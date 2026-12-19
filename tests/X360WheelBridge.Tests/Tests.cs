using X360WheelBridge;
using X360WheelBridge.Diagnostics;
using X360WheelBridge.Ffb;
using X360WheelBridge.Native;
using X360WheelBridge.VirtualPad;
using X360WheelBridge.Wheel;

int failures = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + (detail.Length > 0 ? "   " + detail : ""));
    if (!ok) failures++;
}
void Near(string name, double actual, double expected, double tolerance = 0.01)
    => Check(name, Math.Abs(actual - expected) < tolerance, $"got {actual:0.0000}, want {expected:0.0000}");

var still = new WheelMotion { Position = 0, Velocity = 0, Acceleration = 0 };
// Engine tests that check one tick's arithmetic turn the bridge's own damper
// and slew limit off; those have their own section.
FfbConfig Plain() => new FfbConfig { BridgeDamping = 0, MaxSlewPerSecond = 0, ForceRiseLimitPerSecond = 0 };

Console.WriteLine("Direction decoding");
{
    var e = new FfbEffectState { Polar = true, Direction = 0x40 };   // ~90 degrees
    Near("polar 0x40 (east) -> +1", e.DirectionX(), 1.0, 0.02);

    e.Direction = 0xC0;                                             // ~270 degrees
    Near("polar 0xC0 (west) -> -1", e.DirectionX(), -1.0, 0.02);

    e.Direction = 0x00;                                             // north: no X component
    Near("polar 0x00 falls back to +1", e.DirectionX(), 1.0);

    e.Direction = 0x80;                                             // south
    Near("polar 0x80 falls back to -1", e.DirectionX(), -1.0);

    e.Polar = false; e.DirX = 127;
    Near("cartesian +127 -> +1", e.DirectionX(), 1.0);
    e.DirX = -127;
    Near("cartesian -127 -> -1", e.DirectionX(), -1.0);
    e.DirX = 0;
    Near("cartesian 0 falls back to +1", e.DirectionX(), 1.0);
}

Console.WriteLine();
Console.WriteLine("Constant and ramp forces");
{
    var e = new FfbEffectState
    {
        Type = FfbEffectType.Constant, Polar = true, Direction = 0x40,
        ConstantMagnitude = 0.5, DurationMs = -1,
    };
    Near("constant +0.5 east", FfbEngine.EffectForce(e, still, 0), 0.5);

    e.Direction = 0xC0;
    Near("constant +0.5 west", FfbEngine.EffectForce(e, still, 0), -0.5);

    var ramp = new FfbEffectState
    {
        Type = FfbEffectType.Ramp, Polar = true, Direction = 0x40,
        RampStart = -1.0, RampEnd = 1.0, DurationMs = 1000,
    };
    Near("ramp at t=0", FfbEngine.EffectForce(ramp, still, 0), -1.0);
    Near("ramp at t=500", FfbEngine.EffectForce(ramp, still, 500), 0.0);
    Near("ramp at t=1000", FfbEngine.EffectForce(ramp, still, 1000), 1.0);
}

Console.WriteLine();
Console.WriteLine("Periodic waveforms");
{
    var sine = new FfbEffectState
    {
        Type = FfbEffectType.Sine, PeriodicMagnitude = 1.0,
        PeriodicPeriodMs = 100, PeriodicPhaseDeg = 0, PeriodicOffset = 0,
    };
    Near("sine t=0", FfbEngine.PeriodicValue(sine, 0), 0.0);
    Near("sine quarter period", FfbEngine.PeriodicValue(sine, 25), 1.0);
    Near("sine three-quarter period", FfbEngine.PeriodicValue(sine, 75), -1.0);

    var square = new FfbEffectState
    {
        Type = FfbEffectType.Square, PeriodicMagnitude = 0.5, PeriodicPeriodMs = 100,
    };
    Near("square first half", FfbEngine.PeriodicValue(square, 10), 0.5);
    Near("square second half", FfbEngine.PeriodicValue(square, 60), -0.5);

    var offset = new FfbEffectState
    {
        Type = FfbEffectType.Sine, PeriodicMagnitude = 0.25,
        PeriodicOffset = 0.5, PeriodicPeriodMs = 100,
    };
    Near("offset shifts the centre", FfbEngine.PeriodicValue(offset, 25), 0.75);

    var phased = new FfbEffectState
    {
        Type = FfbEffectType.Sine, PeriodicMagnitude = 1.0,
        PeriodicPeriodMs = 100, PeriodicPhaseDeg = 90,
    };
    Near("90 degree phase starts at peak", FfbEngine.PeriodicValue(phased, 0), 1.0);
}

Console.WriteLine();
Console.WriteLine("Condition effects");
{
    var spring = new FfbEffectState
    {
        Type = FfbEffectType.Spring, HasCondition = true,
        PosCoeff = 1.0, NegCoeff = 1.0, PosSaturation = 1.0, NegSaturation = 1.0,
    };
    var right = new WheelMotion { Position = 0.5 };
    var left = new WheelMotion { Position = -0.5 };
    Near("spring pulls back from the right", FfbEngine.ConditionForce(spring, right), -0.5);
    Near("spring pulls back from the left", FfbEngine.ConditionForce(spring, left), 0.5);

    spring.PosSaturation = 0.2;
    Near("spring respects saturation", FfbEngine.ConditionForce(spring, right), -0.2);

    // A negative coefficient inverts the effect, so the force lands on the
    // opposite side and must be bounded by the *other* saturation.
    spring.PosSaturation = 1.0;
    spring.NegSaturation = 0.1;
    spring.PosCoeff = -1.0;
    Near("negative coefficient is bounded by the opposite saturation",
        FfbEngine.ConditionForce(spring, right), 0.1);
    spring.PosCoeff = 1.0;
    spring.NegSaturation = 1.0;

    spring.PosSaturation = 1.0;
    spring.DeadBand = 0.6;
    Near("spring inside the deadband is silent", FfbEngine.ConditionForce(spring, right), 0.0);

    spring.DeadBand = 0.0;
    spring.CenterOffset = 0.5;
    Near("spring centre offset moves the null point", FfbEngine.ConditionForce(spring, right), 0.0);

    var damper = new FfbEffectState
    {
        Type = FfbEffectType.Damper, HasCondition = true,
        PosCoeff = 1.0, NegCoeff = 1.0, PosSaturation = 1.0, NegSaturation = 1.0,
    };
    var moving = new WheelMotion { Velocity = 6.0 };
    Near("damper opposes motion", FfbEngine.ConditionForce(damper, moving), -1.0);
}

Console.WriteLine();
Console.WriteLine("Envelope");
{
    var e = new FfbEffectState
    {
        HasEnvelope = true, AttackLevel = 0.0, FadeLevel = 0.0,
        AttackTimeMs = 100, FadeTimeMs = 100, DurationMs = 1000,
    };
    Near("attack starts at the attack level", e.Envelope(0), 0.0);
    Near("attack half way", e.Envelope(50), 0.5);
    Near("sustain is full", e.Envelope(500), 1.0);
    Near("fade half way", e.Envelope(950), 0.5);
    Near("fade ends at the fade level", e.Envelope(1000), 0.0);
}

Console.WriteLine();
Console.WriteLine("Full engine");
{
    var config = Plain();
    var engine = new FfbEngine(config);
    Near("no effects means no force", engine.ComputeTorque(still, 0), 0.0);

    config.IdleSpringGain = 0.5;
    Near("idle spring centres the wheel", engine.ComputeTorque(new WheelMotion { Position = 0.4 }, 0), -0.2);
    config.IdleSpringGain = 0.0;

    config.Enabled = false;
    Near("disabled means silent", engine.ComputeTorque(new WheelMotion { Position = 1.0 }, 0), 0.0);
    config.Enabled = true;
}

Console.WriteLine();
Console.WriteLine("Output mapping");
{
    var config = new FfbConfig { OutputMode = FfbOutputMode.Bidirectional };
    var mapper = new ForceMapper(config);

    var (l, r) = mapper.Map(1.0);
    Check("full right drives the right channel", l == 0 && r == 255, $"l={l} r={r}");

    (l, r) = mapper.Map(-1.0);
    Check("full left drives the left channel", l == 255 && r == 0, $"l={l} r={r}");

    (l, r) = mapper.Map(0.0);
    Check("zero torque is silent", l == 0 && r == 0, $"l={l} r={r}");

    config.SwapMotors = true;
    (l, r) = mapper.Map(1.0);
    Check("swap exchanges the channels", l == 255 && r == 0, $"l={l} r={r}");
    config.SwapMotors = false;

    config.OutputMode = FfbOutputMode.LeftMotorOnly;
    (l, r) = mapper.Map(-0.5);
    Check("left-only ignores the sign", l == 128 && r == 0, $"l={l} r={r}");

    config.OutputMode = FfbOutputMode.Bidirectional;
    config.MinForcePercent = 20;
    config.MaxForcePercent = 100;
    (l, r) = mapper.Map(0.001);
    Check("a small force clears the stiction floor", r >= 51, $"r={r}");
    (l, r) = mapper.Map(0.0);
    Check("zero stays zero under a min force", l == 0 && r == 0, $"l={l} r={r}");
    (l, r) = mapper.Map(1.0);
    Check("full force still reaches full scale", r == 255, $"r={r}");
}

Console.WriteLine();
Console.WriteLine("Axis shaping");
{
    var steering = new SteeringConfig { DeadzonePercent = 0, SaturationPercent = 100, Linearity = 1.0 };
    Near("steering passes through", AxisShaping.ShapeBipolar(0.5, steering), 0.5);

    steering.Invert = true;
    Near("steering inverts", AxisShaping.ShapeBipolar(0.5, steering), -0.5);
    steering.Invert = false;

    steering.DeadzonePercent = 10;
    Near("inside the deadzone is zero", AxisShaping.ShapeBipolar(0.05, steering), 0.0);
    Near("just past the deadzone is small", AxisShaping.ShapeBipolar(0.2, steering), 0.111, 0.005);
    Near("full lock is still full lock", AxisShaping.ShapeBipolar(1.0, steering), 1.0);

    steering.DeadzonePercent = 0;
    steering.SaturationPercent = 50;
    Near("saturation reaches full early", AxisShaping.ShapeBipolar(0.5, steering), 1.0);
    Near("beyond saturation clamps", AxisShaping.ShapeBipolar(0.9, steering), 1.0);

    var pedal = new PedalConfig();
    Near("pedal passes through", AxisShaping.ShapeUnipolar(0.5, pedal), 0.5);

    Check("bipolar axis maps to the middle", AxisShaping.ToAxisBipolar(0.0, 0, 32767) == 16384,
        AxisShaping.ToAxisBipolar(0.0, 0, 32767).ToString());
    Check("bipolar axis maps to the top", AxisShaping.ToAxisBipolar(1.0, 0, 32767) == 32767, "");
    Check("unipolar axis maps to the bottom", AxisShaping.ToAxisUnipolar(0.0, 0, 32767) == 0, "");
}

Console.WriteLine();
Console.WriteLine("Effect force output (raw mode)");
{
    Check("torque +1 is magnitude +127 (rim right)", EffectForceOutput.ToMagnitude(1.0) == 127, "");
    Check("torque -1 is magnitude -127 (rim left)", EffectForceOutput.ToMagnitude(-1.0) == -127, "");
    Check("torque beyond full scale clamps", EffectForceOutput.ToMagnitude(-3.0) == -127, "");
    Check("torque 0.25 is magnitude 32", EffectForceOutput.ToMagnitude(0.25) == 32,
        EffectForceOutput.ToMagnitude(0.25).ToString());
    Check("device gain clamps to 0x40..0x7F",
        EffectForceOutput.ClampGain(0) == 0x40 && EffectForceOutput.ClampGain(0x200) == 0x7F, "");

    var sent = new List<byte[]>();
    var fx = new EffectForceOutput(p => sent.Add(p), new FfbConfig { Mode = FfbMode.Direct, ResendIntervalMs = 0, WheelDamper = 0, WheelFriction = 0 });
    bool Is(byte[] p, byte[] want) => p.AsSpan().SequenceEqual(want);
    int Count(byte[] want) => sent.Count(p => Is(p, want));

    fx.Update(10);
    Check("first update sets the effect up", fx.IsActive && fx.Setups == 1, $"setups {fx.Setups}");
    Check("setup resets the wheel first", sent.Count > 0 && Is(sent[0], WheelProtocol.DeviceControl(0x04)), "");
    Check("setup switches the autocentre off", Count(WheelProtocol.DeviceControl(0x10)) == 1, "");
    Check("setup creates exactly one effect", Count(WheelProtocol.CreateConstant(1, 0xFF)) == 1, "");
    Check("setup starts the effect", Count(WheelProtocol.Start(1)) == 1, "");
    Check("no setup packet is on the never-send list",
        sent.All(p => WheelProtocol.WhyDangerous(p) is null), "");

    int afterSetup = sent.Count;
    fx.Update(10);
    Check("an unchanged magnitude sends nothing", sent.Count == afterSetup, $"{sent.Count - afterSetup} sent");

    for (int i = 0; i < 5; i++)
    {
        Thread.Sleep(10);
        fx.Update((sbyte)(20 + i));
    }
    var updates = sent.Skip(afterSetup).ToList();
    Check("each change is one live parameter update", updates.Count == 5
        && updates.All(p => p.Length >= 7 && p[4] == WheelProtocol.ConstantParams(1, 0)[4]),
        $"{updates.Count} packets");
    Check("updates never create another effect", Count(WheelProtocol.CreateConstant(1, 0xFF)) == 1, "");
    Check("last magnitude is tracked", fx.LastMagnitude == 24, fx.LastMagnitude.ToString());

    fx.Update(-30);
    Check("updates are rate-limited to one per 8 ms", fx.LastMagnitude == 24, fx.LastMagnitude.ToString());

    fx.Invalidate();
    Thread.Sleep(1050);   // setups are at most once a second
    fx.Update(0);
    Check("a reconnect sets the effect up again", fx.Setups == 2, $"setups {fx.Setups}");

    sent.Clear();
    fx.Shutdown();
    Check("shutdown stops the effect", Count(WheelProtocol.Stop(1)) == 1, "");
    Check("shutdown frees the effect", Count(WheelProtocol.Free(1)) == 1, "");
    Check("shutdown turns the autocentre back on",
        sent.Count > 0 && sent.Any(p => Is(p, WheelProtocol.DeviceControl(0x20))), "");

    var keep = new List<byte[]>();
    new EffectForceOutput(p => keep.Add(p), new FfbConfig { KeepWheelAutocentre = true }).Update(0);
    Check("KeepWheelAutocentre leaves the autocentre on",
        keep.Any(p => p.AsSpan().SequenceEqual(WheelProtocol.DeviceControl(0x20)))
        && !keep.Any(p => p.AsSpan().SequenceEqual(WheelProtocol.DeviceControl(0x10))), "");
}

Console.WriteLine();
Console.WriteLine("Never-send list");
{
    Check("power-off 00 00 08 C0 is refused", WheelProtocol.WhyDangerous(new byte[] { 0, 0, 8, 0xC0 }) is not null, "");
    Check("LED 00 00 08 46 is allowed", WheelProtocol.WhyDangerous(new byte[] { 0, 0, 8, 0x46 }) is null, "");
}

Console.WriteLine();
Console.WriteLine("vJoy 2.2 value decoding");
{
    Check("S16: 64036 is -1500 (seen from Assetto Corsa EVO)", FfbEngine.S16(64036) == -1500, FfbEngine.S16(64036).ToString());
    Check("S16: 65535 is -1", FfbEngine.S16(65535) == -1, "");
    Check("S16: 32768 is -32768", FfbEngine.S16(32768) == -32768, "");
    Check("S16: 10000 passes through", FfbEngine.S16(10000) == 10000, "");
    Check("S16: 32767 passes through", FfbEngine.S16(32767) == 32767, "");
    Check("S16: 0 passes through", FfbEngine.S16(0) == 0, "");
    Check("S16: an already negative -10000 passes through", FfbEngine.S16(-10000) == -10000, "");
    Check("S16: out-of-16-bit values are left alone", FfbEngine.S16(70000) == 70000, "");

    Check("polar 0 is north (0x00)", FfbEngine.PolarDirection(0) == 0x00, "");
    Check("polar 0x2000 is east (0x40)", FfbEngine.PolarDirection(0x2000) == 0x40, FfbEngine.PolarDirection(0x2000).ToString("X2"));
    Check("polar 8191 (AC EVO) is east (0x40)", FfbEngine.PolarDirection(8191) == 0x40, FfbEngine.PolarDirection(8191).ToString("X2"));
    Check("polar 0x4000 is south (0x80)", FfbEngine.PolarDirection(0x4000) == 0x80, "");
    Check("polar 0x6000 is west (0xC0)", FfbEngine.PolarDirection(0x6000) == 0xC0, "");
    Check("polar 0x7FFF wraps to north", FfbEngine.PolarDirection(0x7FFF) == 0x00, FfbEngine.PolarDirection(0x7FFF).ToString("X2"));

    var e = new FfbEffectState { Polar = true, Direction = FfbEngine.PolarDirection(8191) };
    Near("AC EVO's polar 8191 pushes +1 (right)", e.DirectionX(), 1.0, 0.01);
    e.Direction = FfbEngine.PolarDirection(0x6000);
    Near("polar 0x6000 pushes -1 (left)", e.DirectionX(), -1.0, 0.01);

    Check("cartesian +1 is +127", FfbEngine.CartesianSign(1) == 127, "");
    Check("cartesian 0x7FFF is +127", FfbEngine.CartesianSign(0x7FFF) == 127, "");
    Check("cartesian 0xFFFF (-1) is -127", FfbEngine.CartesianSign(0xFFFF) == -127, "");
    Check("cartesian 0x8000 is -127", FfbEngine.CartesianSign(0x8000) == -127, "");
    Check("cartesian 0 is 0", FfbEngine.CartesianSign(0) == 0, "");
}

Console.WriteLine();
Console.WriteLine("Rumble texture");
{
    var cfg = new FfbConfig();   // Texture, 15 Hz min, 40 Hz split, 200 ms impacts
    var sine = new FfbEffectState { Type = FfbEffectType.Sine, PeriodicMagnitude = 0.6, PeriodicPeriodMs = 10 };
    Check("100 Hz sine goes to the small motor", FfbEngine.RumbleRoute(sine, cfg) == RumbleMotor.Small, "");
    sine.PeriodicPeriodMs = 50;
    Check("20 Hz sine goes to the big motor", FfbEngine.RumbleRoute(sine, cfg) == RumbleMotor.Big, "");
    sine.PeriodicPeriodMs = 200;
    Check("5 Hz sine stays on the steering motor only", FfbEngine.RumbleRoute(sine, cfg) == RumbleMotor.None, "");
    sine.PeriodicPeriodMs = 10;
    Near("rumble level is the amplitude, even at a zero crossing", FfbEngine.RumbleLevel(sine, 0), 0.6);

    var kick = new FfbEffectState { Type = FfbEffectType.Constant, ConstantMagnitude = -0.8, DurationMs = 100 };
    Check("a 100 ms constant is an impact (big motor)", FfbEngine.RumbleRoute(kick, cfg) == RumbleMotor.Big, "");
    Near("impact level is the magnitude", FfbEngine.RumbleLevel(kick, 0), 0.8);
    kick.DurationMs = -1;
    Check("an infinite constant is not an impact", FfbEngine.RumbleRoute(kick, cfg) == RumbleMotor.None, "");
    kick.DurationMs = 1000;
    Check("a 1 s constant is not an impact", FfbEngine.RumbleRoute(kick, cfg) == RumbleMotor.None, "");

    var spring = new FfbEffectState { Type = FfbEffectType.Spring, DurationMs = 50 };
    Check("conditions never rumble", FfbEngine.RumbleRoute(spring, cfg) == RumbleMotor.None, "");

    var off = new FfbConfig { RumbleMode = RumbleMode.Off };
    Check("RumbleMode Off routes nothing", FfbEngine.RumbleRoute(sine, off) == RumbleMotor.None, "");

    Check("no rumble is byte 0", FfbEngine.RumbleByte(0, 40) == 0, "");
    Check("full rumble is byte 255", FfbEngine.RumbleByte(1, 40) == 255, "");
    Check("faint rumble is lifted to the floor", FfbEngine.RumbleByte(0.05, 40) >= 102,
        FfbEngine.RumbleByte(0.05, 40).ToString());
    Check("floor 0 leaves levels as they are", FfbEngine.RumbleByte(0.2, 0) == 51, FfbEngine.RumbleByte(0.2, 0).ToString());

    var rumble = WheelProtocol.Rumble(0x11, 0x22);
    Check("rumble packet: byte 5 small, byte 6 big, report type 00",
        rumble[4] == 0x00 && rumble[5] == 0x11 && rumble[6] == 0x22 && WheelProtocol.WhyDangerous(rumble) is null, "");
}

Console.WriteLine();
Console.WriteLine("Button debounce");
{
    const ushort X = 0x4000, A = 0x1000;
    var d = new ButtonDebouncer(20);
    Check("first state passes through", d.Update(0, 0) == 0, "");
    Check("a press is passed through at once", d.Update(X, 100) == X, "");
    Check("a bounce open is ignored", d.Update(0, 105) == X, "");
    Check("other buttons are not held up", d.Update((ushort)(X | A), 107) == (X | A), "");
    d.Update(A, 110);
    Check("a release waits until the contact has been open 20 ms", d.Update(A, 125) == (X | A), "");
    Check("then it is released", d.Update(A, 130) == A, "");
    Check("a new press right after is immediate", d.Update((ushort)(X | A), 131) == (X | A), "");

    // The X contact on the test unit: 9 transitions in under a second.
    var chatter = new ButtonDebouncer(20);
    chatter.Update(0, 0);
    int presses = 0;
    ushort last = 0;
    double t = 1000;
    // Up to 16 ms open between closes, sampled at 250 Hz (every 4 ms).
    var pattern = new (ushort Raw, int Ms)[] { (X, 8), (0, 4), (X, 12), (0, 16), (X, 4), (0, 8), (X, 8), (0, 12), (X, 80) };
    foreach (var (raw, ms) in pattern)
    {
        for (int elapsed = 0; elapsed < ms; elapsed += 4, t += 4)
        {
            ushort o = chatter.Update(raw, t);
            if ((o & X) != 0 && (last & X) == 0) presses++;
            last = o;
        }
    }
    Check("a 9-transition bounce is one press", presses == 1, $"{presses} presses");
    Check("and the button ends up held", (last & X) != 0, "");
    for (int i = 0; i < 6; i++, t += 4)
        last = chatter.Update(0, t);
    Check("letting go releases it within ~20 ms", (last & X) == 0, "");

    var none = new ButtonDebouncer(0);
    none.Update(0, 0);
    Check("0 ms disables debouncing", none.Update(X, 1) == X && none.Update(0, 2) == 0, "");
}

