# WheelBridge X360

Product name: **WheelBridge X360** (no "Xbox" in the product name; describe it
as "for the Xbox 360 Wireless Racing Wheel"). The exe is `WheelBridge.exe`;
namespaces and folders keep the old `X360WheelBridge` name. The protocol
credit goes to X360TrueWireless and nixxou/x360wheel-ffb; keep them credited
prominently in the README.

A user-mode driver making the Microsoft Xbox 360 Wireless Racing Wheel
(WRW01/WRW02) work on current Windows through the Xbox 360 Wireless Gaming
Receiver. It presents the wheel to games as a DirectInput wheel with force
feedback via vJoy, and maps the game's force back onto the wheel.

## State

Works end to end on the hardware (a Windows test PC, receiver on WinUSB,
vJoy 2.2): `run` with Assetto Corsa EVO drives the steering motor from the
game's constant force and damper. vJoy 2.2 quirks are handled in `FfbEngine`
(the FFB_EFF_REPORT layout, 16-bit direction, `S16()` sign extension). Effects
survive a wheel drop-out, and after a bridge restart under a running game the
engine infers an effect's type from its parameter reports (`InferType`),
because the game never re-uploads them. Buttons
all map correctly (an earlier "dead Y" was the connected-but-silent state,
PROTOCOL.md 2.1.2, which only a Guide-hold power cycle clears; `run`/`monitor`
hint at it via `InputStallDetector`). X bounces, hence `Input.ButtonDebounceMs`. Still being verified: rumble texture from the
force signal (`RumbleMode: Auto`). Follow `docs/TESTING.md`.

Virtual Xbox 360 controller (raw backend, needs ViGEmBus, `Pad.Mode`
MenuOnly by default) so game menus that only take XInput work; never fatal if
ViGEmBus is missing.

Config: `%APPDATA%\WheelBridge\config.json`, falling back to `config.json`
next to the exe for portable use (`AppConfig.ResolvePath`).

## The force feedback question (answered)

The wheel has three actuators: two rumble weights and a **separate force
feedback motor** on the steering shaft. That motor is **not** reached by the
rumble bytes. It is driven by an **effect-upload protocol** (Microsoft patent
US 8,117,364; mapped by X360TrueWireless and x360wheel-ffb), sent over WinUSB.
See `docs/PROTOCOL.md` section 4.0. In short:

- `00 00 0B xx` is device control: gain `7F`, autocentre off `10` / on `20`, reset `04`, stop all `03`.
- `00 01 0F C0 …` is the effect channel: create a constant effect at index 1, envelope, start, then live `08 01 MM` magnitude updates (int8, +MM = rim right).
- Bit 7 of the report type toggles on repeats, because the wheel drops an exact repeat.

Verified on hardware: `ffbtest` with +32 drove the rim to full right, −32 to full
left, and 0 held it still.

`run` on the Raw backend keeps one constant effect alive (`EffectForceOutput`)
and streams the engine's signed torque into it. Rumble (`FfbEngine.Rumble`,
`RawBackend.SetRumble`), with the torque unaffected:

- `Texture` copies high-frequency periodic effects and short impacts.
- `Auto`, the default, also extracts texture from the open-loop game force
  (`Ffb/TextureExtractor.cs`: 10 Hz second-order high-pass, then an envelope
  follower). AC EVO carries all road texture in one constant force.

