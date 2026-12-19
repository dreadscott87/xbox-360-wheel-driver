using System.Globalization;

namespace X360WheelBridge.Wheel;

/// <summary>
/// Decides which OUT packet goes to the receiver next, so the radio is not
/// flooded. Pure logic, no thread: <see cref="RawBackend"/> runs it on its
/// writer thread. Not thread-safe; the caller locks.
/// </summary>
/// <remarks>
/// Why: on hardware every WinUSB write blocked for ~8 ms (a 125 Hz interrupt
/// endpoint), ACKs came back 30-430 ms late with thousands missing, and the
/// wheel's input reports slowed from every 8 ms to every 40-107 ms while the
/// bridge was sending. The receiver or the wheel was building a backlog, so
/// forces arrived hundreds of ms late.
///
/// Rules:
/// - **Budget.** At most Ffb.MaxPacketsPerSecond packets a second, spaced
///   evenly.
/// - **Latest value only.** Updates (constant 08, condition block 04,
///   rumble) are merged per effect: a newer one replaces the queued one in
///   place, so there is never a backlog of stale values.
/// - **Priority.** Constant force first, then the hybrid spring's block
///   (index 7), then control packets (creates, envelopes, start/stop,
///   free, device control) in their original order, then other condition
///   blocks, then rumble.
/// - **Order where it matters.** An update waits while a control packet for
///   the same effect index is still queued (a block before its create would
///   be rejected), and every update waits while a device control or create
///   is queued (the setup sequence).
/// - **In flight.** At most Ffb.MaxInFlight packets that the wheel answers
///   (PROTOCOL.md 4.0.5) may be un-ACKed. An entry that gets no ACK within
///   Ffb.AckTimeoutMs counts as lost and frees its place, so a packet type
///   the wheel does not answer cannot stall the output. ACKs are matched
///   first in, first out, separately for 9S replies and AS replies (to 0B).
/// - A reset (00 00 0B 04) is followed by a 50 ms gap, as setup always did.
/// </remarks>
public sealed class OutputScheduler
{
    public enum Kind { Constant, Spring, Control, Block, Rumble }

    private sealed class Item
    {
        public byte[] Packet = Array.Empty<byte>();
        public Kind Kind;
        public int Index;          // effect index, or -1
        public string? MergeKey;   // updates only
        public bool BlocksAll;     // device control / create: updates wait behind it
        public double GapAfterMs;
        public char AckClass;      // '9', 'A' or '\0'
        public bool Urgent;        // one-shot jolts: before everything else, still within the budget
    }

    private readonly List<Item> _control = new();
    private readonly List<Item> _updates = new();
    private readonly Queue<double> _await9 = new();
    private readonly Queue<double> _awaitA = new();
    private double _lastSentMs = double.NegativeInfinity;
    private double _gapUntilMs = double.NegativeInfinity;

    public OutputScheduler(double maxPerSecond, int maxInFlight, double ackTimeoutMs)
    {
        MaxPerSecond = Math.Max(maxPerSecond, 1);
        MaxInFlight = maxInFlight <= 0 ? int.MaxValue : maxInFlight;   // 0 = no limit
        AckTimeoutMs = Math.Max(ackTimeoutMs, 10);
    }

    public double MaxPerSecond { get; }
    public int MaxInFlight { get; }
    public double AckTimeoutMs { get; }

    public int QueueDepth => _control.Count + _updates.Count;
    public int InFlight => _await9.Count + _awaitA.Count;

    // Counters, for run --latency.
    public long Merged { get; private set; }
    public long Lost { get; private set; }
    public long Acks9 { get; private set; }
    public long AcksA { get; private set; }
    public long Sent9 { get; private set; }
    public long SentA { get; private set; }
    private readonly long[] _sentByKind = new long[5];
    public long SentOf(Kind kind) => _sentByKind[(int)kind];