Console.WriteLine();
Console.WriteLine("Config location");
{
    string app = Path.Combine("appdata", "WheelBridge", "config.json");
    string exe = "exedir";
    Check("--config wins", AppConfig.ResolvePath("custom.json", app, exe, _ => true) == "custom.json", "");
    Check("AppData config is used when present",
        AppConfig.ResolvePath(null, app, exe, p => p == app || p.StartsWith(exe)) == app, "");
    string portable = Path.Combine(exe, "config.json");
    Check("portable config.json next to the exe is the fallback",
        AppConfig.ResolvePath(null, app, exe, p => p == portable) == portable, "");
    string legacy = Path.Combine(exe, "x360wheel.config.json");
    Check("an older build's x360wheel.config.json is still read",
        AppConfig.ResolvePath(null, app, exe, p => p == legacy) == legacy, "");
    Check("nothing anywhere means the AppData path (defaults)",
        AppConfig.ResolvePath(null, app, exe, _ => false) == app, "");
    Check("FilePath is not written into the JSON",
        !System.Text.Json.JsonSerializer.Serialize(new AppConfig { FilePath = "x" }).Contains("FilePath"), "");
}

Console.WriteLine();
Console.WriteLine("Connected-but-silent hint");
{
    // Healthy link: F8 every 2 s, input reports now and then.
    var ok = new InputStallDetector(0);
    string? hint = null;
    for (double t = 0; t <= 120_000; t += 2000)
    {
        ok.OnF8(t);
        if (t % 20_000 == 0) ok.OnInputReport(t + 1);
        hint ??= ok.TakeHint(t + 2);
    }
    Check("healthy link with F8 every 2 s: no hint", hint is null, hint ?? "");

    // Healthy but untouched after an earlier report: idle is not a stall.
    var idle = new InputStallDetector(0);
    idle.OnInputReport(500);
    hint = null;
    for (double t = 1000; t <= 300_000; t += 2000) { idle.OnF8(t); hint ??= idle.TakeHint(t); }
    Check("idle wheel after a report: no hint", hint is null, hint ?? "");

    // Connected, never a report, for over a minute.
    var never = new InputStallDetector(0);
    for (double t = 0; t <= 58_000; t += 2000) never.OnF8(t);
    Check("no hint before 60 s", never.TakeHint(59_000) is null, "");
    never.OnF8(60_000);
    Check("hint after 60 s with no report", never.TakeHint(60_500) is not null, "");
    never.OnF8(62_000);
    Check("only once per occurrence", never.TakeHint(62_500) is null, "");

    // Stuck: reports stopped, presses now produce F8 bursts.
    var stuck = new InputStallDetector(0);
    stuck.OnInputReport(1000);
    for (double t = 2000; t <= 20_000; t += 2000) stuck.OnF8(t);
    Check("regular F8 alone: no hint", stuck.TakeHint(20_100) is null, "");
    stuck.OnF8(20_300); stuck.OnF8(20_600); stuck.OnF8(21_000);
    hint = stuck.TakeHint(21_100);
    Check("F8 burst with no input for 10 s: hint", hint is not null && hint.Contains("F8"), hint ?? "");
    stuck.OnInputReport(35_000);
    stuck.OnF8(41_000); stuck.OnF8(41_200); stuck.OnF8(41_400); stuck.OnF8(41_600);
    Check("F8 burst within 10 s of a report: no hint", stuck.TakeHint(41_700) is null, "");

    // Pad switched off: nothing to warn about.
    var off = new InputStallDetector(0);
    off.OnDisconnect(100);
    for (double t = 0; t <= 90_000; t += 2000) off.OnStatusPacket(t);
    Check("pad reported gone: no hint", off.TakeHint(90_000) is null, "");
    off.OnConnect(91_000);
    for (double t = 91_000; t <= 152_000; t += 2000) off.OnF8(t);
    Check("reconnected and silent for 60 s: hint", off.TakeHint(152_000) is not null, "");

    // Link dead (no packets at all): no hint.
    var dead = new InputStallDetector(0);
    dead.OnF8(0);
    Check("no packets for a while: no hint", dead.TakeHint(70_000) is null, "");

    // Restart into a silent wheel: the receiver answers "present", then
    // nothing at all, not even F8. Seen on hardware; the hint must still come.
    var mute = new InputStallDetector(0);
    mute.OnStatusPacket(50);
    mute.OnConnect(50);
    Check("present then total silence: no hint before 60 s", mute.TakeHint(59_000) is null, "");
    Check("present then total silence: hint after 60 s", mute.TakeHint(61_000) is not null, "");

    var given = new InputStallDetector(0);
    given.OnConnect(0);
    given.MarkWarned();
    Check("a hint already given elsewhere is not repeated", given.TakeHint(61_000) is null, "");
}

Console.WriteLine();
Console.WriteLine("Non-blocking console (QuickEdit-paused window)");
{
    // A sink that blocks like a paused console window, until released.
    var release = new ManualResetEventSlim(false);
    var entered = new ManualResetEventSlim(false);
    var written = new List<string>();
    void Sink(string text)
    {
        entered.Set();
        release.Wait();
        lock (written) written.Add(text);
    }

    var con = new NonBlockingConsole(Sink, capacity: 4);
    con.WriteLine("first");                       // taken by the drain thread, which then blocks
    Check("drain thread reached the blocked sink", entered.Wait(2000), "");

    var clock = System.Diagnostics.Stopwatch.StartNew();
    int accepted = 0;
    for (int i = 0; i < 10; i++)
        if (con.WriteLine($"line {i}")) accepted++;
    for (int i = 0; i < 1000; i++)
        con.Status($"status {i}");                // status never queues
    long elapsedMs = clock.ElapsedMilliseconds;

    Check("writes return at once while the console is blocked", elapsedMs < 200, $"{elapsedMs} ms");
    Check("queue holds its capacity", accepted == 4 && con.Pending == 4, $"accepted {accepted}, pending {con.Pending}");
    Check("the rest is dropped and counted", con.Dropped == 6, $"dropped {con.Dropped}");
    Check("flush gives up on a stuck console", !con.Flush(TimeSpan.FromMilliseconds(50)), "");

    release.Set();
    Check("flush succeeds once the console moves", con.Flush(TimeSpan.FromSeconds(2)), "");
    string all;
    lock (written) all = string.Concat(written);
    Check("queued lines come out in order", all.IndexOf("line 0") < all.IndexOf("line 3") && all.Contains("line 3")
        && !all.Contains("line 4"), "");
    Check("the drop count is reported, after the queued lines", all.Contains("6 console lines dropped")
        && all.IndexOf("6 console lines dropped") > all.IndexOf("line 3"), "");
    Check("only the newest status is drawn", all.Contains("status 999") && !all.Contains("status 998"), "");
    con.Dispose();
}

Console.WriteLine();
Console.WriteLine("Packet dump (--dump-in)");
{
    string path = Path.Combine(Path.GetTempPath(), $"wb-dump-{Guid.NewGuid():N}.txt");
    var dump = new PacketDump(path);
    byte[] status = Convert.FromHexString("000000F0000000000000000000000000");
    byte[] report = Convert.FromHexString("000100F0001300001000FF7F00000000000000000000000000000000000000");
    for (int i = 0; i < 5; i++) dump.In(status, status.Length);
    dump.In(report, 29);
    dump.Out(Convert.FromHexString("00010FC0080140"), true);
    dump.Out(Convert.FromHexString("00010FC0880140"), false);
    dump.InError(31);
    dump.Dispose();
    var lines = File.ReadAllLines(path);
    File.Delete(path);
    int statusLines = lines.Count(l => l.Contains(" IN  000000F0"));
    Check("identical F0 status collapsed to one line", statusLines == 1, $"{statusLines}");
    Check("input report written raw, full length", lines.Any(l => l.EndsWith(" IN  " + Convert.ToHexString(report, 0, 29))), "");
    Check("OUT packets written, failures marked", lines.Any(l => l.Contains("OUT 00010FC0080140") && !l.Contains("FAILED"))
        && lines.Any(l => l.Contains("OUT 00010FC0880140") && l.Contains("FAILED")), "");
    Check("read errors written", lines.Any(l => l.Contains("IN! read failed, Win32 error 31")), "");
    Check("lines are timestamped", lines.Where(l => !l.StartsWith('#')).All(l => double.TryParse(l.Trim().Split(' ')[0],
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)), "");
}

Console.WriteLine();
Console.WriteLine("Silent wheel recovery");
{
    var r = new SilentWheelRecovery();
    var S = SilentWheelRecovery.Step.None;
    Check("reporting: nothing to do", r.Update(false, true, true, 0) == S, "");
    Check("awaiting, no game FFB: no re-init", r.Update(true, false, false, 0) == S
        && r.Update(true, false, false, 20_000) == S, "");

    var g = new SilentWheelRecovery();
    Check("awaiting with game FFB: not before 5 s", g.Update(true, false, true, 1000) == S
        && g.Update(true, false, true, 5_900) == S, "");
    Check("awaiting with game FFB: re-init at 5 s", g.Update(true, false, true, 6_100) == SilentWheelRecovery.Step.Reinit, "");
    Check("only one re-init", g.Update(true, false, true, 7_000) == S && g.Update(true, false, true, 15_000) == S, "");
    Check("hint 10 s after the re-init", g.Update(true, false, true, 16_200) == SilentWheelRecovery.Step.Hint, "");
    Check("hint only once", g.Update(true, false, true, 30_000) == S, "");
    Check("reports back: recovered", g.Update(false, true, true, 31_000) == SilentWheelRecovery.Step.Recovered, "");
    Check("then quiet", g.Update(false, true, true, 32_000) == S, "");

    var d = new SilentWheelRecovery();
    d.Update(true, false, true, 0);
    d.Update(true, false, true, 5_000);
    Check("a disconnect after a re-init is not 'recovered'", d.Update(false, false, true, 6_000) == S, "");
}

