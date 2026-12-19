using System.Diagnostics;
using System.Runtime.InteropServices;
using X360WheelBridge.Diagnostics;
using X360WheelBridge.Ffb;
using X360WheelBridge.Native;
using X360WheelBridge.Telemetry;
using X360WheelBridge.VirtualPad;
using X360WheelBridge.Wheel;

namespace X360WheelBridge;

/// <summary>
/// The bridge proper: reads the wheel, feeds the vJoy device, and pushes the
/// force the game asked for back out to the wheel.
/// </summary>
public sealed class BridgeRunner : IDisposable
{
    private readonly AppConfig _config;
    private readonly IWheelBackend _backend;
    private readonly VJoyFeeder _feeder;
    private readonly FfbEngine _engine;
    private readonly VJoyFfbBridge _ffbBridge;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly uint _steeringAxis;
    private readonly uint _throttleAxis;
    private readonly uint _brakeAxis;
    private readonly uint _combinedAxis;
    private readonly Dictionary<uint, (int Min, int Max)> _axisRange = new();
    private readonly List<(ButtonAxisMapping Map, ButtonAxisRamp Ramp)> _buttonAxes = new();
    private readonly List<string> _buttonAxisProblems = new();

    private double _smoothedSteering;
    private double _lastPosition;
    private double _lastVelocity;
    private double _lastMotionMs;
    private uint _lastMotionSequence;

    // The wheel only sends a report when something changes, so a silent wheel
    // is a stationary one. After this long without a report, velocity decays
    // to zero instead of holding the last moving value.
    private const double StationaryAfterMs = 60;
    private double _nextFfbMs;
    private long _frames;
    private readonly EffectForceOutput? _wheelEffects;

    /// <summary>Damping in use, for the run header.</summary>
    public string DampingDescription { get; }

    /// <summary>Ffb.Mode in use, for the run header.</summary>
    public string ModeDescription { get; }
    private readonly ushort _padButtonMask;
    private readonly SilentWheelRecovery _recovery = new();
    private readonly ButtonDebouncer _buttons;
    private ushort _lastLoggedButtons;
    private readonly bool _rumbleTexture;

    // Optional virtual Xbox 360 controller (Pad.Mode), for game menus.
    private IVirtualPad? _pad;
    private readonly PadToggle _padToggle;
    private bool _padEnabled = true;
    private PadReport? _lastPadReport;
    private readonly bool _forwardRumble;
    private PadRumbleLog? _padRumbleLog;

    /// <summary>run --no-ffb: the wheel's motor stays idle (constant held at 0; the caller also turns off on-wheel conditions).</summary>
    public bool NoForce { get; init; }

    /// <summary>
    /// run --pad-rumble-log: log every feedback notification the virtual pad
    /// gets. Returns a line for the header.
    /// </summary>
    public string StartPadRumbleLog(string path)
    {
        if (_pad is null)
            return $"Pad log: no virtual controller (Pad.Mode {_config.Pad.Mode}, or ViGEmBus missing); nothing to log.";
        try
        {
            _padRumbleLog = new PadRumbleLog(path);
        }
        catch (Exception ex)
        {
            return $"Pad log: could not open {path}: {ex.Message}";
        }
        var log = _padRumbleLog;
        _pad.Feedback += (large, small, led) => log.OnFeedback(large, small, led, SafeUserIndex());
        return $"Pad log: every rumble notification to {log.Path}";
    }

    private int SafeUserIndex()
    {
        try { return _pad?.UserIndex ?? -1; } catch { return -1; }
    }