    /// <summary>Queues one packet (any thread, under the caller's lock).</summary>
    public void Enqueue(byte[] packet, bool urgent = false)
    {
        var item = Classify(packet);
        item.Urgent = urgent;
        if (item.MergeKey is not null)
        {
            for (int i = 0; i < _updates.Count; i++)
            {
                if (_updates[i].MergeKey == item.MergeKey)
                {
                    item.Urgent |= _updates[i].Urgent;   // a kick replaced by a newer level stays first
                    _updates[i] = item;   // the latest value, in the oldest one's place
                    Merged++;
                    return;
                }
            }
            _updates.Add(item);
        }
        else
        {
            _control.Add(item);
        }
    }

    /// <summary>Drops everything queued (shutdown; reconnect).</summary>
    public void Clear()
    {
        _control.Clear();
        _updates.Clear();
        _await9.Clear();
        _awaitA.Clear();
    }

    /// <summary>
    /// The packet to write now, or null to wait. The caller writes it at
    /// once; it counts as sent (and, if answered, in flight) from here.
    /// </summary>
    public byte[]? Next(double nowMs)
    {
        Expire(nowMs);
        if (nowMs < _gapUntilMs || nowMs - _lastSentMs < 1000.0 / MaxPerSecond)
            return null;

        bool roomInFlight = InFlight < MaxInFlight;
        bool setupQueued = _control.Any(c => c.BlocksAll);

        Item? pick = null;
        int updateIndex = -1;
        // Urgent one-shots (Ffb.ShiftKick, Ffb.Impact) first: one packet each
        // at the start and end of a jolt, inside the same budget.
        for (int i = 0; i < _updates.Count && !setupQueued; i++)
        {
            if (_updates[i].Urgent && (_updates[i].AckClass == '\0' || roomInFlight))
            {
                updateIndex = i;
                pick = _updates[i];
                break;
            }
        }
        foreach (var kind in pick is null ? new[] { Kind.Constant, Kind.Spring } : Array.Empty<Kind>())
        {
            updateIndex = FindUpdate(kind, setupQueued, roomInFlight);
            if (updateIndex >= 0) { pick = _updates[updateIndex]; break; }
        }
        if (pick is null && _control.Count > 0 && (roomInFlight || _control[0].AckClass == '\0'))
        {
            pick = _control[0];
            _control.RemoveAt(0);
        }
        if (pick is null)
        {
            foreach (var kind in new[] { Kind.Block, Kind.Rumble })
            {
                updateIndex = FindUpdate(kind, setupQueued, roomInFlight);
                if (updateIndex >= 0) { pick = _updates[updateIndex]; break; }
            }
        }
        if (pick is null)
            return null;
        if (updateIndex >= 0 && _updates.Count > updateIndex && ReferenceEquals(_updates[updateIndex], pick))
            _updates.RemoveAt(updateIndex);

        _lastSentMs = nowMs;
        _gapUntilMs = nowMs + pick.GapAfterMs;
        _sentByKind[(int)pick.Kind]++;
        if (pick.AckClass == '9') { _await9.Enqueue(nowMs); Sent9++; }
        else if (pick.AckClass == 'A') { _awaitA.Enqueue(nowMs); SentA++; }
        return pick.Packet;
    }

    /// <summary>
    /// An ACK arrived: <paramref name="statusNibble"/> 9 or A (byte 3's high
    /// nibble). Returns the round trip in ms of the packet it matches, or NaN.
    /// </summary>
    public double OnAck(int statusNibble, double nowMs)
    {
        Expire(nowMs);
        var queue = statusNibble == 0xA ? _awaitA : _await9;
        if (statusNibble == 0xA) AcksA++; else Acks9++;
        return queue.TryDequeue(out double sent) ? nowMs - sent : double.NaN;
    }