Console.WriteLine();
Console.WriteLine("Effects the bridge never saw created (restart under a running game)");
{
    // AC EVO after a bridge restart: "start effect 2", then constant updates.
    var engine = new FfbEngine(Plain());
    engine.ApplyOperation(new FfbEffOp { EffectBlockIndex = 2, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    Near("a start alone gives no force", engine.ComputeTorque(still, 5), 0.0);
    engine.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 2, Magnitude = 64036 });   // -1500
    Near("start then constant -1500: torque -0.15", engine.ComputeTorque(still, 10), -0.15, 0.001);
    engine.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 2, Magnitude = 4000 });
    Near("later constant +4000: torque +0.40", engine.ComputeTorque(still, 20), 0.40, 0.001);

    // The real effect report arrives after all: it wins (west, half gain).
    engine.ApplyEffectReport(new FfbEffReport
    {
        EffectBlockIndex = 2, EffectType = FfbEffectType.Constant, Duration = 0xFFFF,
        Gain = 128, Polar = 1, Direction = 0x6000,
    });
    Near("a real effect report overrides the inferred direction and gain",
        engine.ComputeTorque(still, 30), -0.40 * 128 / 255.0, 0.002);

    // Constant before start works too.
    var early = new FfbEngine(Plain());
    early.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 3, Magnitude = 2500 });
    early.ApplyOperation(new FfbEffOp { EffectBlockIndex = 3, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    Near("constant then start: torque +0.25", early.ComputeTorque(still, 10), 0.25, 0.001);

    // A known effect is never re-typed by a parameter report.
    var known = new FfbEngine(Plain());
    known.ApplyEffectReport(new FfbEffReport
    {
        EffectBlockIndex = 4, EffectType = FfbEffectType.Damper, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
    });
    known.ApplyCondition(new FfbEffCond { EffectBlockIndex = 4, PosCoeff = 10000, NegCoeff = 10000, PosSatur = 10000, NegSatur = 10000 });
    known.ApplyOperation(new FfbEffOp { EffectBlockIndex = 4, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    Near("a damper stays a damper (no force at rest)",
        known.ComputeTorque(new WheelMotion { Position = 0.5 }, 10), 0.0, 0.001);

    // An inferred condition is not started: AC EVO uploads a damper it never
    // starts, and spring is only a guess at the type.
    var cond = new FfbEngine(Plain());
    cond.ApplyCondition(new FfbEffCond { EffectBlockIndex = 5, PosCoeff = 10000, NegCoeff = 10000, PosSatur = 10000, NegSatur = 10000 });
    Near("an inferred condition does not play by itself",
        cond.ComputeTorque(new WheelMotion { Position = 0.5 }, 10), 0.0, 0.001);
    cond.ApplyOperation(new FfbEffOp { EffectBlockIndex = 5, EffectOp = FfbOp.Start, LoopCount = 1 }, 20);
    Near("... but plays once the game starts it",
        cond.ComputeTorque(new WheelMotion { Position = 0.5 }, 30), -0.5, 0.001);
}

Console.WriteLine();
Console.WriteLine("InvertForce flips the game's open-loop force, not conditions");
{
    var config = Plain();
    config.InvertForce = true;
    var engine = new FfbEngine(config);
    engine.ApplyEffectReport(new FfbEffReport
    {
        EffectBlockIndex = 1, EffectType = FfbEffectType.Spring, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
    });
    engine.ApplyCondition(new FfbEffCond { EffectBlockIndex = 1, PosCoeff = 10000, NegCoeff = 10000, PosSatur = 10000, NegSatur = 10000 });
    engine.ApplyOperation(new FfbEffOp { EffectBlockIndex = 1, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    Near("inverted: a spring still pulls a right-turned wheel left",
        engine.ComputeTorque(new WheelMotion { Position = 0.4 }, 10), -0.4, 0.001);

    engine.ApplyEffectReport(new FfbEffReport
    {
        EffectBlockIndex = 2, EffectType = FfbEffectType.Constant, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
    });
    engine.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 2, Magnitude = 3000 });
    engine.ApplyOperation(new FfbEffOp { EffectBlockIndex = 2, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    Near("inverted: constant +0.3 becomes -0.3 on top of the spring",
        engine.ComputeTorque(new WheelMotion { Position = 0.4 }, 20), -0.7, 0.001);
}

Console.WriteLine();
Console.WriteLine("Bridge damper and slew limit");
{
    Check("damper opposes rightward motion", FfbEngine.BridgeDamperTorque(2.0, 0.15) < 0, "");
    Check("damper opposes leftward motion", FfbEngine.BridgeDamperTorque(-2.0, 0.15) > 0, "");
    Near("damper: 0.15 x 2 units/s = -0.30", FfbEngine.BridgeDamperTorque(2.0, 0.15), -0.30, 1e-9);
    Near("damper: no velocity, no torque", FfbEngine.BridgeDamperTorque(0.0, 0.15), 0.0, 1e-12);
    Near("damper: capped at full scale", FfbEngine.BridgeDamperTorque(50.0, 0.15), -1.0, 1e-12);
    Near("damper off", FfbEngine.BridgeDamperTorque(3.0, 0.0), 0.0, 1e-12);

    Near("slew: -1 to +1 at 8/s over 10 ms moves 0.08", FfbEngine.SlewLimit(-1.0, 1.0, 8.0, 0.01), -0.92, 1e-9);
    Near("slew: small steps pass", FfbEngine.SlewLimit(0.30, 0.35, 8.0, 0.01), 0.35, 1e-9);
    Near("rise limit: 0 to 1 at 3/s over 10 ms gives 0.03", FfbEngine.RiseLimit(0.0, 1.0, 3.0, 0.01), 0.03, 1e-9);
    Near("rise limit: builds from where it is", FfbEngine.RiseLimit(-0.5, -1.0, 3.0, 0.01), -0.53, 1e-9);
    Near("rise limit: falls at once", FfbEngine.RiseLimit(0.9, 0.1, 3.0, 0.01), 0.1, 1e-9);
    Near("rise limit: a sign change drops to 0 and builds from there", FfbEngine.RiseLimit(0.6, -0.8, 3.0, 0.01), -0.03, 1e-9);
    Near("rise limit: 0 = off", FfbEngine.RiseLimit(0.0, 1.0, 0.0, 0.01), 1.0, 1e-9);
    Check("rise limit default 3/s, lead cap 0.08", new FfbConfig().ForceRiseLimitPerSecond == 3.0 && new SteeringPredictor(35).MaxLead == 0.08, "");
    Near("slew: falls as fast as it rises", FfbEngine.SlewLimit(0.5, -0.5, 8.0, 0.01), 0.42, 1e-9);
    Near("slew off", FfbEngine.SlewLimit(-1.0, 1.0, 0.0, 0.01), 1.0, 1e-12);

    // Through the engine: no game effects, wheel still -> exactly zero.
    var config = new FfbConfig { ForceRiseLimitPerSecond = 0 };   // defaults: damping 0.15, slew 8/s (rise limit tested on its own)
    var engine = new FfbEngine(config);
    double z = 0;
    for (double t = 0; t <= 200; t += 10) z = engine.ComputeTorque(still, t);
    Near("engine: still wheel, no effects, zero torque", z, 0.0, 1e-12);

    // Turning right at 2 units/s: the damper pushes left, settling at -0.30
    // once the velocity filter has caught up.
    double d = 0;
    for (double t = 210; t <= 600; t += 10) d = engine.ComputeTorque(new WheelMotion { Position = 0.2, Velocity = 2.0 }, t);
    Near("engine: damper settles to -0.15 x 2", d, -0.30, 0.005);

    // A constant force of +1 flipping to -1: the output may not follow in
    // one tick, but gets there within 250 ms.
    var flip = new FfbEngine(new FfbConfig { BridgeDamping = 0, ForceRiseLimitPerSecond = 0 });
    flip.ApplyEffectReport(new FfbEffReport
    {
        EffectBlockIndex = 1, EffectType = FfbEffectType.Constant, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
    });
    flip.ApplyOperation(new FfbEffOp { EffectBlockIndex = 1, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    flip.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 1, Magnitude = 10000 });
    double f = 0;
    for (double t = 0; t <= 300; t += 10) f = flip.ComputeTorque(still, t);
    Near("slew: reaches +1 from rest", f, 1.0, 1e-3);
    flip.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 1, Magnitude = -10000 });
    double first = flip.ComputeTorque(still, 310);
    Near("slew: one tick after a flip, only 0.08 down", first, 0.92, 1e-3);
    double at100 = 0;
    for (double t = 320; t <= 400; t += 10) at100 = flip.ComputeTorque(still, t);
    Near("slew: 100 ms after the flip, down by 0.8", at100, 0.20, 1e-3);
    for (double t = 410; t <= 600; t += 10) f = flip.ComputeTorque(still, t);
    Near("slew: full -1 within 250 ms", f, -1.0, 1e-3);

    // Neither feeds the rumble texture: the texture comes from the game's
    // open-loop force only, so damping a fast wiggle adds no rumble.
    var quiet = new FfbEngine(new FfbConfig { RumbleMode = RumbleMode.Auto, BridgeDamping = 1.0 });
    double rumble = 0;
    for (double t = 0; t <= 1000; t += 10)
    {
        quiet.ComputeTorque(new WheelMotion { Velocity = Math.Sin(2 * Math.PI * 30 * t / 1000) * 3 }, t);
        var (s1, b1) = quiet.Rumble;
        rumble = Math.Max(rumble, Math.Max(s1, b1));
    }
    Near("damper wiggle: no rumble texture", rumble, 0.0, 1e-12);
}


Console.WriteLine();
Console.WriteLine("Rumble texture from the force signal");
{
    // Runs a game force through the extractor the way the bridge does:
    // the game updates every updMs (sample and hold), the bridge samples
    // every 10 ms. Returns the peak levels after the first 200 ms.
    (double Small, double Big) Peak(Func<double, double> game, double ms = 3000, double updMs = 25, double from = 200)
    {
        var x = new TextureExtractor(0.03);
        double small = 0, big = 0;
        for (double t = 0; t <= ms; t += 10)
        {
            var (s, b) = x.Update(game(Math.Floor(t / updMs) * updMs), t);
            if (t >= from) { small = Math.Max(small, s); big = Math.Max(big, b); }
        }
        return (small, big);
    }

    var steady = Peak(_ => 0.5);
    Check("steady torque: silent", steady.Small == 0 && steady.Big == 0, $"{steady}");
    var cornering = Peak(t => 0.5 * Math.Sin(2 * Math.PI * 0.5 * t / 1000));
    Check("slow 0.5 Hz steering load: silent", cornering.Small == 0 && cornering.Big == 0, $"{cornering}");
    var swing = Peak(t => 1.0 * Math.Sin(2 * Math.PI * 1.0 * t / 1000));
    Check("full-scale 1 Hz swing: silent", swing.Small == 0 && swing.Big == 0, $"{swing}");
    var ramp = Peak(t => Math.Min(1.0, t / 2000));
    Check("ramp to full over 2 s: silent", ramp.Small == 0 && ramp.Big == 0, $"{ramp}");
    var tiny = Peak(t => 0.4 + ((int)(t / 25) % 2 == 0 ? -0.01 : 0.01));
    Check("+-0.01 jitter: under the dead zone", tiny.Small == 0 && tiny.Big == 0, $"{tiny}");

    var step = Peak(t => t >= 1000 ? 0.2 : 0.0);
    Check("a 0.2 step kicks the big motor", step.Big > 0.2 && step.Small == 0, $"{step}");
    var settled = Peak(t => t >= 1000 ? 0.2 : 0.0, from: 1200);
    Check("and it is silent again 200 ms later", settled.Small == 0 && settled.Big == 0, $"{settled}");
    var kerb = Peak(t => 0.4 + ((int)(t / 25) % 2 == 0 ? -0.1 : 0.1));
    Check("+-0.1 kerb buzz at 20 Hz: small motor", kerb.Small > 0.2, $"{kerb}");
    var kerb60 = Peak(t => 0.4 + ((int)(t / 16) % 2 == 0 ? -0.1 : 0.1), updMs: 16);
    Check("same at a 60 Hz update rate: small motor", kerb60.Small > 0.2, $"{kerb60}");
    var spikes = Peak(t => 0.3 + ((int)(t / 40) % 4 == 0 ? 0.15 : 0.0));
    Check("a spike train: big motor", spikes.Big > 0.1, $"{spikes}");

    // Through the engine: one constant effect, as AC EVO uses.
    FfbEngine Engine(RumbleMode mode)
    {
        var engine = new FfbEngine(new FfbConfig { RumbleMode = mode });
        engine.ApplyEffectReport(new FfbEffReport
        {
            EffectBlockIndex = 1, EffectType = FfbEffectType.Constant, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
        });
        engine.ApplyOperation(new FfbEffOp { EffectBlockIndex = 1, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
        return engine;
    }
    (double Small, double Big) Drive(FfbEngine engine, Func<double, int> magnitude)
    {
        double small = 0, big = 0;
        for (double t = 0; t <= 2000; t += 10)
        {
            if ((int)t % 30 == 0)   // the game updates about every 30 ms
                engine.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 1, Magnitude = magnitude(t) });
            engine.ComputeTorque(still, t);
            if (t >= 200) { small = Math.Max(small, engine.Rumble.Small); big = Math.Max(big, engine.Rumble.Big); }
        }
        return (small, big);
    }
    var held = Drive(Engine(RumbleMode.Auto), _ => 4000);
    Check("engine, steady constant: no rumble", held.Small == 0 && held.Big == 0, $"{held}");
    var bumps = Drive(Engine(RumbleMode.Auto), t => t >= 1000 && (int)(t / 60) % 2 == 0 ? 5500 : 4000);
    Check("engine, bumpy constant: rumble", bumps.Small > 0 || bumps.Big > 0, $"{bumps}");
    var oldMode = Drive(Engine(RumbleMode.Texture), t => t >= 1000 && (int)(t / 60) % 2 == 0 ? 5500 : 4000);
    Check("engine, Texture mode ignores the force signal", oldMode.Small == 0 && oldMode.Big == 0, $"{oldMode}");
}

Console.WriteLine();
Console.WriteLine("Virtual Xbox 360 controller mapping");
{
    // Every wheel button reaches the pad as the same XInput bit.
    bool allOneToOne = true;
    foreach (XInputButton b in Enum.GetValues<XInputButton>())
    {
        var r = new WheelReport { Buttons = (ushort)b };
        var p = PadMapper.Map(r, PadMode.Full, enabled: true, hideChord: false);
        if (p.Buttons != (ushort)b) { allOneToOne = false; Console.WriteLine($"    {b}: got 0x{p.Buttons:X4}"); }
    }
    Check("A/B/X/Y, LB/RB, Back, Start, Guide, D-pad, thumbs map 1:1", allOneToOne, "");
    Check("A is 0x1000 and Y is 0x8000 on the pad",
        PadMapper.Map(new WheelReport { Buttons = 0x1000 }, PadMode.Full, true, false).Buttons == 0x1000 &&
        PadMapper.Map(new WheelReport { Buttons = 0x8000 }, PadMode.Full, true, false).Buttons == 0x8000, "");
    Check("the unused bit 0x0800 is dropped",
        PadMapper.Map(new WheelReport { Buttons = 0x0800 }, PadMode.Full, true, false).Buttons == 0, "");

    var driving = new WheelReport { Buttons = 0x1000 | 0x0001, Steering = -32768, Brake = 200, Accelerator = 50 };
    var full = PadMapper.Map(driving, PadMode.Full, true, false);
    Check("Full: steering to left stick X", full.LeftThumbX == -32768, full.ToString());
    Check("Full: brake to LT, throttle to RT", full.LeftTrigger == 200 && full.RightTrigger == 50, full.ToString());
    Check("Full: full right lock is +32767",
        PadMapper.Map(new WheelReport { Steering = 32767 }, PadMode.Full, true, false).LeftThumbX == 32767, "");

    var menu = PadMapper.Map(driving, PadMode.MenuOnly, true, false);
    Check("MenuOnly: buttons and D-pad pass", menu.Buttons == (0x1000 | 0x0001), menu.ToString());
    Check("MenuOnly: stick and triggers stay neutral",
        menu.LeftThumbX == 0 && menu.LeftTrigger == 0 && menu.RightTrigger == 0, menu.ToString());
    Check("Off: neutral", PadMapper.Map(driving, PadMode.Off, true, false) == PadReport.Neutral, "");
    Check("toggled off: neutral", PadMapper.Map(driving, PadMode.Full, false, false) == PadReport.Neutral, "");

    var chord = new WheelReport { Buttons = 0x0020 | 0x0010 | 0x1000 };
    Check("toggle chord held: Back and Start are hidden, A still passes",
        PadMapper.Map(chord, PadMode.MenuOnly, true, hideChord: true).Buttons == 0x1000, "");
    Check("Back alone still passes",
        PadMapper.Map(new WheelReport { Buttons = 0x0020 }, PadMode.MenuOnly, true, hideChord: true).Buttons == 0x0020, "");
    Check("with the chord disabled, Back+Start pass",
        PadMapper.Map(chord, PadMode.MenuOnly, true, hideChord: false).Buttons == (0x0020 | 0x0010 | 0x1000), "");

    var toggle = new PadToggle(1000);
    const ushort BackStart = 0x0030;
    Check("chord not yet held long enough", !toggle.Update(BackStart, 0) && !toggle.Update(BackStart, 999), "");
    Check("chord held 1 s toggles", toggle.Update(BackStart, 1000), "");
    Check("only once per hold", !toggle.Update(BackStart, 1500) && !toggle.Update(BackStart, 3000), "");
    toggle.Update(0x0020, 3010);   // Start let go
    Check("after letting go, holding again toggles again",
        !toggle.Update(BackStart, 3020) && toggle.Update(BackStart, 4020), "");
    Check("Back or Start alone never toggles", !new PadToggle(1000).Update(0x0010, 0) && !toggle.Update(0x0010, 9000), "");

    // Pad.Buttons
    ushort menuMask = PadMapper.ButtonMask(null, PadMode.MenuOnly, out var none1);
    Check("MenuOnly default: A, B, Back, Start, D-pad", menuMask == (0x1000 | 0x2000 | 0x0020 | 0x0010 | 0x000F) && none1.Count == 0,
        $"0x{menuMask:X4}");
    Check("Full default: every button", PadMapper.ButtonMask(null, PadMode.Full, out _) == PadMapper.AllButtons, "");
    var paddles = new WheelReport { Buttons = 0x0200 | 0x0100 | 0x4000 | 0x8000 | 0x1000 };   // RB, LB, X, Y, A
    Check("MenuOnly default: paddles, X and Y stay off the pad (no double input)",
        PadMapper.Map(paddles, PadMode.MenuOnly, true, false, menuMask).Buttons == 0x1000, "");
    Check("MenuOnly default: D-pad passes",
        PadMapper.Map(new WheelReport { Buttons = 0x0008 }, PadMode.MenuOnly, true, false, menuMask).Buttons == 0x0008, "");
    ushort explicitFull = PadMapper.ButtonMask(new List<string> { "a", "RB" }, PadMode.Full, out _);
    Check("explicit list in Full mode, names case-insensitive", explicitFull == (0x1000 | 0x0200), $"0x{explicitFull:X4}");
    Check("explicit list masks Full too",
        PadMapper.Map(paddles, PadMode.Full, true, false, explicitFull).Buttons == (0x1000 | 0x0200), "");
    PadMapper.ButtonMask(new List<string> { "A", "Turbo" }, PadMode.MenuOnly, out var unknown);
    Check("unknown names are reported", unknown.Count == 1 && unknown[0] == "Turbo", "");
    Check("empty list: no buttons", PadMapper.ButtonMask(new List<string>(), PadMode.MenuOnly, out _) == 0, "");
    var bs = new WheelReport { Buttons = 0x0030 };
    Check("chord hiding still works with a mask",
        PadMapper.Map(bs, PadMode.MenuOnly, true, true, menuMask).Buttons == 0, "");
    Check("describe", PadMapper.DescribeMask(menuMask) == "A, B, Back, Start, DPad", PadMapper.DescribeMask(menuMask));
}

Console.WriteLine();
Console.WriteLine("On-wheel condition effects");
{
    string H(byte[] p) => Convert.ToHexString(p);
    Check("create damper at 2: 00 01 0F C0 02 02 05 09 FF FF 00 01",
        H(WheelProtocol.CreateCondition(2, WheelProtocol.EffectTypeDamper)) == "00010FC002020509FFFF0001", H(WheelProtocol.CreateCondition(2, 0x09, 0x00)));
    Check("create spring at 3: type 08",
        H(WheelProtocol.CreateCondition(3, WheelProtocol.EffectTypeSpring)) == "00010FC002030508FFFF0001", "");
    bool threw = false;
    try { WheelProtocol.CreateCondition(2, 0x01); } catch (ArgumentOutOfRangeException) { threw = true; }
    Check("a non-condition type is refused", threw, "");

    var sym = ConditionBlock.Symmetric(0.3);
    Check("0.3 symmetric: coefficients 38, saturations 127", sym == new ConditionBlock(0, 38, 38, 127, 127, 0), sym.ToString());
    Check("condition block: 04 ii CP PC NC PS NS DB",
        H(WheelProtocol.Condition(2, sym)) == "00010FC00402002626" + "7F7F00", H(WheelProtocol.Condition(2, sym)));
    var neg = ConditionBlock.FromFractions(-0.5, 1.0, -1.0, 1.0, 0.5, 0.1);
    Check("signed bytes: centre -0.5 = C0 (-64), coeff -1 = 81",
        H(WheelProtocol.Condition(4, neg)) == "00010FC00404C07F817F400D", H(WheelProtocol.Condition(4, neg)));
    Check("full scale is 127 / -127", WheelProtocol.ToSigned(1.0) == 127 && WheelProtocol.ToSigned(-2.0) == -127, "");
    Check("condition packets are not on the never-send list",
        WheelProtocol.WhyDangerous(WheelProtocol.Condition(2, sym)) is null
        && WheelProtocol.WhyDangerous(WheelProtocol.CreateCondition(2, 0x09, 0x00)) is null, "");

    // The bridge's wheel damper: created and started with the constant, kept alive, freed at exit.
    var sent = new List<byte[]>();
    var fx = new EffectForceOutput(p => sent.Add(p), new FfbConfig { Mode = FfbMode.Direct, ResendIntervalMs = 0, WheelDamper = 0.3, WheelDamperCount = 1, WheelFriction = 0 });
    bool Has(byte[] want) => sent.Any(p => p.AsSpan().SequenceEqual(want));
    int IndexOf(byte[] want) => sent.FindIndex(p => p.AsSpan().SequenceEqual(want));
    fx.Update(0);          // setup (constant)
    fx.Update(0);          // conditions follow on the next tick
    Check("wheel damper created at index 2 as a damper", Has(WheelProtocol.CreateCondition(2, 0x09, 0x00)), "");
    Check("its condition block is sent after the create",
        IndexOf(WheelProtocol.Condition(2, sym)) > IndexOf(WheelProtocol.CreateCondition(2, 0x09, 0x00)), "");
    Check("and it is started", Has(WheelProtocol.Start(2)), "");
    Check("the constant stays at index 1", Has(WheelProtocol.CreateConstant(1, 0xFF)) && Has(WheelProtocol.Start(1)), "");
    Check("one condition playing", fx.ConditionsPlaying == 1, $"{fx.ConditionsPlaying}");
    int n = sent.Count;
    fx.Update(0);
    Check("nothing more while unchanged", sent.Count == n, $"{sent.Count - n}");
    Check("no damper packet is on the never-send list", sent.All(p => WheelProtocol.WhyDangerous(p) is null), "");

    // Reconnect: everything comes back after the next setup.
    fx.Invalidate();
    Thread.Sleep(1050);
    sent.Clear();
    fx.Update(0);
    fx.Update(0);
    Check("after a reconnect the damper is created again",
        Has(WheelProtocol.CreateCondition(2, 0x09, 0x00)) && Has(WheelProtocol.Start(2)), "");

    // Native game conditions: index 3..6, stopped when the game stops them.
    sent.Clear();
    var spring = ConditionBlock.Symmetric(0.5);
    fx.SetNativeConditions(spring, null, null, null);
    fx.Update(0);
    Check("game spring created at index 3 and started",
        Has(WheelProtocol.CreateCondition(3, 0x08, 0x00)) && Has(WheelProtocol.Condition(3, spring)) && Has(WheelProtocol.Start(3)), "");
    sent.Clear();
    fx.SetNativeConditions(null, null, null, null);
    fx.Update(0);
    Check("game spring stopped when no longer playing", Has(WheelProtocol.Stop(3)) && sent.Count == 1, $"{sent.Count}");

    sent.Clear();
    fx.Shutdown();
    Check("shutdown stops and frees the damper", Has(WheelProtocol.Stop(2)) && Has(WheelProtocol.Free(2)), "");
    Check("shutdown frees the game's spring slot too", Has(WheelProtocol.Free(3)), "");

    Check("WheelDamper 0: no damper", new EffectForceOutput(_ => { }, new FfbConfig { WheelDamper = 0 }).WheelDamperBlock is null, "");

    // Engine: with native conditions on, a game spring adds no PC torque and comes out as a block.
    var engine = new FfbEngine(Plain());
    engine.NativeConditionsActive = true;
    engine.ApplyEffectReport(new FfbEffReport
    {
        EffectBlockIndex = 1, EffectType = FfbEffectType.Spring, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
    });
    engine.ApplyCondition(new FfbEffCond { EffectBlockIndex = 1, PosCoeff = 5000, NegCoeff = 5000, PosSatur = 10000, NegSatur = 10000 });
    engine.ApplyOperation(new FfbEffOp { EffectBlockIndex = 1, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    Near("native: no PC torque from the game spring", engine.ComputeTorque(new WheelMotion { Position = 0.5 }, 10), 0.0, 1e-9);
    var nc = engine.NativeConditions;
    Check("native: the spring is a block, coeff 0.5 = 64 both sides",
        nc[0] is { RightCoeff: 64, LeftCoeff: 64, RightSat: 127, LeftSat: 127 } && nc[1] is null, $"{nc[0]}");
    engine.NativeConditionsActive = false;
    Near("PC conditions again: spring torque -0.25", engine.ComputeTorque(new WheelMotion { Position = 0.5 }, 20), -0.25, 1e-9);

    // BridgeDamping not set: the engine falls back to the default.
    Check("BridgeDamping defaults to automatic (null)", new FfbConfig().BridgeDamping is null, "");
}

Console.WriteLine();
Console.WriteLine("Sign chain: steering up -> damper pushes the other way");
{
    // PROTOCOL.md 4.0: +MM turns the rim right, steering + [x360tw]; the
    // bridge assumes raw steering rises when the rim turns right.
    var report = new WheelReport { Steering = 1000 };
    Check("raw steering positive is position positive", report.SteeringNormalized > 0, "");
    var engine = new FfbEngine(new FfbConfig { BridgeDamping = 0.5, MaxSlewPerSecond = 0 });
    double torque = 0;
    for (double t = 0; t <= 200; t += 10)
        torque = engine.ComputeTorque(new WheelMotion { Position = 0.1, Velocity = 2.0 }, t);   // steering rising
    sbyte mm = EffectForceOutput.ToMagnitude(new ForceMapper(new FfbConfig()).Shape(torque));
    Check("steering rising -> negative magnitude (pushes back toward steering -)", mm < 0, $"mm {mm}");
    Check("InvertForce does not flip the bridge damper",
        Math.Sign(new FfbEngine(new FfbConfig { BridgeDamping = 0.5, MaxSlewPerSecond = 0, InvertForce = true })
            .ComputeTorque(new WheelMotion { Velocity = 2.0 }, 0)) < 0, "");
}

Console.WriteLine();
Console.WriteLine("Buttons as axes (Input.ButtonAxes)");
{
    var defaults = ButtonAxes.Resolve(new InputConfig().ButtonAxes, out var p0);
    Check("default: B drives RX (handbrake)", defaults.Count == 1 && defaults[0].Button == "B"
        && defaults[0].Bits == 0x2000 && defaults[0].Usage == HidUsage.RX && p0.Count == 0, ButtonAxes.Describe(defaults, 0));

    var clutch = ButtonAxes.Resolve(new Dictionary<string, string> { ["b"] = "Rx", ["X"] = "ry" }, out var p1);
    Check("B -> Rx and X -> Ry, names case-insensitive", clutch.Count == 2 && p1.Count == 0
        && clutch[1].Bits == 0x4000 && clutch[1].Usage == HidUsage.RY, ButtonAxes.Describe(clutch, 80));
    ButtonAxes.Resolve(new Dictionary<string, string> { ["Turbo"] = "RX", ["A"] = "Q", ["B"] = "RZ", ["Y"] = "RZ" }, out var p2);
    Check("bad button, bad axis and a shared axis are reported", p2.Count == 3, string.Join(" | ", p2));
    Check("empty map: none", ButtonAxes.Resolve(new Dictionary<string, string>(), out _).Count == 0, "");

    var instant = new ButtonAxisRamp(0);
    Near("instant: released is min", instant.Update(false, 0), 0.0, 1e-12);
    Near("instant: held is max", instant.Update(true, 4), 1.0, 1e-12);
    Near("instant: still held", instant.Update(true, 500), 1.0, 1e-12);
    Near("instant: released goes straight back to min", instant.Update(false, 504), 0.0, 1e-12);

    var soft = new ButtonAxisRamp(80);
    soft.Update(false, 0);
    soft.Update(true, 0);
    Near("ramp 80 ms: 40 ms in, half way", soft.Update(true, 40), 0.5, 1e-9);
    Near("ramp 80 ms: full at 80 ms", soft.Update(true, 80), 1.0, 1e-9);
    Near("ramp 80 ms: stays full", soft.Update(true, 200), 1.0, 1e-9);
    Near("ramp 80 ms: 20 ms after release", soft.Update(false, 220), 0.75, 1e-9);
    Near("ramp 80 ms: back at rest", soft.Update(false, 300), 0.0, 1e-9);
    soft.Update(true, 300);
    soft.Update(true, 340);
    soft.Reset();
    Near("reset (wheel gone): straight to rest", soft.Value, 0.0, 1e-12);

    Check("axis value: rest is the axis minimum, full is the maximum",
        AxisShaping.ToAxisUnipolar(0.0, 1, 32768) == 1 && AxisShaping.ToAxisUnipolar(1.0, 1, 32768) == 32768, "");
}

Console.WriteLine();
Console.WriteLine("Hybrid: centring fit, on-wheel spring, residual");
{
    var rng = new Random(7);
    double Noise(double a) => (rng.NextDouble() * 2 - 1) * a;
    // A driver weaving gently: two sines, so the steering covers a range.
    double Steer(double t) => 0.15 * Math.Sin(2 * Math.PI * 0.7 * t) + 0.05 * Math.Sin(2 * Math.PI * 1.9 * t);

    // 1. The fit alone, on a clean law tau = -4 (theta - 0.05) + noise.
    var model = new CentringModel(400);
    for (int i = 0; i < 300; i++)
    {
        double th = Steer(i * 0.01);
        model.Add(th, -4.0 * (th - 0.05) + Noise(0.03), 0.01);
    }
    Check("fit accepted", model.Accepted, model.Rejection ?? "");
    Near("fit recovers k = 4", model.K, 4.0, 0.15);
    Near("fit recovers theta0 = 0.05", model.Theta0, 0.05, 0.01);

    var anti = new CentringModel(400);
    for (int i = 0; i < 300; i++) { double th = Steer(i * 0.01); anti.Add(th, +2.0 * th, 0.01); }
    Check("an anti-spring (k < 0) is never accepted", !anti.Accepted && anti.K < 0, anti.Rejection ?? "");
    var stillFit = new CentringModel(400);
    for (int i = 0; i < 300; i++) stillFit.Add(0.1 + Noise(0.001), -0.4 + Noise(0.05), 0.01);
    Check("a steering held still gives no fit", !stillFit.Accepted && stillFit.Rejection == "steering too still", stillFit.Rejection ?? "");
    var noisy = new CentringModel(400);
    for (int i = 0; i < 300; i++) noisy.Add(Steer(i * 0.01), Noise(0.5), 0.01);
    Check("torque unrelated to the steering gives no fit", !noisy.Accepted, $"{noisy.Rejection}, k {noisy.K:0.00}");
    var offCentre = new CentringModel(400);
    for (int i = 0; i < 300; i++) { double th = Steer(i * 0.01); offCentre.Add(th, -0.5 * (th - 0.9), 0.01); }
    Check("a centre beyond half lock is not accepted", !offCentre.Accepted && offCentre.Rejection == "centre out of range", offCentre.Rejection ?? "");

    // 2. The whole split, with the game answering a position 30 ms old.
    var cfg = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridFitLagMs = 30, HybridProgressive = 0, HybridLoadGain = 0 };
    var hy = new HybridForce(cfg);
    const double k = 0.8, c0 = 0.1;
    double sumAbsResidual = 0, sumAbsTau = 0;
    for (int i = 0; i < 400; i++)
    {
        double t = i * 0.01;
        double tau = -k * (Steer(t - 0.03) - c0) + Noise(0.02);
        double r = hy.Update(tau, Steer(t), true, 0.01, t * 1000);
        if (i >= 200) { sumAbsResidual += Math.Abs(r); sumAbsTau += Math.Abs(tau); }
    }
    Check("model in use", hy.Model.Accepted && hy.Spring is not null, hy.Model.Rejection ?? "");
    Near("hybrid k ~ 0.8", hy.K, k, 0.06);
    Near("hybrid centre ~ 0.1", hy.Theta0, c0, 0.02);
    Check("spring coefficient = k x 127 (102) within 3 counts",
        Math.Abs(hy.SpringCoefficient - 102) <= 3, $"{hy.SpringCoefficient}");
    Check("spring centre byte = 0.1 x 127 (13) within 2 counts",
        hy.Spring is { } sp && Math.Abs(sp.Center - 13) <= 2, $"{hy.Spring}");
    Check("residual stays small: under 10% of the game force",
        sumAbsResidual < 0.10 * sumAbsTau, $"mean |res| {sumAbsResidual / 200:0.000}, mean |tau| {sumAbsTau / 200:0.000}");

    // 3. The spring packet built from k and theta0.
    var block = HybridForce.SpringBlock(WheelProtocol.ToSigned(0.8), 0.1, 1.0);
    Check("spring block from k 0.8, centre 0.1: 04 07 0D 66 66 7F 7F 00",
        Convert.ToHexString(WheelProtocol.Condition(EffectForceOutput.HybridSpringIndex, block)) == "00010FC004070D66667F7F00",
        Convert.ToHexString(WheelProtocol.Condition(EffectForceOutput.HybridSpringIndex, block)));
    Near("spring force model: right of centre pushes left", HybridForce.SpringForce(block, 0.35), -0.8 * (0.35 - 13 / 127.0), 0.01);
    Near("spring force model: saturates", HybridForce.SpringForce(new ConditionBlock(0, 127, 127, 64, 64, 0), -0.9), 64 / 127.0, 1e-9);

    // 4. Fade: the game's force drops to ~0 (stationary, menus).
    double tq = 4.0;
    for (int i = 0; i < 250; i++, tq += 0.01)
        hy.Update(Noise(0.002), Steer(tq), true, 0.01, tq * 1000);
    Check("game torque ~0 for 2.5 s (over HybridIdleMs): spring faded out", hy.Spring is null && hy.Fade < 0.01, $"fade {hy.Fade:0.00}, {hy.Spring}");
    Near("and no residual", hy.Residual, 0, 0.01);
    for (int i = 0; i < 150; i++, tq += 0.01)
        hy.Update(-k * (Steer(tq - 0.03) - c0), Steer(tq), true, 0.01, tq * 1000);
    Check("force back: spring back", hy.Spring is not null && hy.Fade > 0.99, $"fade {hy.Fade:0.00}");
    hy.Update(0, 0, false, 0.01, tq * 1000);
    Check("one tick without effects: the model is kept", hy.K > 0, "");
    for (int i = 0; i < 30; i++, tq += 0.01)
        hy.Update(0, 0, false, 0.01, tq * 1000);
    Check("no effect playing for 300 ms: the model is dropped", hy.K == 0 && !hy.Model.Accepted, "");
    for (int i = 0; i < 50; i++, tq += 0.01)
        hy.Update(0, 0, false, 0.01, tq * 1000);
    Check("and the spring goes", hy.Spring is null, $"{hy.Spring}");

    // 5. Braking on a straight: the game's force drops to ~0 in 400 ms bursts.
    // The spring must stay as it was: no fade, no step, the fit held.
    foreach (var loadGain in new[] { 0.0, 0.5 })
    {
        var bcfg = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridFitLagMs = 30, HybridProgressive = 0, HybridLoadGain = loadGain };
        var bh = new HybridForce(bcfg);
        double bt = 0;
        int lastC = 0, maxStep = 0;
        for (int i = 0; i < 400; i++, bt += 0.01)
        {
            bh.Update(-k * (Steer(bt - 0.03) - c0) + Noise(0.02), Steer(bt), true, 0.01, bt * 1000);
            maxStep = Math.Max(maxStep, Math.Abs(bh.SpringCoefficient - lastC));
            lastC = bh.SpringCoefficient;
        }
        Check($"slew (load gain {loadGain}): the spring rises at most 300 counts/s (12 per 40 ms publish, +1 rounding)", maxStep <= 13, $"largest step {maxStep}");
        // Control: the same drive with no braking, for the coefficient's normal spread.
        var ch = new HybridForce(bcfg);
        int cLo = 127, cHi = 0;
        for (int i = 0; i < 1000; i++)
        {
            double ct = i * 0.01;
            ch.Update(-k * (Steer(ct - 0.03) - c0) + Noise(0.02), Steer(ct), true, 0.01, ct * 1000);
            if (i >= 400) { cLo = Math.Min(cLo, ch.SpringCoefficient); cHi = Math.Max(cHi, ch.SpringCoefficient); }
        }
        double kBefore = bh.K, cBefore = bh.Theta0;
        int bBefore = bh.SpringCoefficient, lo = bBefore, hi = bBefore;
        bool everNull = false, everFaded = false;
        for (int burst = 0; burst < 6; burst++)
        {
            for (int i = 0; i < 40; i++, bt += 0.01)   // 400 ms of ~0 while the rim wanders a little
            {
                bh.Update(Noise(0.01), Steer(bt) * 0.3, true, 0.01, bt * 1000);
                lo = Math.Min(lo, bh.SpringCoefficient); hi = Math.Max(hi, bh.SpringCoefficient);
                everNull |= bh.Spring is null; everFaded |= bh.Fade < 0.999;
            }
            for (int i = 0; i < 60; i++, bt += 0.01)   // 600 ms of force again
            {
                bh.Update(-k * (Steer(bt - 0.03) - c0) + Noise(0.02), Steer(bt), true, 0.01, bt * 1000);
                lo = Math.Min(lo, bh.SpringCoefficient); hi = Math.Max(hi, bh.SpringCoefficient);
                everNull |= bh.Spring is null; everFaded |= bh.Fade < 0.999;
            }
        }
        Check($"braking bursts (load gain {loadGain}): spring never off, never faded", !everNull && !everFaded, $"null {everNull}, faded {everFaded}");
        Check($"braking bursts (load gain {loadGain}): coefficient within 3 counts of a drive without braking ({cLo}..{cHi})", hi - lo <= cHi - cLo + 3, $"{bBefore}: {lo}..{hi}");
        Near($"braking bursts (load gain {loadGain}): k held", bh.K, kBefore, 0.08);
        Near($"braking bursts (load gain {loadGain}): centre held", bh.Theta0, cBefore, 0.02);
    }
    {
        // Hysteresis: a force hovering around the threshold does not flip the state every tick.
        var qh = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit });
        int flips = 0; bool lastQ = qh.Quiet;
        for (int i = 0; i < 300; i++)
        {
            qh.Update(0.03 + 0.01 * Math.Sin(i * 0.9), 0, true, 0.01, i * 10);
            if (qh.Quiet != lastQ) { flips++; lastQ = qh.Quiet; }
        }
        Check("force hovering at the threshold (0.02..0.04): at most one quiet change", flips <= 1, $"{flips}");
    }

    // 5. A stiffer game than the spring can hold (k 4 > 7F): coefficient
    //    capped, the rest left in the residual, the sum kept within range.
    var stiff = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridResidualGain = 1.0 });
    double worstSum = 0;
    for (int i = 0; i < 400; i++)
    {
        double t = i * 0.01;
        double tau = Math.Clamp(-4 * (Steer(t - 0.03) - 0.02), -1, 1);
        double r = stiff.Update(tau, Steer(t), true, 0.01, t * 1000);
        worstSum = Math.Max(worstSum, Math.Abs(r + HybridForce.SpringForce(stiff.Spring, Steer(t))));
    }
    Check("k 4: spring at full 127", stiff.SpringCoefficient == 127, $"{stiff.SpringCoefficient}");
    Check("spring + constant never beyond full scale", worstSum <= 1.0 + 1e-9, $"{worstSum:0.000}");

    // 5b. Progressive and load stiffening.
    var prog = new FfbConfig();   // defaults: 1.5, exponent 2, reference 0.5, load 0.5
    Near("progressive: 1 at the centre", HybridForce.ProgressiveFactor(0, prog), 1.0, 1e-12);
    Near("progressive: 1 + 1.5 at the reference (half lock)", HybridForce.ProgressiveFactor(0.5, prog), 2.5, 1e-12);
    Near("progressive: 1 + 1.5 x 0.25 at a quarter lock", HybridForce.ProgressiveFactor(0.25, prog), 1.375, 1e-12);
    bool monotonic = true;
    double prev = 0;
    for (double d = 0; d <= 1.0001; d += 0.01)
    {
        double f = HybridForce.ProgressiveFactor(d, prog);
        if (f < prev) monotonic = false;
        prev = f;
    }
    Check("progressive: grows monotonically with the offset", monotonic, "");
    Check("progressive: symmetric left and right",
        HybridForce.ProgressiveFactor(-0.3, prog) == HybridForce.ProgressiveFactor(0.3, prog), "");
    Near("progressive 0: a plain linear spring", HybridForce.ProgressiveFactor(0.8, new FfbConfig { HybridProgressive = 0 }), 1.0, 1e-12);
    Near("load: 1 with no force", HybridForce.LoadFactor(0, prog), 1.0, 1e-12);
    Near("load: 1.5 at full force (HybridLoadGain 0.5)", HybridForce.LoadFactor(1, prog), 1.5, 1e-12);
    Near("load: clamped above full force", HybridForce.LoadFactor(3, prog), 1.5, 1e-12);

    // The whole path: a held offset on a k 0.4 law, linear vs progressive.
    double SettledCoefficient(FfbConfig c, double hold)
    {
        var h = new HybridForce(c);
        for (int i = 0; i < 300; i++)
        {
            double t = i * 0.01;
            h.Update(-0.4 * Steer(t - 0.03), Steer(t), true, 0.01, t * 1000);
        }
        // Hold the rim at an offset for a second: the fit is held, the curve acts.
        for (int i = 300; i < 400; i++)
        {
            double t = i * 0.01;
            h.Update(-0.4 * hold, hold, true, 0.01, t * 1000);
        }
        return h.SpringCoefficient;
    }
    var linear = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridProgressive = 0, HybridLoadGain = 0 };
    var curved = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridLoadGain = 0 };
    double cLin = SettledCoefficient(linear, 0.4), cNear = SettledCoefficient(curved, 0.05), cFar = SettledCoefficient(curved, 0.4);
    Check("progressive spring: stiffer far from centre than near it", cFar > cNear + 10, $"near {cNear}, far {cFar}");
    Check("progressive spring: stiffer than the linear one at 0.4", cFar > cLin + 10, $"linear {cLin}, progressive {cFar}");
    var loaded = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridProgressive = 0, HybridLoadGain = 2.0 };
    Check("load stiffening: more force, stiffer spring", SettledCoefficient(loaded, 0.4) > cLin + 5, $"{SettledCoefficient(loaded, 0.4)} vs {cLin}");
    var huge = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit, HybridProgressive = 10, HybridLoadGain = 4, HybridSpringGain = 4 };
    var hh = new HybridForce(huge);
    double maxCoeff = 0;
    for (int i = 0; i < 400; i++)
    {
        double t = i * 0.01;
        hh.Update(Math.Clamp(-4 * Steer(t - 0.03), -1, 1), Steer(t) * 4, true, 0.01, t * 1000);
        maxCoeff = Math.Max(maxCoeff, hh.SpringCoefficient);
    }
    Check("the cap holds: coefficient never above 127 even with keff far above 1",
        maxCoeff == 127 && hh.KEff > 1.5, $"max {maxCoeff}, keff {hh.KEff:0.00}");

    // Smoothing: a sudden offset does not step the coefficient in one tick.
    var sm = new HybridForce(curved);
    for (int i = 0; i < 300; i++) { double t = i * 0.01; sm.Update(-0.4 * Steer(t - 0.03), Steer(t), true, 0.01, t * 1000); }
    double before = sm.KEff;
    sm.Update(-0.4 * 0.6, 0.6, true, 0.01, 3000);
    double oneTick = sm.KEff;
    for (int i = 1; i < 30; i++) sm.Update(-0.4 * 0.6, 0.6, true, 0.01, 3000 + i * 10);
    Check("keff glides: one tick moves it under a quarter of the way",
        oneTick - before < 0.25 * (sm.KEff - before), $"before {before:0.000}, one tick {oneTick:0.000}, after 0.3 s {sm.KEff:0.000}");
    // Rate: sweeping the rim fast changes the wanted coefficient every tick,
    // but blocks still go out at 25 Hz at most, 2 counts or more apart.
    var rate = new HybridForce(curved);
    int publishes = 0, smallSteps = 0;
    ConditionBlock? last = null;
    for (int i = 0; i < 500; i++)
    {
        double t = i * 0.01;
        double th = 0.5 * Math.Sin(2 * Math.PI * 1.5 * t);
        rate.Update(-0.4 * th, th, true, 0.01, t * 1000);
        if (i >= 300 && rate.Spring != last)
        {
            publishes++;
            if (last is { } l && rate.Spring is { } n2 && Math.Abs(n2.RightCoeff - l.RightCoeff) < 2 && n2.Center == l.Center)
                smallSteps++;
        }
        last = rate.Spring;
    }
    Check("spring blocks at 25 Hz or less while the rim sweeps", publishes > 5 && publishes <= 50, $"{publishes} in 2 s");
    Check("and each a change of 2 counts or more (or a held small one)", smallSteps <= publishes / 4, $"{smallSteps} small of {publishes}");

    // 6. The spring and friction on the wheel: indexes 7 and 8.
    var sent = new List<byte[]>();
    bool Has(byte[] want) => sent.Any(p => p.AsSpan().SequenceEqual(want));
    var fx = new EffectForceOutput(p => sent.Add(p), new FfbConfig { Mode = FfbMode.Hybrid, ResendIntervalMs = 0, WheelDamper = 0, WheelFriction = 0.2 });
    fx.Update(0);
    fx.Update(0);
    var friction = ConditionBlock.Symmetric(0.2);
    Check("WheelFriction 0.2: friction created at 8, block, started",
        Has(WheelProtocol.CreateCondition(8, WheelProtocol.EffectTypeFriction, 0x00)) && Has(WheelProtocol.Condition(8, friction))
        && Has(WheelProtocol.Start(8)), "");
    sent.Clear();
    fx.SetHybridSpring(block);
    fx.Update(0);
    Check("hybrid spring created at 7 as a spring, block, started",
        Has(WheelProtocol.CreateCondition(7, WheelProtocol.EffectTypeSpring)) && Has(WheelProtocol.Condition(7, block))
        && Has(WheelProtocol.Start(7)), "");
    sent.Clear();
    var block2 = HybridForce.SpringBlock(WheelProtocol.ToSigned(0.5), 0.1, 1.0);
    Thread.Sleep(25);
    fx.SetHybridSpring(block2);
    fx.Update(0);
    Check("a new spring is one condition block, nothing else", sent.Count == 1 && Has(WheelProtocol.Condition(7, block2)), $"{sent.Count}");
    sent.Clear();
    fx.SetHybridSpring(null);
    fx.Update(0);
    Check("faded spring is stopped", sent.Count == 1 && Has(WheelProtocol.Stop(7)), $"{sent.Count}");
    Check("no hybrid packet is on the never-send list",
        WheelProtocol.WhyDangerous(WheelProtocol.Condition(7, block)) is null
        && WheelProtocol.WhyDangerous(WheelProtocol.CreateCondition(7, 0x08)) is null, "");
    Check("Mode defaults to Console (the release default)", new FfbConfig().Mode == FfbMode.Console, "");
    Check("RumbleMode defaults to Auto", new FfbConfig().RumbleMode == RumbleMode.Auto, "");
}