    public BridgeRunner(AppConfig config, IWheelBackend backend, VJoyFeeder feeder, IVirtualPad? pad = null)
    {
        _config = config;
        _backend = backend;
        _feeder = feeder;
        _pad = pad;
        _padToggle = new PadToggle(config.Pad.ToggleHoldMs);
        _padButtonMask = PadMapper.ButtonMask(config.Pad.Buttons, config.Pad.Mode, out _);
        _forwardRumble = pad is not null && config.Pad.ForwardRumble && backend is RawBackend;
        if (_forwardRumble && backend is RawBackend forwardTo)
        {
            pad!.Rumble += (large, small) =>
            {
                // XInput's large motor is the low, deep one: the wheel's big motor.
                if (_padEnabled) forwardTo.SetExternalRumble(small, large);
                else forwardTo.SetExternalRumble(0, 0);
            };
        }

        _buttons = new ButtonDebouncer(config.Input.ButtonDebounceMs);
        _lead = new SteeringPredictor(config.Input.SteerLeadMs);
        _rumbleTexture = config.Ffb.RumbleMode != RumbleMode.Off;
        _engine = new FfbEngine(config.Ffb, config.Verbose ? Log : null);

        // On-wheel conditions (raw effect mode): the bridge's damper and,
        // with Ffb.NativeConditions, the game's own springs and dampers run
        // on the wheel, with no loop delay. The PC-side damper then defaults
        // to off: it acts through the whole loop and arrives late.
        _wheelEffects = (backend as RawBackend)?.EffectOutput;
        if (_wheelEffects is not null && backend is RawBackend scheduled)
            scheduled.EnableOutputScheduler(config.Ffb);   // writes off the run loop, budgeted
        _engine.NativeConditionsActive = _wheelEffects is not null && config.Ffb.NativeConditions;
        _engine.HybridActive = _wheelEffects is not null && config.Ffb.Mode == FfbMode.Hybrid;
        _engine.ConsoleActive = _wheelEffects is not null && config.Ffb.Mode == FfbMode.Console;
        if (_engine.ConsoleActive && config.Ffb.ConsoleAutoGain)
            _learned = LearnedStore.Load(LearnedStore.DefaultPath);
        if (_wheelEffects is not null && (config.Ffb.ShiftKick || config.Ffb.Impact))
            _kicks = new KickEffects(config.Ffb, KickEffects.GearMask(config.Ffb));
        // Game telemetry (shared memory): gear shifts for the kick, optional
        // rev buzz and kerb rumble. Raw effect mode only, where they play.
        if (_wheelEffects is not null && config.Telemetry.Enabled)
        {
            _telemetry = TelemetryHub.Default(Out.Line);
            _telemetryEffects = new TelemetryEffects(config.Telemetry);
            _speedWeight = new SpeedWeight(config.Telemetry);
            _telemetry.Start();
        }
        _engine.HybridTrackUpdateHz = config.Ffb.HybridTrackUpdateHz;
        ModeDescription = config.Ffb.Mode == FfbMode.Console
            ? _engine.ConsoleActive
                ? $"Console: the game's |force| sets a centring spring's strength, centre 0, sign ignored " +
                  (config.Ffb.ConsoleAutoGain
                      ? $"(ks = {config.Ffb.ConsoleBase:0.00} + |force| / learned p95, over {config.Ffb.ConsoleSmoothMs:0} ms, "
                      : $"(ks = {config.Ffb.ConsoleBase:0.00} + {config.Ffb.ConsoleGain:0.00} x |force| over {config.Ffb.ConsoleSmoothMs:0} ms, ") +
                  (config.Ffb.ConsoleSpringSource switch
                  {
                      ConsoleSpringSource.Effect => $"spring effect x{config.Ffb.ConsoleSpringCount}, updated with the strength",
                      ConsoleSpringSource.DeviceGain => $"spring effect x{config.Ffb.ConsoleSpringCount} at full, strength by device gain 40|n " +
                                                        $"(floor {config.Ffb.ConsoleGainFloorInUse:0.00}" + (config.Ffb.KeepWheelAutocentreInUse ? ", held at full: the autocentre is on" : "") + "; scales the dampers and friction too)",
                      _ => "the wheel's autocentre via device gain 40|n",
                  }) +
                  (config.Ffb.ConsoleDirectGain > 0
                      ? $"); constant x{config.Ffb.ConsoleDirectGain:0.00} of the force " +
                        (config.Ffb.ConsoleDirectChangeOnly ? "change over 50 ms" : "above 3 Hz") +
                        $" past a {config.Ffb.ConsoleDirectDeadband:0.00} deadband"
                      : "); no constant force") +
                  (config.Ffb.ConsoleSpringCentreLead > 0 ? $"; centre lead {config.Ffb.ConsoleSpringCentreLead:0.00} (experimental)" : "")
                : "Console needs raw effect mode (Backend Raw, RawForceMode Effect); running Direct"
            : config.Ffb.Mode == FfbMode.Direct
            ? "Direct (the game's whole force through the constant effect)"
            : _engine.HybridActive && config.Ffb.HybridStyle == HybridStyle.Track
                ? $"Hybrid Track: on-wheel spring (effect {EffectForceOutput.HybridSpringIndex}) re-centred every tick to give the game's force, " +
                  $"stiffness {config.Ffb.HybridTrackBase:0.00} + {config.Ffb.HybridTrackLoadGain:0.00} x load (max 1.00), " +
                  $"{config.Ffb.HybridTrackUpdateHz:0} blocks/s; constant x{config.Ffb.HybridTrackResidualGain:0.00}"
            : _engine.HybridActive
                ? $"Hybrid: centring fitted and played as an on-wheel spring (effect {EffectForceOutput.HybridSpringIndex}, " +
                  $"gain {config.Ffb.HybridSpringGain:0.00}); residual x{config.Ffb.HybridResidualGain:0.00}" +
                  (config.Ffb.HybridResidualHz > 0 ? $" below {config.Ffb.HybridResidualHz:0.#} Hz" : "") +
                  " through the constant effect"
                : "Hybrid needs raw effect mode (Backend Raw, RawForceMode Effect); running Direct";
        bool bridgeDampingAuto = config.Ffb.BridgeDamping is null;
        config.Ffb.BridgeDamping ??= _wheelEffects is not null && config.Ffb.WheelDamperInUse > 0
            ? 0.0 : FfbConfig.DefaultBridgeDamping;
        DampingDescription =
            (_wheelEffects is null
                ? "on the wheel: n/a (needs raw effect mode)"
                : config.Ffb.WheelDamperInUse > 0
                    ? $"on the wheel {config.Ffb.WheelDamperInUse:0.00} (damper effect {EffectForceOutput.WheelDamperIndex})"
                    : "on the wheel off (Ffb.WheelDamper 0)") +
            (_wheelEffects is not null && config.Ffb.WheelFriction > 0
                ? $", friction {config.Ffb.WheelFriction:0.00} (effect {EffectForceOutput.WheelFrictionIndex})" : "") +
            $"; bridge {config.Ffb.BridgeDamping:0.00}" +
            (bridgeDampingAuto ? (config.Ffb.BridgeDamping == 0 ? " (automatic: off while the wheel damps)" : " (automatic)") : " (Ffb.BridgeDamping)") +
            $"; game conditions {(_engine.NativeConditionsActive ? "on the wheel" : "on the PC")}";
        _ffbBridge = new VJoyFfbBridge(_engine, feeder.DeviceId, _clock);

        _steeringAxis = ResolveAxis(config.SteeringAxis, "SteeringAxis");
        _throttleAxis = ResolveAxis(config.ThrottleAxis, "ThrottleAxis");
        _brakeAxis = ResolveAxis(config.BrakeAxis, "BrakeAxis");
        _combinedAxis = ResolveAxis(config.CombinedPedalsAxis, "CombinedPedalsAxis");

        foreach (uint usage in new[] { _steeringAxis, _throttleAxis, _brakeAxis, _combinedAxis })
        {
            if (usage == 0 || _axisRange.ContainsKey(usage))
                continue;
            if (!_feeder.CheckAxis(usage, out int min, out int max))
                throw new InvalidOperationException(
                    $"vJoy device {_feeder.DeviceId} has no {HidUsage.Name(usage)} axis. " +
                    "Enable it in vJoyConf, or point the config at an axis that exists.");
            _axisRange[usage] = (min, max);
        }

        // Buttons as axes (Input.ButtonAxes). Never fatal: a missing axis
        // only drops that mapping, with a hint, because the default (B on RX)
        // applies to every config that does not say otherwise.
        var mainAxes = new[] { _steeringAxis, _throttleAxis, _brakeAxis, _combinedAxis };
        var resolved = ButtonAxes.Resolve(config.Input.ButtonAxes, out var problems);
        foreach (var map in resolved)
        {
            if (Array.IndexOf(mainAxes, map.Usage) >= 0)
            {
                problems.Add($"{map}: {HidUsage.Name(map.Usage)} already carries steering or a pedal; skipped");
                continue;
            }
            if (!_feeder.CheckAxis(map.Usage, out int min, out int max))
            {
                problems.Add($"{map}: vJoy device {_feeder.DeviceId} has no {HidUsage.Name(map.Usage)} axis; skipped. " +
                             $"Add it with: vJoyConfig {_feeder.DeviceId} -f -a x y z rx ry -b 16 -p 1 -e all");
                continue;
            }
            _axisRange[map.Usage] = (min, max);
            _buttonAxes.Add((map, new ButtonAxisRamp(config.Input.ButtonAxisRampMs)));
        }
        _buttonAxisProblems.AddRange(problems);
    }

