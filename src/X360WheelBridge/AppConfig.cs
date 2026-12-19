using System.Text.Json;
using System.Text.Json.Serialization;

namespace X360WheelBridge;

public enum FfbOutputMode
{
    /// <summary>
    /// Torque sign picks the motor: left motor for one direction, right motor
    /// for the other. This is the mapping to use if the wheel's force feedback
    /// motor responds to the XInput vibration channels directionally.
    /// </summary>
    Bidirectional,

    /// <summary>Magnitude only, always on the left (low-frequency) motor.</summary>
    LeftMotorOnly,

    /// <summary>Magnitude only, always on the right (high-frequency) motor.</summary>
    RightMotorOnly,

    /// <summary>Magnitude only, both motors together. Pure rumble feedback.</summary>
    BothMotors,
}

/// <summary>How the raw backend turns torque into something the wheel feels.</summary>
public enum RawForceMode
{
    /// <summary>
    /// Real steering torque: one constant-force effect uploaded to the wheel
    /// and updated live (docs/PROTOCOL.md section 4.0). The default.
    /// </summary>
    Effect,

    /// <summary>
    /// The old path: torque mapped onto the two rumble channels of
    /// <see cref="FfbConfig.RawForcePacket"/>. Vibration only on this wheel.
    /// </summary>
    RumblePacket,
}

/// <summary>Whether texture also drives the wheel's two rumble motors.</summary>
/// <summary>How the game's force reaches the wheel (Ffb.Mode).</summary>
public enum FfbMode
{
    /// <summary>All of it through the constant effect.</summary>
    Direct,

    /// <summary>Centring as an on-wheel spring, the rest through the constant effect.</summary>
    Hybrid,

    /// <summary>
    /// As the Xbox 360 did (Forza 2 in Xenia sends only magnitudes): the
    /// game's |force| sets the strength of a centring spring on the wheel,
    /// centre 0, sign ignored; no constant force by default.
    /// </summary>
    Console,
}

/// <summary>What plays Console mode's centring spring (Ffb.ConsoleSpringSource).</summary>
public enum ConsoleSpringSource
{
    /// <summary>A spring condition effect at index 7, coefficient ks x 7F.</summary>
    Effect,

    /// <summary>The wheel's built-in autocentre, strength through device gain 0x40 | n.</summary>
    Autocentre,

    /// <summary>
    /// The spring effects at full strength, created once; the strength is the
    /// device gain 0x40 | n (one tiny packet per change). The gain scales
    /// every force on the wheel: dampers, friction, autocentre too.
    /// </summary>
    DeviceGain,
}

/// <summary>How Hybrid mode builds its on-wheel spring (Ffb.HybridStyle).</summary>
public enum HybridStyle
{
    /// <summary>A linear spring whose centre follows so it gives the game's torque at the rim.</summary>
    Track,

    /// <summary>An online fit of the game's centring law, played as the spring.</summary>
    Fit,
}

public enum RumbleMode
{
    /// <summary>Rumble motors stay silent; everything goes to the steering motor.</summary>
    Off,

    /// <summary>
    /// Raw + Effect mode: only high-frequency periodic effects and short
    /// impacts drive the rumble motors.
    /// </summary>
    Texture,

    /// <summary>
    /// Texture plus texture taken from the game's force signal itself (fast
    /// changes in a constant force: kerbs, road noise, bumps). The louder
    /// of the two wins. For games such as Assetto Corsa EVO that use one
    /// constant force for everything. The default.
    /// </summary>
    Auto,
}

public enum WheelBackendKind
{
    /// <summary>
    /// Read and write through Windows' in-box XInput driver. Plug and play,
    /// but the only output channel is the two vibration motors.
    /// </summary>
    XInput,

    /// <summary>
    /// Talk to the wireless receiver directly over WinUSB. Requires rebinding
    /// the receiver away from xusb22, and in exchange allows arbitrary output
    /// packets - the only way to reach a force command that XInput does not
    /// expose.
    /// </summary>
    Raw,

    /// <summary>Use Raw if a WinUSB-bound receiver is present, else XInput.</summary>
    Auto,
}

public sealed class SteeringConfig
{
    /// <summary>Centre deadzone as a percentage of full lock. Wheels normally want 0.</summary>
    public double DeadzonePercent { get; set; } = 0.0;

    /// <summary>Fraction of the physical range that reaches full output. 100 = use it all.</summary>
    public double SaturationPercent { get; set; } = 100.0;

    /// <summary>1.0 is linear. &gt;1 softens the centre, &lt;1 sharpens it.</summary>
    public double Linearity { get; set; } = 1.0;

    /// <summary>0 disables smoothing. 0.0-0.95, exponential moving average factor.</summary>
    public double Smoothing { get; set; } = 0.0;

    public bool Invert { get; set; } = false;
}

public sealed class PedalConfig
{
    public double DeadzonePercent { get; set; } = 0.0;
    public double SaturationPercent { get; set; } = 100.0;
    public bool Invert { get; set; } = false;
}

