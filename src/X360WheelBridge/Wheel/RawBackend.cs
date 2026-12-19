using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using X360WheelBridge.Ffb;
using X360WheelBridge.Native;

namespace X360WheelBridge.Wheel;

/// <summary>
/// Talks to the Xbox 360 wireless receiver directly over WinUSB.
/// </summary>
/// <remarks>
/// The receiver must be bound to WinUSB (see README) rather than to the in-box
/// xusb22 driver, because only one function driver can own the device. In
/// exchange this backend can send output packets of any shape, which is what
/// makes it possible to reach a force command that XInput does not expose.
///
/// Packet layout follows the Linux xpad driver
/// (drivers/input/joystick/xpad.c), which is the reference implementation for
/// the wireless protocol.
/// </remarks>
public sealed class RawBackend : IWheelBackend
{
    // Both the genuine receiver and the common clones.
    private static readonly (ushort Vid, ushort Pid, string Name)[] KnownReceivers =
    {
        (0x045E, 0x0719, "Xbox 360 Wireless Receiver for Windows"),
        (0x045E, 0x0291, "Xbox 360 Wireless Receiver (third-party)"),
    };

    private readonly SafeFileHandle _device;
    private readonly IntPtr _rootInterface;
    private readonly IntPtr _interface;
    private readonly byte _inPipe;
    private readonly byte _outPipe;
    private readonly ForceMapper _mapper;
    private readonly OutputThrottle _throttle;
    private readonly byte[] _forceTemplate;
    private readonly int _leftIndex;
    private readonly int _rightIndex;
    private readonly Thread _reader;
    private readonly object _stateGate = new();

    private volatile bool _running = true;
    private WheelReport _latest;
    private uint _sequence;

    // What the receiver last said about the pad, and whether a real input
    // report has arrived since. The wheel only sends a report when something
    // changes, so an idle wheel is silent: silence means "unchanged", never
    // "zero". Only a presence packet saying the pad is gone means disconnected.
    private enum Presence { Unknown, Present, Absent }
    private volatile Presence _presence = Presence.Unknown;
    private volatile bool _hasReport;
    private long _lastReportTicks;

    // Non-report packets seen, for monitor's diagnostics.
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _otherPackets = new();
    private readonly HashSet<string> _otherSeen = new();

    private readonly int _slot;
    private readonly EffectForceOutput? _effect;
    private readonly double _rumbleGain;
    private readonly double _rumbleFloorPercent;

    /// <summary>
    /// The effect-upload force output (real torque), or null when
    /// Ffb.RawForceMode is RumblePacket.
    /// </summary>
    public EffectForceOutput? EffectOutput => _effect;
    private readonly object _writeGate = new();

    private RawBackend(SafeFileHandle device, IntPtr rootInterface, IntPtr iface,
        byte inPipe, byte outPipe, string description, FfbConfig ffb, int slot, string? dumpPath)
    {
        _slot = Math.Clamp(slot, 0, 3);
        _device = device;
        _rootInterface = rootInterface;
        _interface = iface;
        _inPipe = inPipe;
        _outPipe = outPipe;
        Description = description;
        _mapper = new ForceMapper(ffb);
        _throttle = new OutputThrottle(ffb.ResendIntervalMs);
        (_forceTemplate, _leftIndex, _rightIndex) = ParseForceTemplate(ffb.RawForcePacket);
        if (ffb.RawForceMode == RawForceMode.Effect)
            _effect = new EffectForceOutput(packet => SendRawPacket(packet), ffb);
        _rumbleGain = ffb.RumbleMode != RumbleMode.Off ? 1.0 : 0.0;
        _rumbleFloorPercent = ffb.RumbleFloorPercent;

        // Before the reader and the first packets, so the dump has everything.
        if (dumpPath is not null)
        {
            try { _dump = new PacketDump(dumpPath); }
            catch (Exception ex) { DumpError = ex.Message; }
        }

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "wheelbridge-usb-reader" };
        _reader.Start();