Console.WriteLine();
Console.WriteLine("Hybrid Track: a linear spring re-centred to give the game's force");
{
    var cfg = new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Track };
    Check("HybridStyle defaults to Fit (Track is experimental)", new FfbConfig().HybridStyle == HybridStyle.Fit, "");
    Near("defaults: base 0.1", cfg.HybridTrackBase, 0.1, 1e-12);
    Near("defaults: load gain 1.2", cfg.HybridTrackLoadGain, 1.2, 1e-12);
    Near("WheelDamper unset: 1.0 in Track", cfg.WheelDamperInUse, 1.0, 1e-12);
    Near("WheelDamper unset: 0.3 in Direct", new FfbConfig { Mode = FfbMode.Direct }.WheelDamperInUse, 0.3, 1e-12);
    Near("WheelDamper unset: 1.0 in Console", new FfbConfig().WheelDamperInUse, 1.0, 1e-12);
    Near("WheelDamper unset: 1.0 in Fit too", new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit }.WheelDamperInUse, 1.0, 1e-12);
    Near("WheelDamper set: as set", new FfbConfig { Mode = FfbMode.Hybrid, WheelDamper = 0.5 }.WheelDamperInUse, 0.5, 1e-12);

    // Stiffness: linear in load, capped.
    Near("ks at no load = base", HybridForce.TrackStiffness(0, cfg), 0.1, 1e-12);
    Near("ks at load 0.25 = 0.1 + 1.2 x 0.25", HybridForce.TrackStiffness(0.25, cfg), 0.4, 1e-12);
    Near("ks at load 0.5 = 0.7", HybridForce.TrackStiffness(0.5, cfg), 0.7, 1e-12);
    Near("ks linear: equal steps for equal load",
        HybridForce.TrackStiffness(0.5, cfg) - HybridForce.TrackStiffness(0.4, cfg),
        HybridForce.TrackStiffness(0.3, cfg) - HybridForce.TrackStiffness(0.2, cfg), 1e-12);
    Near("ks capped at 1.0 (7F)", HybridForce.TrackStiffness(1.0, cfg), 1.0, 1e-12);

    // Centre: the spring's force at the rim is the game's torque.
    foreach (var (th, tau, ks) in new[] { (0.2, -0.5, 0.7), (-0.3, 0.4, 0.58), (0.0, 0.1, 0.22), (-0.1, 0.9, 1.0) })
    {
        double c = HybridForce.TrackCentre(th, tau, ks, cfg.HybridFadeBelow);
        Near($"theta {th:+0.0;-0.0}, tau {tau:+0.0;-0.0}: spring at theta = tau", -ks * (th - c), tau, 1e-9);
    }
    Near("centre clamps at +1", HybridForce.TrackCentre(0.8, 0.9, 0.2, 0.03), 1.0, 1e-12);
    Near("centre clamps at -1", HybridForce.TrackCentre(-0.5, -1.0, 0.1, 0.03), -1.0, 1e-12);
    Near("small tau (0.01): c = theta, no pull", HybridForce.TrackCentre(0.3, 0.01, 0.1, 0.03), 0.3, 1e-12);
    Near("tau 0: c = theta", HybridForce.TrackCentre(-0.4, 0, 0.1, 0.03), -0.4, 1e-12);
    double cLo = HybridForce.TrackCentre(0, 0.0151, 0.1, 0.03), cHi = HybridForce.TrackCentre(0, 0.0299, 0.1, 0.03);
    Check("the small-force ramp is continuous", cLo < 0.01 && cHi > 0.28 && cHi < 0.3, $"{cLo:0.000} .. {cHi:0.000}");

    // Through the whole path, with the bytes quantised: spring at theta ~ tau.
    var hy = new HybridForce(cfg);
    bool constantSeen = false;
    double worst = 0;
    int publishes = 0;
    ConditionBlock? last = null;
    for (int i = 0; i < 200; i++)
    {
        double t = i * 0.01;
        double th = 0.3 * Math.Sin(2 * Math.PI * 0.5 * t);
        double tau = -0.6 * th + 0.2;
        double r = hy.Update(tau, th, true, 0.01, t * 1000);
        if (r != 0) constantSeen = true;
        if (hy.Spring != last) { publishes++; last = hy.Spring; }
        if (i > 20 && i % 2 == 0)
            worst = Math.Max(worst, Math.Abs(HybridForce.SpringForce(hy.Spring, th) - tau));
    }
    Check("spring output at the rim tracks the game torque (quantised bytes)", worst < 0.03, $"worst {worst:0.000}");
    Check("no constant force by default (HybridTrackResidualGain 0)", !constantSeen, "");
    Check("blocks at most 50 Hz", publishes <= 101, $"{publishes} in 2 s");
    Check("status: ks, c and tau", hy.Ks > 0.1 && Math.Abs(hy.Tau - (-0.6 * 0.3 * Math.Sin(2 * Math.PI * 0.5 * 1.99) + 0.2)) < 1e-9, $"ks {hy.Ks:0.00} c {hy.Centre:0.00} tau {hy.Tau:0.00}");
    hy.TrackPublishIntervalMs = 40;
    publishes = 0;
    for (int i = 200; i < 400; i++)
    {
        double t = i * 0.01;
        double th = 0.3 * Math.Sin(2 * Math.PI * 0.5 * t);
        hy.Update(-0.6 * th + 0.2, th, true, 0.01, t * 1000);
        if (hy.Spring != last) { publishes++; last = hy.Spring; }
    }
    Check("fallback 25 Hz: at most 25 blocks a second", publishes <= 51, $"{publishes} in 2 s");

    // Menus: no game effect, base weight, no pull.
    for (int i = 0; i < 100; i++)
        hy.Update(0.5, 0.2, false, 0.01, 4000 + i * 10);
    Check("no effect playing: spring at base, centred on the rim",
        hy.Spring is { } m && m.RightCoeff == WheelProtocol.ToSigned(0.1) && Math.Abs(m.Center - WheelProtocol.ToSigned(0.2)) <= 1, $"{hy.Spring}");

    var withDetail = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, HybridTrackResidualGain = 1.0, HybridStyle = HybridStyle.Track });
    withDetail.Update(-0.2, 0.0, true, 0.01, 0);
    double detail = withDetail.Update(-0.6, 0.0, true, 0.01, 5);   // inside the 20 ms gap: the spring still gives about -0.2
    Check("HybridTrackResidualGain: the constant carries what the spring has not caught up with",
        detail < -0.2, $"{detail:0.00}");

    // InvertForce: the spring gives the same sign as the Direct path would.
    double DirectAndTrack(bool track)
    {
        var c = Plain();
        c.InvertForce = true;
        c.Mode = track ? FfbMode.Hybrid : FfbMode.Direct;
        c.HybridStyle = HybridStyle.Track;
        var e = new FfbEngine(c) { HybridActive = track };
        e.ApplyEffectReport(new FfbEffReport
        {
            EffectBlockIndex = 2, EffectType = FfbEffectType.Constant, Duration = 0xFFFF, Gain = 255, Polar = 1, Direction = 0x2000,
        });
        e.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 2, Magnitude = 3000 });
        e.ApplyOperation(new FfbEffOp { EffectBlockIndex = 2, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
        double outp = 0;
        for (int i = 1; i <= 60; i++)
            outp = e.ComputeTorque(new WheelMotion { Position = 0.1 }, i * 10);
        return track ? HybridForce.SpringForce(e.HybridSpring, 0.1) : outp;
    }
    double direct = DirectAndTrack(false), viaSpring = DirectAndTrack(true);
    Check("InvertForce: Direct gives -0.3 for a +0.3 constant", Math.Abs(direct + 0.3) < 0.01, $"{direct:0.000}");
    Check("InvertForce: the Track spring gives the same -0.3 at the rim", Math.Abs(viaSpring - direct) < 0.02, $"{viaSpring:0.000}");
}

