using System.Globalization;

namespace X360WheelBridge.Wheel;

/// <summary>
/// The wheel's effect-upload force feedback protocol and the packets that must
/// never be sent. See docs/PROTOCOL.md section 4; the facts come from
/// X360TrueWireless (docs/protocol.md, "Force found 2026-10-18") and
/// x360wheel-ffb (x360wheel_ffb.py), which agree, and the layout from
/// Microsoft's patent US 8,117,364. This is an independent implementation of
/// that documented protocol, not a copy of either project's code.
/// </summary>
public static class WheelProtocol
{
    /// <summary>Header of every packet on the effect channel (same as rumble).</summary>
    public static readonly byte[] FfbHeader = { 0x00, 0x01, 0x0F, 0xC0 };

    // Report types (byte 4 of an effect-channel packet). Bit 7 is a toggle the
    // wheel ignores; a packet identical to the previous one is dropped.
    public const byte ReportCreate = 0x02;
    public const byte ReportEnvelope = 0x03;
    public const byte ReportCondition = 0x04;
    public const byte ReportPeriodic = 0x07;
    public const byte ReportConstant = 0x08;
    public const byte ReportEffectOperation = 0x0B;
    public const byte ReportFree = 0x0C;

    public const byte EffectTypeConstant = 0x01;
    // Condition effect types, played by the wheel itself from its own
    // position and speed [x360tw] [nixxou]. All take the condition block (04).
    public const byte EffectTypeSpring = 0x08;
    public const byte EffectTypeDamper = 0x09;
    public const byte EffectTypeInertia = 0x0A;
    public const byte EffectTypeFriction = 0x0B;

    // Device control / gain, header-only: 00 00 0B xx.
    public const byte ControlDisableMotors = 0x02;
    public const byte ControlStopAll = 0x03;
    public const byte ControlReset = 0x04;          // also enables the motors
    public const byte ControlAutocentreOff = 0x10;
    public const byte ControlAutocentreOn = 0x20;
    public const byte GainFull = 0x7F;               // device gain is 0x40-0x7F

