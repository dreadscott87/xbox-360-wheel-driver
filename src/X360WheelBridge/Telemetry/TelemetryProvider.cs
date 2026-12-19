using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace X360WheelBridge.Telemetry;

/// <summary>A source of a game's live telemetry.</summary>
public interface ITelemetryProvider : IDisposable
{
    /// <summary>Short name for the status line, e.g. "evo".</summary>
    string Name { get; }

    /// <summary>Longer name for the header.</summary>
    string Description { get; }

    /// <summary>The latest plausible sample, or null when the game is not running or the data is stale.</summary>
    TelemetrySample? Latest { get; }

    /// <summary>Turned off for the session after implausible data (a wrong layout).</summary>
    bool Disabled { get; }

    void Start();
}

/// <summary>Reads a named page: null when it does not exist (the game is not running).</summary>
public interface IPageSource : IDisposable
{
    /// <summary>Opens the mapping if present; false if absent.</summary>
    bool TryOpen();

    bool IsOpen { get; }

    /// <summary>Copies the start of the page into <paramref name="buffer"/>; false if it cannot be read.</summary>
    bool Read(Span<byte> buffer);

    void Close();
}

/// <summary>A Windows named file mapping, opened read-only and only if it already exists.</summary>
public sealed class SharedMemoryPage : IPageSource
{
    private readonly string _name;
    private readonly int _size;
    private MemoryMappedFile? _file;
    private MemoryMappedViewAccessor? _view;

    public SharedMemoryPage(string name, int size)
    {
        _name = name;
        _size = size;
    }

    public bool IsOpen => _view is not null;

    public bool TryOpen()
    {
        if (_view is not null)
            return true;
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            // OpenExisting never creates the mapping (a created one would
            // look like a game that is running but frozen).
            _file = MemoryMappedFile.OpenExisting(_name, MemoryMappedFileRights.Read);
            _view = _file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Close();
            return false;
        }
    }

    public bool Read(Span<byte> buffer)
    {
        if (_view is null)
            return false;
        int n = (int)Math.Min(Math.Min(buffer.Length, _size), _view.Capacity);
        buffer.Clear();
        for (int i = 0; i < n; i += 4)
        {
            // Aligned 4-byte reads: each field arrives whole.
            if (i + 4 <= n)
                BitConverter.TryWriteBytes(buffer[i..], _view.ReadInt32(i));
            else
                for (int j = i; j < n; j++) buffer[j] = _view.ReadByte(j);
        }
        return true;
    }

    public void Close()
    {
        _view?.Dispose();
        _file?.Dispose();
        _view = null;
        _file = null;
    }

    public void Dispose() => Close();
}

/// <summary>
/// Shared-memory telemetry for the Kunos games: polls the physics page at
/// 100 Hz on its own thread, retries the mapping every 2 s while the game is
/// absent, detects new data by packetId, and turns itself off with one log
/// line if the values are implausible (a layout that does not match).
/// </summary>
public class SharedMemoryTelemetry : ITelemetryProvider
{
    public const double PollIntervalMs = 10.0;
    public const double RetryMs = 2000.0;
    /// <summary>No new packet for this long: the sample is dropped (paused, menu, loading).</summary>
    public const double StaleMs = 1000.0;
    /// <summary>No new packet for this long: the view is closed and reopened (every RetryMs), as a new session may make a new mapping.</summary>
    public const double ReopenAfterMs = 2000.0;
    /// <summary>Implausible packets in a row, with none plausible since the open, before the provider rests (one may be a torn read).</summary>
    public const int RejectAfter = 10;
    /// <summary>After a rejection, the provider tries again this much later.</summary>
    public const double DisabledRetryMs = 30000.0;