public sealed class FfbConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Master multiplier applied after every per-effect gain.</summary>
    public double OverallGain { get; set; } = 1.0;

    public double ConstantGain { get; set; } = 1.0;
    public double RampGain { get; set; } = 1.0;
    public double PeriodicGain { get; set; } = 1.0;
    public double SpringGain { get; set; } = 1.0;
    public double DamperGain { get; set; } = 1.0;
    public double InertiaGain { get; set; } = 1.0;
    public double FrictionGain { get; set; } = 1.0;

    /// <summary>
    /// Smallest non-zero output, as a percentage of full scale. Raise this if
    /// small forces do nothing because the motor cannot overcome its own
    /// stiction. Applied only when the computed torque is non-zero.
    /// </summary>
    public double MinForcePercent { get; set; } = 0.0;

    /// <summary>Clamp on the output magnitude, as a percentage of full scale.</summary>
    public double MaxForcePercent { get; set; } = 100.0;

    /// <summary>Flip the sign of every computed force.</summary>
    public bool InvertForce { get; set; } = false;

    public FfbOutputMode OutputMode { get; set; } = FfbOutputMode.Bidirectional;

    /// <summary>Exchange the two motor channels in Bidirectional mode.</summary>
    public bool SwapMotors { get; set; } = false;

    /// <summary>
    /// How often vibration packets are pushed to the wheel. The wireless link
    /// will not usefully carry much more than this.
    /// </summary>
    public double UpdateHz { get; set; } = 200.0;

    /// <summary>
    /// Do not resend an unchanged value more often than this. Keeps the
    /// wireless link quiet while a constant force is held.
    /// </summary>
    public int ResendIntervalMs { get; set; } = 250;

    /// <summary>
    /// Synthetic centring spring applied when no game effect is playing, as a
    /// fraction of full scale per unit of steering displacement. 0 disables it.
    /// </summary>
    public double IdleSpringGain { get; set; } = 0.0;

    /// <summary>
    /// Low-pass filter on the final torque, 0 (off) to 0.95. Takes the edge off
    /// the 8-bit output resolution.
    /// </summary>
    public double OutputSmoothing { get; set; } = 0.0;

    /// <summary>
    /// Bridge-side damper, added to whatever the game asks for: a torque of
    /// -BridgeDamping x steering velocity, where velocity is in position
    /// units per second (1.0 = centre to full lock in one second). 0.15 gives
    /// about 0.3 of full torque resisting a brisk 2 units/s correction. It is
    /// the friction a real wheel has and this one lacks: without it a strong
    /// centring force from the game overshoots, and the game's correction
    /// overshoots back (a limit cycle). 0 turns it off.
    ///
    /// Not set (null): 0 when <see cref="WheelDamper"/> runs on the wheel
    /// (raw effect mode), else <see cref="DefaultBridgeDamping"/>. This damper
    /// acts through the whole input-game-output loop, so it arrives late; the
    /// wheel's own damper does not.
    /// </summary>
    public double? BridgeDamping { get; set; }

    public const double DefaultBridgeDamping = 0.15;

    /// <summary>
    /// Damper effect played by the wheel itself (raw effect mode): created
    /// alongside the constant force and kept running all session. The wheel
    /// computes it from its own speed, so unlike BridgeDamping it adds no
    /// loop delay and can stop the hands-off oscillation. 0..1 (coefficient
    /// 127 at 1.0); 0 turns it off. Bench measurements [x360tw] found the
    /// wheel's damper weak even at full, so 0.5-1.0 may be needed.
    /// Not set (null): 1.0 in Hybrid (on hardware, 1.0 clearly helped),
    /// else 0.3. See <see cref="WheelDamperInUse"/>.
    /// </summary>
    public double? WheelDamper { get; set; }

    /// <summary>
    /// Copies of the on-wheel damper (1-3; indexes 2, 9, 10), all with the
    /// same block. If the wheel sums effects, the damping adds up past what
    /// one effect's coefficient 7F gives. Unverified on hardware.
    /// </summary>
    public int WheelDamperCount { get; set; } = 2;

    /// <summary>
    /// Console (sources Effect, DeviceGain): copies of the centring spring
    /// (1-3 on indexes 7, 11, 12; up to 4, adding 13, when KeepWheelAutocentre
    /// is false), updated together. Each copy's update rate is divided by
    /// the count, to stay within the packet budget. Unverified on hardware.
    /// </summary>
    public int ConsoleSpringCount { get; set; } = 3;

    /// <summary>The on-wheel damper actually used: <see cref="WheelDamper"/>, or its mode default.</summary>
    public double WheelDamperInUse =>
        WheelDamper ?? (Mode == FfbMode.Direct ? 0.3 : 1.0);

    /// <summary>
    /// Play the game's own condition effects (spring, damper, inertia,
    /// friction) on the wheel instead of computing them on the PC (raw
    /// effect mode). Zero latency for game dampers and springs.
    /// </summary>
    public bool NativeConditions { get; set; } = true;

    /// <summary>
    /// Friction effect played by the wheel itself (raw effect mode), for
    /// weight in the rim, alongside <see cref="WheelDamper"/>. 0..1; 0 turns
    /// it off. [x360tw] measured on-wheel friction as weak.
    /// </summary>
    public double WheelFriction { get; set; } = 0.15;

    /// <summary>
    /// Direct: the game's whole force goes through the constant effect (the
    /// behaviour up to now). Hybrid (raw effect mode only): the game's
    /// centring law is fitted online and played as a spring on the wheel,
    /// with no loop delay; only the rest goes through the constant effect.
    /// See Ffb/HybridForce.cs.
    /// </summary>
    public FfbMode Mode { get; set; } = FfbMode.Console;

    /// <summary>
    /// Hybrid: Fit (default) fits the game's centring law and plays it as an
    /// on-wheel spring. Track (experimental, flawed) moves a linear spring's
    /// centre every tick so it gives the game's torque at the rim's position:
    /// with the force near zero the centre is the rim itself, so nothing
    /// holds the rim, and any outward error in the centre makes it ratchet
    /// to the lock (seen on hardware).
    /// </summary>
    public HybridStyle HybridStyle { get; set; } = HybridStyle.Fit;

    /// <summary>
    /// Sign of the on-wheel spring's centre byte against the steering: +1
    /// (centre 7F = full right lock, the assumption) or -1 (mirrored).
    /// Measure with "WheelBridge spring 0.3 6000 0.5".
    /// </summary>
    public double SpringCentreSign { get; set; } = 1;

    /// <summary>Scale of the centre byte: byte = centre x sign x this x 127. Measure with the spring bench command.</summary>
    public double SpringCentreScale { get; set; } = 1;

    /// <summary>
    /// Added to every on-wheel spring's centre (steering units, +-0.25), to
    /// put it on the wheel's own autocentre centre. Measure with
    /// `WheelBridge centrecheck`. 0 = none.
    /// </summary>
    public double SpringCentreTrim { get; set; } = 0;

    /// <summary>
    /// Hybrid safety: the rim sitting near a lock (|steering| > 0.9) this
    /// long while the game asks the other way, or the spring pushing outward
    /// there, switches the spring off and falls back to Direct for the
    /// session ("SAFETY: spring runaway"). 0 = off.
    /// </summary>
    public double SpringRunawayMs { get; set; } = 300;

    /// <summary>Hybrid Track: stiffness with no game force, 0..1 (1 = 7F). Menus get this much weight.</summary>
    public double HybridTrackBase { get; set; } = 0.1;

    /// <summary>Hybrid Track: stiffness added per unit of smoothed game force; base + this x |force|, capped at 1.</summary>
    public double HybridTrackLoadGain { get; set; } = 1.2;

    /// <summary>Hybrid Track: game force minus what the spring gives, sent as constant force x this. 0 = none.</summary>
    public double HybridTrackResidualGain { get; set; } = 0.0;

    /// <summary>Hybrid Track: spring blocks per second, at most 50; drops to 25 by itself if the wheel rejects blocks.</summary>
    public double HybridTrackUpdateHz { get; set; } = 50.0;

    /// <summary>Hybrid: on-wheel spring coefficient = fitted k x this (capped at 7F). 0 = no spring.</summary>
    public double HybridSpringGain { get; set; } = 1.0;

    /// <summary>
    /// Hybrid: progressive spring. The coefficient is multiplied by
    /// 1 + HybridProgressive x (d / HybridProgressiveRef) ^ HybridProgressiveExp,
    /// d = |steering - fitted centre|, so the rim gets harder to turn the
    /// further it is turned. 0 = a plain linear spring.
    /// </summary>
    public double HybridProgressive { get; set; } = 1.5;

    /// <summary>Hybrid: exponent of the progressive curve (1 = linear growth, 2 = square).</summary>
    public double HybridProgressiveExp { get; set; } = 2.0;

    /// <summary>Hybrid: offset (0..1 of lock) at which the progressive term reaches HybridProgressive.</summary>
    public double HybridProgressiveRef { get; set; } = 0.5;

    /// <summary>
    /// Hybrid: stiffening with load. The coefficient is multiplied by
    /// 1 + HybridLoadGain x the game's smoothed force level (0..1), so a fast,
    /// high-grip corner is stiffer than a slow one. 0 = off.
    /// </summary>
    public double HybridLoadGain { get; set; } = 0.5;

    /// <summary>Hybrid: largest force the on-wheel spring may produce, 0..1 (its saturation bytes).</summary>
    public double HybridSpringSaturation { get; set; } = 1.0;

    /// <summary>Hybrid: scale on the residual (game torque minus the spring's share) sent as constant force.</summary>
    public double HybridResidualGain { get; set; } = 0.5;

    /// <summary>
    /// Hybrid Fit: low-pass corner on the residual, Hz; 0 = off. It was
    /// meant to keep the residual from carrying the 5 Hz loop, but a
    /// one-pole filter at 4 Hz lags 51 degrees (about 28 ms) at 5 Hz, which
    /// adds to the loop delay. Try 0, or 10 and up.
    /// </summary>
    public double HybridResidualHz { get; set; } = 4.0;

    /// <summary>Old name of <see cref="HybridResidualHz"/>, still read from older configs.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? HybridResidualFilterHz { get => null; set { if (value is { } v) HybridResidualHz = v; } }

    /// <summary>Hybrid: the centring fit's memory, ms (a sample's weight falls by e in this time).</summary>
    public double HybridWindowMs { get; set; } = 400;

    /// <summary>Hybrid: the game's torque is fitted against the position this long ago (input latency).</summary>
    public double HybridFitLagMs { get; set; } = 30;

    /// <summary>Hybrid: below this game torque level (smoothed |torque|) the spring fades out: stationary, pits, menus.</summary>
    public double HybridFadeBelow { get; set; } = 0.03;

    /// <summary>Console: spring strength with no game force (0..1).</summary>
    public double ConsoleBase { get; set; } = 0;

    /// <summary>Console: spring strength added per unit of the game's smoothed |force|.</summary>
    public double ConsoleGain { get; set; } = 2.5;

    /// <summary>Console: smoothing of |force| behind the strength, ms (time constant).</summary>
    public double ConsoleSmoothMs { get; set; } = 300;

    /// <summary>Console: a very slow trim of the spring centre toward where the rim sits, ms time constant. 0 = centre fixed at 0.</summary>
    public double ConsoleCentreTrackMs { get; set; } = 0;

    /// <summary>Console: Effect (spring effect at index 7) or Autocentre (the wheel's own, via device gain).</summary>
    public ConsoleSpringSource ConsoleSpringSource { get; set; } = ConsoleSpringSource.Effect;

    /// <summary>Console: share of the game's signed force, high-passed at 3 Hz, sent as constant force (kerbs, snaps). 0 = none.</summary>
    public double ConsoleDirectGain { get; set; } = 0.3;

    /// <summary>
    /// Console: learn the high end of the game's force (about its 95th
    /// percentile) and map it to full spring strength, per game, stored in
    /// %APPDATA%\WheelBridge\learned.json. Off: ConsoleGain is used.
    /// </summary>
    public bool ConsoleAutoGain { get; set; } = true;

    /// <summary>Console: soft-knee deadband on the high-passed force before ConsoleDirectGain; small physics jitter below it is dropped.</summary>
    public double ConsoleDirectDeadband { get; set; } = 0.08;

    /// <summary>Console: pass only the force's change over the last 50 ms (through the deadband) instead of its 3 Hz high-pass.</summary>
    public bool ConsoleDirectChangeOnly { get; set; }

    /// <summary>Console, sources DeviceGain and Autocentre: the device gain's slew limit, full range per second (0 = none).</summary>
    public double ConsoleGainSlewPerSec { get; set; } = 2.0;

    /// <summary>
    /// Console (experimental): a constant push toward centre, this x the
    /// normalised load, faded in between rim 0.03 and 0.08 and gated on the
    /// game's |force| (0 below 0.05, full from 0.15: none on straights or in
    /// menus). From the rim position only, not the game's sign. 0 = off.
    /// </summary>
    public double ConsoleSpringCentreLead { get; set; } = 0.35;

    /// <summary>Console lead: rim position (steering units) where it starts to fade in; below it, none.</summary>
    public double ConsoleLeadFadeFrom { get; set; } = 0.008;

    /// <summary>Console lead: rim position where it is fully in (smoothstep from ConsoleLeadFadeFrom).</summary>
    public double ConsoleLeadFadeTo { get; set; } = 0.035;

    /// <summary>Console lead: how progressive. lead x (|force| / p95)^curve; 1 = linear, higher keeps light corners light.</summary>
    public double ConsoleLeadCurve { get; set; } = 1.5;

    /// <summary>Console, source DeviceGain: the lowest device gain used (0-1), so the dampers and friction never fade far.</summary>
    public double ConsoleGainFloor { get; set; } = 0.35;

    /// <summary>Console: the small rumble motor also follows changes in the game's |force|.</summary>
    public bool ConsoleRumbleFromLoad { get; set; } = false;

    /// <summary>
    /// Hybrid Fit: the game's force must stay below HybridFadeBelow this long,
    /// without a break, before the spring fades (pits, menus). Shorter lulls,
    /// such as braking on a straight, hold the last fit and the spring.
    /// </summary>
    public double HybridIdleMs { get; set; } = 1500;

    /// <summary>Hybrid Fit: the most the spring coefficient may change, counts per second (127 = full). 0 = no limit.</summary>
    public double HybridSpringSlew { get; set; } = 300;

    /// <summary>
    /// Hybrid: clamp the constant force so spring + constant stays within one
    /// effect's full scale, in case the wheel wraps or clips the sum.
    /// </summary>
    public bool HybridLimitSum { get; set; } = true;

    /// <summary>
    /// Raw run: most OUT packets a second, all effects together. On hardware
    /// the bridge sending freely (constant updates up to 125/s, spring blocks,
    /// refreshes, rumble) built a backlog in the receiver: ACKs 30-430 ms late
    /// and the wheel's own input reports slowed to every 40-107 ms. Updates
    /// are merged to the latest value, so a lower cap loses resolution in time,
    /// never adds a backlog. Tune: raise it while `run --latency` shows ACKs
    /// keeping up and input reports at ~8 ms.
    /// </summary>
    public double MaxPacketsPerSecond { get; set; } = 125;

    /// <summary>
    /// Raw run: most packets the wheel answers (PROTOCOL.md 4.0.5) that may be
    /// un-ACKed at once. Bounds the receiver's queue. 0 = no limit.
    /// </summary>
    public int MaxInFlight { get; set; } = 0;

    /// <summary>Raw run: an ACK not back after this long counts as lost and frees its in-flight place.</summary>
    public double AckTimeoutMs { get; set; } = 150;

    /// <summary>
    /// Raw: the on-wheel damper, friction and the game's own conditions are
    /// created with duration 00 (play until stopped, [x360tw]) instead of FF
    /// with a stop + start every 2 s. Fewer packets. The constant force and
    /// the hybrid spring stay finite either way, so a crashed bridge leaves
    /// no push behind.
    /// </summary>
    public bool InfiniteConditions { get; set; } = true;

    /// <summary>
    /// Fastest the output torque may change, in full scale per second, so it
    /// cannot flip from -1 to +1 in one tick. 8 lets a kerb strike through
    /// (0.8 in 100 ms) but stretches a full reversal over 250 ms. 0 turns it
    /// off.
    /// </summary>
    public double MaxSlewPerSecond { get; set; } = 8.0;

    /// <summary>
    /// Most the constant force's magnitude may grow per second (full scale =
    /// 1). Falls are not limited; through a sign change it builds up again
    /// from 0. 3 = full force in about 330 ms, so steering away from centre
    /// meets pressure that builds rather than an instant nudge. 0 = off.
    /// </summary>
    public double ForceRiseLimitPerSecond { get; set; } = 3.0;

    /// <summary>
    /// Output packet the raw backend sends to the receiver, as hex bytes.
    /// {L} and {R} are replaced with the two 8-bit force channels.
    ///
    /// The default is the standard Xbox 360 wireless rumble packet. If
    /// "WheelBridge discover" finds a command that produces real steering torque
    /// on your wheel, it writes that template here.
    /// </summary>
    public string RawForcePacket { get; set; } = "00 01 0F C0 00 {L} {R} 00 00 00 00 00";

    /// <summary>
    /// Raw backend: Effect (real torque through the wheel's force feedback
    /// motor) or RumblePacket (the vibration motors, via RawForcePacket).
    /// The XInput backend can only ever do rumble.
    /// </summary>
    public RawForceMode RawForceMode { get; set; } = RawForceMode.Effect;

    /// <summary>
    /// Raw + Effect: the wheel's own device gain, 64 (0x40, nothing) to 127
    /// (0x7F, full). It scales every force the wheel produces, its built-in
    /// autocentre included. Prefer OverallGain / MaxForcePercent for taste;
    /// this is the hardware ceiling.
    /// </summary>
    public int WheelDeviceGain { get; set; } = 0x7F;

    /// <summary>
    /// Raw + Effect: leave the wheel's built-in centring spring on while the
    /// bridge drives force feedback. Not set: on in Console mode (it adds to
    /// the centring and tested best there), off in Direct and Hybrid, where
    /// the game supplies its own spring and the two fight. It is always
    /// switched back on when the bridge stops.
    /// </summary>
    public bool? KeepWheelAutocentre { get; set; }

    /// <summary>Not set: on in Console mode (tested best on hardware) except with source DeviceGain, off otherwise.</summary>
    public bool KeepWheelAutocentreInUse => KeepWheelAutocentre ?? (Mode == FfbMode.Console && ConsoleSpringSource != ConsoleSpringSource.DeviceGain);

    /// <summary>
    /// The DeviceGain floor in use: ConsoleGainFloor, or 1.0 (gain never
    /// lowered) when the wheel's autocentre is kept on. On hardware a lowered
    /// gain with the autocentre on let the rim swing by itself in a menu: the
    /// gain weakened the on-wheel dampers but apparently not the autocentre
    /// (PROTOCOL.md 4.0.2).
    /// </summary>
    public double ConsoleGainFloorInUse => KeepWheelAutocentreInUse ? 1.0 : ConsoleGainFloor;

    /// <summary>
    /// Raw + Effect: route texture to the rumble motors as well (road noise,
    /// kerbs, engine vibration, impacts). The steering torque is not changed.
    /// Off, Texture (periodic effects and short impacts), or Auto (that plus
    /// texture taken from the force signal).
    /// </summary>
    public RumbleMode RumbleMode { get; set; } = RumbleMode.Auto;

    /// <summary>
    /// Auto mode: dead zone for texture taken from the force signal, in
    /// torque units (0..1 of full scale) after the 10 Hz high-pass. Raise
    /// it if the rumble buzzes on smooth road; lower it if kerbs are not
    /// felt. Full rumble is reached at 0.12.
    /// </summary>
    public double RumbleTextureThreshold { get; set; } = 0.015;

    /// <summary>Scales the rumble level, 0 (none) to 4.</summary>
    public double RumbleGain { get; set; } = 2.5;

    /// <summary>
    /// Periodic effects (sine, square, triangle, sawtooth) at or above this
    /// frequency count as texture and also drive the rumble motors.
    /// </summary>
    public double RumbleMinFrequencyHz { get; set; } = 15.0;

    /// <summary>
    /// Texture at or above this frequency goes to the small, high-pitched
    /// motor; below it, to the big, deep one.
    /// </summary>
    public double RumbleHighFrequencyHz { get; set; } = 40.0;

    /// <summary>
    /// Constant and ramp effects with a finite duration up to this long count
    /// as impacts (collisions, kerb strikes, gear shifts) and also kick the
    /// big rumble motor. 0 disables impact rumble.
    /// </summary>
    public int RumbleImpactMaxMs { get; set; } = 200;

    /// <summary>Raw effect mode: a jolt on a gear paddle press (rumble on both motors, plus an optional force tick).</summary>
    public bool ShiftKick { get; set; } = true;

    /// <summary>Buttons that count as gear shifts (Pad.Buttons names: LB, RB, A, ...). Default the paddles.</summary>
    public List<string>? ShiftKickButtons { get; set; }

    /// <summary>Upshift kick: a sharp jolt, a force pulse of this size (0-1). 0 = rumble only.</summary>
    public double UpshiftKickForce { get; set; } = 0.6;

    /// <summary>Upshift kick: the force pulse's length, ms.</summary>
    public int UpshiftKickMs { get; set; } = 60;

    /// <summary>Upshift kick: small (high) rumble motor level, 0-255.</summary>
    public int UpshiftKickRumble { get; set; } = 255;

    /// <summary>Upshift kick: rumble length, ms.</summary>
    public int UpshiftKickRumbleMs { get; set; } = 80;

    /// <summary>Downshift clunk: the first force tap (0-1).</summary>
    public double DownshiftClunkForce { get; set; } = 0.5;

    /// <summary>Downshift clunk: the second force tap (0-1), after the gap. 0 = a single tap.</summary>
    public double DownshiftClunkSecondForce { get; set; } = 0.3;

    /// <summary>Downshift clunk: length of each tap, ms.</summary>
    public int DownshiftClunkMs { get; set; } = 40;

    /// <summary>Downshift clunk: gap between the two taps, ms.</summary>
    public int DownshiftClunkGapMs { get; set; } = 40;

    /// <summary>Downshift clunk: big (deep) rumble motor level, 0-255.</summary>
    public int DownshiftClunkRumble { get; set; } = 255;

    /// <summary>Downshift clunk: rumble length, ms.</summary>
    public int DownshiftClunkRumbleMs { get; set; } = 140;

    /// <summary>Old name, an alias for <see cref="UpshiftKickRumble"/> (read only from config files).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ShiftKickRumble { get => null; set { if (value is { } v) UpshiftKickRumble = v; } }

    /// <summary>Old name, an alias for <see cref="UpshiftKickRumbleMs"/> (it was the rumble length).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ShiftKickMs { get => null; set { if (value is { } v) UpshiftKickRumbleMs = v; } }

    /// <summary>Old name, an alias for <see cref="UpshiftKickForce"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ShiftKickForce { get => null; set { if (value is { } v) UpshiftKickForce = v; } }

    /// <summary>A rumble burst on a sudden step in the game's force (kerbs, hits).</summary>
    public bool Impact { get; set; } = true;

    /// <summary>Impact: |change in the game's force| over 30 ms that counts as a hit (0-2).</summary>
    public double ImpactThreshold { get; set; } = 0.25;

    /// <summary>Impact: rumble level on both motors, 0-255.</summary>
    public int ImpactRumble { get; set; } = 255;

    /// <summary>Impact: burst length, ms.</summary>
    public int ImpactMs { get; set; } = 80;

    /// <summary>
    /// Lowest rumble level actually sent, as a percentage, once there is any
    /// rumble at all. On the wheel 25% on its own is not felt and 50% is, so
    /// weak texture is lifted to this level instead of being lost.
    /// </summary>
    public double RumbleFloorPercent { get; set; } = 40.0;
}