    /// <summary>Header-only device control or device gain: 00 00 0B value.</summary>
    public static byte[] DeviceControl(byte value) =>
        new byte[] { 0x00, 0x00, 0x0B, value, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>An effect-channel packet: 00 01 0F C0, report type, then up to 7 bytes.</summary>
    public static byte[] Ffb(byte reportType, params byte[] payload)
    {
        if (payload.Length > 7)
            throw new ArgumentException("an effect-channel payload is at most 7 bytes");
        var p = new byte[12];
        FfbHeader.CopyTo(p, 0);
        p[4] = reportType;
        payload.CopyTo(p, 5);
        return p;
    }

    /// <summary>
    /// Create a constant force: 02 idx 05 01 duration gain 00 01. Duration is
    /// in ~10 ms units (00 = until stopped, FF = the longest finite one, about
    /// 2.5-4.5 s by the two sources). The wheel rejects index 0.
    /// </summary>
    public static byte[] CreateConstant(byte index, byte duration, byte gain = 0xFF) =>
        Ffb(ReportCreate, index, 0x05, EffectTypeConstant, duration, gain, 0x00, 0x01);

    /// <summary>
    /// Create a condition effect (spring 08, damper 09, inertia 0A, friction
    /// 0B): 02 idx 05 type duration gain 00 01, the same layout as the
    /// constant force [x360tw] [nixxou]. It needs the condition block (04)
    /// and then a start; no envelope.
    /// </summary>
    public static byte[] CreateCondition(byte index, byte type, byte duration = 0xFF, byte gain = 0xFF)
    {
        if (type is < EffectTypeSpring or > EffectTypeFriction)
            throw new ArgumentOutOfRangeException(nameof(type), "condition types are 08-0B");
        return Ffb(ReportCreate, index, 0x05, type, duration, gain, 0x00, 0x01);
    }

    /// <summary>
    /// Condition parameters: 04 idx CP PC NC PS NS DB, the patent's order
    /// [x360tw]; named centre, right coefficient, left coefficient, right
    /// saturation, left saturation, dead band by [nixxou]. Signed bytes, 7F
    /// = full; a positive coefficient resists (a spring pulls back to the
    /// centre, a damper opposes motion), a negative one assists.
    /// </summary>
    public static byte[] Condition(byte index, in ConditionBlock c) =>
        Ffb(ReportCondition, index,
            unchecked((byte)c.Center), unchecked((byte)c.RightCoeff), unchecked((byte)c.LeftCoeff),
            unchecked((byte)c.RightSat), unchecked((byte)c.LeftSat), unchecked((byte)c.Deadband));

    /// <summary>-1..1 to a signed byte, -127..127.</summary>
    public static sbyte ToSigned(double value) => (sbyte)Math.Round(Math.Clamp(value, -1.0, 1.0) * 127.0);

    /// <summary>Constant force magnitude, signed: positive turns the rim right.</summary>
    public static byte[] ConstantParams(byte index, sbyte magnitude) =>
        Ffb(ReportConstant, index, unchecked((byte)magnitude));

    /// <summary>All-zero envelope; a constant force will not play without one.</summary>
    public static byte[] ZeroEnvelope(byte index) => Ffb(ReportEnvelope, index);

    public static byte[] Start(byte index) => Ffb(ReportEffectOperation, 0x08, 0x00, index);
    public static byte[] Stop(byte index) => Ffb(ReportEffectOperation, 0x04, 0x00, index);
    public static byte[] Free(byte index) => Ffb(ReportFree, index);

    /// <summary>All-zero rumble packet.</summary>
    public static byte[] RumbleOff() => Ffb(0x00);

    /// <summary>
    /// Rumble: 00 01 0F C0 00 SS BB. On the wheel byte 5 drives the small,
    /// high-pitched motor and byte 6 the big, deep one (the reverse of a
    /// gamepad). Report type 00 is not an effect block: it is not ACKed and
    /// takes no part in the toggle bit.
    /// </summary>
    public static byte[] Rumble(byte small, byte big) => Ffb(0x00, small, big);

    // -----------------------------------------------------------------------

    /// <summary>
    /// Why a packet must not be sent, or null if it is not on the danger list.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>00 xx 08 C0</c>: powers the wheel off (both 00 00 and 00 01 seen).</item>
    /// <item><c>00 xx 08 yy</c> other than the LED codes <c>40</c>-<c>4D</c>: the
    /// LED / power-off family, kept off-limits as a whole.</item>
    /// <item><c>00 xx 09 41</c>: stops all input reports until a power cycle.</item>
    /// <item><c>00 03 0F ..</c>: payload type 03 resets the wheel about 2 s later.</item>
    /// <item><c>00 00 0F 81</c>-<c>BF</c>: resets the wheel.</item>
    /// </list>
    /// </remarks>
    public static string? WhyDangerous(ReadOnlySpan<byte> p)
    {
        if (p.Length < 4 || p[0] != 0x00)
            return null;

        if (p[2] == 0x08 && p[3] == 0xC0)
            return "00 xx 08 C0 powers the wheel off";
        if (p[2] == 0x08 && (p[3] < 0x40 || p[3] > 0x4D))
            return "00 xx 08 is the LED / power-off family; only LED codes 08 40-4D are allowed";
        if (p[2] == 0x09 && p[3] == 0x41)
            return "00 xx 09 41 stops all input reports until the wheel is power cycled";
        if (p[1] == 0x03 && p[2] == 0x0F)
            return "payload type 03 (00 03 0F ..) resets the wheel about 2 s later";
        if (p[1] == 0x00 && p[2] == 0x0F && p[3] >= 0x81 && p[3] <= 0xBF)
            return "00 00 0F 81-BF resets the wheel";
        return null;
    }

    /// <summary>
    /// Parses a packet written as hex: "00010FC0...", "00-01-0F-C0", "00:01..",
    /// "00,01,..". Padded with zeros to 12 bytes; longer is an error.
    /// </summary>
    public static byte[] ParseHex(string text)
    {
        string digits = new string(text.Where(c => !"-:, _".Contains(c)).ToArray());
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            digits = digits[2..];
        if (digits.Length == 0 || digits.Length % 2 != 0 || digits.Length > 24)
            throw new FormatException($"'{text}': expected 1-12 bytes of hex, e.g. 00010FC00B080001");
        var bytes = new byte[12];
        for (int i = 0; i < digits.Length / 2; i++)
            bytes[i] = byte.Parse(digits.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return bytes;
    }

    public static string Hex(ReadOnlySpan<byte> p) => string.Join(' ', p.ToArray().Select(b => b.ToString("X2")));

    // -----------------------------------------------------------------------

    /// <summary>A human-readable description of an IN packet, or null for an input report.</summary>
    public static string? DescribeIn(ReadOnlySpan<byte> d)
    {
        if (d.Length == 2 && (d[0] & 0x08) != 0)
            return (d[1] & 0x80) != 0 ? "presence: pad connected" : "presence: slot empty (pad gone)";
        if (d.Length < 2)
            return "short packet";
        if (d[0] == 0x00 && d[1] == 0x01)
            return null;   // input report

        if (d[0] == 0x00 && d[1] == 0x00 && d.Length >= 5 && d[2] == 0x00)
        {
            int high = d[3] >> 4, low = d[3] & 0x0F;
            byte cc = d[4];
            switch (high)
            {
                case 0x9:
                    return $"ACK block load: {AckStatus(low)} (status {low:X}, checksum {cc:X2})";
                case 0xA:
                    // Bit 8 of S alternates with every 0B packet (a sequence
                    // toggle): A0 and A8 are both fine, A8 is NOT "memory full".
                    return $"ACK effect operation (0B): ok, sequence {((low & 0x8) != 0 ? 1 : 0)}" +
                           $"{((low & 0x7) != 0 ? $", status bits {low & 0x7:X}" : "")}, reply {cc:X2}{DescribeOperationReply(cc)}";
                case 0x8:
                    return $"device state (register 8) {cc:X2}: {DescribeDeviceState(cc)}";
                case 0x1 when d[3] == 0x13 || d[3] == 0x17:
                    return $"battery status {cc:X2} (code {cc >> 5})";
                case 0x5:
                    return $"register 5 (device type) = {cc:X2}{(cc == 0x82 ? " (wheel)" : "")}";
                case 0xF when d[3] == 0xF0:
                    return "periodic status (00 00 00 F0)";
                default:
                    return $"register {high} reply {d[3]:X2} {cc:X2}";
            }
        }

        if (d[0] == 0x00 && d[1] == 0x05 && d.Length >= 5)
        {
            if (d[3] == 0x80)
                return $"device state report {d[4]:X2}: {DescribeDeviceState(d[4])}";
            return $"register reply (00 05 00 {d[3]:X2} ..)";
        }
        if (d[0] == 0x00 && d[1] == 0x0F)
            return "link info (sent after connect)";
        if (d[0] == 0x00 && d[1] == 0xF8)
            return $"00 F8 {(d.Length > 2 ? d[2].ToString("X2") : "")} (unknown; seen on open and when input is not reported)";
        return "unknown";
    }

    private static string AckStatus(int s) => s switch
    {
        0x0 => "accepted",
        0x1 => "parameter block accepted",
        0x2 => "accepted (after free)",
        0x4 => "REJECTED",
        0x5 => "parameter block REJECTED",
        0x6 => "free: nothing loaded",
        0x8 => "effect memory full (only meaningful as the reply to a create; reset with 00 00 0B 04)",
        _ => "unknown status",
    };

    private static string DescribeOperationReply(byte cc)
    {
        var parts = new List<string>();
        for (int slot = 0; slot < 3; slot++)
            if ((cc & (1 << slot)) != 0)
                parts.Add($"slot {slot + 1} not ready");
        if ((cc & 0x20) != 0)
            parts.Add("play list paused");
        return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
    }

    /// <summary>Register 8 / device state bits: 80 toggle, 40 autocentre, 20 motors, 10 pool empty, 08 pool full.</summary>
    public static string DescribeDeviceState(byte s)
    {
        var parts = new List<string>
        {
            (s & 0x40) != 0 ? "autocentre on" : "autocentre off",
            (s & 0x20) != 0 ? "motors enabled" : "motors disabled",
        };
        if ((s & 0x10) != 0) parts.Add("effect pool empty");
        if ((s & 0x08) != 0) parts.Add("effect pool FULL");
        return string.Join(", ", parts);
    }
}

/// <summary>
/// The six bytes of a condition block (<see cref="WheelProtocol.Condition"/>),
/// each -127..127. Right = the positive steering side.
/// </summary>
public readonly record struct ConditionBlock(
    sbyte Center, sbyte RightCoeff, sbyte LeftCoeff, sbyte RightSat, sbyte LeftSat, sbyte Deadband)
{
    /// <summary>The same coefficient both sides, full saturation, no offset or dead band.</summary>
    public static ConditionBlock Symmetric(double coefficient)
    {
        sbyte c = WheelProtocol.ToSigned(coefficient);
        return new ConditionBlock(0, c, c, 127, 127, 0);
    }

    /// <summary>From fractions: centre and coefficients -1..1, saturations and dead band 0..1.</summary>
    public static ConditionBlock FromFractions(double center, double rightCoeff, double leftCoeff,
        double rightSat, double leftSat, double deadband) =>
        new(WheelProtocol.ToSigned(center), WheelProtocol.ToSigned(rightCoeff), WheelProtocol.ToSigned(leftCoeff),
            WheelProtocol.ToSigned(Math.Max(0, rightSat)), WheelProtocol.ToSigned(Math.Max(0, leftSat)),
            WheelProtocol.ToSigned(Math.Max(0, deadband)));

    public override string ToString() =>
        $"centre {Center}, coeff R {RightCoeff} / L {LeftCoeff}, sat R {RightSat} / L {LeftSat}, dead band {Deadband}";
}