    private readonly IPageSource _physics;
    private readonly IPageSource? _static;
    private readonly bool _staticHasMaxRpm;
    private readonly Action<string> _log;
    private readonly byte[] _buffer = new byte[PhysicsPage.Size];
    private readonly byte[] _staticBuffer = new byte[LegacyStaticPage.Size];
    private Thread? _thread;
    private volatile bool _stop;
    private volatile TelemetrySample? _latest;
    private int _lastPacket = int.MinValue, _bad, _staticMaxRpm;
    private double _lastNewMs = double.NegativeInfinity, _nextOpenMs, _disabledUntilMs;
    private bool _everConnected, _connected, _staleLogged, _plausibleSinceOpen;

    public SharedMemoryTelemetry(string name, string description, IPageSource physics, IPageSource? staticPage,
        bool staticHasMaxRpm, Action<string> log)
    {
        Name = name;
        Description = description;
        _physics = physics;
        _static = staticPage;
        _staticHasMaxRpm = staticHasMaxRpm;
        _log = log;
    }

    /// <summary>Assetto Corsa EVO: Local\acevo_pmf_physics / _static.</summary>
    public static SharedMemoryTelemetry AcEvo(Action<string> log) => new("evo", @"Assetto Corsa EVO shared memory (Local\acevo_pmf_physics)",
        new SharedMemoryPage(@"Local\acevo_pmf_physics", PhysicsPage.Size),
        new SharedMemoryPage(@"Local\acevo_pmf_static", EvoStaticPage.Size), false, log);

    /// <summary>AC1, ACC and AC Rally: Local\acpmf_physics / _static.</summary>
    public static SharedMemoryTelemetry AcLegacy(Action<string> log) => new("ac", @"Assetto Corsa / ACC / AC Rally shared memory (Local\acpmf_physics)",
        new SharedMemoryPage(@"Local\acpmf_physics", PhysicsPage.Size),
        new SharedMemoryPage(@"Local\acpmf_static", LegacyStaticPage.Size), true, log);

    public string Name { get; }
    public string Description { get; }

    /// <summary>Resting after implausible data; tries again <see cref="DisabledRetryMs"/> later.</summary>
    public bool Disabled { get; private set; }

    /// <summary>True once this provider has had live data this run (the status line keeps showing it while it waits).</summary>
    public bool EverConnected => _everConnected;

    /// <summary>Reopens so far (stale or vanished mapping).</summary>
    public int Reopens { get; private set; }

    public TelemetrySample? Latest => _latest;