Console.WriteLine();
Console.WriteLine("Spring centre conversion and the runaway guard");
{
    var plainCfg = new FfbConfig();
    Check("centre +0.5 -> byte 64 (sign +1, scale 1)", HybridForce.CentreToByte(0.5, plainCfg) == 64, $"{HybridForce.CentreToByte(0.5, plainCfg)}");
    Check("centre -1 -> byte -127", HybridForce.CentreToByte(-1, plainCfg) == -127, "");
    var mirrored = new FfbConfig { SpringCentreSign = -1 };
    Check("SpringCentreSign -1: centre +0.5 -> byte -64", HybridForce.CentreToByte(0.5, mirrored) == -64, $"{HybridForce.CentreToByte(0.5, mirrored)}");
    var scaled = new FfbConfig { SpringCentreScale = 0.5 };
    Check("SpringCentreScale 0.5: centre +0.5 -> byte 32", HybridForce.CentreToByte(0.5, scaled) == 32, $"{HybridForce.CentreToByte(0.5, scaled)}");
    var big = new FfbConfig { SpringCentreScale = 2 };
    Check("scale 2: centre 0.8 clamps to byte 127", HybridForce.CentreToByte(0.8, big) == 127, "");
    foreach (var cfgX in new[] { plainCfg, mirrored, scaled, new FfbConfig { SpringCentreSign = -1, SpringCentreScale = 0.7 } })
        Near($"round trip, sign {cfgX.SpringCentreSign:+0;-0} scale {cfgX.SpringCentreScale}",
            HybridForce.ByteToCentre(HybridForce.CentreToByte(0.3, cfgX), cfgX), 0.3, 0.012);
    var blockM = HybridForce.SpringBlock(WheelProtocol.ToSigned(0.5), 0.4, 1.0, mirrored);
    Check("the spring block uses the conversion (centre byte mirrored)", blockM.Center == -51, $"{blockM}");
    Near("the force model reads it back: still pulls toward +0.4 in steering units",
        HybridForce.SpringForce(blockM, 0.0, mirrored), 0.5 * 0.4, 0.01);
    var trackM = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, SpringCentreSign = -1, HybridStyle = HybridStyle.Track });
    for (int i = 0; i < 50; i++) trackM.Update(-0.3, 0.2, true, 0.01, i * 10);
    Near("Track with a mirrored centre: the model still gives tau at the rim",
        HybridForce.SpringForce(trackM.Spring, 0.2, new FfbConfig { SpringCentreSign = -1 }), -0.3, 0.02);

    // Spring bench verdicts.
    Check("verdict: toward the centre = OK", BenchVerdicts.SpringVerdict(-0.6, 0.02, 0, null).Contains("OK"), BenchVerdicts.SpringVerdict(-0.6, 0.02, 0, null));
    Check("verdict: away from a centre of +0.5 = mirrored, try sign -1",
        BenchVerdicts.SpringVerdict(0.0, -0.9, 0.5, null) is var v1 && v1.Contains("OPPOSITE") && v1.Contains("SpringCentreSign\": -1"), v1);
    Check("verdict: settled at +0.25 for +0.5 = scale 2",
        BenchVerdicts.SpringVerdict(-0.5, 0.25, 0.5, null) is var v2 && v2.Contains("settled") && v2.Contains("SpringCentreScale\": 2.00"), v2);
    Check("verdict: barely moved = inconclusive", BenchVerdicts.SpringVerdict(0.3, 0.31, 0, null).Contains("inconclusive"), "");

    // Runaway guard: the hardware case. Rim pinned at -1, the game asking right.
    var guarded = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Track });
    double outp = 0;
    int trippedAt = -1;
    for (int i = 0; i < 100; i++)
    {
        outp = guarded.Update(+1.0, -1.0, true, 0.01, i * 10);
        if (trippedAt < 0 && guarded.SafetyTrip is not null) trippedAt = i * 10;
    }
    Check("rim held at left lock while the game asks right: trips", guarded.SafetyTrip is not null, guarded.SafetyTrip ?? "");
    Check("... after about 300 ms", trippedAt >= 290 && trippedAt <= 330, $"{trippedAt} ms");
    Check("... the spring is off", guarded.Spring is null, "");
    Near("... and the game's force goes through the constant (Direct)", outp, 1.0, 1e-9);
    guarded.Reset();
    guarded.Update(0.2, 0.0, true, 0.01, 2000);
    Check("... for the rest of the session (Reset does not clear it)", guarded.SafetyTrip is not null && guarded.Spring is null, "");

    // Ordinary driving never trips: weaving within +-0.6.
    var normal = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Track });
    for (int i = 0; i < 1000; i++)
    {
        double th = 0.6 * Math.Sin(2 * Math.PI * 0.4 * i * 0.01);
        normal.Update(-0.8 * th, th, true, 0.01, i * 10);
    }
    Check("ordinary driving (within +-0.6) never trips", normal.SafetyTrip is null, normal.SafetyTrip ?? "");
    // Fit: holding full lock against the centring force is driving, not a runaway.
    var fitHold = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, HybridStyle = HybridStyle.Fit });
    for (int i = 0; i < 300; i++)
    {
        double th = 0.15 * Math.Sin(2 * Math.PI * 0.7 * i * 0.01) + 0.05 * Math.Sin(2 * Math.PI * 1.9 * i * 0.01);
        fitHold.Update(-0.8 * th, th, true, 0.01, i * 10);
    }
    for (int i = 300; i < 500; i++) fitHold.Update(+0.8, -1.0, true, 0.01, i * 10);
    Check("Fit: rim held at the lock against the game for 2 s does not trip (it did on hardware)",
        fitHold.SafetyTrip is null && fitHold.Spring is not null, fitHold.SafetyTrip ?? $"{fitHold.Spring}");
    var off = new HybridForce(new FfbConfig { Mode = FfbMode.Hybrid, SpringRunawayMs = 0, HybridStyle = HybridStyle.Track });
    for (int i = 0; i < 100; i++) off.Update(+1.0, -1.0, true, 0.01, i * 10);
    Check("SpringRunawayMs 0: the guard is off", off.SafetyTrip is null, "");
}

Console.WriteLine();
Console.WriteLine("Latency probe");
{
    var st = new LatencyStats();
    foreach (var v in new[] { 5.0, 1.0, 3.0, 2.0, 4.0 }) st.Add(v);
    st.Add(-1);   // dropped
    var (n, med, p95) = st.TakeSummary();
    Check("stats: count, median 3, p95 4.8", n == 5 && Math.Abs(med - 3) < 1e-9 && Math.Abs(p95 - 4.8) < 1e-9, $"{n} {med} {p95}");
    Check("stats: emptied after a summary", st.TakeSummary().Count == 0, "");

    // The loop estimate: force = -k x the steering change 40 ms (4 ticks) earlier, plus noise.
    var lag = new LagEstimator(1000);
    var rng = new Random(3);
    var steer = new double[1100];
    for (int i = 1; i < steer.Length; i++) steer[i] = steer[i - 1] + (rng.NextDouble() - 0.5) * 0.02;
    double lastForce = 0;
    for (int i = 5; i < steer.Length; i++)
    {
        double force = -0.8 * steer[i - 4] + (rng.NextDouble() - 0.5) * 0.002;
        lag.Add(steer[i] - steer[i - 1], force - lastForce);
        lastForce = force;
    }
    var (best, r) = lag.Estimate(20);
    Check("loop estimate finds the 4-tick (40 ms) delay", best == 4, $"lag {best}, r {r:0.00}");
    Check("... anti-correlated (centring)", r < -0.5, $"{r:0.00}");
    Check("too few samples: no estimate", new LagEstimator(1000).Estimate(20).Lag == -1, "");

    var probe = new LatencyProbe();
    probe.OnAckablePacketSent(100);
    probe.OnAckablePacketSent(102);
    probe.OnAck(108);
    Check("ACK matched first in, first out: 8 ms, one still awaiting", probe.AwaitingAck == 1, $"{probe.AwaitingAck}");
    probe.OnAck(1000);   // the second is more than 500 ms old: lost, and this ACK has nothing to match
    string line = probe.SummaryLine(10);
    Check("summary line: out->ack 8.0, one lost", line.Contains("out->ack 8.0/8.0") && line.Contains("lost 1"), line);
    Check("summary line names the writer thread", line.Contains("writer thread"), "");
}

Console.WriteLine();
Console.WriteLine("Steering lead (Input.SteerLeadMs): prediction against the loop delay");
{
    Check("SteerLeadMs defaults to 50", new InputConfig().SteerLeadMs == 50, "");
    var off = new SteeringPredictor(0);
    Near("lead 0: position passes through", off.Update(0.3, 0, true), 0.3, 1e-12);

    // A steady ramp of 2 units/s, a report every 4 ms: the lead settles at v x T = 0.07.
    var p = new SteeringPredictor(35);
    double outp = 0;
    for (int i = 0; i <= 100; i++) outp = p.Update(-0.5 + 2.0 * i * 0.004, i * 4, true);
    Near("ramp 2/s: velocity tracked", p.Velocity, 2.0, 0.05);
    Near("ramp 2/s: lead = 2 x 0.035", p.Lead, 0.07, 0.003);
    Near("ramp 2/s: output = position + lead", outp, -0.5 + 2.0 * 0.4 + 0.07, 0.003);

    var flick = new SteeringPredictor(35);
    for (int i = 0; i <= 20; i++) flick.Update(-0.6 + 20.0 * i * 0.004, i * 4, true);   // 20 units/s
    Check("a flick: the lead is capped at 0.08", Math.Abs(flick.Lead - 0.08) < 1e-12, $"{flick.Lead:0.000}");
    var edge = new SteeringPredictor(35);
    double atEdge = 0;
    for (int i = 0; i <= 20; i++) atEdge = edge.Update(Math.Min(0.6 + 5.0 * i * 0.004, 0.98), i * 4, true);
    Check("near the lock the output is clamped to 1", atEdge <= 1.0, $"{atEdge:0.000}");

    var stop = new SteeringPredictor(35);
    for (int i = 0; i <= 50; i++) stop.Update(2.0 * i * 0.004, i * 4, true);
    double held = 0;
    for (int i = 51; i <= 100; i++) held = stop.Update(0.4, i * 4, false);   // no more reports: the rim stopped
    Near("no reports for 200 ms: the lead dies away", held, 0.4, 0.002);

    // The delayed spring loop. A rim with inertia and damping, the game's
    // torque -k x (the steering it read 40 ms ago), reports every 4 ms.
    (double Early, double Late) Simulate(double leadMs)
    {
        const double dt = 0.001, gainA = 120, damping = 8, k = 3, delayMs = 40;
        double theta = 0.1, omega = 0;
        var pred = new SteeringPredictor(leadMs);
        var seen = new List<(double T, double Theta)>();
        double early = 0, late = 0;
        for (int step = 0; step < 6000; step++)
        {
            double tMs = step;
            if (step % 4 == 0)
            {
                double reported = Math.Round(theta * 32767) / 32767;
                seen.Add((tMs, pred.Update(reported, tMs, true)));
            }
            double input = 0;
            for (int i = seen.Count - 1; i >= 0; i--)
                if (seen[i].T <= tMs - delayMs) { input = seen[i].Theta; break; }
            double tau = Math.Clamp(-k * input, -1, 1);
            omega += (gainA * tau - damping * omega) * dt;
            theta = Math.Clamp(theta + omega * dt, -1, 1);
            if (step >= 500 && step < 1500) early = Math.Max(early, Math.Abs(theta));
            if (step >= 5000) late = Math.Max(late, Math.Abs(theta));
        }
        return (early, late);
    }
    var noLead = Simulate(0);
    var withLead = Simulate(35);
    Check("without lead the delayed loop keeps oscillating (or grows)", noLead.Late >= 0.9 * noLead.Early,
        $"amplitude {noLead.Early:0.000} at 0.5-1.5 s, {noLead.Late:0.000} at 5-6 s");
    Check("with 35 ms lead it decays", withLead.Late < 0.3 * withLead.Early,
        $"amplitude {withLead.Early:0.000} at 0.5-1.5 s, {withLead.Late:0.000} at 5-6 s");
}

Console.WriteLine();
Console.WriteLine("Output scheduler: budget, latest value, priority, in flight");
{
    string H(byte[]? p) => p is null ? "-" : Convert.ToHexString(p);
    var con = (sbyte v) => WheelProtocol.ConstantParams(1, v);
    Check("classify: 08 = constant, ACK class 9", OutputScheduler.Describe(con(5)) is var d1 && d1.Kind == OutputScheduler.Kind.Constant && d1.AckClass == '9', $"{d1}");
    Check("classify: 04 at 7 = spring", OutputScheduler.Describe(WheelProtocol.Condition(7, ConditionBlock.Symmetric(0.5))).Kind == OutputScheduler.Kind.Spring, "");
    Check("classify: 04 at 2 = block", OutputScheduler.Describe(WheelProtocol.Condition(2, ConditionBlock.Symmetric(0.5))).Kind == OutputScheduler.Kind.Block, "");
    Check("classify: start = control, ACK class A, index 1", OutputScheduler.Describe(WheelProtocol.Start(1)) is var d2 && d2.Kind == OutputScheduler.Kind.Control && d2.AckClass == 'A' && d2.Index == 1, $"{d2}");
    Check("classify: rumble = rumble, no ACK", OutputScheduler.Describe(WheelProtocol.Rumble(10, 20)) is var d3 && d3.Kind == OutputScheduler.Kind.Rumble && d3.AckClass == '\0', $"{d3}");
    Check("classify: toggle bit ignored", OutputScheduler.Describe(WheelProtocol.ConstantParams(1, 5).Select((b, i) => i == 4 ? (byte)(b | 0x80) : b).ToArray()).Kind == OutputScheduler.Kind.Constant, "");

    // Budget: 50/s = one packet per 20 ms.
    var sch = new OutputScheduler(50, 0, 150);
    sch.Enqueue(con(1));
    Check("first packet goes at once", sch.Next(0) is not null, "");
    sch.Enqueue(con(2));
    Check("within 20 ms: wait", sch.Next(10) is null, "");
    Check("at 20 ms: the next", H(sch.Next(20)) == H(con(2)), "");

    // Latest value only: three constant updates queued -> one packet, the last.
    sch.Enqueue(con(3)); sch.Enqueue(con(4)); sch.Enqueue(con(5));
    Check("merged: one in the queue", sch.QueueDepth == 1 && sch.Merged == 2, $"depth {sch.QueueDepth}, merged {sch.Merged}");
    Check("merged: the latest value goes", H(sch.Next(40)) == H(con(5)), "");
    Check("then nothing", sch.Next(60) is null, "");

    // Priority: rumble, a block, a stop, a spring and a constant queued -> constant, spring, stop, block, rumble.
    var pri = new OutputScheduler(1000, 0, 150);
    pri.Enqueue(WheelProtocol.Rumble(9, 9));
    pri.Enqueue(WheelProtocol.Condition(2, ConditionBlock.Symmetric(1)));
    pri.Enqueue(WheelProtocol.Stop(4));
    pri.Enqueue(WheelProtocol.Condition(7, ConditionBlock.Symmetric(0.5)));
    pri.Enqueue(con(9));
    var order = new List<OutputScheduler.Kind>();
    for (int t = 0; t < 10; t += 2) if (pri.Next(t) is { } p) order.Add(OutputScheduler.Describe(p).Kind);
    Check("priority: constant, spring, control, block, rumble",
        string.Join(",", order) == "Constant,Spring,Control,Block,Rumble", string.Join(",", order));

    // Order where it matters: a block waits for its create; everything waits for device control.
    var ord = new OutputScheduler(1000, 0, 150);
    ord.Enqueue(WheelProtocol.DeviceControl(WheelProtocol.ControlReset));
    ord.Enqueue(WheelProtocol.CreateCondition(2, WheelProtocol.EffectTypeDamper));
    ord.Enqueue(WheelProtocol.Condition(2, ConditionBlock.Symmetric(1)));
    ord.Enqueue(con(7));
    var seq = new List<string>();
    for (int t = 0; t < 200; t += 1) if (ord.Next(t) is { } p) seq.Add($"{t}:{OutputScheduler.Describe(p).Kind}");
    Check("setup order kept: reset, create, then the updates", seq.Count == 4 && seq[0].EndsWith("Control") && seq[1].EndsWith("Control")
        && seq[2].EndsWith("Constant") && seq[3].EndsWith("Block"), string.Join(" ", seq));
    Check("50 ms gap after a reset", seq.Count > 1 && int.Parse(seq[1].Split(':')[0]) >= 50, string.Join(" ", seq));

    // In flight: at most 2 un-ACKed; an ACK frees one; no ACK within 150 ms counts as lost.
    var fl = new OutputScheduler(1000, 2, 150);
    fl.Enqueue(WheelProtocol.Start(1)); fl.Enqueue(WheelProtocol.Start(2)); fl.Enqueue(WheelProtocol.Start(3));
    fl.Enqueue(WheelProtocol.Rumble(1, 1));
    Check("in flight: two answered packets go", fl.Next(0) is not null && fl.Next(2) is not null && fl.InFlight == 2, $"{fl.InFlight}");
    var third = fl.Next(4);
    Check("the third waits, but unanswered rumble may pass", third is not null && OutputScheduler.Describe(third).Kind == OutputScheduler.Kind.Rumble, H(third));
    Check("nothing else while two are in flight", fl.Next(6) is null, "");
    Near("an AS ACK matches the oldest start: round trip 30 ms", fl.OnAck(0xA, 30), 30, 1e-9);
    Check("then the third start goes", fl.Next(32) is { } st && OutputScheduler.Describe(st).Index == 3, "");
    fl.Next(500);
    Check("no ACK within 150 ms: lost, and its place freed", fl.Lost == 2 && fl.InFlight == 0, $"lost {fl.Lost}, in flight {fl.InFlight}");
    string stats = fl.TakeStatsLine(1000);
    Check("stats line: per-type rate, in flight, ACK balance", stats.Contains("ctrl 3") && stats.Contains("rumble 1") && stats.Contains("A-acks 1/3"), stats);

    // EffectForceOutput: infinite conditions need no refresh; the constant still has one.
    var sent = new List<byte[]>();
    var fx = new EffectForceOutput(p => sent.Add(p), new FfbConfig { ResendIntervalMs = 0, WheelDamper = 0.5, WheelFriction = 0 }) { SenderSpaces = true };
    fx.Update(0); fx.Update(0);
    Check("InfiniteConditions (default): the damper is created with duration 00",
        sent.Any(p => p.AsSpan().SequenceEqual(WheelProtocol.CreateCondition(2, WheelProtocol.EffectTypeDamper, 0x00))), "");
    sent.Clear();
    Thread.Sleep(2100);
    fx.Update(0);
    Check("after 2 s: the constant is refreshed, the damper is not",
        sent.Any(p => p.AsSpan().SequenceEqual(WheelProtocol.Start(1))) && !sent.Any(p => p.AsSpan().SequenceEqual(WheelProtocol.Start(2))),
        string.Join(" ", sent.Select(H)));
    var springSent = new List<byte[]>();
    var fx2 = new EffectForceOutput(p => springSent.Add(p), new FfbConfig { WheelDamper = 0, WheelFriction = 0 }) { SenderSpaces = true };
    fx2.Update(0);
    fx2.SetHybridSpring(ConditionBlock.Symmetric(0.5));
    fx2.Update(0);
    Check("the hybrid spring stays finite (duration FF)",
        springSent.Any(p => p.AsSpan().SequenceEqual(WheelProtocol.CreateCondition(7, WheelProtocol.EffectTypeSpring, 0xFF))), "");
}

Console.WriteLine();
Console.WriteLine("Steering curve (Input.SteerCurve, vJoy only)");
{
    double[] curves = { 0.7, 1.0, 1.5, 2.0, 3.0 };
    double[] mixes = { 0.0, 0.5, 1.0 };
    bool mono = true, sym = true, ends = true, ident = true;
    foreach (var c in curves) foreach (var m in mixes)
    {
        double prev = double.NegativeInfinity;
        for (int i = -200; i <= 200; i++)
        {
            double x = i / 200.0, y = SteeringCurve.Apply(x, c, m);
            if (y < prev) mono = false;
            prev = y;
            if (Math.Abs(SteeringCurve.Apply(-x, c, m) + y) > 1e-12) sym = false;
            if (c == 1.0 && Math.Abs(y - x) > 1e-12) ident = false;
        }
        if (SteeringCurve.Apply(1, c, m) != 1 || SteeringCurve.Apply(-1, c, m) != -1 || SteeringCurve.Apply(0, c, m) != 0) ends = false;
    }
    Check("monotonic for every curve and mix", mono, "");
    Check("symmetric: f(-x) = -f(x)", sym, "");
    Check("endpoints kept: 0, +1, -1", ends, "");
    Check("curve 1 = identity", ident, "");
    Near("curve 2, mix 1: 0.5 -> 0.25", SteeringCurve.Apply(0.5, 2, 1), 0.25, 1e-12);
    Near("curve 2, mix 0.5: 0.5 -> 0.375", SteeringCurve.Apply(0.5, 2, 0.5), 0.375, 1e-12);
    Near("centre gain: curve 2, mix 0.5 = 0.5", SteeringCurve.CentreGain(2, 0.5), 0.5, 1e-12);
    Check("defaults: curve 2, mix 0.5 (release)", new InputConfig().SteerCurve == 2.0 && new InputConfig().SteerCurveMix == 0.5, "");
}

Console.WriteLine();
Console.WriteLine("Pad rumble log and summary (Xenia capture)");
{
    var snap = new PadRumbleLog.InputSnapshot(-0.25, 200, 0, -8192, 0x1000);
    string line = PadRumbleLog.Format(12.3456, 128, 0, 1, 0, snap);
    Check("log line matches the column list", line == "12.346,128,0,1,0,-0.2500,200,0,-8192,1000" && PadRumbleLog.Columns.Split(',').Length == line.Split(',').Length, line);
    Check("log line without input keeps the columns", PadRumbleLog.Format(1, 2, 3, 4, -1, null).Split(',').Length == PadRumbleLog.Columns.Split(',').Length, "");

    // A synthetic capture: 100 Hz, a centring force split onto the two motors.
    var lines = new List<string> { PadRumbleLog.Header, PadRumbleLog.Columns };
    for (int i = 0; i < 200; i++)
    {
        double st = 0.5 * Math.Sin(i * 0.05);
        int f = (int)Math.Round(-st * 2 * 255 / 2) / 2 * 2;   // even values only
        int large = Math.Max(f, 0), small = Math.Max(-f, 0);
        lines.Add(PadRumbleLog.Format(i * 10.0, (byte)Math.Min(large, 255), (byte)Math.Min(small, 255), 1, 0, snap with { Steer = st }));
    }
    string sum = RumbleLogSummary.Summarise(lines);
    Check("summary: count and rate", sum.Contains("Notifications: 200 over 2.0 s, 100.0 per second"), sum);
    Check("summary: the motors are never both on", sum.Contains("never"),"");
    Check("summary: (large - small) anti-correlated with steering", sum.Contains("Correlation of (large - small) with steering: -1.00"),"");
    Check("summary: quantisation step 2 found", sum.Contains("all multiples of 2"),"");
    Check("summary: an empty file says so", RumbleLogSummary.Summarise(new[] { PadRumbleLog.Columns }).StartsWith("No notifications"), "");

    // Pad.Mode Full: raw steering, pedals on the triggers, buttons 1:1.
    var wr = new WheelReport { Steering = -32768, Accelerator = 255, Brake = 17, Buttons = 0x9001 };
    var pr = PadMapper.Map(wr, PadMode.Full, true, false);
    Check("Full: steering 1:1 to the left stick X, full range", pr.LeftThumbX == -32768
        && PadMapper.Map(wr with { Steering = 32767 }, PadMode.Full, true, false).LeftThumbX == 32767
        && PadMapper.Map(wr with { Steering = 100 }, PadMode.Full, true, false).LeftThumbX == 100, $"{pr.LeftThumbX}");
    Check("Full: accelerator -> right trigger, brake -> left trigger", pr.RightTrigger == 255 && pr.LeftTrigger == 17, $"{pr}");
    Check("Full: buttons 1:1", pr.Buttons == 0x9001, $"{pr.Buttons:X4}");
}