    /// <summary>One line for run --latency: packets/s by type since the last call, queue, in flight, ACK balance.</summary>
    public string TakeStatsLine(double sinceMs)
    {
        double s = Math.Max(sinceMs, 1) / 1000.0;
        long[] now = (long[])_sentByKind.Clone();
        string Rate(Kind k) => ((now[(int)k] - _prevByKind[(int)k]) / s).ToString("0", CultureInfo.InvariantCulture);
        string line = $"out/s const {Rate(Kind.Constant)} spring {Rate(Kind.Spring)} ctrl {Rate(Kind.Control)} " +
                      $"block {Rate(Kind.Block)} rumble {Rate(Kind.Rumble)} (cap {MaxPerSecond:0}) | " +
                      $"queue {QueueDepth} merged {Merged - _prevMerged} | in flight {InFlight}/{(MaxInFlight == int.MaxValue ? "-" : MaxInFlight.ToString(CultureInfo.InvariantCulture))} | " +
                      $"9-acks {Acks9 - _prevAcks9}/{Sent9 - _prevSent9} sent, A-acks {AcksA - _prevAcksA}/{SentA - _prevSentA}, " +
                      $"lost {Lost - _prevLost}";
        Array.Copy(now, _prevByKind, now.Length);
        _prevMerged = Merged; _prevLost = Lost;
        _prevAcks9 = Acks9; _prevSent9 = Sent9; _prevAcksA = AcksA; _prevSentA = SentA;
        return line;
    }

    private readonly long[] _prevByKind = new long[5];
    private long _prevMerged, _prevLost, _prevAcks9, _prevSent9, _prevAcksA, _prevSentA;

    private int FindUpdate(Kind kind, bool setupQueued, bool roomInFlight)
    {
        if (setupQueued)
            return -1;
        for (int i = 0; i < _updates.Count; i++)
        {
            var u = _updates[i];
            if (u.Kind != kind)
                continue;
            if (u.AckClass != '\0' && !roomInFlight)
                continue;
            if (u.Index >= 0 && _control.Any(c => c.Index == u.Index))
                continue;
            return i;
        }
        return -1;
    }

    private void Expire(double nowMs)
    {
        foreach (var q in new[] { _await9, _awaitA })
        {
            while (q.TryPeek(out double sent) && nowMs - sent > AckTimeoutMs)
            {
                q.Dequeue();
                Lost++;
            }
        }
    }

    /// <summary>What kind of packet this is, and how it may be scheduled.</summary>
    internal static (Kind Kind, int Index, string? MergeKey, char AckClass) Describe(byte[] packet)
    {
        var i = Classify(packet);
        return (i.Kind, i.Index, i.MergeKey, i.AckClass);
    }

    private static Item Classify(byte[] p)
    {
        var item = new Item { Packet = p, Kind = Kind.Control, Index = -1 };
        bool effectChannel = p.Length >= 6 && p[0] == 0x00 && p[1] == 0x01 && p[2] == 0x0F && p[3] == 0xC0;
        if (effectChannel)
        {
            int kk = p[4] & 0x7F;
            switch (kk)
            {
                case 0x00:
                    item.Kind = Kind.Rumble;
                    item.MergeKey = "rumble";
                    break;
                case 0x08:
                    item.Kind = Kind.Constant;
                    item.Index = p[5];
                    item.MergeKey = $"08:{p[5]}";
                    break;
                case 0x04:
                    item.Index = p[5];
                    item.Kind = EffectForceOutput.IsSpringIndex(p[5]) ? Kind.Spring : Kind.Block;
                    item.MergeKey = $"04:{p[5]}";
                    break;
                case 0x0B:
                    item.Index = p.Length > 7 ? p[7] : -1;
                    break;
                case 0x02:
                    item.Index = p[5];
                    item.BlocksAll = true;
                    break;
                default:
                    item.Index = p[5];
                    break;
            }
            item.AckClass = kk is >= 0x02 and <= 0x05 or >= 0x07 and <= 0x09 or 0x0C ? '9'
                : kk == 0x0B ? 'A' : '\0';
        }
        else if (p.Length >= 4 && p[0] == 0x00 && p[1] == 0x00 && p[2] == 0x0B)
        {
            item.BlocksAll = true;   // device control: gain, autocentre, reset
            if (p[3] == WheelProtocol.ControlReset)
                item.GapAfterMs = 50;
        }
        return item;
    }
}
