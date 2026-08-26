using System.Diagnostics;

namespace X360WheelBridge.Wheel;

/// <summary>
/// Keeps the wireless link quiet: a force value is only pushed when it changes,
/// or when the resend interval expires so the wheel does not time out a held
/// force.
/// </summary>
public sealed class OutputThrottle
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly int _resendIntervalMs;
    private byte _lastLeft;
    private byte _lastRight;
    private double _lastSendMs = double.NegativeInfinity;
    private bool _primed;

    public OutputThrottle(int resendIntervalMs) => _resendIntervalMs = resendIntervalMs;

    public long SentCount { get; private set; }

    public bool ShouldSend(byte left, byte right)
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        bool changed = !_primed || left != _lastLeft || right != _lastRight;
        bool stale = _resendIntervalMs > 0 && now - _lastSendMs >= _resendIntervalMs;

        // Zero is the resting state; there is no need to keep reasserting it.
        if (!changed && (!stale || (left == 0 && right == 0)))
            return false;

        _lastLeft = left;
        _lastRight = right;
        _lastSendMs = now;
        _primed = true;
        SentCount++;
        return true;
    }

    public void Invalidate() => _primed = false;
}