Console.WriteLine();
Console.WriteLine("Console mode: the game's |force| sets the spring strength");
{
    var d = new FfbConfig();
    Check("release defaults: Console, base 0.05, gain 2.5, 300 ms, Effect x3, direct 0.3, auto-gain, autocentre off",
        d.Mode == FfbMode.Console && d.ConsoleBase == 0.05 && d.ConsoleGain == 2.5 && d.ConsoleSmoothMs == 300
        && d.ConsoleSpringSource == ConsoleSpringSource.Effect && d.ConsoleSpringCount == 3 && d.ConsoleDirectGain == 0.3
        && d.ConsoleAutoGain && !d.KeepWheelAutocentreInUse && d.WheelDamperCount == 2 && d.WheelDamperInUse == 1.0 && d.WheelFriction == 0.15 && !d.ConsoleRumbleFromLoad
        && d.RumbleGain == 2.5 && d.RumbleTextureThreshold == 0.015 && d.RumbleFloorPercent == 40
        && d.MaxPacketsPerSecond == 125 && d.MaxInFlight == 0 && d.UpdateHz == 200 && d.ShiftKick && d.Impact, "");
    Check("autocentre not kept in Direct unless set", !new FfbConfig { Mode = FfbMode.Direct }.KeepWheelAutocentreInUse
        && new FfbConfig { Mode = FfbMode.Direct, KeepWheelAutocentre = true }.KeepWheelAutocentreInUse, "");
    // The manual law, with the earlier defaults, for the tests below.
    var cc = new FfbConfig { Mode = FfbMode.Console, ConsoleBase = 0.15, ConsoleGain = 1.5, ConsoleSmoothMs = 120,
        ConsoleDirectGain = 0, ConsoleAutoGain = false, ConsoleSpringCount = 1, ConsoleSpringCentreLead = 0 };
    Near("stiffness: no force = base", ConsoleForce.Stiffness(0, cc), 0.15, 1e-12);
    Near("stiffness: 0.3 -> 0.15 + 0.45", ConsoleForce.Stiffness(0.3, cc), 0.60, 1e-12);
    Near("stiffness: clamped at 1", ConsoleForce.Stiffness(0.9, cc), 1.0, 1e-12);
    bool mono = true;
    for (int i = 1; i <= 100; i++) if (ConsoleForce.Stiffness(i / 100.0, cc) < ConsoleForce.Stiffness((i - 1) / 100.0, cc)) mono = false;
    Check("stiffness monotonic in |force|", mono, "");

    // Sign independence: the same |tau| with either sign gives the same ks and spring.
    var pos = new ConsoleForce(cc);
    var neg = new ConsoleForce(cc);
    bool same = true;
    double tt = 0;
    for (int i = 0; i < 300; i++, tt += 0.01)
    {
        double tau = 0.4 * Math.Abs(Math.Sin(tt * 3));
        double rp = pos.Update(tau, 0.1, true, 0.01, tt * 1000);
        double rn = neg.Update(-tau, -0.1, true, 0.01, tt * 1000);
        if (Math.Abs(pos.Ks - neg.Ks) > 1e-12 || pos.Spring != neg.Spring) same = false;
    }
    Check("ks and the spring do not depend on the force's sign", same, $"{pos.Ks:0.000} vs {neg.Ks:0.000}");
    Check("centre stays 0", pos.Spring is { } ps && ps.Center == 0, $"{pos.Spring}");
    Check("no constant force with direct gain and centre lead 0", pos.Output == 0 && neg.Output == 0, "");

    // Effect source: at most 25 a second, only on a change of 2 counts or more.
    var fx = new ConsoleForce(cc);
    int publishes = 0; ConditionBlock? lastSpring = null; double lastPub = double.NegativeInfinity, minGap = double.PositiveInfinity;
    for (int i = 0; i < 1000; i++)
    {
        double ms = i * 5.0;   // 200 Hz ticks
        fx.Update(0.5 * Math.Abs(Math.Sin(ms / 300.0)), 0, true, 0.005, ms);
        if (fx.Spring != lastSpring)
        {
            if (lastSpring is { } a && fx.Spring is { } b && Math.Abs(a.RightCoeff - b.RightCoeff) < 2) publishes = -9999;
            publishes++; minGap = Math.Min(minGap, ms - lastPub); lastPub = ms; lastSpring = fx.Spring;
        }
    }
    Check("effect: published at most every 40 ms (25/s)", minGap >= 40 - 1e-9, $"min gap {minGap:0} ms");
    Check("effect: every publish a change of 2 counts or more", publishes > 0, $"{publishes}");
    Check("effect: coefficient = ks x 127", fx.Spring is { } fs && Math.Abs(fs.RightCoeff - fx.Ks * 127) <= 2.5, $"{fx.Spring} ks {fx.Ks:0.00}");

    // Autocentre source: 0x40 | round(ks x 63), at most 10 a second, only on change.
    Check("autocentre byte: 0 -> 40, 1 -> 7F, 0.5 -> 60", ConsoleForce.AutocentreByte(0) == 0x40 && ConsoleForce.AutocentreByte(1) == 0x7F
        && ConsoleForce.AutocentreByte(0.5) == 0x60 && ConsoleForce.AutocentreByte(2) == 0x7F && ConsoleForce.AutocentreByte(-1) == 0x40, "");
    var ac = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleSpringSource = ConsoleSpringSource.Autocentre });
    int acChanges = 0; byte? lastAc = null; double lastAcMs = double.NegativeInfinity, minAcGap = double.PositiveInfinity;
    for (int i = 0; i < 1000; i++)
    {
        double ms = i * 5.0;
        ac.Update(0.5 * Math.Abs(Math.Sin(ms / 200.0)), 0, true, 0.005, ms);
        if (ac.AutocentreGain != lastAc) { acChanges++; minAcGap = Math.Min(minAcGap, ms - lastAcMs); lastAcMs = ms; lastAc = ac.AutocentreGain; }
    }
    Check("autocentre: at most one change per 30 ms", minAcGap >= 30 - 1e-9, $"min gap {minAcGap:0} ms");
    Check("autocentre: no spring effect", ac.Spring is null, "");
    Check("autocentre source keeps the wheel's autocentre on", new Func<bool>(() =>
    {
        var a = new AppConfig(); a.Ffb.Mode = FfbMode.Console; a.Ffb.ConsoleSpringSource = ConsoleSpringSource.Autocentre; a.Validate();
        return a.Ffb.KeepWheelAutocentreInUse;
    })(), "");

    // Menus: back to the base over 300 ms.
    var idle = new ConsoleForce(cc);
    for (int i = 0; i < 100; i++) idle.Update(0.5, 0, true, 0.01, i * 10);
    double before = idle.Ks;
    for (int i = 0; i < 15; i++) idle.Update(0, 0, false, 0.01, 1000 + i * 10);
    Check("no effect: ks heads for the base, not instantly", idle.Ks < before && idle.Ks > 0.15, $"{before:0.00} -> {idle.Ks:0.00}");
    for (int i = 15; i < 40; i++) idle.Update(0, 0, false, 0.01, 1000 + i * 10);
    Near("no effect for 400 ms: ks = base", idle.Ks, 0.15, 1e-9);

    // Direct detail: high-passed, so a steady force adds nothing.
    var det = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleDirectGain = 0.5, ConsoleDirectDeadband = 0 });
    for (int i = 0; i < 300; i++) det.Update(0.6, 0, true, 0.01, i * 10);
    Near("direct gain: a steady force fades out of the constant", det.Output, 0, 0.01);
    det.Update(0.9, 0, true, 0.01, 3000);
    Check("direct gain: a step passes through", det.Output > 0.1, $"{det.Output:0.00}");

    Check("status text", ConsoleForce.StatusText(0.62, ConsoleSpringSource.Effect) == "cons ks 0.62 src effect | ", ConsoleForce.StatusText(0.62, ConsoleSpringSource.Effect));
    Near("load rumble: 0.1 x rate, capped at 0.3", FfbEngine.ConsoleLoadRumble(10), 0.3, 1e-12);
}

Console.WriteLine();
Console.WriteLine("Effect stacking: WheelDamperCount, ConsoleSpringCount");
{
    var sent = new List<byte[]>();
    bool Has(byte[] want) => sent.Any(p => p.AsSpan().SequenceEqual(want));
    var cfg = new FfbConfig { WheelDamper = 0.5, WheelDamperCount = 3, WheelFriction = 0, Mode = FfbMode.Console, ConsoleSpringCount = 2 };
    var fx = new EffectForceOutput(p => sent.Add(p), cfg) { SenderSpaces = true };
    fx.Update(0); fx.Update(0);
    var dblock = ConditionBlock.Symmetric(0.5);
    Check("three identical dampers at 2, 9, 10", new byte[] { 2, 9, 10 }.All(i =>
        Has(WheelProtocol.CreateCondition(i, WheelProtocol.EffectTypeDamper, 0x00)) && Has(WheelProtocol.Condition(i, dblock)) && Has(WheelProtocol.Start(i))), "");
    sent.Clear();
    var spring = HybridForce.SpringBlock(64, 0, 1.0);
    fx.SetHybridSpring(spring);
    fx.Update(0);
    Check("spring copies at 7 and 11 created and given the same block in the same tick",
        Has(WheelProtocol.Condition(7, spring)) && Has(WheelProtocol.Condition(11, spring)) && !sent.Any(p => p[5] == 12 && p[4] == 0x04), "");
    Check("a spring copy gets spring priority in the scheduler",
        OutputScheduler.Describe(WheelProtocol.Condition(11, spring)).Kind == OutputScheduler.Kind.Spring
        && OutputScheduler.Describe(WheelProtocol.Condition(9, dblock)).Kind == OutputScheduler.Kind.Block, "");
    Check("slots described for the header", EffectForceOutput.DescribeSlots(cfg) == "1 constant, 2 9 10 damper x3, 3-6 game conditions, 7 11 spring x2 (10 of at most 16)",
        EffectForceOutput.DescribeSlots(cfg));
    var hybrid = new FfbConfig { Mode = FfbMode.Hybrid, ConsoleSpringCount = 3 };
    Check("spring copies only in Console mode", EffectForceOutput.SpringCount(hybrid) == 1, "");
    var app = new AppConfig(); app.Ffb.WheelDamperCount = 9; app.Ffb.ConsoleSpringCount = 0; app.Validate();
    Check("counts clamped to 1..3", app.Ffb.WheelDamperCount == 3 && app.Ffb.ConsoleSpringCount == 1, "");
    var most = new FfbConfig { Mode = FfbMode.Console, WheelDamperCount = 3, ConsoleSpringCount = 3, WheelFriction = 0.5 };
    Check("the largest config stays within the slot limit", EffectForceOutput.SlotsUsed(most) <= EffectForceOutput.MaxEffectSlots, $"{EffectForceOutput.SlotsUsed(most)}");

    // Rate halving: two copies -> one spring publish per 80 ms at most.
    var cf = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleSpringCount = 2 });
    ConditionBlock? last = null; double lastMs = double.NegativeInfinity, minGap = double.PositiveInfinity;
    for (int i = 0; i < 1000; i++)
    {
        double ms = i * 5.0;
        cf.Update(0.5 * Math.Abs(Math.Sin(ms / 300.0)), 0, true, 0.005, ms);
        if (cf.Spring != last) { minGap = Math.Min(minGap, ms - lastMs); lastMs = ms; last = cf.Spring; }
    }
    Check("two spring copies: each publish at least 80 ms apart", minGap >= 80 - 1e-9, $"{minGap:0} ms");

    // Bridge damper outside the rise limit: the damping is the same with and without it.
    double Damp(double rise)
    {
        var eng = new FfbEngine(new FfbConfig { BridgeDamping = 0.2, MaxSlewPerSecond = 0, ForceRiseLimitPerSecond = rise, Mode = FfbMode.Console }) { ConsoleActive = true };
        double r = 0;
        for (double t = 0; t <= 60; t += 10) r = eng.ComputeTorque(new WheelMotion { Position = 0.1, Velocity = 2.0 }, t);
        return r;
    }
    double d = Damp(3);
    Check("Console: BridgeDamping is active and not slowed by the 3/s rise limit", d < -0.05 && Math.Abs(d - Damp(0)) < 1e-12, $"{d:0.000} vs {Damp(0):0.000}");
}

Console.WriteLine();
Console.WriteLine("Shift kick and impact bursts");
{
    const ushort LB = 0x0100, RB = 0x0200, A = 0x1000;
    var kc = new FfbConfig();
    Check("defaults: upshift 0.6 for 60 ms + small 255 for 100 ms; clunk 0.5/40, gap 40, 0.3/40 + big 255 for 140 ms; impact 0.25 -> 255 for 80 ms",
        kc.ShiftKick && kc.UpshiftKickForce == 0.6 && kc.UpshiftKickMs == 60 && kc.UpshiftKickRumble == 255 && kc.UpshiftKickRumbleMs == 100
        && kc.DownshiftClunkForce == 0.5 && kc.DownshiftClunkMs == 40 && kc.DownshiftClunkGapMs == 40 && kc.DownshiftClunkSecondForce == 0.3
        && kc.DownshiftClunkRumble == 255 && kc.DownshiftClunkRumbleMs == 140
        && kc.Impact && kc.ImpactThreshold == 0.25 && kc.ImpactRumble == 255 && kc.ImpactMs == 80, "");
    var k = new KickEffects(kc, LB | RB);
    k.OnButtons(0, 0, 0);
    Check("a non-gear button: no kick", k.OnButtons(A, 10, 0) is null && k.Rumble(11) == (0, 0) && k.Force(11) == 0, "");
    Check("RB press: an upshift", k.OnButtons(A | RB, 20, 0.3) == true, "");
    Check("upshift: small motor 255 for 100 ms, big off", k.Rumble(20) == (255, 0) && k.Rumble(119) == (255, 0) && k.Rumble(120) == (0, 0), $"{k.Rumble(20)}");
    Check("upshift: a 0.6 pulse for 60 ms against the rim's side (rim right -> left)", k.Force(25) == -0.6 && k.Force(79) == -0.6 && k.Force(80) == 0, $"{k.Force(25)}");
    Check("held paddle: one kick only", k.OnButtons(A | RB, 30, 0.3) is null && k.Shifts == 1, $"{k.Shifts}");
    k.OnButtons(A, 200, 0);
    Check("LB press: a downshift", k.OnButtons(A | LB, 300, -0.3) == false, "");
    Check("clunk: big motor 255 for 140 ms, small off", k.Rumble(300) == (0, 255) && k.Rumble(439) == (0, 255) && k.Rumble(440) == (0, 0), $"{k.Rumble(300)}");
    Check("clunk: double tap 0.5 (40 ms), gap (40 ms), 0.3 (40 ms), rim left -> push right",
        k.Force(300) == 0.5 && k.Force(339) == 0.5 && k.Force(340) == 0 && k.Force(379) == 0 && k.Force(380) == 0.3 && k.Force(419) == 0.3 && k.Force(420) == 0,
        $"{k.Force(300)} {k.Force(350)} {k.Force(390)} {k.Force(425)}");
    Check("kick active for its whole length", k.KickActive(300) && k.KickActive(439) && !k.KickActive(441), "");
    var straight = new KickEffects(kc, LB | RB);
    straight.Shift(true, 0, 0.005);
    double s1 = straight.Force(1);
    straight.Shift(true, 500, -0.004);
    Check("on a straight (|rim| < 0.01) the pulse alternates", s1 != 0 && straight.Force(501) == -s1, $"{s1} then {straight.Force(501)}");
    var off = new KickEffects(new FfbConfig { ShiftKick = false }, LB | RB);
    off.OnButtons(RB, 0, 0);
    off.Shift(true, 0, 0);
    Check("ShiftKick false: nothing", off.Rumble(1) == (0, 0) && off.Force(1) == 0, "");
    var rumbleOnly = new KickEffects(new FfbConfig { UpshiftKickForce = 0 }, LB | RB);
    rumbleOnly.OnButtons(RB, 0, 0);
    Check("UpshiftKickForce 0: rumble only", rumbleOnly.Rumble(1).Small == 255 && rumbleOnly.Force(1) == 0, "");
    Check("default gear buttons are LB and RB", KickEffects.GearMask(new FfbConfig()) == (LB | RB) && KickEffects.GearMask(new FfbConfig { ShiftKickButtons = new() { "A" } }) == A, "");
    var custom = new KickEffects(kc, A);
    Check("another gear button counts as up", custom.OnButtons(A, 0, 0) == true, "");

    // Old names are aliases for the upshift values.
    var alias = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{ \"Ffb\": { \"ShiftKickRumble\": 200, \"ShiftKickMs\": 100, \"ShiftKickForce\": 0.45 } }", AppConfig.Options)!;
    Check("ShiftKickRumble/Ms/Force set the upshift rumble, rumble length and force",
        alias.Ffb.UpshiftKickRumble == 200 && alias.Ffb.UpshiftKickRumbleMs == 100 && alias.Ffb.UpshiftKickForce == 0.45, "");
    Check("the old names are not written back", !System.Text.Json.JsonSerializer.Serialize(new AppConfig(), AppConfig.Options).Contains("ShiftKickForce"), "");

    // Impact: a step of 0.4 within 30 ms fires; a slow ramp of the same size does not.
    var imp = new KickEffects(kc, 0);
    for (int i = 0; i <= 20; i++) imp.OnGameForce(0.1, i * 5);
    imp.OnGameForce(0.5, 105);
    Check("a 0.4 step: impact burst 255", imp.Impacts == 1 && imp.Rumble(106) == (255, 255) && imp.Rumble(184) == (255, 255) && imp.Rumble(186) == (0, 0), $"{imp.Impacts}");
    var ramp = new KickEffects(kc, 0);
    for (int i = 0; i <= 200; i++) ramp.OnGameForce(0.1 + 0.4 * i / 200.0, i * 5);
    Check("the same change over a second: no impact", ramp.Impacts == 0, $"{ramp.Impacts}");
    var chatter = new KickEffects(kc, 0);
    for (int i = 0; i <= 40; i++) chatter.OnGameForce(i % 2 == 0 ? 0 : 0.6, i * 5);
    Check("repeated steps: at most one burst per 150 ms", chatter.Impacts <= 2, $"{chatter.Impacts}");

    // Scheduler: a kick's rumble goes before a queued constant, inside the budget.
    var sch = new OutputScheduler(100, 2, 150);
    sch.Enqueue(WheelProtocol.ConstantParams(1, 20));
    sch.Enqueue(WheelProtocol.Rumble(200, 200), urgent: true);
    var first = sch.Next(0);
    Check("urgent rumble goes first", first is not null && OutputScheduler.Describe(first).Kind == OutputScheduler.Kind.Rumble, "");
    Check("... and still waits for the budget slot", sch.Next(5) is null && sch.Next(10) is { } c && OutputScheduler.Describe(c).Kind == OutputScheduler.Kind.Constant, "");
    sch.Enqueue(WheelProtocol.Rumble(200, 200), urgent: true);
    sch.Enqueue(WheelProtocol.Rumble(30, 30));
    Check("a newer level replacing a queued kick stays first", sch.Next(20) is { } r && r[5] == 30 && sch.Merged >= 1, "");
}