    /// <summary>Button-axes in use, for the run header.</summary>
    public string ButtonAxesDescription =>
        ButtonAxes.Describe(_buttonAxes.Select(b => b.Map), _config.Input.ButtonAxisRampMs);

    /// <summary>Input.ButtonAxes entries that were skipped, and why.</summary>
    public IReadOnlyList<string> ButtonAxisProblems => _buttonAxisProblems;

    public FfbEngine Engine => _engine;

    private static uint ResolveAxis(string name, string settingName)
    {
        if (!HidUsage.TryParse(name, out uint usage))
            throw new InvalidOperationException(
                $"{settingName}: '{name}' is not an axis name. Use X, Y, Z, RX, RY, RZ, SL0, SL1 or none.");
        return usage;
    }

    public void Run(CancellationToken token)
    {
        double tickMs = 1000.0 / _config.PollHz;
        double ffbIntervalMs = 1000.0 / _config.Ffb.UpdateHz;
        double nextTickMs = _clock.Elapsed.TotalMilliseconds;

        using var _ = new HighResolutionTimerScope();

        bool wasConnected = true;
        while (!token.IsCancellationRequested)
        {
            double nowMs = _clock.Elapsed.TotalMilliseconds;

            if (_backend.TryRead(out var report))
            {
                if (!wasConnected)
                {
                    Out.Line("Wheel reporting.");
                    wasConnected = true;
                }

                FeedControls(report, nowMs);
                if (_kicks?.OnButtons(_buttons.State, nowMs, report.SteeringNormalized) is { } paddleUp)
                    Out.Line($"  kick {(paddleUp ? "up" : "down")} (paddle)");

                if (nowMs >= _nextFfbMs)
                {
                    _nextFfbMs = nowMs + ffbIntervalMs;
                    var motion = Motion(report, nowMs);
                    double torque = _engine.ComputeTorque(motion, nowMs);
                    long updatesBefore = _wheelEffects?.Updates ?? 0;
                    if (_engine.NativeConditionsActive && _wheelEffects is not null)
                    {
                        var n = _engine.NativeConditions;
                        _wheelEffects.SetNativeConditions(n[0], n[1], n[2], n[3]);
                    }
                    if (_engine.ConsoleActive && _wheelEffects is not null)
                    {
                        if (_config.Ffb.ConsoleSpringSource != ConsoleSpringSource.Autocentre)
                            _wheelEffects.SetHybridSpring(_engine.ConsoleSpring);
                        if (_config.Ffb.ConsoleSpringSource != ConsoleSpringSource.Effect)
                            SendAutocentreGain(_engine.ConsoleAutocentreGain);
                        WatchLearning(nowMs);
                    }
                    if (_engine.HybridActive && _wheelEffects is not null)
                    {
                        _wheelEffects.SetHybridSpring(_engine.HybridSpring);
                        WatchTrackRate();
                        if (!_safetyLogged && _engine.HybridSafetyTrip is { } trip)
                        {
                            _safetyLogged = true;
                            Out.Line($"  SAFETY: spring runaway - {trip}. The on-wheel spring is off and the game's force " +
                                     "goes through the constant effect (Direct) for the rest of this session. " +
                                     "Check the spring's sign with: WheelBridge spring 0.3 6000 0.5");
                        }
                    }
                    if (_telemetry is not null && _telemetryEffects is not null)
                    {
                        var sample = _telemetry.Current?.Sample;
                        var shift = _telemetryEffects.Update(sample, nowMs);
                        if (_kicks is not null)
                        {
                            // Telemetry knows the real gear (automatics too): it
                            // fires the kick, and the paddles alone do not.
                            _kicks.SuppressPaddles = _telemetryEffects.ReportsGears;
                            if (shift is { } gs && _config.Ffb.ShiftKick)
                            {
                                _kicks.Shift(gs.Up, nowMs, motion.Position);
                                Out.Line($"  {gs.LogText}");
                            }
                        }
                        (_backend as RawBackend)?.SetTelemetryRumble(TelemetryEffects.Rumble(sample, _config.Telemetry));
                        if (_speedWeight is not null)
                        {
                            // Power steering: lighter floor and damper at low speed.
                            bool publish = _speedWeight.Update(sample?.SpeedKmh, nowMs);
                            _engine.ConsoleBaseScale = _speedWeight.Factor;
                            if (publish)
                                _wheelEffects?.SetWheelDamperScale(_speedWeight.DamperScale);
                        }
                    }
                    if (_kicks is not null)
                    {
                        // One-shot jolts, added after the engine: outside its
                        // rise and slew limits and the lead.
                        _kicks.OnGameForce(_engine.LastGameTorque, nowMs);
                        torque = Math.Clamp(torque + _kicks.Force(nowMs), -1.0, 1.0);
                        var (kickSmall, kickBig) = _kicks.Rumble(nowMs);
                        (_backend as RawBackend)?.SetKickRumble(kickSmall, kickBig);
                    }
                    _backend.SetForce(NoForce ? 0.0 : torque);
                    if (_latency is not null)
                        SampleLatency(motion.Position, updatesBefore);

                    // Texture on the rumble motors, alongside the steering
                    // torque (raw Effect mode only; elsewhere the rumble
                    // channels already carry the torque).
                    if ((_rumbleTexture || _forwardRumble || _kicks is not null || _telemetry is not null) && _backend is RawBackend { EffectOutput: not null } raw)
                    {
                        var (small, big) = _engine.Rumble;
                        raw.SetRumble(small, big);
                    }
                }
            }
            else if (wasConnected)
            {
                wasConnected = false;
                Out.Line(_backend.LinkState == WheelLinkState.Disconnected
                    ? "Wheel disconnected - waiting for it to come back."
                    : "Waiting for the wheel's first report - it only reports changes, so tap a pedal.");
                // Keep the game's effects: vJoy (what the game talks to) never
                // went away, so the game will not re-upload them. Wiping them here
                // left the wheel with no force after any wheel drop-out until the
                // game restarted. The wheel-side motor setup redoes itself.
                _buttons.Reset();
                _lead.Reset();
                _kicks?.Reset();
                (_backend as RawBackend)?.SetKickRumble(0, 0);
                // A handbrake must not stay pulled while the wheel is away.
                foreach (var (map, ramp) in _buttonAxes)
                {
                    ramp.Reset();
                    _feeder.SetAxis(map.Usage, _axisRange[map.Usage].Min);
                }
                SubmitPad(PadReport.Neutral);   // let go of everything while the wheel is away
                _lastMotionMs = 0;
                _lastVelocity = 0;
            }

            if (_latency is not null && nowMs >= _nextLatencyLineMs)
            {
                _nextLatencyLineMs = nowMs + 1000;
                Out.Line("  " + _latency.SummaryLine(ffbIntervalMs));
                if (_backend is RawBackend { } stats && stats.TakeOutputStats(nowMs - _lastStatsMs) is { } outLine)
                    Out.Line("  " + outLine);
                _lastStatsMs = nowMs;
            }

            _frames++;
            if (_config.ShowStatusLine && _frames % 25 == 0)
                DrawStatus();
            if (_frames % 250 == 0 && _backend is RawBackend stallCheck && stallCheck.TakeInputStallHint() is { } hint)
            {
                Out.Line(hint);
            }
            if (_backend is RawBackend silent)
                RecoverSilentWheel(silent, nowMs);

            nextTickMs += tickMs;
            double sleepMs = nextTickMs - _clock.Elapsed.TotalMilliseconds;
            if (sleepMs > 1.5)
                Thread.Sleep((int)(sleepMs - 1));
            else if (sleepMs <= 0)
                nextTickMs = _clock.Elapsed.TotalMilliseconds;  // fell behind: resync
            else
                Thread.SpinWait(200);
        }

        _backend.StopForce();
    }

