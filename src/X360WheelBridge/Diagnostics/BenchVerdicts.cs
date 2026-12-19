namespace X360WheelBridge.Diagnostics;

/// <summary>Pure verdict text for the bench commands, kept apart so the tests can check it.</summary>
public static class BenchVerdicts
{
    /// <summary>
    /// Verdict of the spring bench: did the rim move toward the centre we
    /// asked for, away from it, or settle somewhere else (then: the scale)?
    /// Start with the rim on the far side of the centre and let go.
    /// </summary>
    public static string SpringVerdict(double start, double end, double centre, FfbConfig? ffb)
    {
        double before = Math.Abs(start - centre), after = Math.Abs(end - centre);
        double sign = ffb?.SpringCentreSign ?? 1, scale = ffb?.SpringCentreScale ?? 1;
        if (Math.Abs(end - start) < 0.05)
            return $"Spring verdict: inconclusive - the rim hardly moved ({start:+0.00;-0.00} -> {end:+0.00;-0.00}). " +
                   "Turn it well away from the centre before starting, let go, or raise the coefficient a little.";
        if (after > before + 0.05)
            return $"Spring verdict: MOVED AWAY / OPPOSITE - from {start:+0.00;-0.00} to {end:+0.00;-0.00}, away from the centre " +
                   $"{centre:+0.00;-0.00}. " + (Math.Abs(centre) < 0.05
                       ? "With centre 0 that means the spring itself pushes outward (a coefficient sign problem). Please report this."
                       : $"The centre byte is mirrored: try \"SpringCentreSign\": {-sign:+0;-0} and run this again.");
        if (after <= 0.08)
            return $"Spring verdict: OK - rim moved toward centre ({start:+0.00;-0.00} -> {end:+0.00;-0.00}, target {centre:+0.00;-0.00}).";
        string suggestion = Math.Abs(centre) >= 0.2 && Math.Abs(end) >= 0.05 && Math.Sign(end) == Math.Sign(centre)
            ? $" If that is where the spring holds it (not friction), \"SpringCentreScale\": {scale * Math.Abs(centre / end):0.00} would put it at {centre:+0.00;-0.00}."
            : Math.Abs(centre) >= 0.2 && Math.Abs(end) >= 0.05
                ? $" It settled on the other side: try \"SpringCentreSign\": {-sign:+0;-0}."
                : "";
        return $"Spring verdict: settled at {end:+0.00;-0.00} (target {centre:+0.00;-0.00}; started at {start:+0.00;-0.00}) - " +
               "moved toward it but stopped short or went past." + suggestion;
    }

    /// <summary>
    /// Where a centring force really centres: the midpoint of the rests
    /// reached from the right and from the left (friction stops each one
    /// short on its own side; half their gap is that stiction band).
    /// </summary>
    public static (double Centre, double Band) Rest(double fromRight, double fromLeft) =>
        ((fromRight + fromLeft) / 2, Math.Abs(fromRight - fromLeft) / 2);

    /// <summary>Ffb.SpringCentreTrim that would put the spring's centre on the autocentre's.</summary>
    public static double SuggestedTrim(double autocentreCentre, double springCentre, double currentTrim) =>
        Math.Round(Math.Clamp(currentTrim + autocentreCentre - springCentre, -0.25, 0.25), 3);

    public static string CentreCheckVerdict(double acRight, double acLeft, double spRight, double spLeft, double currentTrim)
    {
        var (ac, acBand) = Rest(acRight, acLeft);
        var (sp, spBand) = Rest(spRight, spLeft);
        double gap = ac - sp, trim = SuggestedTrim(ac, sp, currentTrim);
        string head = $"Autocentre rests at {ac:+0.000;-0.000} (+-{acBand:0.000}), spring at {sp:+0.000;-0.000} (+-{spBand:0.000}): " +
                      $"gap {gap:+0.000;-0.000}. ";
        if (Math.Abs(gap) < 0.01)
            return head + "Centre verdict: aligned (under 0.01), no trim needed.";
        return head + $"Centre verdict: MISMATCH - two centres fight near the middle, a notch when crossing it. " +
               $"Set \"SpringCentreTrim\": {trim:0.000} (now {currentTrim:0.000}) and run this again, " +
               "or keep the autocentre off (\"KeepWheelAutocentre\": false).";
    }

}
