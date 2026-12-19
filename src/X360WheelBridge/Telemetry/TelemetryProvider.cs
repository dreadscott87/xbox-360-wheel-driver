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
    public const double StaleMs = 1000.0;
    /// <summary>Implausible new packets in a row before the provider gives up (one may be a torn read).</summary>
    public const int RejectAfter = 10;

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
    private double _lastNewMs = double.NegativeInfinity, _nextOpenMs;
    private bool _announced;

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
    public bool Disabled { get; private set; }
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
        while (!_stop && !Disabled)
        {
            try { Poll(clock.Elapsed.TotalMilliseconds); }
            catch (Exception ex) { _log($"  Telemetry ({Name}): read failed ({ex.Message}); retrying."); _physics.Close(); }
            Thread.Sleep((int)PollIntervalMs);
        }
    }

    /// <summary>One poll (the thread calls it every 10 ms; tests call it directly).</summary>
    public void Poll(double nowMs)
    {
        if (Disabled)
            return;
        if (!_physics.IsOpen)
        {
            _latest = null;
            if (nowMs < _nextOpenMs)
                return;
            _nextOpenMs = nowMs + RetryMs;
            if (!_physics.TryOpen())
                return;
            _lastNewMs = nowMs;   // give a just-opened page time to tick
            ReadStatic();
        }

        if (!_physics.Read(_buffer))
        {
            _physics.Close();
            return;
        }
        int packet = PhysicsPage.Int(_buffer, PhysicsPage.PacketId);
        if (packet == _lastPacket)
        {
            if (nowMs - _lastNewMs > StaleMs)
                _latest = null;   // paused, in a menu, or the game has gone
            if (nowMs - _lastNewMs > 5 * RetryMs)
            {
                // A game restart makes a new mapping: drop the old one.
                _physics.Close();
                _static?.Close();
                _announced = false;
            }
            return;
        }
        _lastPacket = packet;
        _lastNewMs = nowMs;

        var sample = PhysicsPage.Parse(_buffer, _staticMaxRpm);
        if (PhysicsPage.Implausible(sample) is { } why)
        {
            if (++_bad >= RejectAfter)
            {
                Disabled = true;
                _latest = null;
                _physics.Close();
                _static?.Close();
                _log($"  Telemetry ({Name}): implausible data ({why}) - the layout does not match this game version. Telemetry off for this session.");
            }
            return;
        }
        _bad = 0;
        if (!_announced)
        {
            _announced = true;
            _log($"  Telemetry: {Description} connected.");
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

    public string Description => string.Join("; ", _providers.Select(p => p.Description)) + " - used when the game runs";

    public void Dispose()
    {
        foreach (var p in _providers) p.Dispose();
    }
}
