namespace X360WheelBridge.Wheel;

/// <summary>
/// Per-button debounce for the 16 XInput button bits.
/// </summary>
/// <remarks>
/// A press is passed through at once, so a clean press gets no added latency.
/// A release is accepted only once the contact has stayed open for the whole
/// debounce time. Chatter while a button is held, or as it closes or opens,
/// cannot turn into extra presses. The cost is that a release is reported
/// that much later.
///
/// The wheel only sends a report when something changes, so call
/// <see cref="Update"/> every tick with the latest held report, not only when
/// a new report arrives. Otherwise a pending release would wait for the next
/// report.
/// </remarks>
public sealed class ButtonDebouncer
{
    private readonly double _holdMs;
    private readonly double[] _rawSinceMs = new double[16];
    private ushort _raw;
    private ushort _stable;
    private bool _primed;

    public ButtonDebouncer(double holdMs)
    {
        _holdMs = Math.Max(0, holdMs);
    }

    /// <summary>Debounced button state as of the last <see cref="Update"/>.</summary>
    public ushort State => _stable;

    /// <summary>Feeds the raw button bits; returns the debounced bits.</summary>
    public ushort Update(ushort raw, double nowMs)
    {
        if (!_primed || _holdMs <= 0)
        {
            _primed = true;
            _raw = _stable = raw;
            Array.Fill(_rawSinceMs, nowMs);
            return _stable;
        }

        // When did each contact last change? A release needs it to have been
        // open continuously for the hold time.
        ushort rawChanged = (ushort)(raw ^ _raw);
        for (int bit = 0; bit < 16; bit++)
        {
            if ((rawChanged & (1 << bit)) != 0)
                _rawSinceMs[bit] = nowMs;
        }
        _raw = raw;

        ushort pressed = (ushort)(raw & ~_stable);
        _stable |= pressed;   // presses: at once

        ushort released = (ushort)(_stable & ~raw);
        for (int bit = 0; bit < 16; bit++)
        {
            ushort mask = (ushort)(1 << bit);
            if ((released & mask) != 0 && nowMs - _rawSinceMs[bit] >= _holdMs)
                _stable &= (ushort)~mask;   // releases: once settled open
        }
        return _stable;
    }

    /// <summary>Forgets everything; the next update is taken as is.</summary>
    public void Reset()
    {
        _primed = false;
        _raw = _stable = 0;
    }
}