`InvertForce: true` is right for AC EVO; it flips only open-loop effects,
never conditions, which the engine computes in the wheel's own frame. With
no damping of its own, the wheel went into a limit cycle under EVO's strong
centring force (steer ±0.24, force ∓1, about 5 Hz). A PC-side damper
(`Ffb.BridgeDamping`) cannot fix that: it acts through the whole radio and
game loop, and at 0.55 it made the rim oscillate on its own. The fix is
`Ffb.WheelDamper` (0.3), a damper effect the wheel plays itself (index 2,
create type `09`, condition block `04`). `Ffb.NativeConditions` plays the
game's own conditions on the wheel at indexes 3–6. `BridgeDamping` is unset
by default, so 0 while the wheel damps. Both are unverified on hardware.
`torque` prints a sign check. Restarting the bridge under a running game can
leave the wheel silent (PROTOCOL.md 2.1.2). The mitigations are a spaced
exit sequence, clean exit on window close, and `SilentWheelRecovery`'s
gentle re-init. XInput can only rumble.
Even `WheelDamper` 1.0 did not stop EVO's loop on hardware, so
`Ffb.Mode = Hybrid` (`Ffb/HybridForce.cs`, `Ffb/CentringModel.cs`) fits the
game's centring law online and plays it as an on-wheel spring (index 7),
sending only the filtered residual as constant force. `HybridStyle` Fit is the default; Track (experimental, flawed: with no
force its centre is the rim itself, and a slightly outward centre ratchets
the rim to the lock, seen on hardware) drops the fit: a linear spring of stiffness base + load × |force| whose
centre is moved every tick (up to 50 Hz) so it gives the game's force at
the rim, with no constant force; `Fit` keeps the fit (with progressive and
load stiffening). The bench measured the centre
byte's sign as assumed and its scale as ~1.03 (PROTOCOL.md 4.0.10); it is
configurable (`SpringCentreSign`/`Scale`, one conversion,
`HybridForce.CentreToByte`), `spring <c> <ms> <centre>` measures it, and
`SpringRunawayMs` falls back to Direct on a runaway. Unset `WheelDamper` is 1.0 in Hybrid. `Input.SteerLeadMs` (35) feeds vJoy
a predicted steering (`Wheel/SteeringPredictor.cs`) to cancel loop delay.
Forza 2 in Xenia (XamInputSetState logged) never sends a direction: two
magnitudes growing with cornering, flags 0 (PROTOCOL.md 4.4). So
`Ffb.Mode = Console` (`Ffb/ConsoleForce.cs`): ks = ConsoleBase + ConsoleGain ×
LP|τ|, centre 0, sign ignored, as a spring effect at 7 or (`ConsoleSpringSource`
Autocentre) the wheel's autocentre via device gain `40|n`. **Console is the
release default** (best on hardware in EVO), with the tested values as
defaults (README "Tested on"). `ConsoleAutoGain` learns p95 of the load
(`LoadScale`), per game in `%APPDATA%\WheelBridge\learned.json`
(`LearnedStore`, game = foreground process at effect load). Source
`DeviceGain` (springs at full, strength by device gain, floor 0.35) is
unverified and not the default. `autocentre <0-1>` benches the gain. DeviceGain with the autocentre on
swung the rim in a menu on hardware (gain weakens the dampers, apparently
not the autocentre), so DeviceGain defaults the autocentre off and never
lowers the gain with it on (`ConsoleGainFloorInUse`); its gain is slewed
(`ConsoleGainSlewPerSec`, ≤1 change per 30 ms, `gs N/s` on the status line).
Against the nudges near centre: `ConsoleDirectDeadband` (0.08, soft knee;
`ConsoleDirectChangeOnly` uses the 50 ms change), `Ffb.SpringCentreTrim`
measured by `centrecheck`, and a 4th spring (index 13) only with the
autocentre off. `ConsoleSpringCentreLead` (0.7) is the corner fight: −sign(θ) × lead ×
(|τ|/p95)^`ConsoleLeadCurve` (1.2), from the rim alone, faded in over
`ConsoleLeadFadeFrom`–`To` (0.008–0.035: racing uses little of the rim, so
the spring's kθ stays small), sign held inside FadeFrom, gated on |τ|, 4/s,
added after the rise limit (full lead reaches ±1); `lead +0.42` on status.
The code defaults are the v1.0.0 baseline ("V1": f16e125 plus the tested
config, autocentre off, ConsoleBase 0.05, 3 springs; best so far in EVO;
`InvertForce` stays per game, false). `presets/*.json` (baseline,
more-fight, light; embedded in the exe) are applied by `WheelBridge preset
<name>` (`Presets.cs`: merge into the config, unknown keys refused, `.bak`
kept); a test checks `baseline.json` equals the code defaults.
`Telemetry/` reads game shared memory (AC EVO `Local\acevo_pmf_*`; AC1/ACC/
AC Rally `Local\acpmf_*`; one physics layout, offsets from mvoof/kerb and
live-telemetry-evo, 800 bytes): a 100 Hz thread per provider, opened only
if present, retried every 2 s, new data by packetId; no new packet for 2 s
closes and reopens the mapping every 2 s (kicks vanished after a new level
on hardware); 10 implausible packets on a fresh open rest it for 30 s;
status `tel evo (waiting)` when not live. A forward-gear change fires the shift kick and
suppresses the paddle kick; `RevBuzz`/`KerbRumble` are off by default. None
of it has run against a game yet.
`Ffb.ShiftKick`: upshift kick (0.6 for 60 ms, small motor 255 for 100 ms)
and downshift clunk (taps 0.5/0.3 of 40 ms with a 40 ms gap, big motor 255
for 140 ms), against the rim's side, from telemetry or the paddles (RB up,
LB down), logged per kick; the kick's rumble replaces the texture while it
plays; old `ShiftKick*` names alias the upshift. `Telemetry.SpeedWeight`
scales ConsoleBase and the damper by speed (0.35 at rest, full from 80 km/h,
damper sent on ≥0.05 at ≤5/s). `Ffb.Impact` (|Δτ| > 0.25 in 30 ms: rumble 255 for 80 ms)
live in `Ffb/KickEffects.cs`; their rumble edges are urgent in the scheduler.
`Ffb.WheelDamperCount` / `ConsoleSpringCount` (1–3) stack identical
effects (dampers 2, 9, 10; springs 7, 11, 12; at most 16 slots), in case the
wheel sums them; `damper <c> [ms] [n]` benches it. `BridgeDamping` works in
every mode and is outside `ForceRiseLimitPerSecond` (it was being slowed).
Fit's spring fades only out of the car (no effect for 250 ms, or force ~0
for `HybridIdleMs` 1.5 s); lulls while driving hold the fit, after hardware
showed the old fade toggling the spring 127→0→127 under braking. The spring
coefficient is slew-limited (`HybridSpringSlew` 300 counts/s), the constant
force's rise is limited (`ForceRiseLimitPerSecond` 3/s), and the lead is
capped at 0.08. `Input.SteerCurve`/`SteerCurveMix` (default linear) curve the vJoy steering
only, after the lead (`SteeringCurve` in `SteeringPredictor.cs`), to lower
centre gain; the force path keeps the raw rim. In `run`, OUT packets go through `Wheel/OutputScheduler.cs` on a writer
thread (`Ffb.MaxPacketsPerSecond` 60, `Ffb.MaxInFlight` 2, latest value
only, constant first) after `--latency` on hardware showed the radio
saturated (8 ms writes, ACKs 430 ms late, input slowed to 40–107 ms);
conditions other than the Hybrid spring use duration `00`
(`InfiniteConditions`), unverified. `run --latency` prints where the
loop's time goes (`Diagnostics/LatencyProbe.cs`); `Ffb.WheelFriction`
(index 8) adds weight. Both are unverified on hardware; `Direct` stays the
default. Periodic effects are still collapsed into the one torque on the host.