/// <summary>What the optional virtual Xbox 360 controller carries.</summary>
public enum PadMode
{
    /// <summary>No virtual controller.</summary>
    Off,

    /// <summary>
    /// Buttons and D-pad only; stick and triggers stay neutral. Lets games
    /// whose menus only answer an XInput pad be driven from the wheel,
    /// without a second steering/pedal input reaching the game in-car.
    /// </summary>
    MenuOnly,

    /// <summary>Buttons, steering on the left stick X, brake on LT, throttle on RT.</summary>
    Full,
}

/// <summary>The optional virtual Xbox 360 controller (needs ViGEmBus).</summary>
public sealed class PadConfig
{
    public PadMode Mode { get; set; } = PadMode.MenuOnly;

    /// <summary>
    /// Pass rumble that a game sends to the virtual controller on to the
    /// wheel's rumble motors (the louder of it and the bridge's own texture
    /// rumble wins). Off by default: a game that sees both devices may
    /// rumble the pad for things the force feedback already conveys.
    /// </summary>
    public bool ForwardRumble { get; set; } = false;

    /// <summary>
    /// Holding Back + Start for <see cref="ToggleHoldMs"/> switches the
    /// virtual controller's output on or off (it stays connected, but sends
    /// a neutral report while off). While both are held they are not passed
    /// to the virtual controller.
    /// </summary>
    public bool ToggleChord { get; set; } = true;