        // Ask the receiver whether a pad is bound to this slot, so a wheel that
        // is connected but idle is not mistaken for one that is absent, and
        // light the player LED: nothing else does in raw mode, and without it
        // the ring keeps flashing as if still searching. The LED is sent again
        // on every connect (see ProcessPacket).
        RequestPresence();
        SetLed();
    }

    public string Name => "Raw (WinUSB)";
    public string Description { get; }
    public bool IsConnected => _presence != Presence.Absent && (_hasReport || _presence == Presence.Present);

    public WheelLinkState LinkState =>
        _presence == Presence.Absent ? WheelLinkState.Disconnected
        : _hasReport ? WheelLinkState.Reporting
        : _presence == Presence.Present ? WheelLinkState.AwaitingReport
        : WheelLinkState.Unknown;

    public TimeSpan? SinceLastReport =>
        _hasReport ? System.Diagnostics.Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastReportTicks)) : null;

    /// <summary>
    /// If set, called from the reader thread with every packet received, as
    /// hex. For monitor --verbose.
    /// </summary>
    public Action<string>? PacketTap { get; set; }

    /// <summary>
    /// Distinct non-report packets received since the last call (first 12
    /// bytes, hex), for diagnostics. Each distinct packet is returned once.
    /// </summary>
    public List<string> DrainOtherPackets()
    {
        var list = new List<string>();
        while (_otherPackets.TryDequeue(out string? hex))
            list.Add(hex);
        return list;
    }

    /// <summary>
    /// Presence inquiry, as the Linux xpad driver sends when it starts a
    /// wireless pad (xpad_inquiry_pad_presence): 08 00 0F C0 then zeros. The
    /// receiver answers with a presence packet for this slot. Note this is
    /// NOT the 00 00 08 LED / power-off family; it starts with 0x08.
    /// </summary>
    public void RequestPresence()
    {
        try { SendRawPacket(new byte[] { 0x08, 0x00, 0x0F, 0xC0, 0, 0, 0, 0, 0, 0, 0, 0 }); }
        catch { /* best effort: a missing answer only leaves presence Unknown */ }
    }
    public bool SupportsRawOutput => true;

    /// <summary>Force packet currently in use, for display.</summary>
    public string ForcePacketDescription => string.Join(' ',
        _forceTemplate.Select((b, i) =>
            i == _leftIndex ? "{L}" : i == _rightIndex ? "{R}" : b.ToString("X2")));

    // -----------------------------------------------------------------------

    /// <summary>
    /// Every plugged-in Xbox 360 receiver, with its driver and, if WinUSB
    /// exposes one, the device interface path raw mode opens.
    /// </summary>
    /// <remarks>
    /// The hub's GUID_DEVINTERFACE_USB_DEVICE interface says which receivers
    /// are present but cannot be opened with WinUSB. The openable path is the
    /// interface WinUSB registers from the device's DeviceInterfaceGUIDs value:
    /// the project GUID written by tools/bind-clone-receiver.ps1, or whatever
    /// GUID Zadig/libwdi generated for its install.
    /// </remarks>
    public static List<ReceiverDevice> FindReceivers()
    {
        var instances = new List<(string Id, string Name)>();
        void Collect(Guid interfaceGuid)
        {
            foreach (string path in WinUsb.EnumerateInterfacePaths(interfaceGuid))
            {
                string? name = KnownReceiverName(path);
                string? id = name is null ? null : WinUsb.InstanceIdFromPath(path);
                if (id is not null && !instances.Exists(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                    instances.Add((id, name!));
            }
        }
        Collect(WinUsb.UsbDeviceInterface);
        Collect(WinUsb.BridgeInterfaceGuid);

        var found = new List<ReceiverDevice>();
        foreach (var (id, name) in instances)
        {
            var registered = WinUsb.ReadDeviceInterfaceGuids(id);
            var candidates = new List<Guid> { WinUsb.BridgeInterfaceGuid };
            foreach (Guid g in registered)
                if (g != WinUsb.UsbDeviceInterface && !candidates.Contains(g))
                    candidates.Add(g);

            string needle = id.Replace('\\', '#').ToLowerInvariant();
            string? winUsbPath = null;
            foreach (Guid g in candidates)
            {
                winUsbPath = WinUsb.EnumerateInterfacePaths(g)
                    .FirstOrDefault(p => p.ToLowerInvariant().Contains(needle));
                if (winUsbPath is not null)
                    break;
            }

            found.Add(new ReceiverDevice(id, name, WinUsb.ReadService(id), registered, winUsbPath));
        }
        return found;
    }

    private static string? KnownReceiverName(string path)
    {
        string lower = path.ToLowerInvariant();
        foreach (var (vid, pid, name) in KnownReceivers)
            if (lower.Contains($"vid_{vid:x4}&pid_{pid:x4}"))
                return name;
        return null;
    }

    /// <summary>
    /// Opens pad slot <paramref name="padIndex"/> (0-3) on the first receiver
    /// that WinUSB will accept.
    /// </summary>
    public static RawBackend? Open(int padIndex, FfbConfig ffb, out string error, string? dumpPath = null)
    {
        var receivers = FindReceivers();
        if (receivers.Count == 0)
        {
            error = "no Xbox 360 wireless receiver found (looked for USB VID 045E, PID 0719 or 0291).";
            return null;
        }

        var problems = new List<string>();
        foreach (var receiver in receivers)
        {
            string name = receiver.Name;
            if (receiver.WinUsbPath is null)
            {
                problems.Add($"{name}: {receiver.Diagnose()}");
                continue;
            }

            var device = WinUsb.Open(receiver.WinUsbPath);
            if (device.IsInvalid)
            {
                int err = Marshal.GetLastPInvokeError();
                problems.Add($"{name}: could not open {receiver.WinUsbPath}: {new Win32Exception(err).Message} " +
                             $"(0x{err:X8}). Is another program using it?");
                continue;
            }

            if (!WinUsb.Initialize(device, out IntPtr root))
            {
                int err = Marshal.GetLastPInvokeError();
                device.Dispose();
                problems.Add($"{name}: WinUsb_Initialize failed on {receiver.WinUsbPath}: " +
                             $"{new Win32Exception(err).Message} (0x{err:X8}). Service: {receiver.Service ?? "none"}.");
                continue;
            }

            // Pad N lives on USB interface 2N. WinUsb_Initialize hands back
            // interface 0, and associated interface index i is interface i+1.
            IntPtr iface = root;
            if (padIndex > 0)
            {
                if (!WinUsb.GetAssociatedInterface(root, (byte)(2 * padIndex - 1), out iface))
                {
                    WinUsb.Free(root);
                    device.Dispose();
                    problems.Add($"{name}: pad slot {padIndex} is not available on this receiver.");
                    continue;
                }
            }

            if (!TryFindPipes(iface, out byte inPipe, out byte outPipe))
            {
                if (iface != root) WinUsb.Free(iface);
                WinUsb.Free(root);
                device.Dispose();
                problems.Add($"{name}: no interrupt IN/OUT pipe pair on pad slot {padIndex}.");
                continue;
            }

            // Without a timeout a read blocks forever while the wheel is off,
            // which would leave the reader thread unkillable.
            WinUsb.SetPipeTimeout(iface, inPipe, 250);
            WinUsb.SetPipeTimeout(iface, outPipe, 250);

            error = "";
            return new RawBackend(device, root, iface, inPipe, outPipe,
                $"{name}, pad slot {padIndex}, IN 0x{inPipe:X2} / OUT 0x{outPipe:X2}", ffb, padIndex, dumpPath);
        }

        error = string.Join(Environment.NewLine, problems);
        return null;
    }

    private static bool TryFindPipes(IntPtr iface, out byte inPipe, out byte outPipe)
    {
        inPipe = 0;
        outPipe = 0;
        if (!WinUsb.QueryInterfaceSettings(iface, out var descriptor))
            return false;

        for (byte i = 0; i < descriptor.bNumEndpoints; i++)
        {
            if (!WinUsb.QueryPipe(iface, i, out var pipe))
                continue;
            if (pipe.PipeType != WinUsb.UsbdPipeTypeInterrupt)
                continue;

            if ((pipe.PipeId & 0x80) != 0)
            {
                if (inPipe == 0) inPipe = pipe.PipeId;
            }
            else
            {
                if (outPipe == 0) outPipe = pipe.PipeId;
            }
        }

        return inPipe != 0 && outPipe != 0;
    }

    // -----------------------------------------------------------------------

    private const int ErrorSemTimeout = 121;   // WinUSB's pipe timeout

    private PacketDump? _dump;

    /// <summary><c>--dump-in</c> file in use (full path), or null.</summary>
    public string? DumpPath => _dump?.Path;

    /// <summary>Why the dump file could not be opened, or null.</summary>
    public string? DumpError { get; private set; }

    private void ReadLoop()
    {
        var buffer = new byte[32];
        int lastError = 0;
        while (_running)
        {
            if (!WinUsb.Read(_interface, _inPipe, buffer, out int transferred))
            {
                // A timeout is the normal state when the wheel is idle or off.
                // Anything else goes in the dump (once per change of error):
                // a read that fails for another reason loses that packet.
                int error = Marshal.GetLastPInvokeError();
                if (error != ErrorSemTimeout && error != lastError && _running)
                    _dump?.InError(error);
                lastError = error;
                Thread.Sleep(2);
                continue;
            }
            lastError = 0;
            // Raw, before the tap and before any parsing or filtering.
            _dump?.In(buffer, transferred);
            if (transferred >= 2)
            {
                PacketTap?.Invoke(Convert.ToHexString(buffer, 0, transferred));
                ProcessPacket(buffer.AsSpan(0, transferred));
            }
        }
    }

    /// <summary>
    /// Decodes one receiver packet.
    /// Byte 0 bit 3 flags a presence change, byte 1 bit 7 is "controller
    /// present", byte 1 == 0x01 marks a pad data packet whose gamepad report
    /// starts at byte 4 (type 0x00, then its length).
    /// </summary>
    private readonly Stopwatch _stallClock = Stopwatch.StartNew();
    private readonly InputStallDetector _stall = new(0);

    /// <summary>
    /// The "connected but not sending input" hint, once per occurrence, or
    /// null. See <see cref="InputStallDetector"/>. Poll it about once a second.
    /// </summary>
    public string? TakeInputStallHint() => _stall.TakeHint(_stallClock.Elapsed.TotalMilliseconds);

    private void ProcessPacket(ReadOnlySpan<byte> d)
    {
        double stallNow = _stallClock.Elapsed.TotalMilliseconds;
        if ((d[0] & 0x08) != 0)
        {
            if ((d[1] & 0x80) != 0)
            {
                // Connected (or reconnected). No report yet: _hasReport stays
                // false until the wheel sends one, since it may have moved.
                _stall.OnConnect(stallNow);
                MarkPresent();
            }
            else
            {
                // A real disconnect: the held position is stale from here on,
                // and a reconnected wheel may be anywhere.
                _presence = Presence.Absent;
                _hasReport = false;
                _stall.OnDisconnect(stallNow);
                _effect?.Invalidate();   // the wheel forgets its effects when it drops
                lock (_schedulerGate)
                    _scheduler?.Clear(); // nothing queued is wanted by a wheel that has gone
                _rumbleSmall = _rumbleBig = 0;   // ...and its rumble
            }
        }

        // Only an input report counts: message type 0x01 with payload type
        // 0x00. Byte 5 is not a usable length on the wheel (seen as 0x02 on
        // hardware while steering data was valid), so it is not checked.
        // Status, battery, link and acknowledgement packets must not be
        // decoded as controls.
        if (d[1] != 0x01 || d.Length < 18 || d[4] != 0x00)
        {
            // Block-load ACK 00 00 00 9S: S = 4/5 means a block of ours was
            // rejected, so the effect is not what we think - set it up again.
            // (S = 8, memory full, cannot follow our own create: setup resets
            // the effect memory first. AS replies to 0B use bit 8 as a
            // sequence toggle, not an error.)
            if (d.Length >= 4 && d[0] == 0 && d[1] == 0 && d[2] == 0 && ((d[3] >> 4) == 0x9 || (d[3] >> 4) == 0xA))
            {
                double ackMs = Diagnostics.LatencyProbe.NowMs;
                if (_scheduler is not null)
                {
                    double rtt;
                    lock (_schedulerGate)
                        rtt = _scheduler?.OnAck(d[3] >> 4, ackMs) ?? double.NaN;
                    Latency?.AckRoundTrip.Add(rtt);
                }
                else
                {
                    Latency?.OnAck(ackMs);
                }
            }
            if (d.Length >= 5 && d[0] == 0 && d[1] == 0 && d[2] == 0 && (d[3] >> 4) == 0x9
                && ((d[3] & 0x0F) == 0x4 || (d[3] & 0x0F) == 0x5))
                _effect?.OnRejected();
            if (d.Length >= 2 && d[0] == 0x00 && d[1] == 0xF8)
                _stall.OnF8(stallNow);
            else if ((d[0] & 0x08) == 0 || (d[1] & 0x80) != 0)
                _stall.OnStatusPacket(stallNow);   // not a "pad gone" presence packet
            NoteOther(d);
            return;
        }

        var p = d[4..];
        var report = new WheelReport
        {
            // The two button bytes use the same bit order as XInput, low byte
            // first, so they can be concatenated directly.
            Buttons = (ushort)(p[2] | (p[3] << 8)),
            Brake = p[4],
            Accelerator = p[5],
            Steering = (short)(p[6] | (p[7] << 8)),
        };

        double arrivalMs = Latency is not null ? Diagnostics.LatencyProbe.NowMs : 0;
        lock (_stateGate)
        {
            report.Sequence = ++_sequence;
            _latest = report;
            if (Latency is { } probe)
            {
                if (_latestArrivalMs > 0 && arrivalMs - _latestArrivalMs < 200)
                    probe.InInterval.Add(arrivalMs - _latestArrivalMs);
                _latestArrivalMs = arrivalMs;
            }
        }
        Interlocked.Exchange(ref _lastReportTicks, System.Diagnostics.Stopwatch.GetTimestamp());
        _hasReport = true;
        _stall.OnInputReport(stallNow);
        MarkPresent();
    }

    /// <summary>
    /// Records the pad as present; on a transition from absent/unknown, lights
    /// the player LED again (the wheel forgets it on every reconnect). The
    /// write is done off the reader thread so reading never waits on it.
    /// </summary>
    private void MarkPresent()
    {
        if (_presence == Presence.Present)
            return;
        _presence = Presence.Present;
        _effect?.Invalidate();   // a (re)joined wheel has none of our host state
        ThreadPool.QueueUserWorkItem(_ => { try { if (_running) SetLed(); } catch { /* best effort */ } });
    }

    private void NoteOther(ReadOnlySpan<byte> d)
    {
        string hex = Convert.ToHexString(d[..Math.Min(d.Length, 12)]);
        lock (_otherSeen)
        {
            if (_otherSeen.Count < 256 && _otherSeen.Add(hex))
                _otherPackets.Enqueue(hex);
        }
    }

    /// <summary>
    /// The last input report the wheel sent. The wheel only reports changes,
    /// so this stays valid while it is idle. False before the first report
    /// since opening, and after the receiver says the pad has gone.
    /// </summary>
    /// <summary>`run --latency`: the probe to feed, or null (nothing is measured).</summary>
    public Diagnostics.LatencyProbe? Latency { get; set; }

    private double _latestArrivalMs;

    /// <summary>When the latest input report arrived (LatencyProbe.NowMs), with --latency; else 0.</summary>
    public double LatestArrivalMs
    {
        get { lock (_stateGate) return _latestArrivalMs; }
    }

    // ---- Output scheduling (run) --------------------------------------------

    private OutputScheduler? _scheduler;
    private Thread? _writer;
    private volatile bool _writerRunning;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _schedulerGate = new();

    /// <summary>
    /// run: OUT packets go through an <see cref="OutputScheduler"/> on a
    /// writer thread of their own (budget, latest value only, priority, ACKs
    /// in flight), so a write (~8 ms on the receiver's interrupt endpoint)
    /// never holds up the run loop, and the radio is not flooded. The bench
    /// commands keep writing directly.
    /// </summary>
    public void EnableOutputScheduler(FfbConfig ffb)
    {
        if (_scheduler is not null)
            return;
        _scheduler = new OutputScheduler(ffb.MaxPacketsPerSecond, ffb.MaxInFlight, ffb.AckTimeoutMs);
        if (_effect is not null)
            _effect.SenderSpaces = true;
        _writerRunning = true;
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "wheelbridge-usb-writer", Priority = ThreadPriority.AboveNormal };
        _writer.Start();
    }

    private void WriteLoop()
    {
        while (_writerRunning)
        {
            byte[]? packet;
            lock (_schedulerGate)
                packet = _scheduler?.Next(Diagnostics.LatencyProbe.NowMs);
            if (packet is null)
            {
                _wake.WaitOne(2);
                continue;
            }
            try { Write(packet); } catch { /* the device may be gone; the reader notices */ }
        }
    }

    /// <summary>run --latency: the scheduler's packets/s by type, queue and ACK balance, or null.</summary>
    public string? TakeOutputStats(double sinceMs)
    {
        lock (_schedulerGate)
            return _scheduler?.TakeStatsLine(sinceMs);
    }

    private void StopWriter()
    {
        if (_writer is null)
            return;
        _writerRunning = false;
        _wake.Set();
        _writer.Join(TimeSpan.FromMilliseconds(500));
        lock (_schedulerGate)
        {
            _scheduler?.Clear();
            _scheduler = null;
        }
        if (_effect is not null)
            _effect.SenderSpaces = false;
        _writer = null;
    }

    public bool TryRead(out WheelReport report)
    {
        lock (_stateGate)
            report = _latest;
        return _hasReport && _presence != Presence.Absent;
    }

    /// <summary>
    /// Applies a signed torque (-1 left .. +1 right). In Effect mode this is a
    /// live update of the wheel's constant-force effect (+ = rim right, as
    /// measured on hardware); call it every FFB tick, which also keeps the
    /// effect alive. In RumblePacket mode it drives the two rumble channels.
    /// </summary>
    public void SetForce(double torque)
    {
        if (_effect is not null)
        {
            _effect.Update(EffectForceOutput.ToMagnitude(_mapper.Shape(torque)));
            return;
        }
        var (left, right) = _mapper.Map(torque);
        SetForceChannels(left, right);
    }

    // Rumble texture (Effect mode). Sent on change, at most every
    // RumbleMinIntervalMs; a held non-zero level is refreshed now and then in
    // case a packet was lost on the radio link.
    private const int RumbleMinIntervalMs = 20;
    private const int RumbleRefreshMs = 500;
    private readonly Stopwatch _rumbleClock = Stopwatch.StartNew();
    private byte _rumbleSmall, _rumbleBig;
    private double _rumbleSentMs = double.NegativeInfinity;

    /// <summary>Last rumble bytes sent by <see cref="SetRumble"/> (small, big).</summary>
    public (byte Small, byte Big) LastRumble => (_rumbleSmall, _rumbleBig);

    /// <summary>
    /// Effect mode: drives the rumble motors with texture, 0..1 per motor,
    /// independently of the steering torque. Rate-limited and sent only on
    /// change. Does nothing in RumblePacket mode, where the rumble packet
    /// carries the torque itself.
    /// </summary>
    public void SetRumble(double small, double big)
    {
        if (_effect is null)
            return;
        byte s = FfbEngine.RumbleByte(small * _rumbleGain, _rumbleFloorPercent);
        byte b = FfbEngine.RumbleByte(big * _rumbleGain, _rumbleFloorPercent);
        // Game rumble from the virtual pad (Pad.ForwardRumble): the louder wins.
        s = Math.Max(s, _externalSmall);
        b = Math.Max(b, _externalBig);
        s = Math.Max(s, _telemetrySmall);
        // Ffb.ShiftKick / Ffb.Impact: absolute levels, not scaled by
        // RumbleGain. While a kick plays it is all the motors do (the
        // texture is held off), so the kick's own motor pattern is felt.
        int kick = _kickRumble;
        if (kick != 0)
        {
            s = (byte)(kick & 0xFF);
            b = (byte)(kick >> 8);
        }
        bool kickEdge = kick != _kickSent;
        _kickSent = kick;
        SendRumble(s, b, urgent: kickEdge);
    }

    private volatile int _kickRumble;
    private int _kickSent;

    /// <summary>
    /// Shift kick / impact rumble per motor (both 0 = none), applied on the
    /// next <see cref="SetRumble"/> in place of the texture; its start and end
    /// go out ahead of everything else.
    /// </summary>
    public void SetKickRumble(byte small, byte big) => _kickRumble = small | (big << 8);

    private volatile byte _telemetrySmall;

    /// <summary>Telemetry rumble (rev buzz, kerbs) on the small motor, absolute 0-255; the louder wins.</summary>
    public void SetTelemetryRumble(byte small) => _telemetrySmall = small;

    private volatile byte _externalSmall, _externalBig;

    /// <summary>
    /// Rumble from another source (a game's XInput rumble on the virtual
    /// pad), combined with the texture rumble by taking the louder of the
    /// two on the next <see cref="SetRumble"/>. Any thread.
    /// </summary>
    public void SetExternalRumble(byte small, byte big)
    {
        _externalSmall = small;
        _externalBig = big;
    }

    private void SendRumble(byte small, byte big, bool urgent = false)
    {
        double now = _rumbleClock.Elapsed.TotalMilliseconds;
        bool changed = small != _rumbleSmall || big != _rumbleBig;
        bool stopping = changed && small == 0 && big == 0;
        bool refresh = !changed && (small | big) != 0 && now - _rumbleSentMs >= RumbleRefreshMs;
        if (!stopping && !refresh && !(changed && (urgent || now - _rumbleSentMs >= RumbleMinIntervalMs)))
            return;
        SendRawPacket(WheelProtocol.Rumble(small, big), urgent && changed);
        _rumbleSmall = small;
        _rumbleBig = big;
        _rumbleSentMs = now;
    }

    /// <summary>Effect mode only: sets the raw magnitude, -127..127, bypassing the mapping.</summary>
    public void SetEffectMagnitude(sbyte magnitude)
    {
        if (_effect is null)
            throw new InvalidOperationException("Ffb.RawForceMode is RumblePacket; set it to Effect.");
        _effect.Update(magnitude);
    }

    public void SetForceChannels(byte left, byte right)
    {
        if (!_throttle.ShouldSend(left, right))
            return;

        var packet = (byte[])_forceTemplate.Clone();
        if (_leftIndex >= 0) packet[_leftIndex] = left;
        if (_rightIndex >= 0) packet[_rightIndex] = right;
        SendRawPacket(packet);
    }

    /// <summary>
    /// Sends one packet. Refuses anything on <see cref="WheelProtocol.WhyDangerous"/>'s
    /// list (power-off, input kill, resets) by throwing.
    /// </summary>
    public void SendRawPacket(ReadOnlySpan<byte> packet) => SendRawPacket(packet, urgent: false);

    /// <summary>As <see cref="SendRawPacket(ReadOnlySpan{byte})"/>; urgent packets go out first through the scheduler.</summary>
    public void SendRawPacket(ReadOnlySpan<byte> packet, bool urgent)
    {
        string? danger = WheelProtocol.WhyDangerous(packet);
        if (danger is not null)
            throw new InvalidOperationException($"refusing to send {WheelProtocol.Hex(packet)}: {danger}");
        if (_scheduler is not null)
        {
            lock (_schedulerGate)
            {
                if (_scheduler is { } scheduler)
                {
                    scheduler.Enqueue(packet.ToArray(), urgent);
                    _wake.Set();
                    return;
                }
            }
        }
        Write(packet);
    }

    /// <summary>
    /// Sends one packet with no danger check. Only for `WheelBridge send --unsafe`.
    /// </summary>
    public void SendRawPacketUnchecked(ReadOnlySpan<byte> packet) => Write(packet);

    private byte[]? _lastEffectPacket;

    /// <summary>
    /// The wheel drops an effect-channel packet identical to the previous one
    /// (it treats it as a retransmission). Bit 7 of the report type is a toggle
    /// it ignores, so a repeat of the last effect packet goes out with that bit
    /// flipped. Rumble (report type 00) is never flipped and is not compared. <see cref="LastSent"/> holds what went out.
    /// </summary>
    private long _packetsWritten, _rateCount;
    private double _rateMs = double.NaN, _rate;

    /// <summary>OUT packets per second, measured over the last second or so (status line).</summary>
    public double PacketsPerSecond(double nowMs)
    {
        long count = Interlocked.Read(ref _packetsWritten);
        if (double.IsNaN(_rateMs))
        {
            _rateMs = nowMs;
            _rateCount = count;
        }
        else if (nowMs - _rateMs >= 1000)
        {
            _rate = (count - _rateCount) * 1000.0 / (nowMs - _rateMs);
            _rateMs = nowMs;
            _rateCount = count;
        }
        return _rate;
    }

    private void Write(ReadOnlySpan<byte> packet)
    {
        Interlocked.Increment(ref _packetsWritten);
        var buffer = packet.ToArray();
        lock (_writeGate)
        {
            bool effectChannel = buffer.Length >= 5 && buffer.AsSpan(0, 4).SequenceEqual(WheelProtocol.FfbHeader)
                                 && (buffer[4] & 0x7F) != 0;
            if (effectChannel)
            {
                if (_lastEffectPacket is not null && _lastEffectPacket.AsSpan().SequenceEqual(buffer))
                    buffer[4] ^= 0x80;
                _lastEffectPacket = buffer;
            }
            // Rumble (report type 00) neither flips the toggle nor counts as
            // "the previous packet": comparing effect packets only with each
            // other means a repeat is flipped even with rumble sent in
            // between, which is safe whichever way the wheel compares.
            LastSent = buffer;
            var probe = Latency;
            double t0 = probe is not null ? Diagnostics.LatencyProbe.NowMs : 0;
            bool ok = WinUsb.Write(_interface, _outPipe, buffer, out _);
            if (probe is not null)
            {
                probe.WriteBlock.Add(Diagnostics.LatencyProbe.NowMs - t0);
                // Report types the wheel answers (PROTOCOL.md 4.0.5).
                int kk = effectChannel ? buffer[4] & 0x7F : 0;
                if (ok && _scheduler is null && kk is >= 0x02 and <= 0x05 or >= 0x07 and <= 0x09 or 0x0B or 0x0C)
                    probe.OnAckablePacketSent(t0);
            }
            _dump?.Out(buffer, ok);
        }
    }

    /// <summary>The bytes of the last packet written (after any toggle), for display.</summary>
    public byte[]? LastSent { get; private set; }

    /// <summary>
    /// Lights this slot's player quadrant solid: xpad's XPAD_360W LED packet
    /// 00 00 08 (0x40 + code), code 6..9 = "player 1..4 on".
    /// </summary>
    /// <remarks>
    /// This is the 00 00 08 family that discover must never probe, because
    /// 00 00 08 C0 switches the wheel off. Here the byte is fixed and checked:
    /// only 0x46-0x49 can be sent.
    /// </remarks>
    public void SetLed()
    {
        byte command = LedCommandByte(_slot);
        SendRawPacket(new byte[] { 0x00, 0x00, 0x08, command, 0, 0, 0, 0, 0, 0, 0, 0 });
    }

    /// <summary>Byte 3 of the LED packet for a slot: 0x46-0x49, never anything else.</summary>
    internal static byte LedCommandByte(int slot)
    {
        byte command = (byte)(0x40 + 6 + Math.Clamp(slot, 0, 3));
        if (command < 0x46 || command > 0x49)
            throw new InvalidOperationException($"refusing LED byte 0x{command:X2}: only 0x46-0x49 are allowed (0xC0 is power-off)");
        return command;
    }

    /// <summary>
    /// A gentle attempt to wake a wheel that the receiver reports present but
    /// that sends no input: the presence inquiry, the player LED, autocentre
    /// on and rumble off - all packets the bridge already sends on every start
    /// or exit, none from the reset / power-off families. The effect is set up
    /// again from scratch once reports flow. Returns what was sent, for the log.
    /// </summary>
    public string GentleReinit()
    {
        var sent = new List<string>();
        void Step(string name, Action send)
        {
            try { send(); sent.Add(name); } catch { /* best effort */ }
            Thread.Sleep(20);
        }

        Step("presence inquiry", RequestPresence);
        Step("LED", SetLed);
        if (_effect is not null)
            Step("autocentre on", () => SendRawPacket(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn)));
        Step("rumble off", () => SendRawPacket(WheelProtocol.RumbleOff()));
        _rumbleSmall = _rumbleBig = 0;
        _effect?.Invalidate();
        return string.Join(", ", sent);
    }

    /// <summary>Stops the 60 s stall hint repeating one already given elsewhere.</summary>
    public void SuppressInputStallHint() => _stall.MarkWarned();

    public void StopForce()
    {
        _throttle.Invalidate();
        _mapper.Reset();
        SetForceChannels(0, 0);
        _rumbleSmall = _rumbleBig = 0;   // that was a rumble-off packet too
        _effect?.Zero();
    }

    public void Dispose()
    {
        // Effect mode: one spaced sequence that zeroes, stops and frees the
        // effect, gives the wheel its autocentre back and stops the rumble
        // (EffectForceOutput.Shutdown). StopForce would only add a duplicate
        // zero and rumble-off in front of it.
        // The shutdown sequence goes out directly, spaced, after anything
        // still queued is dropped.
        StopWriter();
        if (_effect is not null)
        {
            try { _effect.Shutdown(); } catch { }
        }
        else
        {
            try { StopForce(); } catch { /* the device may already be gone */ }
        }

        _running = false;
        try { WinUsb.AbortPipe(_interface, _inPipe); } catch { }
        _reader.Join(TimeSpan.FromMilliseconds(750));

        if (_interface != _rootInterface)
            WinUsb.Free(_interface);
        WinUsb.Free(_rootInterface);
        _device.Dispose();
        _dump?.Dispose();   // after the shutdown packets, so they are in it
        _dump = null;
    }

    // -----------------------------------------------------------------------

    /// <summary>
    /// Parses a template such as "00 01 0F C0 00 {L} {R} 00 ..." into a byte
    /// array plus the positions of the two force channels.
    /// </summary>
    public static (byte[] Packet, int LeftIndex, int RightIndex) ParseForceTemplate(string template)
    {
        var tokens = template.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var bytes = new byte[tokens.Length];
        int leftIndex = -1, rightIndex = -1;

        for (int i = 0; i < tokens.Length; i++)
        {
            string t = tokens[i].Trim();
            if (t.Equals("{L}", StringComparison.OrdinalIgnoreCase)) { leftIndex = i; continue; }
            if (t.Equals("{R}", StringComparison.OrdinalIgnoreCase)) { rightIndex = i; continue; }

            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                t = t[2..];
            if (!byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                throw new FormatException($"'{tokens[i]}' is not a hex byte, {{L}} or {{R}} (in force packet template).");
        }

        if (leftIndex < 0 && rightIndex < 0)
            throw new FormatException("The force packet template contains neither {L} nor {R}.");

        return (bytes, leftIndex, rightIndex);
    }
}