The wheel's **AC adapter must be plugged in** or the motors are unpowered and
every result is a zero.

Release: v1.0.0 (`Version` in the csproj, `AppVersion.Text`, shown by
`--version`, `help` and the `run` header; `CHANGELOG.md`; MIT `LICENSE`).

## Layout

| Path | What |
| --- | --- |
| `src/X360WheelBridge/` | The bridge. C#, .NET 8, x64, Windows. |
| `src/X360WheelBridge/Ffb/FfbEngine.cs` | PID effect set collapsed to one signed torque. The heart. |
| `src/X360WheelBridge/Wheel/XInputBackend.cs` | In-box driver transport. No setup needed. |
| `src/X360WheelBridge/Wheel/RawBackend.cs` | WinUSB transport. Can send arbitrary packets (danger list enforced). |
| `src/X360WheelBridge/Wheel/WheelProtocol.cs` | Effect-protocol packet builders, IN-packet decoder, never-send list. |
| `src/X360WheelBridge/Wheel/EffectForceOutput.cs` | Keeps one constant effect alive and streams torque into it. Raw `run`'s force path. |
| `src/X360WheelBridge/Wheel/ButtonDebouncer.cs` | Per-button debounce: press at once, release once open for `Input.ButtonDebounceMs`. |
| `src/X360WheelBridge/Pad/` | Optional virtual Xbox 360 controller for game menus: `PadMapping.cs` (pure mapping, `Pad.Mode`, Back+Start toggle), `IVirtualPad`, `ViGEmPad.cs` (the only code touching ViGEmBus). |
| `src/X360WheelBridge/Diagnostics/FfbCommands.cs` | `send`, `ffbtest`, `torque`, `ffbdemo`. |
| `src/X360WheelBridge/Diagnostics/MotorDiscovery.cs` | Closed-loop search for a command that drives the motor. |
| `tests/X360WheelBridge.Tests/` | Maths tests. Run anywhere, no Windows needed. |
| `docs/TESTING.md` | **The hardware run sheet. Start here.** |
| `docs/PROTOCOL.md` | USB protocol, with every claim sourced and graded. |
| `docs/XENIA-TRACE.md` | Capturing a reference force stream from a real 360 game (Xenia Canary + `run --no-ffb --pad-rumble-log`, `rumblelog-summary`; `Diagnostics/PadRumbleLog.cs`). |
| `tools/wheel-setup.ps1` | Read-only Windows environment check. |
| `tools/bind-clone-receiver.ps1` | Binds the receiver to in-box xusb22 (default) or `-Driver WinUSB` for raw mode. `-WhatIf` for a dry run. |

## Commands

```powershell
cd src\X360WheelBridge
dotnet publish -c Release
# exe lands in bin\Release\net8.0-windows\win-x64\publish\WheelBridge.exe

dotnet run --project tests\X360WheelBridge.Tests   # from the repo root
```

## Conventions

- Every factual claim in `docs/PROTOCOL.md` is tagged with its source and how
  far it can be trusted (`[xpad]`, `[pni]`, `[msdn]`, `[unverified]`). Keep that
  up when adding to it — the grading is the point.
- The FFB maths has been cross-checked against Linux `ff-memless.c` (direction
  convention) and OpenFFBoard (condition and periodic formulas). Check changes
  to `FfbEngine` against those rather than reasoning from first principles.
- Nothing on the vJoy FFB callback thread or in the run loop may write to
  `Console` directly: use `Out.Line` / `Out.Status` (`ConsoleOutput.cs`, a
  bounded queue that drops when full). A QuickEdit-paused console once
  blocked the FFB callback and hung AC EVO. `Program` also turns QuickEdit
  off for its own window (`Native/ConsoleMode.cs`).
- `discover` must not send anything in the `00 00 08` command family: that
  prefix covers the LED command and the power-off command, and a stray probe
  would switch the wheel off mid-run.