    public int ToggleHoldMs { get; set; } = 1000;

    /// <summary>
    /// Which wheel buttons the virtual controller carries: any of A, B, X, Y,
    /// LB, RB, Back, Start, Guide, LS, RS, DPad. Not set (null): MenuOnly
    /// carries A, B, Back, Start and the D-pad, so in-car buttons bound on
    /// vJoy (the paddles on gears, say) do not also hit the game's gamepad
    /// layout; Full carries everything. Set it to choose explicitly in
    /// either mode.
    /// </summary>
    public List<string>? Buttons { get; set; }
}

/// <summary>
/// Game telemetry (shared memory) for effects the force signal cannot give:
/// Assetto Corsa EVO, and AC1 / ACC / AC Rally (Telemetry/).
/// </summary>
public sealed class TelemetryConfig
{
    /// <summary>Read game telemetry when a supported game is running. Off: never opened.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Fire Ffb.ShiftKick on a gear change seen in telemetry (automatic gearboxes too); the paddle kick is suppressed meanwhile.</summary>
    public bool GearShifts { get; set; } = true;

    /// <summary>Gear shifts: the longest stay in neutral between two forward gears that still counts as one shift, ms (EVO shows N briefly on every shift).</summary>
    public double ShiftNeutralMaxMs { get; set; } = 400;