    public void Start()
    {
        if (_thread is not null)
            return;
        _thread = new Thread(Run) { IsBackground = true, Name = $"telemetry-{Name}" };
        _thread.Start();
    }

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        while (!_stop)
        {
            try { Poll(clock.Elapsed.TotalMilliseconds); }
            catch (Exception ex) { _log($"  Telemetry ({Name}): read failed ({ex.Message}); reopening."); CloseAll(); }
            Thread.Sleep((int)PollIntervalMs);
        }
    }

    private void CloseAll()
    {
        _physics.Close();
        _static?.Close();
        _latest = null;
    }

    /// <summary>One poll (the thread calls it every 10 ms; tests call it directly).</summary>
    public void Poll(double nowMs)
    {
        if (Disabled)
        {
            if (nowMs < _disabledUntilMs)
                return;
            Disabled = false;   // try the layout again: a game update or a new session may fix it
            _bad = 0;
            _nextOpenMs = nowMs;
        }
        if (!_physics.IsOpen)
        {
            _latest = null;
            if (nowMs < _nextOpenMs)
                return;
            _nextOpenMs = nowMs + RetryMs;
            if (!_physics.TryOpen())
                return;
            _lastNewMs = nowMs;   // give a just-opened page time to tick
            _plausibleSinceOpen = false;
            _bad = 0;
            ReadStatic();
        }

        if (!_physics.Read(_buffer))
        {
            // The mapping has gone: reopen on the next retry.
            if (_connected)
                _log($"  Telemetry ({Name}): mapping gone, reopening.");
            _connected = false;
            CloseAll();
            return;
        }
        int packet = PhysicsPage.Int(_buffer, PhysicsPage.PacketId);
        if (packet == _lastPacket)
        {
            if (nowMs - _lastNewMs > StaleMs)
                _latest = null;   // paused, in a menu, loading
            if (nowMs - _lastNewMs > ReopenAfterMs)
            {
                // A new session may have made a new mapping: drop this view
                // and handle and open the name again, every RetryMs.
                if (_connected && !_staleLogged)
                {
                    _log($"  Telemetry ({Name}): stale, reopening.");
                    _staleLogged = true;
                }
                _connected = false;
                Reopens++;
                CloseAll();
                _nextOpenMs = Math.Max(_nextOpenMs, nowMs);
            }
            return;
        }
        _lastPacket = packet;
        _lastNewMs = nowMs;

        var sample = PhysicsPage.Parse(_buffer, _staticMaxRpm);
        if (PhysicsPage.Implausible(sample) is { } why)
        {
            _latest = null;
            // Only a fresh open that has never read sense counts against the
            // layout; garbage mid-session (loading) just waits.
            if (!_plausibleSinceOpen && ++_bad >= RejectAfter)
            {
                Disabled = true;
                _disabledUntilMs = nowMs + DisabledRetryMs;
                _connected = false;
                CloseAll();
                _log($"  Telemetry ({Name}): implausible data ({why}) - the layout may not match this game version. Trying again in 30 s.");
            }
            return;
        }
        _bad = 0;
        _plausibleSinceOpen = true;
        _staleLogged = false;
        if (!_connected)
        {
            _connected = true;
            _log(_everConnected ? $"  Telemetry ({Name}): reconnected." : $"  Telemetry: {Description} connected.");
            _everConnected = true;
        }
        _latest = sample;
    }

    private void ReadStatic()
    {
        if (_static is null || !_static.TryOpen() || !_static.Read(_staticBuffer))
            return;
        if (_staticHasMaxRpm)
        {
            int max = LegacyStaticPage.ReadMaxRpm(_staticBuffer);
            _staticMaxRpm = max is > 0 and <= 25000 ? max : 0;
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(200);
        _physics.Dispose();
        _static?.Dispose();
    }
}

/// <summary>All providers; the first with live data wins (EVO before the older games).</summary>
public sealed class TelemetryHub : IDisposable
{
    private readonly ITelemetryProvider[] _providers;

    public TelemetryHub(params ITelemetryProvider[] providers) => _providers = providers;

    public static TelemetryHub Default(Action<string> log) =>
        new(SharedMemoryTelemetry.AcEvo(log), SharedMemoryTelemetry.AcLegacy(log));

    public IReadOnlyList<ITelemetryProvider> Providers => _providers;

    public void Start()
    {
        foreach (var p in _providers) p.Start();
    }

    /// <summary>The provider with a live sample now, and the sample; null if none.</summary>
    public (ITelemetryProvider Provider, TelemetrySample Sample)? Current
    {
        get
        {
            foreach (var p in _providers)
                if (p.Latest is { } s)
                    return (p, s);
            return null;
        }
    }

    /// <summary>
    /// For the status line: the live provider's section, or "tel evo
    /// (waiting) | " for the provider last connected (else the first) when
    /// none is live, so a lost connection is plain to see.
    /// </summary>
    public string StatusText()
    {
        if (Current is { } c)
            return TelemetryEffects.StatusText(c.Provider.Name, c.Sample);
        var shown = _providers.FirstOrDefault(p => p is SharedMemoryTelemetry { EverConnected: true }) ?? _providers.FirstOrDefault();
        return shown is null ? "" : $"tel {shown.Name} ({(shown.Disabled ? "off" : "waiting")}) | ";
    }

    public string Description => string.Join("; ", _providers.Select(p => p.Description)) + " - used when the game runs";

    public void Dispose()
    {
        foreach (var p in _providers) p.Dispose();
    }
}
