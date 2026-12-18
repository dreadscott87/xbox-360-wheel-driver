namespace X360WheelBridge;

/// <summary>
/// Console output that can never block the caller. Lines go into a bounded
/// queue that a background thread writes out; when the queue is full, new
/// lines are dropped and counted, and the count is printed once the console
/// moves again. The status line is a single "latest wins" slot, so it never
/// fills the queue.
/// </summary>
/// <remarks>
/// Why: a console window paused by QuickEdit (someone clicked in it) or by
/// a selection blocks every Console.Write. Seen on hardware: the FFB log
/// line, written on vJoy's force-feedback callback thread, blocked; vJoy's
/// callback never returned; Assetto Corsa EVO's DirectInput effect calls then
/// blocked on vJoy and the game hung ("stopped responding"). The FFB callback
/// and the run loop must only ever talk to this class, never to Console.
/// </remarks>
public sealed class NonBlockingConsole : IDisposable
{
    public const int DefaultCapacity = 512;

    private readonly Action<string> _sink;
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;

    private string? _status;          // pending status text, newest only
    private long _dropped;
    private long _droppedReported;
    private bool _writing;            // the drain thread is inside the sink
    private volatile bool _stopping;
    private bool _statusOnScreen;     // drain thread only

    /// <param name="sink">Where text ends up (Console.Out.Write). Only the
    /// drain thread calls it, so it may block.</param>
    public NonBlockingConsole(Action<string> sink, int capacity = DefaultCapacity)
    {
        _sink = sink;
        _capacity = Math.Max(1, capacity);
        _thread = new Thread(Drain) { IsBackground = true, Name = "wheelbridge-console" };
        _thread.Start();
    }

    /// <summary>Lines dropped because the queue was full.</summary>
    public long Dropped
    {
        get { lock (_gate) return _dropped; }
    }

    /// <summary>Lines waiting to be written.</summary>
    public int Pending
    {
        get { lock (_gate) return _lines.Count; }
    }

    /// <summary>
    /// Queues a line. Returns at once; false if the queue was full and the
    /// line was dropped. Starts on a fresh line if the status line is showing.
    /// </summary>
    public bool WriteLine(string line = "")
    {
        lock (_gate)
        {
            if (_lines.Count >= _capacity)
            {
                _dropped++;
                return false;
            }
            _lines.Enqueue(line);
        }
        _wake.Set();
        return true;
    }

    /// <summary>
    /// Replaces the status line (redrawn in place with a carriage return).
    /// Only the newest one is kept, so it costs nothing while the console is stuck.
    /// </summary>
    public void Status(string text)
    {
        lock (_gate)
            _status = text;
        _wake.Set();
    }

    /// <summary>
    /// Waits until everything queued has been written, or the timeout runs
    /// out (a stuck console). True if it all went out.
    /// </summary>
    public bool Flush(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            lock (_gate)
            {
                if (_lines.Count == 0 && _status is null && !_writing)
                    return true;
            }
            if (DateTime.UtcNow >= deadline)
                return false;
            _wake.Set();
            Thread.Sleep(5);
        }
    }

    private void Drain()
    {
        while (!_stopping)
        {
            _wake.WaitOne(100);
            while (TakeNext(out string? text, out bool isStatus))
            {
                try
                {
                    if (isStatus)
                    {
                        _sink("\r" + text);
                        _statusOnScreen = true;
                    }
                    else
                    {
                        if (_statusOnScreen)
                            _sink(Environment.NewLine);
                        _sink(text + Environment.NewLine);
                        _statusOnScreen = false;
                    }
                }
                catch
                {
                    // A broken console must not kill the thread, or the queue fills.
                }
                finally
                {
                    lock (_gate)
                        _writing = false;
                }
            }
        }
    }

    /// <summary>
    /// Next thing to write: queued lines, then a drop notice, then the status
    /// line once the queue is empty.
    /// </summary>
    private bool TakeNext(out string? text, out bool isStatus)
    {
        lock (_gate)
        {
            isStatus = false;
            if (_lines.Count > 0)
            {
                text = _lines.Dequeue();
            }
            else if (_dropped > _droppedReported)
            {
                // After the lines that were queued before the drops.
                long n = _dropped - _droppedReported;
                _droppedReported = _dropped;
                text = $"  ({n} console line{(n == 1 ? "" : "s")} dropped while the console was blocked)";
            }
            else if (_status is not null)
            {
                text = _status;
                _status = null;
                isStatus = true;
            }
            else
            {
                text = null;
                return false;
            }
            _writing = true;
            return true;
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        // Not joined: if the sink is stuck, the thread is too, and it is a
        // background thread, so it cannot keep the process alive.
    }
}

/// <summary>The process-wide non-blocking console. See <see cref="NonBlockingConsole"/>.</summary>
public static class Out
{
    public static NonBlockingConsole Console { get; } = new(text => System.Console.Out.Write(text));

    public static void Line(string text = "") => Console.WriteLine(text);
    public static void Status(string text) => Console.Status(text);

    /// <summary>Before writing to the console directly again (after the run loop).</summary>
    public static bool Flush(int timeoutMs = 500) => Console.Flush(TimeSpan.FromMilliseconds(timeoutMs));
}