    /// <summary>Small rumble motor rises near the rev limit. Off by default (unverified).</summary>
    public bool RevBuzz { get; set; } = false;

    /// <summary>RevBuzz: share of the max rpm where it starts (0.5-0.99); full at the max.</summary>
    public double RevBuzzFrom { get; set; } = 0.92;

    /// <summary>RevBuzz: small-motor level at the max rpm, 0-255.</summary>
    public int RevBuzzLevel { get; set; } = 140;

    /// <summary>Small rumble motor from the game's kerbVibration. Off by default (unverified).</summary>
    public bool KerbRumble { get; set; } = false;

    /// <summary>KerbRumble: small-motor level at kerbVibration 1.0, 0-255.</summary>
    public int KerbRumbleLevel { get; set; } = 200;

    /// <summary>Speed-sensitive weight (power steering): lighter ConsoleBase and on-wheel damper at low speed, from telemetry speed.</summary>
    public bool SpeedWeight { get; set; } = true;

    /// <summary>Speed weight: below this speed (km/h) the weight is LowSpeedWeight.</summary>
    public double SpeedLightKmh { get; set; } = 10;

    /// <summary>Speed weight: from this speed (km/h) the weight is full (smoothstep between).</summary>
    public double SpeedFullKmh { get; set; } = 80;