/// <summary>A plugged-in receiver as raw mode sees it.</summary>
/// <param name="InstanceId">Device instance ID, e.g. USB\VID_045E&amp;PID_0291\6&amp;2F985C08&amp;0&amp;13.</param>
/// <param name="Service">Function driver service (xusb22, WINUSB, ...), or null if none.</param>
/// <param name="RegisteredGuids">Its Device Parameters\DeviceInterfaceGUIDs.</param>
/// <param name="WinUsbPath">The WinUSB interface path to open, or null if there is none.</param>
public sealed record ReceiverDevice(
    string InstanceId, string Name, string? Service, IReadOnlyList<Guid> RegisteredGuids, string? WinUsbPath)
{
    private const string BindScript = @"tools\bind-clone-receiver.ps1 -Driver WinUSB";

    /// <summary>Why there is no WinUSB path to open, in terms of what to do about it.</summary>
    public string Diagnose()
    {
        string service = Service ?? "";
        if (service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase))
        {
            return RegisteredGuids.Count == 0
                ? "bound to WinUSB, but the device has no DeviceInterfaceGUIDs value, so WinUSB exposes " +
                  $"no interface to open. Run {BindScript} (it sets the value and restarts the device)."
                : "bound to WinUSB with DeviceInterfaceGUIDs " +
                  string.Join(", ", RegisteredGuids.Select(g => g.ToString("B"))) +
                  $", but no such interface is present. Restart the device (pnputil /restart-device \"{InstanceId}\"), " +
                  $"replug it, or run {BindScript}.";
        }
        if (service.Equals("xusb22", StringComparison.OrdinalIgnoreCase))
            return $"bound to the in-box xusb22 (XInput) driver, not WinUSB. Switch with {BindScript} (or Zadig) - see README: Raw mode.";
        if (service.Length == 0)
            return $"has no driver installed. Run {BindScript}.";
        return $"bound to the '{service}' driver, not WinUSB. Switch with {BindScript} (or Zadig).";
    }
}