Console.WriteLine();
Console.WriteLine("Console auto-gain, DeviceGain source, quieter constant");
{
    var ls = new LoadScale();
    Near("prior p95 0.5 = gain 2", ls.Gain, 2.0, 1e-12);
    Near("ks = load / p95 with base 0", ls.Stiffness(0.25, 0), 0.5, 1e-12);
    Near("ks with base 0.2: 0.2 + 0.5 x 0.8", ls.Stiffness(0.25, 0.2), 0.6, 1e-12);
    Near("ks saturates at 1 above p95", ls.Stiffness(0.9, 0), 1.0, 1e-12);

    // A game whose corners load 0.3: p95 comes down to it, slowly.
    var game = new LoadScale();
    for (int i = 0; i < 100 * 600; i++) game.Update(0.3 * Math.Abs(Math.Sin(i * 0.01 * 0.5)), 0.01);   // 10 min of driving
    Check("10 min of 0..0.3 loads: p95 settles toward 0.3 (gain ~3)", game.P95 < 0.36 && game.P95 > 0.25, $"p95 {game.P95:0.000}");
    double before = game.P95;
    for (int i = 0; i < 100; i++) game.Update(0.9, 0.01);   // a 1 s peak
    Check("a new peak raises it fast (fast attack)", game.P95 > before + 0.25, $"{before:0.00} -> {game.P95:0.00}");
    double peak = game.P95;
    for (int i = 0; i < 100 * 60; i++) game.Update(0.1, 0.01);   // a quiet minute
    Check("and it falls slowly (5 min half-life)", game.P95 > peak * 0.8, $"{peak:0.00} -> {game.P95:0.00}");
    var clamp = new LoadScale();
    for (int i = 0; i < 100000; i++) clamp.Update(0.01, 0.01);
    Check("gain clamped at 4", clamp.Gain <= 4.0 + 1e-9, $"{clamp.Gain:0.00}");
    for (int i = 0; i < 1000; i++) clamp.Update(5, 0.01);
    Check("gain clamped at 0.8", clamp.Gain >= 0.8 - 1e-9, $"{clamp.Gain:0.00}");
    var re = new LoadScale();
    re.Relearn(1.0);
    Check("relearn starts from the stored value", re.P95 == 1.0 && re.Relearning, "");
    for (int i = 0; i < 100 * 40; i++) re.Update(0.3, 0.01);
    Check("relearning: falls fast at first (20 s half-life)", re.P95 < 0.6, $"{re.P95:0.00}");

    // Console with auto-gain: sign-independent, saturating at the learned p95.
    var auto = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleBase = 0, ConsoleSmoothMs = 0 });
    auto.Update(0.25, 0, true, 0.01, 0);
    Near("auto: |tau| 0.25 with p95 0.5 -> ks 0.5", auto.Ks, 0.5, 0.01);
    var autoNeg = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleBase = 0, ConsoleSmoothMs = 0 });
    autoNeg.Update(-0.25, 0, true, 0.01, 0);
    Near("auto: sign ignored", autoNeg.Ks, auto.Ks, 1e-12);
    Check("status text with p95 and gain", ConsoleForce.StatusText(0.62, ConsoleSpringSource.Effect, new LoadScale(0.42)) == "cons ks 0.62 src effect p95 0.42 gain 2.4 | ",
        ConsoleForce.StatusText(0.62, ConsoleSpringSource.Effect, new LoadScale(0.42)));

    // New effect set: a create with nothing loaded counts, one with effects loaded does not.
    var eng = new FfbEngine(new FfbConfig());
    eng.NoteNewEffect();
    Check("first create: a new effect set", eng.EffectSetGeneration == 1, $"{eng.EffectSetGeneration}");

    // Learned store: per game, survives a reload, broken file starts empty.
    string dir = Path.Combine(Path.GetTempPath(), "wb-learned-" + Guid.NewGuid().ToString("N"));
    string file = Path.Combine(dir, "learned.json");
    var store = LearnedStore.Load(file);
    Check("empty store: nothing for a game", store.Get("AC2-Win64-Shipping") is null, "");
    store.Set("AC2-Win64-Shipping", 0.42);
    Check("saves", store.TrySave() is null && File.Exists(file), "");
    var again = LearnedStore.Load(file);
    Near("reloaded value, case-insensitive name", again.Get("ac2-win64-shipping") ?? -1, 0.42, 1e-9);
    File.WriteAllText(file, "{ not json");
    Check("a broken file loads empty", LearnedStore.Load(file).Get("AC2-Win64-Shipping") is null, "");
    try { Directory.Delete(dir, true); } catch { }

    // DeviceGain: springs at full, strength through the device gain, floor 0.35, hysteresis, 10/s.
    var dg = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleSpringSource = ConsoleSpringSource.DeviceGain, ConsoleAutoGain = false,
        ConsoleBase = 0, ConsoleGain = 2.5, ConsoleSmoothMs = 0 });
    dg.Update(0, 0, true, 0.01, 0);
    Check("device gain: the spring is at full coefficient", dg.Spring is { } fs && fs.RightCoeff == 127 && fs.Center == 0, $"{dg.Spring}");
    Check("device gain: floor 0.35 with no load (0x40 | 22)", dg.AutocentreGain == ConsoleForce.AutocentreByte(0.35), $"{dg.AutocentreGain:X2}");
    int changes = 0; byte? lastG = dg.AutocentreGain; double lastMs = 0, minGap = double.PositiveInfinity;
    var springBefore = dg.Spring;
    for (int i = 1; i < 2000; i++)
    {
        double ms = i * 5.0;
        dg.Update(0.4 * Math.Abs(Math.Sin(ms / 400.0)) + 0.002 * Math.Sin(ms), 0, true, 0.005, ms);
        if (dg.AutocentreGain != lastG) { changes++; minGap = Math.Min(minGap, ms - lastMs); lastMs = ms; lastG = dg.AutocentreGain; }
    }
    Check("device gain: at most one change per 30 ms", minGap >= 30 - 1e-9, $"min gap {minGap:0} ms, {changes} changes");
    Check("device gain: the spring block never changes (created once)", dg.Spring == springBefore, "");
    Check("device gain: spring copies x3 like Effect", EffectForceOutput.SpringCount(new FfbConfig { ConsoleSpringSource = ConsoleSpringSource.DeviceGain }) == 3, "");
    var hy = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleSpringSource = ConsoleSpringSource.DeviceGain, ConsoleAutoGain = false,
        ConsoleBase = 0, ConsoleGain = 1, ConsoleSmoothMs = 0, ConsoleGainFloor = 0 });
    hy.Update(0.5, 0, true, 0.01, 0);
    byte g0 = hy.AutocentreGain!.Value;
    for (int i = 1; i <= 50; i++) hy.Update(0.5 + 0.9 / 63, 0, true, 0.01, i * 10);   // under one step away
    Check("device gain hold: a target under 1 step away is not followed", hy.AutocentreGain == g0, $"{hy.AutocentreGain:X2} vs {g0:X2}");
    // Constant detail: only on a 2-count change, at most 60/s.
    var dc = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleDirectGain = 1.0 });
    int outChanges = 0; double lastOut = 0, minOutGap = double.PositiveInfinity, lastOutMs = double.NegativeInfinity;
    for (int i = 0; i < 2000; i++)
    {
        double ms = i * 2.0;
        double o = dc.Update(0.5 * Math.Sin(ms / 20.0), 0, true, 0.002, ms);
        if (o != lastOut)
        {
            if (Math.Abs(o - lastOut) * 127 < 2 - 1e-9 && o != 0) outChanges = -9999;
            outChanges++; minOutGap = Math.Min(minOutGap, ms - lastOutMs); lastOutMs = ms; lastOut = o;
        }
    }
    Check("direct detail: changes of 2 counts or more", outChanges > 0, $"{outChanges}");
    Check("direct detail: at most 60 a second", minOutGap >= 1000.0 / 60 - 1e-9, $"{minOutGap:0.0} ms");
}

Console.WriteLine();
Console.WriteLine("Console nudges: direct deadband, gain slew, centre lead; centrecheck, trim, 4th spring");
{
    // 1. Soft-knee deadband.
    Near("deadband: below d - k/2 is zero", ConsoleForce.SoftDeadband(0.05, 0.08), 0, 1e-12);
    Near("deadband: above d + k/2 is |x| - d", ConsoleForce.SoftDeadband(0.3, 0.08), 0.22, 1e-12);
    Near("deadband: odd", ConsoleForce.SoftDeadband(-0.3, 0.08), -0.22, 1e-12);
    Near("deadband: knee joins without a step (lower)", ConsoleForce.SoftDeadband(0.06 + 1e-9, 0.08), 0, 1e-6);
    Near("deadband: knee joins without a step (upper)", ConsoleForce.SoftDeadband(0.10, 0.08), 0.02, 1e-9);
    Check("deadband: knee is monotonic", Enumerable.Range(0, 100).All(i => ConsoleForce.SoftDeadband((i + 1) * 0.002, 0.08) >= ConsoleForce.SoftDeadband(i * 0.002, 0.08)), "");
    Near("deadband 0 passes everything", ConsoleForce.SoftDeadband(0.01, 0), 0.01, 1e-12);

    var cfgDb = new FfbConfig { Mode = FfbMode.Console, ConsoleDirectGain = 1.0, ConsoleSpringCentreLead = 0 };
    Near("deadband default 0.08", cfgDb.ConsoleDirectDeadband, 0.08, 1e-12);
    var jit = new ConsoleForce(cfgDb);
    double maxJit = 0;
    for (int i = 0; i < 2000; i++)
    {
        double ms = i * 5.0;
        double o0 = jit.Update(0.4 + 0.04 * Math.Sin(ms / 7.0), 0, true, 0.005, ms);
        if (i > 200) maxJit = Math.Max(maxJit, Math.Abs(o0));
    }
    Check("deadband: +-0.04 physics jitter gives no constant force", maxJit == 0, $"{maxJit:0.000}");
    double kerb = 0;
    for (int i = 0; i < 20; i++) kerb = Math.Max(kerb, jit.Update(0.8, 0, true, 0.005, 10000 + i * 5.0));
    Check("deadband: a 0.4 kerb step passes", kerb > 0.25, $"{kerb:0.00}");

    var ch = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleDirectGain = 1.0, ConsoleDirectChangeOnly = true, ConsoleSpringCentreLead = 0 });
    for (int i = 0; i < 200; i++) ch.Update(0.4, 0, true, 0.005, i * 5.0);
    double chPeak = 0;
    for (int i = 0; i < 8; i++) chPeak = Math.Max(chPeak, ch.Update(0.8, 0, true, 0.005, 1000 + i * 5.0));
    Check("change-only: a step passes while it is under 50 ms old", chPeak > 0.25, $"{chPeak:0.00}");
    double chAfter = 0;
    for (int i = 8; i < 40; i++) chAfter = ch.Update(0.8, 0, true, 0.005, 1000 + i * 5.0);
    Near("change-only: gone once the step is over 50 ms old", chAfter, 0, 1e-12);
    double chJit = 0;
    for (int i = 0; i < 400; i++) { double o1 = ch.Update(0.8 + 0.03 * Math.Sin(i), 0, true, 0.005, 2000 + i * 5.0); if (i > 20) chJit = Math.Max(chJit, Math.Abs(o1)); }
    Check("change-only: jitter under the deadband is dropped", chJit == 0, $"{chJit:0.000}");

    // 2. Device gain slew.
    var slewCfg = new FfbConfig { Mode = FfbMode.Console, ConsoleSpringSource = ConsoleSpringSource.DeviceGain, ConsoleAutoGain = false,
        ConsoleBase = 0, ConsoleGain = 1, ConsoleSmoothMs = 0, ConsoleGainFloor = 0, ConsoleSpringCentreLead = 0 };
    Near("gain slew default 2.0/s", slewCfg.ConsoleGainSlewPerSec, 2.0, 1e-12);
    var sl = new ConsoleForce(slewCfg);
    sl.Update(0, 0, true, 0.005, 0);
    int maxJump = 0; byte prevG = sl.AutocentreGain!.Value; double fullAtMs = double.NaN, minGap2 = double.PositiveInfinity, lastSend = 0;
    for (int i = 1; i < 400; i++)
    {
        double ms = i * 5.0;
        sl.Update(1.0, 0, true, 0.005, ms);
        byte now = sl.AutocentreGain!.Value;
        if (now != prevG) { maxJump = Math.Max(maxJump, Math.Abs(now - prevG)); minGap2 = Math.Min(minGap2, ms - lastSend); lastSend = ms; prevG = now; }
        if (now == 0x7F && double.IsNaN(fullAtMs)) fullAtMs = ms;
        if (i == 100) Check("gain steps counter counts the changes in the last second", sl.GainStepsPerSecond is > 10 and <= 34, $"{sl.GainStepsPerSecond}");
    }
    Check("gain slew: 0 -> 1 takes about 0.5 s", fullAtMs is >= 480 and <= 560, $"{fullAtMs:0} ms");
    Check("gain slew: no jump over 4 steps (2/s x 30 ms x 63)", maxJump <= 4, $"{maxJump}");
    Check("gain slew: at most one change per 30 ms", minGap2 >= 30 - 1e-9, $"{minGap2:0} ms");
    Check("status shows the lead", ConsoleForce.StatusText(0.5, ConsoleSpringSource.Effect, null, null, 0.42) == "cons ks 0.50 src effect lead +0.42 | ",
        ConsoleForce.StatusText(0.5, ConsoleSpringSource.Effect, null, null, 0.42));
    // Full lead reaches the motor: not held back by the game force's 3/s rise limit.
    var full = new FfbEngine(new FfbConfig { Mode = FfbMode.Console, ConsoleAutoGain = false, ConsoleSmoothMs = 0, ConsoleDirectGain = 0,
        ConsoleSpringCentreLead = 1.0, BridgeDamping = 0, ForceRiseLimitPerSecond = 3, InvertForce = false, IdleSpringGain = 0 }) { ConsoleActive = true };
    full.ApplyOperation(new FfbEffOp { EffectBlockIndex = 1, EffectOp = FfbOp.Start, LoopCount = 1 }, 0);
    full.ApplyConstant(new FfbEffConstant { EffectBlockIndex = 1, Magnitude = 10000 });
    double tq = 0, reachMs = double.NaN;
    for (int i = 0; i <= 200; i++) { tq = full.ComputeTorque(new WheelMotion { Position = 0.3 }, i * 5.0); if (tq <= -0.9 && double.IsNaN(reachMs)) reachMs = i * 5.0; }
    Check("full lead drives the motor to -1", tq <= -0.99, $"{tq:0.000}");
    Check("... at the lead's own 4/s, not the 3/s rise limit", reachMs <= 260, $"{reachMs:0} ms");
    Check("status shows gain steps", ConsoleForce.StatusText(0.5, ConsoleSpringSource.DeviceGain, null, 7) == "cons ks 0.50 src devicegain gs 7/s | ",
        ConsoleForce.StatusText(0.5, ConsoleSpringSource.DeviceGain, null, 7));

    // 3. Centre lead.
    Near("centre lead default 0.7", new FfbConfig().ConsoleSpringCentreLead, 0.7, 1e-12);
    var fd = new FfbConfig();
    Check("lead fade defaults 0.008-0.035, curve 1.2", fd.ConsoleLeadFadeFrom == 0.008 && fd.ConsoleLeadFadeTo == 0.035 && fd.ConsoleLeadCurve == 1.2, "");
    Near("lead fade: 0 inside FadeFrom", ConsoleForce.LeadFade(0.006, 0.008, 0.035), 0, 1e-12);
    Near("lead fade: 1 past FadeTo", ConsoleForce.LeadFade(-0.04, 0.008, 0.035), 1, 1e-12);
    Near("lead fade: smoothstep, half at the midpoint", ConsoleForce.LeadFade(0.0215, 0.008, 0.035), 0.5, 1e-9);
    Check("lead fade: monotonic and symmetric", Enumerable.Range(0, 50).All(i => ConsoleForce.LeadFade((i + 1) * 0.001, 0.008, 0.035) >= ConsoleForce.LeadFade(i * 0.001, 0.008, 0.035)
        && ConsoleForce.LeadFade(-i * 0.001, 0.008, 0.035) == ConsoleForce.LeadFade(i * 0.001, 0.008, 0.035)), "");
    Check("lead fade: full by 0.035, so ordinary racing angles get all of it", ConsoleForce.LeadFade(0.05, 0.008, 0.035) == 1, "");
    Near("lead curve 1.5: half load -> 0.354", ConsoleForce.LeadShape(0.25, 0.5, 1.5), Math.Pow(0.5, 1.5), 1e-12);
    Near("lead curve: full load -> 1, clamped beyond p95", ConsoleForce.LeadShape(0.9, 0.5, 1.5), 1, 1e-12);
    Check("lead curve: progressive (light corners lighter than linear)", ConsoleForce.LeadShape(0.1, 0.5, 1.5) < 0.2 && ConsoleForce.LeadShape(0.1, 0.5, 1.0) == 0.2, "");
    Check("lead sign hysteresis: holds inside FadeFrom", ConsoleForce.LeadSign(-0.005, 0.008, 1) == 1 && ConsoleForce.LeadSign(0.005, 0.008, -1) == -1, "");
    Check("lead sign hysteresis: follows the rim past FadeFrom", ConsoleForce.LeadSign(-0.01, 0.008, 1) == -1 && ConsoleForce.LeadSign(0.01, 0.008, -1) == 1, "");
    Near("lead gate: 0 for |force| under 0.05", ConsoleForce.LeadGate(0.04), 0, 1e-12);
    Near("lead gate: 1 from 0.15", ConsoleForce.LeadGate(0.2), 1, 1e-12);
    FfbConfig LeadCfg(double curve) => new FfbConfig { Mode = FfbMode.Console, ConsoleAutoGain = false, ConsoleSmoothMs = 0, ConsoleDirectGain = 0, ConsoleSpringCentreLead = 0.35, ConsoleLeadCurve = curve };
    var leadCfg = LeadCfg(1.0);
    var ld = new ConsoleForce(leadCfg);
    double lo = 0;
    for (int i = 0; i < 200; i++) lo = ld.Update(0.6, 0.3, true, 0.005, i * 5.0);
    Check("lead: rim right, cornering -> push left (toward centre)", lo < -0.15, $"{lo:0.00}");
    for (int i = 0; i < 200; i++) lo = ld.Update(0.6, -0.3, true, 0.005, 1000 + i * 5.0);
    Check("lead: rim left -> push right, sign from the rim not the force", lo > 0.15, $"{lo:0.00}");
    double maxStep = 0, lastLead = ld.Lead;
    for (int i = 0; i < 400; i++)
    {
        ld.Update(0.6, 0.02 * Math.Sin(i * 0.7), true, 0.005, 2000 + i * 5.0);
        maxStep = Math.Max(maxStep, Math.Abs(ld.Lead - lastLead)); lastLead = ld.Lead;
    }
    Check("lead: rate-limited (4/s)", maxStep <= 4 * 0.005 + 1e-12, $"{maxStep:0.000}");
    for (int i = 0; i < 400; i++) ld.Update(0.6, 0.006 * Math.Sin(i * 0.7), true, 0.005, 4000 + i * 5.0);
    Near("lead: chatter inside FadeFrom settles to none", ld.Lead, 0, 1e-12);
    // Sign hysteresis in the force: rim at +0.02, then wobbling across centre within FadeFrom.
    var hs = new ConsoleForce(LeadCfg(1.0));
    for (int i = 0; i < 200; i++) hs.Update(0.6, 0.02, true, 0.005, i * 5.0);
    bool flipped = false;
    for (int i = 0; i < 200; i++) { hs.Update(0.6, (i % 2 == 0 ? 1 : -1) * 0.007, true, 0.005, 1000 + i * 5.0); if (hs.Lead > 0) flipped = true; }
    Check("lead: no sign flip-flop while the rim jitters across centre", !flipped, "");
    var gentle = new ConsoleForce(LeadCfg(1.5));
    var hard = new ConsoleForce(LeadCfg(1.5));
    for (int i = 0; i < 200; i++) { gentle.Update(0.3, 0.05, true, 0.005, i * 5.0); hard.Update(1.0, 0.05, true, 0.005, i * 5.0); }
    Check("lead: gradual to very hard (0.3 load ~0.16 of the hard corner)", Math.Abs(hard.Lead) > 0.34 && Math.Abs(gentle.Lead) / Math.Abs(hard.Lead) is > 0.12 and < 0.2,
        $"{gentle.Lead:0.000} vs {hard.Lead:0.000}");
    for (int i = 0; i < 200; i++) ld.Update(0.02, 0.3, true, 0.005, 5000 + i * 5.0);
    Near("lead: none on a straight (small |force|)", ld.Lead, 0, 1e-12);
    for (int i = 0; i < 200; i++) ld.Update(0.6, 0.3, true, 0.005, 6000 + i * 5.0);
    for (int i = 0; i < 200; i++) ld.Update(0, 0.3, false, 0.005, 7000 + i * 5.0);
    Near("lead: none in menus", ld.Lead, 0, 1e-12);

    // Centre check and trim.
    var (cRest, cBand) = BenchVerdicts.Rest(0.05, -0.01);
    Near("centrecheck: rest is the midpoint", cRest, 0.02, 1e-12);
    Near("centrecheck: band is half the gap", cBand, 0.03, 1e-12);
    Near("centrecheck: suggested trim moves the spring onto the autocentre", BenchVerdicts.SuggestedTrim(0.02, -0.01, 0.005), 0.035, 1e-12);
    Check("centrecheck verdict: mismatch suggests the trim",
        BenchVerdicts.CentreCheckVerdict(0.04, 0.0, 0.0, -0.04, 0).Contains("\"SpringCentreTrim\": 0.040"),
        BenchVerdicts.CentreCheckVerdict(0.04, 0.0, 0.0, -0.04, 0));
    Check("centrecheck verdict: aligned", BenchVerdicts.CentreCheckVerdict(0.01, -0.01, 0.012, -0.008, 0).Contains("aligned"), "");
    var trimCfg = new FfbConfig { SpringCentreTrim = 0.05 };
    Check("trim moves the centre byte", HybridForce.CentreToByte(0, trimCfg) == WheelProtocol.ToSigned(0.05), $"{HybridForce.CentreToByte(0, trimCfg)}");
    Near("trim: ByteToCentre is the inverse", HybridForce.ByteToCentre(HybridForce.CentreToByte(0.2, trimCfg), trimCfg), 0.2, 0.01);
    var trimCons = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, SpringCentreTrim = -0.04, ConsoleAutoGain = false, ConsoleSpringCentreLead = 0 });
    for (int i = 0; i < 50; i++) trimCons.Update(0.5, 0, true, 0.01, i * 10);
    Check("Console spring uses the trim", trimCons.Spring is { } ts && ts.Center == WheelProtocol.ToSigned(-0.04), $"{trimCons.Spring}");

    // DeviceGain with the autocentre: the menu swing on hardware.
    var dgAuto = new FfbConfig { Mode = FfbMode.Console, ConsoleSpringSource = ConsoleSpringSource.DeviceGain };
    Check("DeviceGain: autocentre off unless set", !dgAuto.KeepWheelAutocentreInUse && Math.Abs(dgAuto.ConsoleGainFloorInUse - 0.35) < 1e-12, "");
    var dgKeep = new FfbConfig { Mode = FfbMode.Console, ConsoleSpringSource = ConsoleSpringSource.DeviceGain, KeepWheelAutocentre = true, ConsoleAutoGain = false, ConsoleSpringCentreLead = 0 };
    var dgk = new ConsoleForce(dgKeep);
    for (int i = 0; i < 100; i++) dgk.Update(0, 0, false, 0.01, i * 10);
    Check("DeviceGain with the autocentre kept on: gain never below full (menu)", dgk.AutocentreGain == 0x7F, $"{dgk.AutocentreGain:X2}");
    Check("Effect stays the release default; autocentre off with it (v1.0)", new FfbConfig().ConsoleSpringSource == ConsoleSpringSource.Effect && !new FfbConfig().KeepWheelAutocentreInUse, "");

    // 4th spring copy only with the autocentre off.
    var four = new AppConfig(); four.Ffb.Mode = FfbMode.Console; four.Ffb.KeepWheelAutocentre = true; four.Ffb.ConsoleSpringCount = 4; four.Validate();
    Check("ConsoleSpringCount 4 clamps to 3 with the autocentre kept on", four.Ffb.ConsoleSpringCount == 3, $"{four.Ffb.ConsoleSpringCount}");
    var fourOff = new AppConfig(); fourOff.Ffb.Mode = FfbMode.Console; fourOff.Ffb.KeepWheelAutocentre = false; fourOff.Ffb.ConsoleSpringCount = 4; fourOff.Validate();
    Check("... and is allowed with KeepWheelAutocentre false", fourOff.Ffb.ConsoleSpringCount == 4, $"{fourOff.Ffb.ConsoleSpringCount}");
    Check("4 springs: indexes 7, 11, 12, 13 within the slot cap", EffectForceOutput.SpringCount(fourOff.Ffb) == 4
        && EffectForceOutput.SlotsUsed(fourOff.Ffb) <= EffectForceOutput.MaxEffectSlots && EffectForceOutput.IsSpringIndex(13), EffectForceOutput.DescribeSlots(fourOff.Ffb));
}

