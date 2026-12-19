namespace X360WheelBridge.Wheel;

/// <summary>
/// Decides when to try waking a wheel that the receiver reports present but
/// that sends no input, the state bridge restarts under a running game left
/// it in (docs/PROTOCOL.md 2.1.2). Pure timing logic; the packets are
/// <c>RawBackend.GentleReinit</c>.
/// </summary>
/// <remarks>
/// The wheel only reports changes, so a healthy wheel nobody is touching
/// looks the same. Hence the extra condition that the game is already
/// sending force feedback (someone is driving, so the wheel is being moved),
/// one attempt per occurrence, and a re-init that only resends packets the
/// bridge sends on every start anyway.
/// </remarks>
public sealed class SilentWheelRecovery
{
    public const double ReinitAfterMs = 5_000;
    public const double HintAfterReinitMs = 10_000;

    public enum Step
    {
        None,

        /// <summary>Send the gentle re-init now.</summary>
        Reinit,

        /// <summary>The re-init did not bring reports back: tell the user to power cycle.</summary>
        Hint,

        /// <summary>Reports are flowing again after a re-init.</summary>
        Recovered,
    }

    private double? _awaitingSinceMs;
    private double? _reinitAtMs;
    private bool _hinted;

    /// <summary>
    /// Call every loop. <paramref name="awaitingReport"/>: the receiver says
    /// the pad is present but no input report has arrived.
    /// <paramref name="reporting"/>: input reports are arriving.
    /// <paramref name="gameSendingFfb"/>: the game has sent force feedback.
    /// </summary>
    public Step Update(bool awaitingReport, bool reporting, bool gameSendingFfb, double nowMs)
    {
        if (!awaitingReport)
        {
            bool recovered = reporting && _reinitAtMs is not null;
            _awaitingSinceMs = null;
            _reinitAtMs = null;
            _hinted = false;
            return recovered ? Step.Recovered : Step.None;
        }

        _awaitingSinceMs ??= nowMs;

        if (_reinitAtMs is null)
        {
            if (gameSendingFfb && nowMs - _awaitingSinceMs.Value >= ReinitAfterMs)
            {
                _reinitAtMs = nowMs;
                return Step.Reinit;
            }
            return Step.None;
        }

        if (!_hinted && nowMs - _reinitAtMs.Value >= HintAfterReinitMs)
        {
            _hinted = true;
            return Step.Hint;
        }
        return Step.None;
    }
}