    private void FeedControls(in WheelReport report, double nowMs)
    {
        // Input.SteerLeadMs: the game gets the steering predicted ahead, so
        // its force is for where the rim will be when the force arrives.
        bool newReport = report.Sequence != _leadSequence;
        _leadSequence = report.Sequence;
        double steering = _lead.Update(report.SteeringNormalized, nowMs, newReport);
        // Input.SteerCurve: softer response around the centre, for vJoy only.
        // The force path (Hybrid fit, conditions) uses the raw rim position.
        steering = SteeringCurve.Apply(steering, _config.Input.SteerCurve, _config.Input.SteerCurveMix);
        _smoothedSteering = AxisShaping.Smooth(_smoothedSteering, steering, _config.Steering.Smoothing);

        if (_steeringAxis != 0)
        {
            double shaped = AxisShaping.ShapeBipolar(_smoothedSteering, _config.Steering);
            var range = _axisRange[_steeringAxis];
            _feeder.SetAxis(_steeringAxis, AxisShaping.ToAxisBipolar(shaped, range.Min, range.Max));
        }
        if (_latency is not null && report.Sequence != _latencySequence && _backend is RawBackend arrived)
        {
            _latencySequence = report.Sequence;
            double arrival = arrived.LatestArrivalMs;
            if (arrival > 0)
                _latency.InputPath.Add(LatencyProbe.NowMs - arrival);
        }

        double throttle = AxisShaping.ShapeUnipolar(report.Accelerator / 255.0, _config.Throttle);
        double brake = AxisShaping.ShapeUnipolar(report.Brake / 255.0, _config.Brake);

        if (_throttleAxis != 0)
        {
            var r = _axisRange[_throttleAxis];
            _feeder.SetAxis(_throttleAxis, AxisShaping.ToAxisUnipolar(throttle, r.Min, r.Max));
        }
        if (_brakeAxis != 0)
        {
            var r = _axisRange[_brakeAxis];
            _feeder.SetAxis(_brakeAxis, AxisShaping.ToAxisUnipolar(brake, r.Min, r.Max));
        }
        if (_combinedAxis != 0)
        {
            var r = _axisRange[_combinedAxis];
            _feeder.SetAxis(_combinedAxis, AxisShaping.ToAxisBipolar(throttle - brake, r.Min, r.Max));
        }

        var debounced = report;
        debounced.Buttons = _buttons.Update(report.Buttons, nowMs);
        if (_config.Verbose && debounced.Buttons != _lastLoggedButtons)
        {
            Out.Line($"  buttons {debounced.Buttons:X4} (raw {report.Buttons:X4})");
            _lastLoggedButtons = debounced.Buttons;
        }
        FeedButtons(debounced);
        FeedButtonAxes(debounced.Buttons, nowMs);
        FeedPad(debounced, nowMs);
    }

