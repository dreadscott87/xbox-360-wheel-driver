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

}