Console.WriteLine();
Console.WriteLine("Presets: baseline = code defaults, more-fight, light, merge");
{
    string dir = AppContext.BaseDirectory;
    while (dir is not null && !Directory.Exists(Path.Combine(dir, "presets"))) dir = Path.GetDirectoryName(dir)!;
    string P(string n) => File.ReadAllText(Path.Combine(dir!, "presets", n + ".json"));
    var defaults = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new AppConfig(), AppConfig.Options))!.AsObject();
    var docOpts = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip };
    var baseline = System.Text.Json.Nodes.JsonNode.Parse(P("baseline"), documentOptions: docOpts)!.AsObject();
    var diffs = new List<string>();
    foreach (var (section, node) in baseline)
        foreach (var (key, value) in node!.AsObject())
        {
            var d = defaults[section]![key];
            bool same = d is not null && value is not null && (double.TryParse(d.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out double a)
                && double.TryParse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out double b) ? a == b : d.ToJsonString() == value.ToJsonString());
            // KeepWheelAutocentre is unset by default but resolves to true in Console Effect.
            if (key == "KeepWheelAutocentre") same = new FfbConfig().KeepWheelAutocentreInUse == value!.GetValue<bool>();
            if (key == "BridgeDamping" || key == "WheelDamper") same = true;   // unset: 0 and 1.0 in Console raw (checked below)
            if (!same) diffs.Add($"{section}.{key} preset {value?.ToJsonString()} default {d?.ToJsonString()}");
        }
    Check("baseline preset = the code defaults", diffs.Count == 0, string.Join("; ", diffs));
    Check("baseline: WheelDamper unset is 1.0 in Console", new FfbConfig().WheelDamperInUse == 1.0, "");

    var dflt = Presets.Load(Presets.Merge(null, P("baseline")));
    var fight = Presets.Load(Presets.Merge(null, P("more-fight")));
    var light = Presets.Load(Presets.Merge(null, P("light")));
    Check("more-fight: lead 0.9, curve 1.0, curve mix 0.4", fight.Ffb.ConsoleSpringCentreLead == 0.9 && fight.Ffb.ConsoleLeadCurve == 1.0 && fight.Input.SteerCurveMix == 0.4 && fight.Ffb.WheelFriction == 0.15, "");
    Check("light: 2 springs, lead 0.4, friction 0.1", light.Ffb.ConsoleSpringCount == 2 && light.Ffb.ConsoleSpringCentreLead == 0.4 && light.Ffb.WheelFriction == 0.1
        && light.Input.SteerCurveMix == 0.5, "");
    Check("presets keep Console mode, Effect source", new[] { dflt, fight, light }.All(c => c.Ffb.Mode == FfbMode.Console && c.Ffb.ConsoleSpringSource == ConsoleSpringSource.Effect), "");

    string user = "{ \"Backend\": \"Raw\", \"ffb\": { \"invertforce\": true, \"WheelFriction\": 0.9 }, \"Input\": { \"SteerCurveMix\": 0.1 } }";
    var merged = Presets.Load(Presets.Merge(user, P("more-fight")));
    Check("merge keeps the user's other settings (InvertForce, Backend)", merged.Ffb.InvertForce && merged.Backend == WheelBackendKind.Raw, "");
    Check("merge overrides the preset's keys, case-insensitively", merged.Ffb.WheelFriction == 0.15 && merged.Input.SteerCurveMix == 0.4, "");
    Check("merge does not duplicate a key spelt differently", !Presets.Merge(user, P("more-fight")).Contains("\"Ffb\""), "");
    bool threw = false;
    try { Presets.Merge(null, "{ \"Ffb\": { \"WheelFricton\": 1 } }"); } catch (InvalidDataException) { threw = true; }
    Check("a misspelt preset key is refused", threw, "");

    string tmp = Path.Combine(Path.GetTempPath(), "wb-preset-" + Guid.NewGuid().ToString("N"));
    string cfgFile = Path.Combine(tmp, "config.json");
    Directory.CreateDirectory(tmp);
    File.WriteAllText(cfgFile, user);
    Presets.Apply(cfgFile, P("light"), out string bak);
    Check("apply writes the config and a .bak", File.ReadAllText(bak) == user && Presets.Load(File.ReadAllText(cfgFile)).Ffb.ConsoleSpringCount == 2, "");
    try { Directory.Delete(tmp, true); } catch { }
}

Console.WriteLine();
Console.WriteLine("Telemetry: physics page parsing, gear shifts, sanity rejection");
{
    byte[] Page(int packet, int gear, int rpm, float speed, int maxRpm = 8000, float kerb = 0, int auto = 0)
    {
        var b = new byte[X360WheelBridge.Telemetry.PhysicsPage.Size];
        void I(int o, int v) => System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o), v);
        void F(int o, float v) => System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), v);
        I(0, packet); F(4, 0.7f); I(16, gear); I(20, rpm); F(28, speed); I(264, auto); I(588, maxRpm); F(784, kerb); F(792, 0.1f);
        return b;
    }
    var s0 = X360WheelBridge.Telemetry.PhysicsPage.Parse(Page(42, 5, 6200, 181.5f, 8000, 0.5f, 1));
    Check("parse: packet, gear, rpm, speed", s0.PacketId == 42 && s0.Gear == 5 && s0.Rpm == 6200 && s0.SpeedKmh == 181.5f, $"{s0}");
    Check("parse: max rpm, auto shifter, kerb and road vibration", s0.MaxRpm == 8000 && s0.AutoShifter && s0.KerbVibration == 0.5f && s0.RoadVibration == 0.1f, $"{s0}");
    Check("gear encoding: raw 5 is 4th; 0 = R, 1 = N", s0.GearText == "4" && s0 with { Gear = 0 } is { GearText: "R" } && s0 with { Gear = 1 } is { GearText: "N" }, "");
    Check("offsets: the EVO page is 800 bytes, kerbVibration at 784", X360WheelBridge.Telemetry.PhysicsPage.Size == 800 && X360WheelBridge.Telemetry.PhysicsPage.KerbVibration == 784
        && X360WheelBridge.Telemetry.PhysicsPage.CurrentMaxRpm == 588 && X360WheelBridge.Telemetry.PhysicsPage.AutoShifterOn == 264, "");
    var s1 = X360WheelBridge.Telemetry.PhysicsPage.Parse(Page(1, 3, 5000, 90, 0), staticMaxRpm: 7500);
    Check("no current max rpm: the static page's is used (AC1)", s1.MaxRpm == 7500, $"{s1.MaxRpm}");
    var shortPage = X360WheelBridge.Telemetry.PhysicsPage.Parse(Page(1, 3, 5000, 90).AsSpan(0, 300));
    Check("a short page reads missing fields as 0", shortPage.Gear == 3 && shortPage.KerbVibration == 0 && shortPage.MaxRpm == 0, "");
    var stat = new byte[X360WheelBridge.Telemetry.LegacyStaticPage.Size];
    System.Text.Encoding.Unicode.GetBytes("1.9").CopyTo(stat, 0);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(stat.AsSpan(412), 9250);
    Check("legacy static page: version and maxRpm at 412", X360WheelBridge.Telemetry.LegacyStaticPage.Version(stat) == "1.9" && X360WheelBridge.Telemetry.LegacyStaticPage.ReadMaxRpm(stat) == 9250, "");

    Check("sane values pass", X360WheelBridge.Telemetry.PhysicsPage.Implausible(s0) is null, "");
    Check("gear 40 is implausible", X360WheelBridge.Telemetry.PhysicsPage.Implausible(s0 with { Gear = 40 }) is not null, "");
    Check("rpm 90000 is implausible", X360WheelBridge.Telemetry.PhysicsPage.Implausible(s0 with { Rpm = 90000 }) is not null, "");
    Check("speed 2000 or NaN is implausible", X360WheelBridge.Telemetry.PhysicsPage.Implausible(s0 with { SpeedKmh = 2000 }) is not null
        && X360WheelBridge.Telemetry.PhysicsPage.Implausible(s0 with { SpeedKmh = float.NaN }) is not null, "");

    // The provider over a fake page.
    var fake = new FakePage();
    var log = new List<string>();
    var prov = new X360WheelBridge.Telemetry.SharedMemoryTelemetry("evo", "test", fake, null, false, log.Add);
    prov.Poll(0);
    Check("absent mapping: no sample, no crash", prov.Latest is null && !prov.Disabled, "");
    fake.Present = true;
    prov.Poll(1000);
    Check("retry waits 2 s", !fake.IsOpen, "");
    fake.Data = Page(1, 3, 4000, 80);
    prov.Poll(2000);
    Check("opens on retry and reads", prov.Latest is { Gear: 3 } && log.Any(l => l.Contains("connected")), string.Join("|", log));
    prov.Poll(2010);
    Check("same packetId: still the last sample", prov.Latest is { Rpm: 4000 }, "");
    prov.Poll(3100);
    Check("no new packet for 1 s: stale, no sample", prov.Latest is null, "");
    fake.Data = Page(2, 4, 4100, 85);
    prov.Poll(3110);
    Check("new packetId: live again", prov.Latest is { Gear: 4 }, "");
    for (int i = 0; i < 12; i++) { fake.Data = Page(10 + i, 99, 4000, 80); prov.Poll(4000 + i * 10); }
    Check("implausible packets after good ones (loading): no sample, but not disabled", !prov.Disabled && prov.Latest is null, "");
    fake.Data = Page(40, 4, 4100, 85); prov.Poll(4200);
    Check("... and live again with the next good packet", prov.Latest is { Gear: 4 } && !log.Any(l => l.Contains("implausible")), "");

    // Stale -> reopen: the packetId stops (a new level) for 2 s.
    int opensBefore = fake.Opens;
    prov.Poll(5000);
    prov.Poll(6300);
    prov.Poll(6310);
    Check("stale 2 s: view closed and reopened, one log line", fake.Opens > opensBefore && log.Count(l => l.Contains("stale, reopening")) == 1 && prov.Latest is null,
        $"opens {fake.Opens - opensBefore} | {string.Join("|", log)}");
    prov.Poll(8400); prov.Poll(8410); prov.Poll(10500); prov.Poll(10510);
    Check("still stale: reopened every 2 s, logged once", fake.Opens - opensBefore >= 3 && log.Count(l => l.Contains("stale, reopening")) == 1, $"{fake.Opens - opensBefore}");
    fake.Data = Page(1, 3, 3000, 60);    // the new session's mapping, counting from 1
    prov.Poll(10600);
    Check("new data after reopening: live, \"reconnected\"", prov.Latest is { Gear: 3 } && log.Any(l => l.Contains("reconnected")), string.Join("|", log));

    // The mapping disappears: reopened when it comes back.
    fake.Present = false; fake.Close();
    prov.Poll(11000);
    Check("mapping gone: waiting", prov.Latest is null, "");
    prov.Poll(13100);
    fake.Present = true; fake.Data = Page(5, 4, 3000, 60);
    prov.Poll(15200);
    Check("mapping back: reopened and live", prov.Latest is { Gear: 4 }, "");

    // A fresh open with nothing but garbage: rests, retries after 30 s.
    var bad = new FakePage { Present = true };
    var blog = new List<string>();
    var bprov = new X360WheelBridge.Telemetry.SharedMemoryTelemetry("evo", "test", bad, null, false, blog.Add);
    for (int i = 0; i < 12; i++) { bad.Data = Page(100 + i, 99, 4000, 80); bprov.Poll(i * 10); }
    Check("10 implausible packets on a fresh open: disabled, one log line", bprov.Disabled && blog.Count(l => l.Contains("implausible")) == 1, string.Join("|", blog));
    bad.Data = Page(200, 3, 4000, 80);
    bprov.Poll(10_000);
    Check("disabled: nothing for 30 s", bprov.Latest is null && bprov.Disabled, "");
    bprov.Poll(31_000); bprov.Poll(31_010);
    bad.Data = Page(201, 3, 4000, 80); bprov.Poll(31_020);
    Check("after 30 s: tries again and reads", !bprov.Disabled && bprov.Latest is { Gear: 3 }, "");

    // Status: tel evo (waiting) when not live.
    var hub = new X360WheelBridge.Telemetry.TelemetryHub(prov);
    Check("status: live provider", hub.StatusText().StartsWith("tel evo g"), hub.StatusText());
    fake.Present = false; fake.Close(); prov.Poll(20_000);
    Check("status: tel evo (waiting) when lost", hub.StatusText() == "tel evo (waiting) | ", hub.StatusText());

    // Gear shifts.
    var te = new X360WheelBridge.Telemetry.TelemetryEffects(new TelemetryConfig());
    X360WheelBridge.Telemetry.TelemetrySample G(int g) => s0 with { Gear = g };
    Check("first sample: no shift", te.Update(G(2)) is null, "");
    var up12 = te.Update(G(3));
    Check("1st -> 2nd: an upshift, logged as g1→g2", up12 is { Up: true } u && u.LogText == "kick up g1\u2192g2" && te.ReportsGears, $"{up12}");
    Check("same gear: no shift", te.Update(G(3)) is null, "");
    var dn = te.Update(G(2));
    Check("2nd -> 1st: a downshift, logged as g2→g1", dn is { Up: false } d2 && d2.LogText == "kick down g2\u2192g1", $"{dn}");
    Check("1st -> N: no shift", te.Update(G(1)) is null, "");
    Check("N -> 1st: no shift", te.Update(G(2)) is null, "");
    Check("R: no shift", te.Update(G(0)) is null && te.Update(G(2)) is null, "");
    Check("telemetry gone: gears not reported (paddles back)", te.Update(null) is null && !te.ReportsGears, "");
    Check("after a gap: no shift on the first sample", te.Update(G(5)) is null, "");
    // EVO on hardware: neutral for a sample or two on every shift.
    var ev = new X360WheelBridge.Telemetry.TelemetryEffects(new TelemetryConfig());
    ev.Update(G(4), 0);                       // 3rd
    Check("3, N, 4: N alone is no shift", ev.Update(G(1), 10) is null, "");
    var up34 = ev.Update(G(5), 40);           // 4th, 30 ms later
    Check("3, N, 4: an upshift g3→g4", up34 is { Up: true } a34 && a34.LogText == "kick up g3\u2192g4", $"{up34}");
    ev.Update(G(1), 2000);
    var dn43 = ev.Update(G(4), 2050);
    Check("4, N, 3: a downshift g4→g3", dn43 is { Up: false } d43 && d43.LogText == "kick down g4\u2192g3", $"{dn43}");
    ev.Update(G(1), 3000); ev.Update(G(1), 3200);
    Check("N for 400 ms still counts (the limit)", ev.Update(G(5), 3400) is { Up: true }, "");
    ev.Update(G(1), 5000); ev.Update(G(1), 5300);
    Check("a long neutral (1 s): no kick", ev.Update(G(4), 6000) is null, "");
    ev.Update(G(0), 7000);
    Check("R ignored: 3rd, R, 3rd is no shift", ev.Update(G(4), 7100) is null, "");
    Check("several N samples within the limit: one shift", ev.Update(G(1), 8000) is null && ev.Update(G(1), 8020) is null && ev.Update(G(5), 8060) is { Up: true } && ev.Update(G(5), 8070) is null, "");
    var teOff = new X360WheelBridge.Telemetry.TelemetryEffects(new TelemetryConfig { GearShifts = false });
    Check("GearShifts off: never", teOff.Update(G(2)) is null && teOff.Update(G(3)) is null && !teOff.ReportsGears, "");

    // Kick suppression.
    var kc = new FfbConfig { ShiftKick = true };
    var kick = new KickEffects(kc, 0x0100);
    kick.SuppressPaddles = true;
    kick.OnButtons(0x0100, 0, 0);
    Check("paddle suppressed while telemetry reports gears", kick.Shifts == 0 && kick.Rumble(10) == (0, 0), "");
    kick.Shift(true, 100, 0);
    Check("telemetry shift fires the kick", kick.Shifts == 1 && kick.Rumble(110).Small == kc.UpshiftKickRumble, "");
    kick.SuppressPaddles = false;
    kick.OnButtons(0, 200, 0); kick.OnButtons(0x0100, 210, 0);
    Check("paddles kick again without telemetry", kick.Shifts == 2, "");

    // Rev buzz and kerb rumble.
    var tc = new TelemetryConfig { RevBuzz = true, KerbRumble = true };
    Check("telemetry effects off by default", !new TelemetryConfig().RevBuzz && !new TelemetryConfig().KerbRumble
        && X360WheelBridge.Telemetry.TelemetryEffects.Rumble(s0 with { Rpm = 8000, KerbVibration = 1 }, new TelemetryConfig()) == 0, "");
    Check("rev buzz: none below 92%", X360WheelBridge.Telemetry.TelemetryEffects.Rumble(s0 with { Rpm = 7000, KerbVibration = 0 }, tc) == 0, "");
    Check("rev buzz: full at the max", X360WheelBridge.Telemetry.TelemetryEffects.Rumble(s0 with { Rpm = 8000, KerbVibration = 0 }, tc) == tc.RevBuzzLevel, "");
    Check("kerb rumble from kerbVibration", X360WheelBridge.Telemetry.TelemetryEffects.Rumble(s0 with { Rpm = 1000, KerbVibration = 0.5f }, tc) == 100, "");
    Check("status text", X360WheelBridge.Telemetry.TelemetryEffects.StatusText("evo", s0) == "tel evo g4 6200rpm | ", X360WheelBridge.Telemetry.TelemetryEffects.StatusText("evo", s0));
}

Console.WriteLine();
Console.WriteLine("Speed weight (power steering)");
{
    var tcfg = new TelemetryConfig();
    Check("defaults: on, 10-80 km/h, 0.35 at a standstill", tcfg.SpeedWeight && tcfg.SpeedLightKmh == 10 && tcfg.SpeedFullKmh == 80 && tcfg.LowSpeedWeight == 0.35, "");
    Near("0 km/h: 0.35", X360WheelBridge.Telemetry.SpeedWeight.Weight(0, 10, 80, 0.35), 0.35, 1e-12);
    Near("10 km/h: still 0.35", X360WheelBridge.Telemetry.SpeedWeight.Weight(10, 10, 80, 0.35), 0.35, 1e-12);
    Near("45 km/h (midpoint): 0.675", X360WheelBridge.Telemetry.SpeedWeight.Weight(45, 10, 80, 0.35), 0.675, 1e-12);
    Near("80 km/h and above: full", X360WheelBridge.Telemetry.SpeedWeight.Weight(200, 10, 80, 0.35), 1, 1e-12);
    var sw = new X360WheelBridge.Telemetry.SpeedWeight(tcfg);
    Check("no telemetry: factor 1, nothing published", !sw.Update(null, 0) && sw.Factor == 1 && sw.DamperScale == 1 && sw.SpeedKmh is null, "");
    int pubs = 0; double lastPub = double.NegativeInfinity, minGap = double.PositiveInfinity, maxStep = 0, prevScale = 1;
    sw.Update(0, 0); pubs++; lastPub = 0; prevScale = sw.DamperScale;
    for (int i = 1; i <= 1000; i++)
    {
        double ms = i * 5.0, v = 100 * i / 1000.0;   // 0 -> 100 km/h over 5 s
        if (sw.Update(v, ms)) { pubs++; minGap = Math.Min(minGap, ms - lastPub); lastPub = ms; maxStep = Math.Max(maxStep, Math.Abs(sw.DamperScale - prevScale)); prevScale = sw.DamperScale; }
    }
    Check("damper scale published at most 5/s", minGap >= 200 - 1e-9, $"{minGap:0} ms, {pubs} publishes");
    Check("... and reaches full at speed", sw.DamperScale == 1 && sw.Factor == 1, $"{sw.DamperScale}");
    var small = new X360WheelBridge.Telemetry.SpeedWeight(tcfg);
    small.Update(45, 0); double held = small.DamperScale;
    small.Update(46, 1000);
    Check("a change under 0.05 is not sent", small.DamperScale == held, "");
    small.Update(null, 2000);
    Check("telemetry gone: back to full", small.DamperScale == 1 && small.Factor == 1, "");
    var swOff = new X360WheelBridge.Telemetry.SpeedWeight(new TelemetryConfig { SpeedWeight = false });
    swOff.Update(0, 0);
    Check("off: no speed weight", swOff.Factor == 1 && swOff.SpeedKmh is null, "");
    Check("status text", X360WheelBridge.Telemetry.SpeedWeight.StatusText(45, 0.71) == "spd 45 wt 0.71 | ", "");
    // ConsoleBase scaled.
    var cb = new ConsoleForce(new FfbConfig { Mode = FfbMode.Console, ConsoleBase = 0.2, ConsoleAutoGain = false, ConsoleSmoothMs = 0, ConsoleGain = 1, ConsoleSpringCentreLead = 0 }) { BaseScale = 0.35 };
    cb.Update(0, 0, true, 0.01, 0);
    Near("ConsoleBase at standstill: 0.2 x 0.35", cb.Ks, 0.07, 1e-9);
    // Damper block scaled on the wheel.
    var dsent = new List<byte[]>();
    var dfx = new EffectForceOutput(p => dsent.Add(p), new FfbConfig { Mode = FfbMode.Console, WheelDamper = 1.0, WheelDamperCount = 2, WheelFriction = 0 });
    dfx.SetWheelDamperScale(0.35);
    Check("damper block at 0.35 of WheelDamper", dfx.WheelDamperBlock is { } db && db == ConditionBlock.Symmetric(0.35), $"{dfx.WheelDamperBlock}");
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) FAILED.");
return failures == 0 ? 0 : 1;

sealed class FakePage : X360WheelBridge.Telemetry.IPageSource
{
    public bool Present;
    public byte[] Data = Array.Empty<byte>();
    public bool IsOpen { get; private set; }
    public int Opens;
    public bool TryOpen() { if (Present) Opens++; return IsOpen = Present; }
    public bool Read(Span<byte> buffer) { buffer.Clear(); Data.AsSpan(0, Math.Min(Data.Length, buffer.Length)).CopyTo(buffer); return IsOpen; }
    public void Close() => IsOpen = false;
    public void Dispose() => Close();
}