    private void FeedButtonAxes(ushort buttons, double nowMs)
    {
        foreach (var (map, ramp) in _buttonAxes)
        {
            double level = ramp.Update((buttons & map.Bits) != 0, nowMs);
            var r = _axisRange[map.Usage];
            _feeder.SetAxis(map.Usage, AxisShaping.ToAxisUnipolar(level, r.Min, r.Max));
        }
    }

    /// <summary>
    /// The virtual pad: the toggle chord, then the mapped report, submitted
    /// only when it changes (a wheel at rest costs nothing; a moving wheel in
    /// Full mode at most one submit per loop tick).
    /// </summary>
    private void FeedPad(in WheelReport report, double nowMs)
    {
        if (_pad is null)
            return;

        if (_config.Pad.ToggleChord && _padToggle.Update(report.Buttons, nowMs))
        {
            _padEnabled = !_padEnabled;
            if (!_padEnabled && _forwardRumble && _backend is RawBackend raw)
                raw.SetExternalRumble(0, 0);
            Out.Line(_padEnabled
                ? $"Virtual Xbox 360 controller ON ({_config.Pad.Mode}). Back+Start for {_config.Pad.ToggleHoldMs} ms to switch it off."
                : "Virtual Xbox 360 controller OFF (neutral). Back+Start again to switch it back on.");
        }

        var padReport = PadMapper.Map(report, _config.Pad.Mode, _padEnabled, _config.Pad.ToggleChord, _padButtonMask);
        if (_padRumbleLog is { } log)
            log.Input = new PadRumbleLog.InputSnapshot(report.SteeringNormalized, report.Accelerator, report.Brake, padReport.LeftThumbX, report.Buttons);
        SubmitPad(padReport);
    }