    /// <summary>Speed weight: share of the normal ConsoleBase and damper at a standstill (0-1).</summary>
    public double LowSpeedWeight { get; set; } = 0.35;
}

/// <summary>Input handling that is not specific to one axis.</summary>
public sealed class InputConfig
{
    /// <summary>
    /// Steering lead for the game, ms: vJoy gets the steering predicted
    /// this far ahead (θ + v·T, the lead capped at 0.08 of the range), so the
    /// game's force is for where the rim will be when it arrives. Counters
    /// the loop delay behind the oscillation. 0 = off.
    /// </summary>
    public double SteerLeadMs { get; set; } = 50;

    /// <summary>
    /// Steering response for the game: out = sign(x)·|x|^curve, blended
    /// with linear by <see cref="SteerCurveMix"/>. 1 = linear. 1.5–2 softens
    /// the centre (useful when the game's steering ratio is quick for the
    /// wheel's ~270°) and keeps full lock. Applied after the lead, to the vJoy
    /// axis only; force feedback uses the raw rim position. Range 0.5–4.
    /// </summary>
    public double SteerCurve { get; set; } = 2.0;

    /// <summary>Blend of the curve with linear, 0–1 (1 = the full curve).</summary>
    public double SteerCurveMix { get; set; } = 0.6;

    /// <summary>
    /// A press is passed through at once; a release only once the contact
    /// has stayed open this long, so a chattering contact gives one press,
    /// not a burst. Releases are reported this much later. 0 disables it.
    /// </summary>
    public int ButtonDebounceMs { get; set; } = 20;

    /// <summary>
    /// Buttons that also drive a vJoy axis: full while held, rest when
    /// released. For games whose handbrake or clutch accepts only an axis
    /// (Assetto Corsa EVO). Button names as in Pad.Buttons; axes X, Y, Z,
    /// RX, RY, RZ, SL0, SL1. The button is still sent as a button too.
    /// Default: B is a handbrake on RX. {} turns it off.
    /// </summary>
    public Dictionary<string, string> ButtonAxes { get; set; } = new() { ["B"] = "RX" };

    /// <summary>Time for a button-axis to travel from rest to full and back. 0 = instant.</summary>
    public int ButtonAxisRampMs { get; set; } = 0;
}

public sealed class AppConfig
{
    /// <summary>Which transport to use for the wheel.</summary>
    public WheelBackendKind Backend { get; set; } = WheelBackendKind.Auto;

    /// <summary>Receiver slot to use in Raw mode, 0-3 (the four wireless pads).</summary>
    public int RawPadIndex { get; set; } = 0;

    /// <summary>vJoy device (report) ID to feed, 1-16.</summary>
    public uint VJoyDeviceId { get; set; } = 1;

    /// <summary>XInput slot 0-3, or -1 to pick the first connected device.</summary>
    public int XInputUserIndex { get; set; } = -1;

    /// <summary>
    /// Only bind to a slot whose XInput subtype is "wheel" (0x02). Off by
    /// default: some receivers and third-party wheels report as a gamepad.
    /// </summary>
    public bool RequireWheelSubtype { get; set; } = false;

    /// <summary>Input polling rate.</summary>
    public double PollHz { get; set; } = 250.0;

    public string SteeringAxis { get; set; } = "X";
    public string ThrottleAxis { get; set; } = "Y";
    public string BrakeAxis { get; set; } = "Z";

    /// <summary>
    /// Optional single axis carrying throttle minus brake, for older games that
    /// only understand combined pedals. "none" to disable.
    /// </summary>
    public string CombinedPedalsAxis { get; set; } = "none";

    public SteeringConfig Steering { get; set; } = new();
    public PedalConfig Throttle { get; set; } = new();
    public PedalConfig Brake { get; set; } = new();
    public FfbConfig Ffb { get; set; } = new();
    public InputConfig Input { get; set; } = new();
    public PadConfig Pad { get; set; } = new();
    public TelemetryConfig Telemetry { get; set; } = new();

    /// <summary>Print a live status line while running.</summary>
    public bool ShowStatusLine { get; set; } = true;

    public bool Verbose { get; set; } = false;

    // ------------------------------------------------------------------

    internal static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Folder under %APPDATA% that holds the config.</summary>
    public const string AppDataFolder = "WheelBridge";

    /// <summary>Config file name, both in %APPDATA%\WheelBridge and next to the exe.</summary>
    public const string FileName = "config.json";

    /// <summary>Names older builds wrote next to the exe; still read for portable use.</summary>
    public static readonly string[] LegacyPortableNames = { "WheelBridge.config.json", "x360wheel.config.json" };

    /// <summary>
    /// The normal home of the config: %APPDATA%\WheelBridge\config.json. It
    /// survives rebuilding or replacing the exe. `init` writes here.
    /// </summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppDataFolder, FileName);

    /// <summary>The file this config was loaded from or should be saved to.</summary>
    [JsonIgnore]
    public string FilePath { get; set; } = "";

    /// <summary>
    /// Where the config lives: an explicit --config path; else the AppData
    /// file if it exists; else a portable config next to the exe
    /// (config.json, or an older build's name); else the AppData path, which
    /// does not exist yet and means "defaults".
    /// </summary>
    public static string ResolvePath(string? explicitPath, string appDataPath, string exeDirectory, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;
        if (exists(appDataPath))
            return appDataPath;
        foreach (string name in LegacyPortableNames.Prepend(FileName))
        {
            string portable = System.IO.Path.Combine(exeDirectory, name);
            if (exists(portable))
                return portable;
        }
        return appDataPath;
    }

