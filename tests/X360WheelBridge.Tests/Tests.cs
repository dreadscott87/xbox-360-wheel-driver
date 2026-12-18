using X360WheelBridge;
using X360WheelBridge.Ffb;
using X360WheelBridge.Native;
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
    var config = new FfbConfig();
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
    var fx = new EffectForceOutput(p => sent.Add(p), new FfbConfig { ResendIntervalMs = 0 });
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
Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) FAILED.");
return failures == 0 ? 0 : 1;