    private void SubmitPad(in PadReport padReport)
    {
        if (_pad is null || _lastPadReport == padReport)
            return;
        try
        {
            _pad.Submit(padReport);
            _lastPadReport = padReport;
        }
        catch (Exception ex)
        {
            // Never take the bridge down for the pad.
            Out.Line($"Virtual Xbox 360 controller stopped ({ex.GetType().Name}: {ex.Message}); carrying on without it.");
            try { _pad.Dispose(); } catch { }
            _pad = null;
        }
    }

    /// <summary>
    /// Button numbering matches the order the wheel's controls are usually
    /// listed in game menus: face buttons, shoulders/paddles, then the rest.
    /// </summary>
    private void FeedButtons(in WheelReport report)
    {
        _feeder.SetButton(1, report.IsDown(XInputButton.A));
        _feeder.SetButton(2, report.IsDown(XInputButton.B));
        _feeder.SetButton(3, report.IsDown(XInputButton.X));
        _feeder.SetButton(4, report.IsDown(XInputButton.Y));
        _feeder.SetButton(5, report.IsDown(XInputButton.LeftShoulder));   // left paddle
        _feeder.SetButton(6, report.IsDown(XInputButton.RightShoulder));  // right paddle
        _feeder.SetButton(7, report.IsDown(XInputButton.Back));
        _feeder.SetButton(8, report.IsDown(XInputButton.Start));
        _feeder.SetButton(9, report.IsDown(XInputButton.LeftThumb));
        _feeder.SetButton(10, report.IsDown(XInputButton.RightThumb));
        _feeder.SetButton(11, report.IsDown(XInputButton.Guide));

        // The D-pad goes to the POV hat when the device has one, and to
        // buttons 12-15 as well so it can always be bound to something.
        _feeder.SetButton(12, report.IsDown(XInputButton.DPadUp));
        _feeder.SetButton(13, report.IsDown(XInputButton.DPadRight));
        _feeder.SetButton(14, report.IsDown(XInputButton.DPadDown));
        _feeder.SetButton(15, report.IsDown(XInputButton.DPadLeft));

        int pov = -1;
        if (report.IsDown(XInputButton.DPadUp)) pov = 0;
        else if (report.IsDown(XInputButton.DPadRight)) pov = 1;
        else if (report.IsDown(XInputButton.DPadDown)) pov = 2;
        else if (report.IsDown(XInputButton.DPadLeft)) pov = 3;
        _feeder.SetPov(pov);
    }

    /// <summary>
    /// Differentiates the steering position so spring, damper, inertia and
    /// friction effects have something to work against.
    /// </summary>
    /// <remarks>
    /// Reports arrive only when a control changes, so the position held
    /// between reports is the real position, not a gap. Velocity is taken
    /// between consecutive reports (by sequence number, over the real time
    /// between them) rather than per FFB tick, which would read a held value
    /// as "stopped" and the next report as a spike.
    /// </remarks>
    private WheelMotion Motion(in WheelReport report, double nowMs)
    {
        double position = report.SteeringNormalized;
        double velocity = _lastVelocity;
        double acceleration = 0;

        if (_lastMotionMs <= 0)
        {
            velocity = 0;
            _lastPosition = position;
            _lastMotionSequence = report.Sequence;
            _lastMotionMs = nowMs;
        }
        else if (report.Sequence != _lastMotionSequence)
        {
            double dt = (nowMs - _lastMotionMs) / 1000.0;
            if (dt > 1e-4)
            {
                velocity = (position - _lastPosition) / dt;
                acceleration = (velocity - _lastVelocity) / dt;

                // The position is quantised, so raw differences are noisy; a light
                // filter keeps damper and inertia from chattering.
                velocity = AxisShaping.Smooth(_lastVelocity, velocity, 0.6);
            }
            _lastPosition = position;
            _lastMotionSequence = report.Sequence;
            _lastMotionMs = nowMs;
        }
        else if (nowMs - _lastMotionMs > StationaryAfterMs)
        {
            velocity = AxisShaping.Smooth(_lastVelocity, 0, 0.6);
        }

        _lastVelocity = velocity;

        return new WheelMotion { Position = position, Velocity = velocity, Acceleration = acceleration };
    }

    /// <summary>
    /// Present but no input while the game is already driving force feedback
    /// (a bridge restart under a running game): one gentle re-init, then the
    /// power-cycle hint if that did not help. See SilentWheelRecovery.
    /// </summary>
    private void RecoverSilentWheel(RawBackend raw, double nowMs)
    {
        var link = raw.LinkState;
        switch (_recovery.Update(link == WheelLinkState.AwaitingReport, link == WheelLinkState.Reporting,
                                 _engine.PacketCount > 0, nowMs))
        {
            case SilentWheelRecovery.Step.Reinit:
                Log($"The wheel is connected but has sent no input for {SilentWheelRecovery.ReinitAfterMs / 1000:0} s " +
                    "while the game is sending force feedback. Trying a gentle re-init: " + raw.GentleReinit() + ".");
                break;
            case SilentWheelRecovery.Step.Hint:
                raw.SuppressInputStallHint();
                Out.Line(InputStallDetector.Hint +
                    " (The re-init did not help. If you simply haven't touched the wheel or pedals, ignore this.)");
                break;
            case SilentWheelRecovery.Step.Recovered:
                Log("Input is back after the re-init. (If you also moved the wheel just then, it may simply have been idle.)");
                break;
        }
    }