    public static AppConfig Load(string? path, out string resolvedPath)
    {
        resolvedPath = ResolvePath(path, DefaultPath, AppContext.BaseDirectory, File.Exists);
        var config = File.Exists(resolvedPath)
            ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(resolvedPath), Options) ?? new AppConfig()
            : new AppConfig();
        config.FilePath = resolvedPath;
        return config;
    }

    /// <summary>Writes the config, creating its folder if needed.</summary>
    public void Save(string path)
    {
        string? folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Options));
        FilePath = path;
    }

    /// <summary>Clamps every value into a range the rest of the code can trust.</summary>
    public void Validate()
    {
        VJoyDeviceId = (uint)Math.Clamp((int)VJoyDeviceId, 1, 16);
        XInputUserIndex = Math.Clamp(XInputUserIndex, -1, 3);
        RawPadIndex = Math.Clamp(RawPadIndex, 0, 3);
        PollHz = Math.Clamp(PollHz, 30.0, 1000.0);

        Clamp(Steering);
        Clamp(Throttle);
        Clamp(Brake);

        Steering.Smoothing = Math.Clamp(Steering.Smoothing, 0.0, 0.95);
        Steering.Linearity = Math.Clamp(Steering.Linearity, 0.2, 5.0);

        Ffb.OverallGain = Math.Clamp(Ffb.OverallGain, 0.0, 4.0);
        Ffb.ConstantGain = Math.Clamp(Ffb.ConstantGain, 0.0, 4.0);
        Ffb.RampGain = Math.Clamp(Ffb.RampGain, 0.0, 4.0);
        Ffb.PeriodicGain = Math.Clamp(Ffb.PeriodicGain, 0.0, 4.0);
        Ffb.SpringGain = Math.Clamp(Ffb.SpringGain, 0.0, 4.0);
        Ffb.DamperGain = Math.Clamp(Ffb.DamperGain, 0.0, 4.0);
        Ffb.InertiaGain = Math.Clamp(Ffb.InertiaGain, 0.0, 4.0);
        Ffb.FrictionGain = Math.Clamp(Ffb.FrictionGain, 0.0, 4.0);
        Ffb.MinForcePercent = Math.Clamp(Ffb.MinForcePercent, 0.0, 90.0);
        Ffb.MaxForcePercent = Math.Clamp(Ffb.MaxForcePercent, 1.0, 100.0);
        Ffb.UpdateHz = Math.Clamp(Ffb.UpdateHz, 10.0, 250.0);
        Ffb.ResendIntervalMs = Math.Clamp(Ffb.ResendIntervalMs, 0, 5000);
        Ffb.IdleSpringGain = Math.Clamp(Ffb.IdleSpringGain, 0.0, 1.0);
        Ffb.OutputSmoothing = Math.Clamp(Ffb.OutputSmoothing, 0.0, 0.95);
        if (Ffb.BridgeDamping is { } bd)
            Ffb.BridgeDamping = Math.Clamp(bd, 0.0, 2.0);
        if (Ffb.WheelDamper is { } wd)
            Ffb.WheelDamper = Math.Clamp(wd, 0.0, 1.0);
        Ffb.WheelFriction = Math.Clamp(Ffb.WheelFriction, 0.0, 1.0);
        Ffb.HybridSpringGain = Math.Clamp(Ffb.HybridSpringGain, 0.0, 4.0);
        Ffb.SpringCentreSign = Ffb.SpringCentreSign < 0 ? -1 : 1;
        Ffb.SpringCentreScale = Math.Clamp(Ffb.SpringCentreScale, 0.1, 10.0);
        Ffb.SpringCentreTrim = Math.Clamp(Ffb.SpringCentreTrim, -0.25, 0.25);
        Ffb.SpringRunawayMs = Math.Clamp(Ffb.SpringRunawayMs, 0.0, 5000.0);
        Ffb.HybridTrackBase = Math.Clamp(Ffb.HybridTrackBase, 0.0, 1.0);
        Ffb.HybridTrackLoadGain = Math.Clamp(Ffb.HybridTrackLoadGain, 0.0, 4.0);
        Ffb.HybridTrackResidualGain = Math.Clamp(Ffb.HybridTrackResidualGain, 0.0, 1.0);
        Ffb.HybridTrackUpdateHz = Math.Clamp(Ffb.HybridTrackUpdateHz, 5.0, 50.0);
        Ffb.HybridProgressive = Math.Clamp(Ffb.HybridProgressive, 0.0, 10.0);
        Ffb.HybridProgressiveExp = Math.Clamp(Ffb.HybridProgressiveExp, 0.5, 5.0);
        Ffb.HybridProgressiveRef = Math.Clamp(Ffb.HybridProgressiveRef, 0.05, 1.0);
        Ffb.HybridLoadGain = Math.Clamp(Ffb.HybridLoadGain, 0.0, 4.0);
        Ffb.HybridSpringSaturation = Math.Clamp(Ffb.HybridSpringSaturation, 0.0, 1.0);
        Ffb.HybridResidualGain = Math.Clamp(Ffb.HybridResidualGain, 0.0, 2.0);
        Ffb.HybridResidualHz = Ffb.HybridResidualHz <= 0 ? 0 : Math.Clamp(Ffb.HybridResidualHz, 0.5, 50.0);
        Ffb.HybridWindowMs = Math.Clamp(Ffb.HybridWindowMs, 100.0, 3000.0);
        Ffb.HybridFitLagMs = Math.Clamp(Ffb.HybridFitLagMs, 0.0, 200.0);
        Ffb.HybridFadeBelow = Math.Clamp(Ffb.HybridFadeBelow, 0.0, 0.5);
        Ffb.WheelDamperCount = Math.Clamp(Ffb.WheelDamperCount, 1, 3);
        Ffb.ConsoleBase = Math.Clamp(Ffb.ConsoleBase, 0.0, 1.0);
        Ffb.ConsoleGainFloor = Math.Clamp(Ffb.ConsoleGainFloor, 0.0, 1.0);
        Ffb.ConsoleGain = Math.Clamp(Ffb.ConsoleGain, 0.0, 20.0);
        Ffb.ConsoleSmoothMs = Math.Clamp(Ffb.ConsoleSmoothMs, 0.0, 5000.0);
        Ffb.ConsoleCentreTrackMs = Math.Clamp(Ffb.ConsoleCentreTrackMs, 0.0, 600000.0);
        Ffb.ConsoleDirectGain = Math.Clamp(Ffb.ConsoleDirectGain, 0.0, 2.0);
        Ffb.ConsoleDirectDeadband = Math.Clamp(Ffb.ConsoleDirectDeadband, 0.0, 1.0);
        Ffb.ConsoleGainSlewPerSec = Math.Clamp(Ffb.ConsoleGainSlewPerSec, 0.0, 100.0);
        Ffb.ConsoleSpringCentreLead = Math.Clamp(Ffb.ConsoleSpringCentreLead, 0.0, 1.0);
        Ffb.ConsoleLeadFadeFrom = Math.Clamp(Ffb.ConsoleLeadFadeFrom, 0.0, 0.5);
        Ffb.ConsoleLeadFadeTo = Math.Clamp(Ffb.ConsoleLeadFadeTo, Ffb.ConsoleLeadFadeFrom, 1.0);
        Ffb.ConsoleLeadCurve = Math.Clamp(Ffb.ConsoleLeadCurve, 0.25, 4.0);
        if (Ffb.Mode == FfbMode.Console && Ffb.ConsoleSpringSource == ConsoleSpringSource.Autocentre)
            Ffb.KeepWheelAutocentre = true;   // the wheel's own spring is the force
        // A 4th spring copy only with the autocentre off: no second centre to fight.
        Ffb.ConsoleSpringCount = Math.Clamp(Ffb.ConsoleSpringCount, 1, Ffb.KeepWheelAutocentreInUse ? 3 : 4);
        Ffb.HybridIdleMs = Math.Clamp(Ffb.HybridIdleMs, 0.0, 10000.0);
        Ffb.HybridSpringSlew = Math.Clamp(Ffb.HybridSpringSlew, 0.0, 10000.0);
        Ffb.MaxPacketsPerSecond = Math.Clamp(Ffb.MaxPacketsPerSecond, 5.0, 125.0);
        Ffb.MaxInFlight = Math.Clamp(Ffb.MaxInFlight, 0, 32);
        Ffb.AckTimeoutMs = Math.Clamp(Ffb.AckTimeoutMs, 20.0, 2000.0);
        Ffb.MaxSlewPerSecond = Math.Clamp(Ffb.MaxSlewPerSecond, 0.0, 1000.0);
        Ffb.ForceRiseLimitPerSecond = Math.Clamp(Ffb.ForceRiseLimitPerSecond, 0.0, 1000.0);
        Ffb.WheelDeviceGain = Math.Clamp(Ffb.WheelDeviceGain, 0x40, 0x7F);
        Ffb.RumbleGain = Math.Clamp(Ffb.RumbleGain, 0.0, 4.0);
        Ffb.RumbleTextureThreshold = Math.Clamp(Ffb.RumbleTextureThreshold, 0.0, 0.1);
        Ffb.RumbleMinFrequencyHz = Math.Clamp(Ffb.RumbleMinFrequencyHz, 1.0, 500.0);
        Ffb.RumbleHighFrequencyHz = Math.Clamp(Ffb.RumbleHighFrequencyHz, 1.0, 1000.0);
        Ffb.RumbleImpactMaxMs = Math.Clamp(Ffb.RumbleImpactMaxMs, 0, 2000);
        Ffb.UpshiftKickForce = Math.Clamp(Ffb.UpshiftKickForce, 0.0, 1.0);
        Ffb.UpshiftKickMs = Math.Clamp(Ffb.UpshiftKickMs, 0, 500);
        Ffb.UpshiftKickRumble = Math.Clamp(Ffb.UpshiftKickRumble, 0, 255);
        Ffb.UpshiftKickRumbleMs = Math.Clamp(Ffb.UpshiftKickRumbleMs, 0, 1000);
        Ffb.DownshiftClunkForce = Math.Clamp(Ffb.DownshiftClunkForce, 0.0, 1.0);
        Ffb.DownshiftClunkSecondForce = Math.Clamp(Ffb.DownshiftClunkSecondForce, 0.0, 1.0);
        Ffb.DownshiftClunkMs = Math.Clamp(Ffb.DownshiftClunkMs, 0, 500);
        Ffb.DownshiftClunkGapMs = Math.Clamp(Ffb.DownshiftClunkGapMs, 0, 500);
        Ffb.DownshiftClunkRumble = Math.Clamp(Ffb.DownshiftClunkRumble, 0, 255);
        Ffb.DownshiftClunkRumbleMs = Math.Clamp(Ffb.DownshiftClunkRumbleMs, 0, 1000);
        Ffb.ImpactThreshold = Math.Clamp(Ffb.ImpactThreshold, 0.01, 2.0);
        Ffb.ImpactRumble = Math.Clamp(Ffb.ImpactRumble, 0, 255);
        Telemetry.RevBuzzFrom = Math.Clamp(Telemetry.RevBuzzFrom, 0.5, 0.99);
        Telemetry.RevBuzzLevel = Math.Clamp(Telemetry.RevBuzzLevel, 0, 255);
        Telemetry.KerbRumbleLevel = Math.Clamp(Telemetry.KerbRumbleLevel, 0, 255);
        Telemetry.ShiftNeutralMaxMs = Math.Clamp(Telemetry.ShiftNeutralMaxMs, 0.0, 5000.0);
        Telemetry.SpeedLightKmh = Math.Clamp(Telemetry.SpeedLightKmh, 0.0, 300.0);
        Telemetry.SpeedFullKmh = Math.Clamp(Telemetry.SpeedFullKmh, Telemetry.SpeedLightKmh, 400.0);
        Telemetry.LowSpeedWeight = Math.Clamp(Telemetry.LowSpeedWeight, 0.0, 1.0);
        Ffb.ImpactMs = Math.Clamp(Ffb.ImpactMs, 0, 1000);
        Ffb.RumbleFloorPercent = Math.Clamp(Ffb.RumbleFloorPercent, 0.0, 100.0);
        Input ??= new InputConfig();
        Input.ButtonDebounceMs = Math.Clamp(Input.ButtonDebounceMs, 0, 250);
        Input.SteerLeadMs = Math.Clamp(Input.SteerLeadMs, 0.0, 100.0);
        Input.SteerCurve = double.IsFinite(Input.SteerCurve) ? Math.Clamp(Input.SteerCurve, 0.5, 4.0) : 1.0;
        Input.SteerCurveMix = double.IsFinite(Input.SteerCurveMix) ? Math.Clamp(Input.SteerCurveMix, 0.0, 1.0) : 1.0;
        Input.ButtonAxisRampMs = Math.Clamp(Input.ButtonAxisRampMs, 0, 2000);
        Input.ButtonAxes ??= new();
        Pad ??= new PadConfig();
        Pad.ToggleHoldMs = Math.Clamp(Pad.ToggleHoldMs, 200, 5000);

        static void Clamp(object o)
        {
            switch (o)
            {
                case SteeringConfig s:
                    s.DeadzonePercent = Math.Clamp(s.DeadzonePercent, 0.0, 50.0);
                    s.SaturationPercent = Math.Clamp(s.SaturationPercent, 10.0, 100.0);
                    break;
                case PedalConfig p:
                    p.DeadzonePercent = Math.Clamp(p.DeadzonePercent, 0.0, 50.0);
                    p.SaturationPercent = Math.Clamp(p.SaturationPercent, 10.0, 100.0);
                    break;
            }
        }
    }
}
