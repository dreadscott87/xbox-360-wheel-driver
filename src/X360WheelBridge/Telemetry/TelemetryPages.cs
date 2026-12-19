using System.Buffers.Binary;
using System.Text;

namespace X360WheelBridge.Telemetry;

/// <summary>One physics sample from a game's shared memory.</summary>
/// <param name="Gear">The game's raw gear: 0 = reverse, 1 = neutral, 2+ = forward (display gear = Gear - 1).</param>
public sealed record TelemetrySample(
    int PacketId, int Gear, int Rpm, float SpeedKmh, int MaxRpm, bool AutoShifter,
    float KerbVibration, float RoadVibration)
{
    /// <summary>The gear as a driver reads it: -1 = R, 0 = N, 1+ = forward.</summary>
    public int DisplayGear => Gear - 1;

    public string GearText => Gear == 0 ? "R" : Gear == 1 ? "N" : (Gear - 1).ToString();
}

/// <summary>
/// The physics page shared by Assetto Corsa EVO (SPageFilePhysicsEvo), ACC,
/// AC Rally and AC1 (SPageFilePhysics): the same field order, 4-byte fields,
/// natural C alignment. Offsets from the field list of mvoof/kerb
/// src/ac_evo/structs.rs (main, 2026-12) and albertowd/live-telemetry-evo
/// docs/SHARED_MEMORY.md section 4, which agree on every field. AC1's older
/// page ends before the vibration fields; read past its end the view holds
/// zeros (the mapping is page-rounded), so they read as 0.
/// </summary>
public static class PhysicsPage
{
    public const int PacketId = 0;
    public const int Gas = 4;
    public const int Brake = 8;
    public const int Gear = 16;
    public const int Rpms = 20;
    public const int SpeedKmh = 28;
    public const int AutoShifterOn = 264;
    public const int FinalFf = 308;
    public const int CurrentMaxRpm = 588;
    public const int KerbVibration = 784;
    public const int SlipVibrations = 788;
    public const int RoadVibrations = 792;
    public const int AbsVibrations = 796;
    /// <summary>sizeof(SPageFilePhysicsEvo).</summary>
    public const int Size = 800;

    public static int Int(ReadOnlySpan<byte> page, int offset) =>
        page.Length >= offset + 4 ? BinaryPrimitives.ReadInt32LittleEndian(page[offset..]) : 0;

    public static float Float(ReadOnlySpan<byte> page, int offset) =>
        page.Length >= offset + 4 ? BinaryPrimitives.ReadSingleLittleEndian(page[offset..]) : 0f;

    /// <summary>Parses a physics page; <paramref name="staticMaxRpm"/> (AC1/ACC static page) is used when the page has no current max rpm.</summary>
    public static TelemetrySample Parse(ReadOnlySpan<byte> page, int staticMaxRpm = 0)
    {
        int current = Int(page, CurrentMaxRpm);
        return new TelemetrySample(
            Int(page, PacketId), Int(page, Gear), Int(page, Rpms), Float(page, SpeedKmh),
            current > 0 ? current : staticMaxRpm,
            Int(page, AutoShifterOn) != 0,
            Float(page, KerbVibration), Float(page, RoadVibrations));
    }

    /// <summary>
    /// Null if the sample is plausible, else why not (a wrong layout reads
    /// garbage here): raw gear 0..11 (R, N, 1-10), rpm 0..25000, speed
    /// 0..500 km/h, max rpm 0..25000, vibrations finite.
    /// </summary>
    public static string? Implausible(TelemetrySample s)
    {
        if (s.Gear is < 0 or > 11) return $"gear {s.Gear}";
        if (s.Rpm is < 0 or > 25000) return $"rpm {s.Rpm}";
        if (!float.IsFinite(s.SpeedKmh) || s.SpeedKmh < -1 || s.SpeedKmh > 500) return $"speed {s.SpeedKmh}";
        if (s.MaxRpm is < 0 or > 25000) return $"max rpm {s.MaxRpm}";
        if (!float.IsFinite(s.KerbVibration) || !float.IsFinite(s.RoadVibration)) return "vibration not a number";
        return null;
    }
}

/// <summary>
/// AC1/ACC/AC Rally static page (SPageFileStatic): wchar_t smVersion[15],
/// acVersion[15], int numberOfSessions, numCars, wchar_t carModel[33],
/// track[33], playerName[33], playerSurname[33], playerNick[33], int
/// sectorCount, float maxTorque, maxPower, int maxRpm. EVO's static page
/// has no maxRpm (EVO uses the physics page's currentMaxRpm).
/// </summary>
public static class LegacyStaticPage
{
    public const int SmVersion = 0;      // wchar_t[15]
    public const int MaxRpm = 412;
    public const int Size = 416;

    public static int ReadMaxRpm(ReadOnlySpan<byte> page) => PhysicsPage.Int(page, MaxRpm);

    public static string Version(ReadOnlySpan<byte> page) =>
        page.Length < 30 ? "" : Encoding.Unicode.GetString(page[..30]).TrimEnd('\0');
}

/// <summary>EVO static page: char smVersion[15], char acEvoVersion[15] (kerb, live-telemetry-evo section 6).</summary>
public static class EvoStaticPage
{
    public const int Size = 32;

    public static string Version(ReadOnlySpan<byte> page) =>
        page.Length < 30 ? "" : $"{Ascii(page[..15])}/{Ascii(page[15..30])}";

    private static string Ascii(ReadOnlySpan<byte> b)
    {
        int end = b.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? b : b[..end]);
    }
}