    private void DrawStatus()
    {
        if (!_backend.TryRead(out var report))
            return;

        var status = _engine.Status;
        string bar = Meter(report.SteeringNormalized);
        string force = Meter(status.Torque);

        Out.Status($"steer {bar} {report.SteeringNormalized,6:+0.00;-0.00} | " +
                      $"thr {report.Accelerator,3} brk {report.Brake,3} btn {_buttons.State:X4} | " +
                      $"force {force} {status.Torque,6:+0.00;-0.00} | " +
                      (_backend is RawBackend { EffectOutput: { } fx } raw
                          ? $"mm {fx.LastMagnitude,4} " +
                            (_rumbleTexture ? $"rmb {raw.LastRumble.Small,3}/{raw.LastRumble.Big,3} " : "")
                          : "") +
                      (_engine.HybridActive ? HybridStatusText(_engine.Hybrid) : "") +
                      (_telemetry?.Current is { } tel ? TelemetryEffects.StatusText(tel.Provider.Name, tel.Sample) : "") +
                      (_speedWeight?.SpeedKmh is { } spd ? SpeedWeight.StatusText(spd, _speedWeight.Factor) : "") +
                      (_engine.ConsoleActive ? ConsoleForce.StatusText(_engine.ConsoleKs, _config.Ffb.ConsoleSpringSource,
                          _config.Ffb.ConsoleAutoGain ? _engine.ConsoleScale : null,
                          _config.Ffb.ConsoleSpringSource == ConsoleSpringSource.Effect ? null : _engine.ConsoleGainStepsPerSecond,
                          _config.Ffb.ConsoleSpringCentreLead > 0 ? _engine.ConsoleLead : null) : "") +
                      (_backend is RawBackend counted ? $"out {counted.PacketsPerSecond(LatencyProbe.NowMs),3:0}/s " : "") +
                      $"fx {status.ActiveEffects}/{status.AllocatedEffects} " +
                      $"upd {_engine.ParameterReportsPerSecond,3:0}/s " +
                      (_pad is null ? "" : _padEnabled ? "pad on " : "pad off ") +
                      $"pkts {_engine.PacketCount}   ");
    }

    private long _rejectionsSeen;

    // Ffb.ConsoleAutoGain: per game, stored in learned.json.
    private readonly LearnedStore? _learned;
    private long _effectSetSeen = -1;
    private string? _game;
    private double _nextLearnSaveMs;

    /// <summary>
    /// A new effect set from the game (a new car or session), or effects
    /// already loaded when the bridge started: find the game and start from
    /// what was learned for it. Saves the estimate once a minute.
    /// </summary>
    private void WatchLearning(double nowMs)
    {
        if (_learned is null || !_config.Ffb.ConsoleAutoGain)
            return;
        long generation = _engine.EffectSetGeneration;
        bool loaded = _engine.Status.AllocatedEffects > 0;
        if (generation != _effectSetSeen && (generation > 0 || loaded))
        {
            _effectSetSeen = generation;
            SaveLearned();
            _game = ForegroundProcess.GameName();
            double p95 = _learned.Get(_game) ?? LoadScale.Prior;
            _engine.ConsoleRelearn(p95);
            Out.Line($"  Console auto-gain: {_game}, starting from p95 {p95:0.00} " +
                     $"({(_learned.Get(_game) is null ? "the prior" : "learned before")}); relearning for a minute.");
        }
        if (nowMs >= _nextLearnSaveMs)
        {
            _nextLearnSaveMs = nowMs + 60_000;
            SaveLearned();
        }
    }

    private void SaveLearned()
    {
        if (_learned is null || _game is null)
            return;
        _learned.Set(_game, _engine.ConsoleScale.P95);
        string? error = _learned.TrySave();
        if (error is not null)
            Out.Line($"  Could not save {_learned.Path}: {error}");
    }
    private readonly KickEffects? _kicks;
    private readonly TelemetryHub? _telemetry;
    private readonly TelemetryEffects? _telemetryEffects;
    private readonly SpeedWeight? _speedWeight;

    /// <summary>For the header: the telemetry providers, or why there are none.</summary>
    public string TelemetryDescription => _telemetry?.Description
        ?? (_config.Telemetry.Enabled ? "off (needs raw effect mode)" : "off (Telemetry.Enabled false)");
    private byte? _autocentreSent;
    private long _autocentreSetups = -1;

    /// <summary>
    /// Console, source Autocentre: the device gain byte, only on change (the
    /// engine already limits it to 10 a second), and again after the wheel's
    /// setup, which sends the configured gain.
    /// </summary>
    private void SendAutocentreGain(byte? gain)
    {
        if (gain is not { } b || _backend is not RawBackend raw || _wheelEffects is null)
            return;
        if (_wheelEffects.Setups == 0)
            return;   // before the first setup: it would be overwritten
        if (_autocentreSetups != _wheelEffects.Setups)
        {
            _autocentreSetups = _wheelEffects.Setups;
            _autocentreSent = null;
        }
        if (b == _autocentreSent)
            return;
        raw.SendRawPacket(WheelProtocol.DeviceControl(b));
        _autocentreSent = b;
    }
    private readonly SteeringPredictor _lead;
    private uint _leadSequence;

    // run --latency
    private LatencyProbe? _latency;
    private double _nextLatencyLineMs, _lastStatsMs;
    private uint _latencySequence;
    private double _latencyLastPosition = double.NaN, _latencyLastGameTorque;

    /// <summary>
    /// run --latency: measure the bridge's stages and print a summary line
    /// once a second (raw backend; on XInput only the loop estimate).
    /// </summary>
    public void EnableLatency()
    {
        _latency = new LatencyProbe();
        if (_backend is RawBackend raw)
            raw.Latency = _latency;
    }

    private void SampleLatency(double position, long updatesBefore)
    {
        // 2. vJoy constant update -> its 08 01 packet. An update that asked
        // for the magnitude already on the wheel produces no packet, so it
        // is dropped rather than counted until the next change.
        double pending = _engine.ConstantPendingMs;
        if (!double.IsNaN(pending) && _wheelEffects is not null)
        {
            if (_wheelEffects.Updates > updatesBefore)
            {
                _latency!.OutputPath.Add(_clock.Elapsed.TotalMilliseconds - pending);
                _engine.ClearConstantPending();
            }
            else if (_wheelEffects.LastRequested == _wheelEffects.LastMagnitude)
            {
                _engine.ClearConstantPending();
            }
        }

        // Loop: steering change against game force change, per FFB tick.
        double game = _engine.LastGameTorque;
        if (!double.IsNaN(_latencyLastPosition))
            _latency!.Loop.Add(position - _latencyLastPosition, game - _latencyLastGameTorque);
        _latencyLastPosition = position;
        _latencyLastGameTorque = game;
    }
    private bool _safetyLogged;

    /// <summary>
    /// Track sends spring blocks at up to 50 Hz. If the wheel starts
    /// rejecting blocks, fall back to 25 Hz for the rest of the session.
    /// </summary>
    private void WatchTrackRate()
    {
        long rejections = _wheelEffects!.Rejections;
        if (rejections > _rejectionsSeen && _config.Ffb.HybridStyle == HybridStyle.Track && _engine.HybridTrackUpdateHz > 25.5)
        {
            _engine.HybridTrackUpdateHz = 25;
            Out.Line($"  The wheel rejected an effect block at {_config.Ffb.HybridTrackUpdateHz:0} spring updates/s; " +
                     "dropping to 25/s for this session (set Ffb.HybridTrackUpdateHz 25 to start there).");
        }
        _rejectionsSeen = rejections;
    }

    /// <summary>k, centre, offset, effective coefficient, residual constant force and the spring byte sent: "k 3.9 c0 +0.02 d 0.10 keff 1.12 res +0.10 spr 127".</summary>
    internal static string HybridStatusText(in HybridStatus h) => h.SafetyOff
        ? "SPRING OFF (safety trip, Direct) | "
        : h.Track
        ? $"ks {h.Ks,4:0.00} c {h.Centre,5:+0.00;-0.00} tau {h.Tau,5:+0.00;-0.00} spr {h.SpringCoefficient,3} | "
        :
        $"k {h.K,4:0.0}{(h.FitAccepted ? " " : "*")}c0 {h.Theta0,5:+0.00;-0.00} d {h.Offset,4:0.00} keff {h.KEff,4:0.00} " +
        $"res {h.Residual,5:+0.00;-0.00} " +
        $"spr {h.SpringCoefficient,3}{(h.Fade < 0.999 ? $"~{h.Fade:0.0}" : "")} | ";

    private static string Meter(double value)
    {
        const int half = 10;
        int position = (int)Math.Round(Math.Clamp(value, -1, 1) * half);
        var cells = new char[half * 2 + 1];
        Array.Fill(cells, '-');
        cells[half] = '|';
        cells[Math.Clamp(half + position, 0, cells.Length - 1)] = '#';
        return new string(cells);
    }

    private static void Log(string message)
    {
        Out.Line($"  {message}");
    }

    public void Dispose()
    {
        if (_pad is not null)
        {
            try { _pad.Submit(PadReport.Neutral); } catch { }
        }
        _padRumbleLog?.Dispose();
        _telemetry?.Dispose();
        SaveLearned();
        _ffbBridge.Dispose();
    }

    /// <summary>
    /// Raises the system timer resolution for the life of the run loop, so
    /// Thread.Sleep can actually pace a 250 Hz loop.
    /// </summary>
    private sealed class HighResolutionTimerScope : IDisposable
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint ms);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint ms);

        private readonly bool _raised;

        public HighResolutionTimerScope() => _raised = TimeBeginPeriod(1) == 0;

        public void Dispose()
        {
            if (_raised)
                TimeEndPeriod(1);
        }
    }
}
