# WheelBridge X360

**For the Xbox 360 Wireless Racing Wheel, on Windows.** A user-mode bridge
that makes the Microsoft Xbox 360 Wireless Racing Wheel (WRW01 / WRW02) work
properly on current Windows, real force feedback included, through the Xbox
360 Wireless Gaming Receiver.

> **Credit where it is due.** The wheel's force feedback protocol was worked
> out by **[X360TrueWireless](https://github.com/NewAbbreviations950/X360TrueWireless)**,
> which mapped it on real hardware, and by
> **[nixxou/x360wheel-ffb](https://github.com/nixxou/x360wheel-ffb)**, the first
> Windows bridge to drive it over WinUSB. Without their work this wheel would
> still only rumble on a PC. WheelBridge X360 is an independent implementation
> from their documented findings (no code copied). See
> [the protocol notes](docs/PROTOCOL.md#40-the-effect-upload-protocol).

WheelBridge X360 is **free and open source** ([MIT licence](LICENSE)). If it
brought your wheel back to life, you can
[buy me a coffee on Ko-fi](https://ko-fi.com/dreadlabs).
Version history: [CHANGELOG.md](CHANGELOG.md).

*Not affiliated with or endorsed by Microsoft. Xbox and Xbox 360 are
trademarks of Microsoft.*

Windows already sees the wheel as an XInput gamepad. That is not much use for a
racing wheel: the steering arrives as a thumbstick, the pedals arrive as
triggers, and games that expect a DirectInput wheel with force feedback see
nothing they can use. This bridge sits in between and presents a proper wheel.

```
  wheel  ──2.4GHz──▶  receiver  ──▶  bridge  ──▶  vJoy device  ──▶  game
                                        ▲                             │
                                        └──────── force feedback ─────┘
```

## Quick start

For force feedback, on Windows 10 or 11 (64-bit), with the wheel's AC adapter
plugged in:

1. Install [vJoy 2.2.2.0](https://github.com/BrunnerInnovation/vJoy) and, in
   **vJoyConf**, give device 1 axes X, Y, Z, 15+ buttons, one POV hat and
   **Enable Effects** ([details](#2-vjoy)).
2. Optional: install [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)
   so the wheel can drive game menus that only take a controller.
3. Bind the receiver to WinUSB, from an elevated PowerShell in this folder
   ([details](#raw-mode); run it without `-Driver` to undo):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1 -Driver WinUSB
   ```
4. Pair the wheel: the receiver's button, then hold the wheel's connect button.
5. Get `WheelBridge.exe` (a release, or [build it](#3-build)) and run:
   ```powershell
   WheelBridge info        # checks the receiver and vJoy
   WheelBridge run
   ```
6. In the game, pick the vJoy device as the wheel and calibrate it. The
   defaults are the tested feel (`WheelBridge preset baseline`); see
   [Tuning](#tuning) and [Recommended game settings](#recommended-game-settings).

## What it does

- Presents the wheel to games as a **DirectInput wheel with force feedback**,
  via a vJoy virtual device.
- **Separate throttle and brake axes** instead of two trigger axes, with an
  optional combined axis for older games.
- Full **PID force-feedback engine**: constant, ramp, sine, square, triangle,
  both sawtooths, spring, damper, inertia and friction, with envelopes,
  direction decoding, per-effect and per-type gains, and device gain.
- Condition effects run **closed loop** against the wheel's reported position
  and velocity, so a spring genuinely pulls back and a damper genuinely resists.
- Steering deadzone, saturation, curve and smoothing; per-pedal shaping.
- Buttons, paddles and D-pad mapped to buttons and a POV hat.
- Diagnostics: system check, live input monitor, and a **motor discovery tool**
  that searches for an output command capable of driving the wheel's force
  feedback motor.

## Read this before you start: the force feedback situation

The wheel has a real force feedback motor on the steering shaft, separate from
its two rumble weights ([teardown](https://newscrewdriver.com/2018/12/01/xbox-360-steering-wheel-teardown/)).
Microsoft announced PC drivers with force feedback for this wheel and
[never shipped them](https://learn.microsoft.com/en-us/answers/questions/2427669/force-feedback-on-xbox-360-racing-wheel-using-wire).
So there are two routes, and only one of them gives real force feedback:

- **XInput (in-box driver, no setup): rumble only.** XInput's only output is
  [two vibration motor speeds](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_vibration),
  and those drive the rumble weights, not the steering motor. You get steering,
  pedals, buttons and rumble, plus the wheel's own centring while the AC adapter
  is connected.
- **Raw mode (receiver bound to WinUSB): real, directional torque.** The motor
  is driven by an **effect-upload protocol**: the host uploads a force effect
  to the wheel, starts it, and then updates its magnitude live. The protocol is
  described in Microsoft patent US 8,117,364 and was mapped on hardware by
  [X360TrueWireless](https://github.com/NewAbbreviations950/X360TrueWireless) and [x360wheel-ffb](https://github.com/nixxou/x360wheel-ffb). This bridge
  reimplements it from the documented facts; see
  [the protocol notes](docs/PROTOCOL.md#40-the-effect-upload-protocol).
  It has been **verified on a real wheel**: a constant force of +32 turned the
  rim to full right, −32 to full left, and 0 held it still.

In raw mode `run` keeps **one constant-force effect** alive on the wheel. Every
frame it collapses whatever the game uploaded (constant, spring, damper,
periodic, all of it) into one signed torque (`FfbEngine.ComputeTorque`), and it
sends that torque as a magnitude update only when the value changes. Uploading
the game's periodic and condition effects to the wheel natively is future work.

**The AC adapter must be plugged in.** On batteries the motors are unpowered
and nothing moves.

## Requirements

- Windows 10 or 11, 64-bit.
- Xbox 360 Wireless Gaming Receiver (genuine `045E:0719`, or a clone
  `045E:0291`).
- The wheel's **AC adapter**, for any force feedback at all.
- [vJoy 2.2.2.0](https://github.com/BrunnerInnovation/vJoy) — the Brunner
  Innovation build. It is EV-signed and Microsoft attestation-signed, so it
  installs on current Windows 11 with Secure Boot and Core Isolation enabled.
  Older 2.1.x builds are signed with an expired certificate and will not load.
- [.NET 8 SDK](https://dotnet.microsoft.com/download) to build.
- Optional: [HidHide](https://github.com/nefarius/HidHide), to hide the
  physical wheel from games so they bind to the vJoy device.
- Optional: [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases), for the
  virtual Xbox 360 controller that lets the wheel drive game menus (see
  [Game menus](#game-menus-the-virtual-xbox-360-controller)).

## Setup

### 1. Receiver

Plug it in. Genuine receivers bind to the in-box driver automatically.

Clone receivers (`PID_0291`) usually show up as an unknown device, because the
in-box driver's INF does not list their hardware ID. Point it at the driver by
hand — the driver itself is signed and works fine:

> Device Manager → the unknown device → Update driver → Browse my computer →
> Let me pick from a list → **Xbox 360 Peripherals** → **Xbox 360 Wireless
> Receiver for Windows**

Or let a script do exactly that, from an elevated PowerShell. It only points
this one device at the in-box `xusb22.inf` (no INF is added or changed, no test
signing); `-WhatIf` lists the candidate drivers without installing anything:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1 -WhatIf
powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1
```

Then bind the wheel: press the round button on the receiver, then hold the
connect button on the wheel until the lights settle.

### 2. vJoy

Install vJoy 2.2.2.0, then open **vJoyConf** and configure device 1:

| Setting | Value |
| --- | --- |
| Axes | X, Y, Z |
| Buttons | 15 or more |
| POV hat | 1, 4-direction, discrete |
| Effects | **Enable Effects** ticked |

"Enable Effects" is the important one. Without it the device has no force
feedback interface and no game force will ever reach the wheel.

### 3. Build

```powershell
cd src\X360WheelBridge
dotnet publish -c Release
```

The executable lands in `src\X360WheelBridge\bin\Release\net8.0-windows\win-x64\publish\WheelBridge.exe`.

### 4. Check

```powershell
powershell -ExecutionPolicy Bypass -File tools\wheel-setup.ps1
WheelBridge info
```

`info` reports every XInput slot, the receiver and its driver binding, and the
vJoy device with a list of anything misconfigured.

### 5. Check the force (raw mode, no vJoy needed)

With the AC adapter connected and space for the rim to turn:

```powershell
WheelBridge torque 32 3000      # push right for 3 s
WheelBridge torque -32 3000     # push left
WheelBridge ffbdemo             # slow sine torque through the full mapped path
```

`torque` drives the wheel's constant-force effect at a fixed magnitude (−127 to
127). `ffbdemo` feeds a sine torque through the same mapping `run` uses (gain,
curve, smoothing, min/max force), so it tests everything except the game and
vJoy. Both restore the wheel's autocentre when they finish.

### 6. Run

```powershell
WheelBridge run
```

Then point the game at the vJoy device and calibrate it there as you would any
other wheel.

## Commands

| Command | What it does |
| --- | --- |
| `WheelBridge run` | Bridge the wheel to the vJoy device. This is the default. |
| `WheelBridge info` | Check XInput, the receiver and vJoy; report what is wrong. |
| `WheelBridge exports` | Dump XInput's export table, including ordinal-only exports. |
| `WheelBridge init` | Write a config file full of defaults. |
| `WheelBridge monitor` | Show live input: steering, pedals, buttons. |
| `WheelBridge preset [name]` | Apply a tuning preset (`baseline`, `more-fight`, `light`, or a `.json` file) to your config. Only the preset's settings change; the old file is kept as `config.json.bak`. No name lists them. See [Tuning](#tuning). |
| `WheelBridge centrecheck [c]` | Raw, hands off: where the wheel's autocentre and the bridge's spring each let the rim rest, and the `Ffb.SpringCentreTrim` that aligns them. |
| `WheelBridge torque <mm> [ms]` | Raw: hold a constant force of `mm` (−127…127, + = right) for `ms` (2000). |
| `WheelBridge ffbdemo` | Raw: sine torque through the full force mapping. `--force N` (32), `--seconds S` (20), `--period P` (4). |
| `WheelBridge ffbtest` | Raw: the scripted effect-protocol test, +N, −N, 0, with a steering trace. |
| `WheelBridge send <hex>...` | Raw: send single packets and print the replies. Refuses the never-send list. |
| `WheelBridge discover` | Search the rumble channel for a command that moves the wheel. |
| `WheelBridge characterize` | Sweep one force channel to learn what its values mean. |
| `WheelBridge force <l> <r> [ms]` | Drive the rumble channels directly. |
| `WheelBridge --version` | Print the version (also `WheelBridge version`). The `run` header and `help` show it too. |

Options: `--config <path>`, `--backend <XInput\|Raw\|Auto>`, `--verbose`,
`--deep`, `--interactive`, `--right`.

`--verbose` logs every force feedback packet the game sends, which is the
quickest way to see whether a game is talking to the device at all.

## Configuration

The config lives in **`%APPDATA%\WheelBridge\config.json`**, so rebuilding or
replacing the exe does not touch your settings. `WheelBridge init` writes a
file full of defaults there. For a portable install, put `config.json` next to
`WheelBridge.exe` instead; it is used when there is no AppData config. A
`x360wheel.config.json` left next to the exe by an older build is still read.
`--config <path>` overrides both. `info` and `run` print which file is in use.

The settings that matter most:

| Setting | Default | Notes |
| --- | --- | --- |
| `Backend` | `Auto` | `Raw` if a WinUSB-bound receiver is present, else `XInput`. |
| `VJoyDeviceId` | `1` | Which vJoy device to feed. |
| `SteeringAxis` / `ThrottleAxis` / `BrakeAxis` | `X` / `Y` / `Z` | vJoy axes to drive. |
| `CombinedPedalsAxis` | `none` | Set to e.g. `RZ` for old games that want one pedal axis. |
| `Steering.DeadzonePercent` | `0` | Wheels normally want zero. |
| `Steering.Linearity` | `1.0` | Above 1 softens the centre, below 1 sharpens it. |
| `Ffb.OverallGain` | `1.0` | Master force multiplier. |
| `Ffb.MinForcePercent` | `0` | Raise if small forces do nothing — the motor has stiction to overcome. |
| `Ffb.OutputMode` | `Bidirectional` | How torque maps onto the output channels. |
| `Ffb.IdleSpringGain` | `0` | Synthetic centring when no game effect is playing. |
| `Ffb.WheelDamper` | not set | Not set: 1.0 in Console and Hybrid (it clearly helped on hardware), 0.3 in Direct. Raw mode: a damper effect played by the wheel itself, all session (0–1). |
| `Ffb.WheelDamperCount` | `2` | 1–3 identical on-wheel dampers (indexes 2, 9, 10). If the wheel sums effects, damping adds up beyond one effect's 7F. Feel it with `WheelBridge damper 1 10000 3`. Unverified. |
| `Ffb.ConsoleSpringCount` | `3` | Console (Effect and DeviceGain sources): 1–3 copies of the centring spring (7, 11, 12; a 4th at 13 only with `KeepWheelAutocentre` false, so stacking stays strong without a second centre), updated in the same tick; each copy's rate is divided by the count. The run header's `Slots:` line lists what is in use (at most 16). Unverified. |
| `Ffb.NativeConditions` | `true` | Raw mode: the game's own spring, damper, inertia and friction effects are played by the wheel instead of being computed on the PC. |
| `Ffb.WheelFriction` | `0.15` | Raw mode: a friction effect played by the wheel itself, all session, for weight in the rim (0–1, 0 = off). |
| `Ffb.Mode` | `Console` | `Console` (the default, raw mode): the game's force sets the strength of a centring spring the wheel plays itself, as the Xbox 360 seems to have done (see "Tested on"). Alternatives: `Direct`, the game's whole signed force through the constant effect (the most detail, but EVO's strong centring loops through the radio delay and wobbles); `Hybrid`, the game's centring fitted online and played as a spring, the rest as constant force (see "Hybrid force feedback" below). On the XInput backend there is no force motor, so neither applies. |
| `Ffb.HybridStyle` | `Fit` | Hybrid: `Fit` fits the game's centring law online and plays it as a spring on the wheel. `Track` is **experimental and flawed** (see "Hybrid Track" below); don't use it for driving. |
| `Ffb.SpringCentreSign` | `1` | Hybrid: sign of the on-wheel spring's centre byte against the steering (−1 mirrors it). Measure with `WheelBridge spring 0.3 6000 0.5`. |
| `Ffb.SpringCentreScale` | `1` | Hybrid: scale of the centre byte (byte = (centre + trim) × sign × scale × 127). The spring bench command suggests a value. |
| `Ffb.SpringCentreTrim` | `0` | Added to every on-wheel spring's centre (steering units, ±0.25), to put it exactly on the wheel's own autocentre centre: two centres a little apart give a notch or nudge when crossing the middle. `WheelBridge centrecheck` (hands off) measures both rests and prints the value. |
| `Ffb.SpringRunawayMs` | `300` | Hybrid safety: the rim at a lock (\|steering\| > 0.9) this long while the game pulls the other way, or the spring pushing outward there, switches the spring off and falls back to Direct for the session (`SAFETY: spring runaway` in the log). 0 = off. |
| `Ffb.HybridTrackBase` | `0.1` | Track: spring stiffness with no game force (0–1, 1 = 7F). Light weight on straights and in menus. |
| `Ffb.HybridTrackLoadGain` | `1.2` | Track: stiffness added per unit of game force, smoothed over about 150 ms. Stiffness = base + this × force, capped at 1.0, so it gets heavier the harder you corner. |
| `Ffb.HybridTrackResidualGain` | `0` | Track: what the spring has not caught up with, sent as constant force × this, for fast detail. 0 = no constant force at all. |
| `Ffb.HybridTrackUpdateHz` | `50` | Track: spring blocks per second (the centre byte changes almost every tick). Drops to 25 by itself for the session if the wheel rejects a block. |
| `Ffb.HybridSpringGain` | `1.0` | Hybrid: spring coefficient = fitted stiffness × this (capped at full). Lower it if the wheel feels stiffer than the game should be; raise it if centring feels weak. |
| `Ffb.HybridProgressive` | `1.5` | Hybrid: progressive spring. The coefficient is multiplied by 1 + this × (d / `HybridProgressiveRef`)^`HybridProgressiveExp`, d = distance of the rim from the fitted centre, so the wheel gets harder to turn the further it is turned. With the defaults: ×1 at the centre, ×1.375 at a quarter lock, ×2.5 at half lock, ×7 at full lock. Still capped at full (7F). 0 = linear. |
| `Ffb.HybridProgressiveExp` | `2.0` | Hybrid: shape of that curve: 1 grows evenly, 2 (square) stays soft near the centre and climbs steeply, 3 even more so. |
| `Ffb.HybridProgressiveRef` | `0.5` | Hybrid: the offset (fraction of lock, 0.5 = half lock) at which the progressive term reaches `HybridProgressive`. |
| `Ffb.HybridLoadGain` | `0.5` | Hybrid: stiffening with load. The coefficient is multiplied by 1 + this × the game's smoothed force level (0–1), so a fast, high-grip corner is stiffer than a slow one. 0 = off. |
| `Ffb.HybridSpringSaturation` | `1.0` | Hybrid: largest force the spring may give (0–1). |
| `Ffb.HybridResidualGain` | `0.5` | Hybrid: scale on what is left of the game's force after the spring. Higher means more corner force but more loop gain. |
| `Ffb.HybridResidualHz` | `4` | Hybrid Fit: low-pass on that residual, Hz (0 = off). Careful: at 5 Hz a 4 Hz filter lags 51° (about 28 ms), which adds to the loop delay that causes the bounce. Try 0 (off) or 10+. The old name `HybridResidualFilterHz` is still read. Rumble texture still comes from the unfiltered game force. |
| `Ffb.HybridWindowMs` | `400` | Hybrid: memory of the centring fit. |
| `Ffb.HybridFitLagMs` | `30` | Hybrid: the game's force is fitted against the steering this long ago. |
| `Ffb.Mode` `Console` | | The game's \|force\| sets the spring's strength, centre 0, sign ignored. No loop delay, so it cannot wobble; you lose the force's direction (no counter-steer pull), which `ConsoleDirectGain` puts a little of back. Needs raw effect mode. |
| `Ffb.ConsoleBase` / `ConsoleGain` / `ConsoleSmoothMs` | `0.05` / `2.5` / `300` | Console: ks = base + gain × \|force\| smoothed over the given ms, clamped to 0–1; `ConsoleGain` is used only with `ConsoleAutoGain` off. With no game effect ks returns to the base over 300 ms. |
| `Ffb.ConsoleAutoGain` | `true` | Console: no per-game tuning. Learns the high end of the game's smoothed \|force\| (about its 95th percentile: fast to rise on a new peak, 5-minute half-life to fall) and maps it to full strength: ks = base + min(1, \|force\| / p95) × (1 − base). Starts from p95 0.5, gain held within 0.8–4. A new effect set from the game (a new car or session) relearns quickly for a minute. Saved per game (the foreground process) in `%APPDATA%\WheelBridge\learned.json`, so the next session starts calibrated. The status line shows `p95 0.42 gain 2.4`. |
| `Ffb.ConsoleSpringSource` | `Effect` | Console: `Effect` = spring effects (7, 11, 12), coefficient ks × 7F, at most 25 updates/s (divided by the copies) on a change of 2 counts. `DeviceGain` = the same springs at full strength, created once, with ks carried by the device gain `00 00 0B 40\|n` (64 steps, slew-limited by `ConsoleGainSlewPerSec`, at most one change per 30 ms, a target under one step away is held): far less radio traffic, but the device gain scales the dampers and friction too, never below `ConsoleGainFloor` (0.35). **On hardware, DeviceGain with the autocentre on let the rim swing by itself in a menu** (the lowered gain weakened the dampers, not the autocentre), so DeviceGain turns the autocentre off by default, and with `KeepWheelAutocentre: true` the gain is never lowered (unsupported in practice). `Autocentre` = no spring effect; the wheel's own autocentre at device gain `40\|n`. Whether gain `40` is zero or a minimum is not measured; `DeviceGain` and `Autocentre` are unverified on hardware. Compare the status line's `out …/s`. |
| `Ffb.ConsoleGainFloor` | `0.35` | Console `DeviceGain`: the lowest device gain used (0–1), so the dampers and friction never fade far at low load. 1.0 in effect while the autocentre is kept on. |
| `Ffb.ConsoleGainSlewPerSec` | `2.0` | Console `DeviceGain`/`Autocentre`: the device gain moves at most this much per second (full range in 0.5 s), so it cannot step suddenly. The status line shows `gs N/s`, gain changes in the last second. 0 = no limit. |
| `Ffb.ConsoleCentreTrackMs` | `0` | Console: a very slow trim of the spring centre toward where the rim sits (time constant, ms, within ±0.25). 0 = centre fixed at 0. |
| `Ffb.ConsoleDirectGain` | `0.3` | Console: add this share of the game's signed force, high-passed at 3 Hz, as constant force (kerbs, snaps, a hint of direction), after `ConsoleDirectDeadband`. Sent only on a change of 2 counts, at most 60/s. |
| `Ffb.ConsoleDirectDeadband` | `0.08` | Console: the high-passed force passes only beyond this, out = sign(x) × max(0, \|x\| − deadband) × gain, with a soft knee (width deadband/2), so small physics jitter (the "nudges") is dropped and kerbs, snaps and impacts come through. 0 = everything. |
| `Ffb.ConsoleDirectChangeOnly` | `false` | Console: use the force's change over the last 50 ms instead of the 3 Hz high-pass (through the same deadband): only sudden steps pass, each for about 50 ms. |
| `Ffb.ConsoleSpringCentreLead` | `0.7` | Console: the **corner fight**, the main load-dependent force. A constant push toward centre, −sign(rim) × lead × (\|force\| / p95)^`ConsoleLeadCurve`, from the rim position only (about 8 ms old, not the game's delayed sign). Racing uses only a little of the rim's travel, so the spring's k × angle stays small however stiff it is; the lead does not depend on the angle once past a few degrees. Gated on the game's \|force\| (none below 0.05, full from 0.15: nothing on straights or in menus), slewed at 4/s, added after the game force's rise limit so 1.0 reaches the motor's full force. 0 = off. |
| `Ffb.ConsoleLeadFadeFrom` / `ConsoleLeadFadeTo` | `0.008` / `0.035` | Console lead: none within ±FadeFrom of the centre, full from FadeTo (smoothstep between), in steering units (1 = full lock, so 0.035 is about 5° at the rim). Its sign holds until the rim is past FadeFrom on the other side, so it cannot flip-flop at the centre; the on-wheel dampers settle the rest. |
| `Ffb.ConsoleLeadCurve` | `1.2` | Console lead: how progressive. 1 = in proportion to the load; higher keeps light corners light and ramps hard ones to the full lead (at 1.2, half the load gives 44%). |
| `Ffb.ConsoleRumbleFromLoad` | `false` | Console: the small rumble motor also follows how fast the game's \|force\| changes (up to 0.3), on top of the `RumbleMode` texture. |
| `Ffb.HybridFadeBelow` | `0.03` | Hybrid: the game's force counts as "about zero" below this (and stops counting above 1.5×). While it is, the fit is held, not updated. |
| `Ffb.HybridIdleMs` | `1500` | Hybrid Fit: the spring fades only after the force has been about zero this long without a break, or no game effect has played for 250 ms (pits, menus). Braking lulls on a straight keep the spring, its k, centre and load level. |
| `Ffb.HybridSpringSlew` | `300` | Hybrid Fit: the most the spring coefficient may change, counts per second (127 = full), so it never steps. 0 = off. |
| `Ffb.HybridLimitSum` | `true` | Hybrid: keep spring + constant within one effect's full scale, because how the wheel adds effects is not known. |
| `Ffb.BridgeDamping` | not set | The PC-side damper: torque = −value × steering speed (1.0 = centre to full lock in a second). Not set: 0 while `WheelDamper` runs on the wheel, else 0.15. It acts through the whole input → game → output loop, so a high value (0.5 and up) can itself oscillate. The `run` header's `Damping:` line shows what is in use. Never fed into the rumble texture. |
| `Ffb.ForceRiseLimitPerSecond` | `3` | Applies to the game's force only, not `BridgeDamping`. Most the constant force's magnitude may grow per second; falls are immediate, and through a sign change it builds again from 0. Full force takes about 330 ms, so a dab off centre meets pressure that builds rather than an instant opposite nudge. 0 = off. |
| `Ffb.MaxSlewPerSecond` | `8` | Fastest the output may change, in full scale per second: a full −1 → +1 reversal takes 250 ms, a kerb strike (0.8) 100 ms. 0 = off. |
| `Ffb.RawForceMode` | `Effect` | Raw mode: `Effect` drives the steering motor (real force feedback); `RumblePacket` sends `RawForcePacket` instead. |
| `Ffb.WheelDeviceGain` | `127` (`0x7F`) | The wheel's own device gain, sent on connect. Clamped to 64–127. |
| `Ffb.KeepWheelAutocentre` | not set | Leave the wheel's built-in centring on while the bridge drives forces. Not set: off (the v1.0 baseline; in Console the on-wheel springs carry the centring, and a 4th copy is allowed). `ConsoleSpringSource: Autocentre` turns it on. In Direct and Hybrid it would fight the game's own spring. Always switched back on at exit. |
| `Ffb.UpdateHz` | `200` | How often torque is computed. Effect mode sends an update only when the value changes, at most every 8 ms. |
| `Ffb.MaxPacketsPerSecond` | `125` | Raw `run`: cap on OUT packets per second, all kinds together (5–125). A writer thread sends them; the run loop and input reading never wait for a write. Priority: constant force, then the Hybrid spring, then setup/start/stop, then the other condition blocks, then rumble. Updates keep only the latest value, so nothing backs up. |
| `Ffb.MaxInFlight` | `0` | Raw `run`: at most this many packets the wheel answers (creates, blocks, constant updates, starts) are sent before an ACK. 0 = no limit. If the `--latency` line shows the constant held back (`9-acks` far below `sent`), try 0. |
| `Ffb.AckTimeoutMs` | `150` | An unanswered packet stops counting as in flight after this long and is counted lost. |
| `Ffb.InfiniteConditions` | `true` | Create the damper, friction and game conditions with duration `00` (play until stopped), so they need no periodic restart. `false` = the old finite `FF` with a keepalive. The constant and the Hybrid spring stay finite either way. |
| `Ffb.ResendIntervalMs` | `250` | Effect mode also re-sends a non-zero magnitude this often even when unchanged. |
| `Ffb.RumbleMode` | `Auto` | Effect mode: also drive the rumble motors with texture (see below). `Texture` uses only periodic effects and impacts; `Off` keeps them silent. |
| `Ffb.RumbleTextureThreshold` | `0.015` | `Auto`: dead zone for texture taken from the force signal. Raise if smooth road buzzes, lower if kerbs aren't felt. 0–0.1. |
| `Ffb.RumbleGain` | `2.5` | Rumble strength, 0–4. |
| `Ffb.RumbleMinFrequencyHz` | `15` | Periodic effects at or above this frequency count as texture. |
| `Ffb.RumbleHighFrequencyHz` | `40` | Texture at or above this goes to the small motor, below it to the big one. |
| `Ffb.RumbleImpactMaxMs` | `200` | Constant/ramp effects this short or shorter count as impacts (big motor). 0 = off. |
| `Ffb.ShiftKick` | `true` | Raw effect mode: a kick up through the gears and a clunk down. The gear comes from game telemetry when there is some (automatics too), else from the paddles (RB up, LB down). Each kick is logged (`kick up g3→g4`, `kick down g4→g3`, or `(paddle)`). The pulse pushes against the rim's side, so it reads as a jolt in the hands (alternating on a straight); it is added after the engine, outside the rise, slew and lead limits. While a kick's rumble plays, the texture rumble is held off, and its start and end go out ahead of everything else. |
| `Ffb.UpshiftKickForce` / `UpshiftKickMs` | `0.6` / `60` | Upshift: a sharp jolt, a force pulse of this size for this long. 0 force = rumble only. Old names: `ShiftKickForce`. |
| `Ffb.UpshiftKickRumble` / `UpshiftKickRumbleMs` | `255` / `100` | Upshift: the small (high) rumble motor. Old names: `ShiftKickRumble`, `ShiftKickMs`. |
| `Ffb.DownshiftClunkForce` / `DownshiftClunkSecondForce` | `0.5` / `0.3` | Downshift: a double tap, the first then the second force, each `DownshiftClunkMs` (40) long with a `DownshiftClunkGapMs` (40) gap. |
| `Ffb.DownshiftClunkRumble` / `DownshiftClunkRumbleMs` | `255` / `140` | Downshift: the big (deep) rumble motor, heavier and longer than the upshift. |
| `Ffb.ShiftKickButtons` | `["LB", "RB"]` | The gear buttons, by `Pad.Buttons` names (the paddles by default). |
| `Ffb.Impact` | `true` | A rumble burst at `ImpactRumble` (255) for `ImpactMs` (80) when the game's force jumps by more than `ImpactThreshold` (0.25) within 30 ms (kerbs, hits), at most one per 150 ms. Separate from `RumbleImpactMaxMs`, which only picks out a game's own short effects; EVO sends one constant force, so a step in it is the only sign of a kerb. |
| `Ffb.RumbleFloorPercent` | `40` | Any rumble is lifted to at least this level: 25% alone is not felt on the wheel, 50% is. |
| `Input.ButtonAxes` | `{"B": "RX"}` | Buttons that also drive a vJoy axis: full while held, rest when released. For handbrake and clutch bindings that only accept an axis. `{}` turns it off. |
| `Input.ButtonAxisRampMs` | `0` | Travel time for a button-axis, rest to full and back. 0 = instant; 80 gives a softer pull. |
| `Pad.Mode` | `MenuOnly` | Virtual Xbox 360 controller: `Off`, `MenuOnly` (buttons and D-pad only), `Full` (plus steering on the left stick and pedals on the triggers). Needs ViGEmBus. |
| `Pad.Buttons` | not set | Which buttons the virtual controller carries: any of `A`, `B`, `X`, `Y`, `LB`, `RB`, `Back`, `Start`, `Guide`, `LS`, `RS`, `DPad`. Not set: `MenuOnly` carries `["A","B","Back","Start","DPad"]`, `Full` carries all. |
| `Pad.Mode` `Full` | | Steering 1:1 to left stick X (full range, no deadzone, curve or lead: those are vJoy-only), accelerator to RT, brake to LT, buttons 1:1. `run --pad-rumble-log <file>` logs every rumble notification the pad gets; `rumblelog-summary <file>` reads it. See `docs/XENIA-TRACE.md`. |
| `Pad.ForwardRumble` | `false` | Pass rumble a game sends to the virtual controller on to the wheel's rumble motors. |
| `Pad.ToggleChord` / `Pad.ToggleHoldMs` | `true` / `1000` | Hold Back+Start this long to switch the virtual controller on or off. |
| `Input.ButtonDebounceMs` | `20` | Presses pass at once; a release counts only after the contact stays open this long, so chattering contacts give one press, not a burst. 0 = off. |
| `Input.SteerLeadMs` | `50` | The steering the game sees is predicted this far ahead (position + speed × lead, the lead at most 0.08 of the range, clamped to full lock), so the game's force is for where the rim will be when it arrives. That cancels much of the loop delay behind the oscillation. 0 = off. |
| `Input.SteerCurve` | `2.0` | Steering response for the game: sign(x)·\|x\|^curve, full lock kept. 1.5–2 softens the centre, which lowers the loop gain when the game's ratio is quick for the wheel's ~270° (EVO's 840° cars are about 3× quick). Applied after `SteerLeadMs`, to vJoy only; force feedback uses the raw rim. |
| `Input.SteerCurveMix` | `0.5` | Blend with linear, 0–1: (1−m)·x + m·curved. Centre gain is 1−m, so mix 1 with a curve above 1 leaves almost no response just off centre; 0.5–0.7 keeps some. |
| `Ffb.RawForcePacket` | rumble packet | The output packet in `RumblePacket` mode. `discover` writes this. |

**Rumble texture.** The wheel also has two rumble motors. In Effect mode the
steering motor gets the full torque as before, and texture is copied to the
rumble motors as well. Texture means periodic effects (sine, square, triangle,
sawtooth) at road-noise and engine frequencies, plus short constant or ramp
"kicks" from collisions and kerbs. High frequencies go to the small motor and
lower ones, and impacts, to the big one.

Many games, Assetto Corsa EVO among them, use no periodic effects at all. They
carry every bump and kerb as fast changes in one constant force. `Auto` (the
default) therefore also takes texture from the game's force signal:

- It high-passes the signal at 10 Hz (second order), which removes the
  steering load.
- It follows the envelope with a 5 ms attack and 60 ms release.
- Steps and spikes go to the big motor, and sustained buzz to the small one.
- A dead zone, `Ffb.RumbleTextureThreshold`, keeps steady driving silent.

The louder of the two sources wins. Games update their forces only about
30–60 times a second, so the signal carries nothing above roughly 15–30 Hz.
The status line shows that rate as `upd N/s`, and the two rumble bytes sent
as `rmb s/b`.

`Ffb.OutputMode` applies only to rumble output (XInput, or raw `RumblePacket`
mode). Effect mode always sends a signed torque. For rumble output:

- **`Bidirectional`** — torque sign picks the channel: one channel pushes left,
  the other right.
- **`LeftMotorOnly` / `RightMotorOnly`** — magnitude on one channel only. Use
  this when a single byte carries a signed value.
- **`BothMotors`** — magnitude on both. Pure rumble feedback.

## Recommended game settings

The wheel turns about **270°** lock to lock. A game set for 900° or 1080°
moves its steering three to four times further than the rim, which makes the
car twitchy and raises the gain around the centre, where the force loops
back through the game.

| Game | Setting | Why |
| --- | --- | --- |
| Assetto Corsa EVO | Steering rotation **270°** | Matches the rim, so 1° at the rim is 1° in the car. |
| | Force feedback **~70%** | The bridge's auto-gain scales the spring to the game's force; 70% leaves headroom so kerbs and slides still stand out. |
| | Dynamic damping **50** | The wheel plays its own dampers (`WheelDamper` 1.0, two copies); the game's on top at 50 keeps the rim settled hands-off without feeling dead. |
| | Bridge: `"InvertForce": true` | EVO's force sign is the other way round. Not the default, because it is per game: without it EVO's direct detail and kicks push the wrong way. |

Other games: set the rotation to 270° (or the car's own lock if the game
insists, then lower `Input.SteerCurve` if it feels slow), start the force
around 70%, and leave the bridge on `WheelBridge preset baseline`. If kerbs
and slides jolt the wrong way, flip `InvertForce`. The defaults are the
tested baseline; change the feel with the [Tuning](#tuning) knobs.

## Tuning

The defaults (`WheelBridge preset baseline`) are the tested feel. Everything
else is taste. Three presets: `baseline`; `more-fight` (more push back on
turn-in, firmer centre); `light` (less centring and weight). Apply one with
`WheelBridge preset <name>` and restart `run`. These knobs cover nearly all of
it, all in `config.json`:

| Feel | Knob | Default | More / less |
| --- | --- | --- | --- |
| **Centring** | `Ffb.ConsoleSpringCount` | `3` | Springs 1–3: how firmly the rim returns to the centre. `light` uses 2. |
| **Corner fight** | `Ffb.ConsoleSpringCentreLead` | `0.7` | 0–1: how hard the wheel pushes back in a loaded corner (the status line shows `lead +0.42`). `more-fight` uses 0.9, `light` 0.4. |
| **How progressive** | `Ffb.ConsoleLeadCurve` | `1.2` | 1 = the fight grows in step with the load; 2 = light corners stay light and only the hard ones fight hard. |
| **Centre feel** | `Input.SteerCurveMix` | `0.5` | Lower (0.4) is less vague around the centre, a quicker first few degrees; higher is calmer and slower there. 0 = linear. |
| **Weight** (rim heaviness when you move it) | `Ffb.WheelFriction` / `Ffb.WheelDamperCount` | `0.15` / `2` | Friction 0–0.3 adds drag at any speed (too much feels notchy near the centre); dampers 1–3 resist fast moves. |
| **Kerb jolts** | `Ffb.ConsoleDirectGain` | `0.3` | 0 = none; 0.6 = big. Small jitter is filtered out by `ConsoleDirectDeadband` (0.08) either way. |
| **Rumble** | `Ffb.RumbleGain` | `2.5` | 0 = off; 1–4 from subtle to strong. |

## Game telemetry

With a supported game running, the bridge also reads its telemetry
(shared memory, read-only, opened only when the game has created it; no
setup). That gives what the force signal cannot: the real gear, so the
**shift kick works with an automatic gearbox too**. While telemetry reports
the gear, a paddle press alone no longer kicks, so a shift never kicks twice.
The status line shows `tel evo g4 6200rpm`; the header lists the providers.

| Game | Mapping | Status |
| --- | --- | --- |
| Assetto Corsa EVO | `Local\acevo_pmf_physics`, `_static` | Layout from Kunos's guide as mirrored by [kerb](https://github.com/mvoof/kerb) and [live-telemetry-evo](https://github.com/albertowd/live-telemetry-evo); not yet run against the game. |
| Assetto Corsa Competizione, Assetto Corsa, AC Rally | `Local\acpmf_physics`, `_static` | The classic AC layout (same physics field order, max rpm from the static page); not yet run against the games. |

If the data stops (a new level or session, a game restart), the bridge
closes the mapping after 2 s and reopens it every 2 s (`Telemetry (evo):
stale, reopening`, then `reconnected`); the status line shows `tel evo
(waiting)` meanwhile. Offsets change between game patches: if a fresh
connection reads nothing but nonsense (gear outside R..10, rpm over 25000,
speed over 500 km/h, ten packets in a row), that provider rests for 30 s
with one log line and tries again; everything else carries on.

| Setting | Default | What it does |
| --- | --- | --- |
| `Telemetry.Enabled` | `true` | Read telemetry when a supported game runs (raw effect mode). |
| `Telemetry.GearShifts` | `true` | `Ffb.ShiftKick` on a gear change between forward gears seen in telemetry, instead of on the paddles. |
| `Telemetry.ShiftNeutralMaxMs` | `400` | EVO shows neutral for a sample or two on every shift (3, N, 4): a forward gear after at most this long in N (or R) still counts as a shift from the last forward gear. Longer is a real neutral: no kick. |
| `Telemetry.RevBuzz` | `false` | Small rumble motor rising from `RevBuzzFrom` (0.92) of the max rpm to `RevBuzzLevel` (140 of 255) at the limiter. Unverified. |
| `Telemetry.SpeedWeight` | `true` | Power steering: with telemetry speed, the spring's floor (`ConsoleBase`) and the on-wheel damper are scaled from `LowSpeedWeight` (0.35) at a standstill, rising smoothly from `SpeedLightKmh` (10) to full at `SpeedFullKmh` (80). The damper changes go to the wheel only on a step of 0.05, at most 5/s. Status: `spd 45 wt 0.71`. No telemetry: unchanged. |
| `Telemetry.KerbRumble` | `false` | Small rumble motor from the game's `kerbVibration` (0–1), up to `KerbRumbleLevel` (200). Unverified. |

## Tested on

- **Hardware:** the Xbox 360 Wireless Racing Wheel through the Xbox 360
  Wireless Gaming Receiver on WinUSB, vJoy 2.2, ViGEmBus, Windows, 2026-12.
- **Assetto Corsa EVO:** Console mode with the defaults above was the best
  of every mode tried. Direct (the game's signed force streamed as a
  constant force) went into a 2–5 Hz hands-off wobble: EVO's strong centring
  arrives through the radio and the game one loop late, and no damper small
  enough to drive through could stop it. Hybrid (fitting EVO's centring and
  playing it as an on-wheel spring) helped but toggled under braking and
  needed tuning per car.
- **Forza Motorsport 2 in Xenia** (a retail copy, `XamInputSetState`
  logged, the game showing the wheel with force feedback at 100%): about 30
  calls a second, the extra `flags` parameter always 0, two motor values
  that grow with cornering, all zero when stationary, and no direction at
  all: (large − small) against steering correlated +0.07 over 3350 samples.
  So the 360 never streamed a signed force to this wheel; the console or
  wheel turned two magnitudes into a centring force the wheel played itself,
  with no loop delay. Console mode does the same, which is why it does not
  wobble. Details: `docs/XENIA-TRACE.md`, `docs/PROTOCOL.md` 4.4.

## Raw mode

Raw mode talks to the receiver directly over WinUSB, which lets the bridge send
output packets of any shape. That is the only route to the wheel's force
feedback motor: `run` uploads a constant-force effect when the wheel connects
(and again after it reconnects), streams the game's torque into it, and on exit
or Ctrl+C stops it, frees it and turns the wheel's autocentre back on.

The cost: only one function driver can own the device, so while WinUSB owns the
receiver it is no longer an XInput device. Nothing else on the PC will see the
wheel as a controller — including the bridge's XInput backend.

To switch over without extra software, from an elevated PowerShell:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1 -Driver WinUSB
```

It binds the in-box WinUSB driver (works for genuine and clone receivers),
gives the device the project's WinUSB interface GUID
`{7E1C4F2A-3B60-4E5D-9A21-5C0F1B8D2E47}` and checks the receiver opens the way
raw mode needs. Or use [Zadig](https://zadig.akeo.ie): Options → List All
Devices, select the Xbox 360 Wireless Receiver, choose **WinUSB**, Replace
Driver.

In-box WinUSB only exposes something to open when the device's
`Device Parameters\DeviceInterfaceGUIDs` registry value names an interface
GUID; the hub's generic USB device interface cannot be used with WinUSB. Zadig
writes a random GUID there and the script writes the project's one. Raw mode
looks for the project GUID and for whatever GUIDs that value lists, so either
route works. `WheelBridge info` shows the receiver's driver, interface GUIDs and
the WinUSB path it found.

To switch back, run the same script without `-Driver` (it also removes the
`DeviceInterfaceGUIDs` value), or: Device Manager → the receiver → Update
driver → Browse → Let me pick → Xbox 360 Peripherals → Xbox 360 Wireless
Receiver for Windows.

`tools\wheel-setup.ps1 -Raw` prints this too, and reports which driver is
currently bound.

## Buttons as axes (handbrake, clutch)

Some games accept only an axis for the handbrake or clutch. Assetto Corsa EVO
is one, and the wheel has no spare axis. `Input.ButtonAxes` turns a button
into an axis. While the button is held, the axis is at full; when it is
released, the axis returns to rest. The default makes **B** a handbrake on
vJoy's **RX** axis. For a clutch on X as well:

```json
"Input": { "ButtonAxes": { "B": "RX", "X": "RY" }, "ButtonAxisRampMs": 0 }
```

- The button is still sent as a button too, to vJoy and the virtual
  controller. Bind the axis in the game.
- `ButtonAxisRampMs` (for example 80) makes the pull gradual rather than
  instant.
- The axis must be enabled on the vJoy device. If it is not, `run` skips that
  mapping and prints a hint. `info` checks it too. To add RX and RY:

  ```
  vJoyConfig 1 -f -a x y z rx ry -b 16 -p 1 -e all
  ```

  This is from an elevated prompt in the vJoy install folder, with 1 being
  the vJoy device. It sets up axes X, Y, Z, RX and RY, 16 buttons, a POV
  and all force feedback effects.
- The `run` header's `Axes:` line shows the mappings in use.

## Game menus: the virtual Xbox 360 controller

In raw mode games only see the vJoy device, which is a DirectInput wheel. Many
sims, Assetto Corsa EVO among them, only let an **XInput pad** drive their
menus. With [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)
installed, `run` adds a virtual Xbox 360 controller alongside vJoy, so the
wheel can drive menus too.

**Install ViGEmBus** with one of these:
- the installer from the releases page;
- `winget install --id ViGEm.ViGEmBus -e`;
- `tools\wheel-setup.ps1`, which offers to install it and asks first.

Without ViGEmBus the bridge runs exactly as before. It prints a note and
carries on, and `info` shows whether ViGEmBus is present.

**What the virtual controller carries** depends on `Pad.Mode`:

| `Pad.Mode` | Buttons, D-pad, thumb clicks | Left stick X / LT / RT |
| --- | --- | --- |
| `MenuOnly` (default) | `Pad.Buttons`, by default A, B, Back, Start and the D-pad | neutral |
| `Full` | every button, unless `Pad.Buttons` is set | steering / brake / throttle |
| `Off` | — no virtual controller — | |

`MenuOnly` is the default because a game that reads both devices then gets
steering and pedals from vJoy only. It never gets a second, unshaped steering
input from the pad. Use `Full` for games that only accept an XInput pad
in-car.

**Double input.** A game may see a wheel button on vJoy and the same button
on the pad at once. That is why `MenuOnly` leaves the paddles, X and Y off
the pad by default. In AC EVO a right paddle bound to gear up on vJoy also
pressed the pad's RB, which EVO's default layout uses for a camera change and
for switching menu tabs. To choose for yourself, list the buttons:

```json
"Pad": { "Mode": "MenuOnly", "Buttons": ["A", "B", "Y", "Back", "Start", "DPad"] }
```

The run header's `Pad:` line shows which buttons the pad carries. If a game still reacts twice, or its default pad bindings get in
the way while driving, hold **Back+Start for 1 s** to switch the virtual
controller off. It stays connected but goes neutral. Hold them again to switch
it back on. The state is printed, and the status line shows `pad on` or
`pad off`. While both are held, Back and Start are not passed to the pad.

**Guide.** The Guide button is passed through. On Windows, Guide on an Xbox
controller can open the Xbox Game Bar. Turn that off in Settings → Gaming →
Xbox Game Bar if it gets in the way.

**Rumble.** Rumble that a game sends to the virtual controller is ignored by
default. With `Pad.ForwardRumble: true` it goes to the wheel's rumble motors,
and the louder of it and the bridge's own texture rumble wins.

**XInput backend.** With the receiver on the Xbox driver, the wheel already
is an XInput pad, so no virtual controller is created.

**Licensing and status.**
- **ViGEmBus** is a kernel driver under the BSD-3-Clause licence.
- **Nefarius.ViGEm.Client**, the .NET client compiled into WheelBridge, is
  MIT-licensed.
- **Status:** both are by Benjamin Höglinger-Stelzer (Nefarius), who retired
  the project in 2023. The repositories are archived, but the final releases
  still work and are widely used.

## How it works

| Piece | File |
| --- | --- |
| XInput transport | `src/X360WheelBridge/Wheel/XInputBackend.cs` |
| WinUSB transport | `src/X360WheelBridge/Wheel/RawBackend.cs`, `Native/WinUsb.cs` |
| Force feedback engine | `src/X360WheelBridge/Ffb/FfbEngine.cs` |
| vJoy device | `src/X360WheelBridge/Wheel/VJoyFeeder.cs`, `Native/VJoy.cs` |
| Main loop | `src/X360WheelBridge/BridgeRunner.cs` |
| Effect protocol, never-send list | `src/X360WheelBridge/Wheel/WheelProtocol.cs` |
| Raw force output | `src/X360WheelBridge/Wheel/EffectForceOutput.cs` |
| `send`, `ffbtest`, `torque`, `ffbdemo` | `src/X360WheelBridge/Diagnostics/FfbCommands.cs` |
| Motor discovery | `src/X360WheelBridge/Diagnostics/MotorDiscovery.cs` |

The input loop runs at 250 Hz and the force output at 100 Hz, which is about as
fast as the 2.4 GHz link will usefully carry. Output packets are only sent when
the value changes, or every 250 ms to hold a steady force, so the link is not
saturated.

In raw mode the force goes out through `Wheel/EffectForceOutput.cs`. When the
wheel connects it sends reset, device gain, autocentre off, then creates one
constant effect, sets its envelope and starts it. After that each change of
torque is one 3-byte parameter update, at most one every 8 ms. The effect has
a finite duration, so if the bridge dies the wheel stops pushing within a few
seconds. While running, a stop and start every 2 s keeps it playing.

The wireless packet layout follows the Linux
[xpad driver](https://github.com/torvalds/linux/blob/master/drivers/input/joystick/xpad.c),
which is the reference implementation for this protocol: a data packet is
flagged by byte 1 being `0x01`, the gamepad report starts at byte 4, and the two
button bytes happen to use the same bit order as XInput.

## Protocol

[`docs/PROTOCOL.md`](docs/PROTOCOL.md) documents the USB protocol this is built
on: the receiver's endpoints, the input report layout and button bits, the
rumble, LED and power-off output packets, the effect-upload force feedback
protocol, and the packets that must never be sent. Every claim is marked with where it came from and how
far it can be trusted.

## Capturing a reference force stream

[`docs/XENIA-TRACE.md`](docs/XENIA-TRACE.md) covers running an Xbox 360 racing
title under the Xenia emulator with the call that sends force to the wheel
logged, so you can see the exact values a game of the era sent, and check the
bridge's output against them.

## Tests

The force decoding, waveform shapes, condition effects, output mapping, axis
shaping and the raw effect output's packet sequence are covered by tests that run anywhere:

```powershell
dotnet run --project tests\X360WheelBridge.Tests
```

## Troubleshooting

**No force feedback in game.** Check "Enable Effects" is ticked for the vJoy
device in vJoyConf, then run `WheelBridge run --verbose` and see whether packets
arrive when the game is running. No packets means the game is not talking to
the vJoy device; packets but no movement means the output side is the problem.

**The wheel does not push back at all.** Check the AC adapter, then check the
`run` header. The force line must say "wheel force feedback motor"; XInput can
only rumble. Then try `WheelBridge torque 32 3000`.

**The wheel is connected but sends no input.** Hold the Guide button about
10 s to switch the wheel off, then press it to turn it back on. The wheel can
get stuck sending status packets but no input, so far always after a bridge
restart. `run` and `monitor` print a hint when they see this. If the game is
already sending force feedback, `run` first tries a gentle re-init after 5 s
(presence inquiry, LED, autocentre on, rumble off) and says whether input came
back. Stop the bridge with Ctrl+C or by closing its window; both now run the
wheel's clean shutdown.

**The game freezes ("not responding") while the bridge runs.** Older builds
did this when their console window was paused, for example by a click in it
with QuickEdit on: console output blocked vJoy's force-feedback callback,
and the game waited on vJoy. The bridge now switches QuickEdit off for its
own window and never writes to the console from the force path. If the
console is stuck, lines are dropped and counted instead.

**Where the loop's time goes: `run --latency`.** Once a second it prints
the median and 95th percentile of these stages, in ms:

- `in->vjoy`: a wheel report received, to the steering written to vJoy.
- `ffb->out`: a constant-force update from the game, to its `08 01` packet
  on the wire.
- `out->ack`: an effect packet, to the wheel's ACK (the radio round trip).
- `in-interval`: the time between input reports.
- `write`: how long a USB write blocks the writer thread.
- `out/s`: packets sent per second by kind, the queue depth, how many updates
  were merged into a newer value, packets in flight, and ACKs received against
  packets sent per ACK class (`9` = create/block/constant, `A` = start/stop).
- `loop`: steering change to game force change, from a 10 s
  cross-correlation. This includes the game but not the radio.

Delays in the bridge's own path, from the code:

| Source | Delay |
| --- | --- |
| Run loop polls the latest report at 250 Hz | up to 4 ms (about 2 ms on average) |
| FFB tick at `Ffb.UpdateHz` 100 | up to 10 ms between the game's update and the force being computed (about 5 ms on average) |
| At most one `08 01` every 8 ms | up to 8 ms, only when the force changes faster than that |
| `Ffb.MaxSlewPerSecond` 8 | none for small, slow changes. A ±0.6 swing at 2 Hz needs 7.5/s, right at the limit; at 5 Hz it needs 20+/s, so the force becomes a late triangle wave. Try 0 (off) or 30 |
| Hybrid Fit residual low-pass (`HybridResidualHz` 4) | 27° (about 38 ms) at 2 Hz, 51° (about 28 ms) at 5 Hz. Try 0 or 10+ |
| Writes | each one holds the 125 Hz pipe for about 8 ms (measured). They run on their own thread under `Ffb.MaxPacketsPerSecond` and `Ffb.MaxInFlight`, keeping only the latest value, so a backlog can no longer build up |

**The wheel swings from lock to lock on a straight.** The game's centring
force is strong and the wheel has no damping of its own, so each correction
overshoots. The status line shows steer and force flipping sign every sample,
about 5 Hz on hardware. The loop runs game → vJoy → bridge → radio → wheel and
back, so anything the PC adds arrives late.

- **The fix is damping on the wheel itself:** `Ffb.WheelDamper` (default
  0.3). Feel it first with `WheelBridge damper 0.5` and `WheelBridge damper 1`
  (no game), then raise `WheelDamper` until the hands-off swing dies out.
- **Leave `Ffb.BridgeDamping` unset** (it is 0 while the wheel damps). At
  0.5 and above it made the rim oscillate on its own.
- **Keep `Ffb.OverallGain` at 1.0 and `Ffb.MinForcePercent` at 0** until it
  is stable. Both raise the loop gain.

**Hybrid Track (`"HybridStyle": "Track"`): experimental, and flawed.** On
hardware it ratcheted the rim to the lock twice: −0.73 to −0.98 over about
9 s, with coefficient 13 and the game's force near zero. The reason is in
the design. With no force, the centre is put at the rim itself (c = θ), so
nothing holds the rim where it is. Any small outward error in the centre
(the measured centre scale is about 1.03, not 1) then places each new
centre a little beyond the rim, and the rim follows it, update by update,
to the lock. Fit, the default, does not move the centre with the rim.
How Track works: No model and no fit: each
tick the spring's stiffness is `HybridTrackBase` + `HybridTrackLoadGain` ×
the game's force level, and its centre is put where the spring gives the
game's force at the rim's position. The status line reads, for example,
`ks 0.46 c +0.62 tau -0.31 spr 58`: stiffness, centre, game force and the
coefficient byte sent. When the game's force is near zero, the centre is
the rim's own position, so there is no pull, only the base weight. The
centre is limited to ±1 (full lock), so a large force at a low stiffness
far from the centre is cut short.

**Hybrid force feedback (`Ffb.Mode = Hybrid`).** If the on-wheel damper
does not stop the loop (on hardware even `WheelDamper` 1.0 did not, under
AC EVO), the stiff part of the game's force has to come off the loop:

- **The centring force becomes a spring on the wheel.** The bridge fits the
  game's force against the steering position over the last ~0.4 s, as
  force = −k × (steering − centre). It plays that as a spring on the wheel,
  which reacts to its own position at once. A stiff spring there cannot
  loop the way the same force sent through the game can.
- **The rest still goes through the constant effect.** Only what is left
  over (cornering load the spring does not cover, kerbs, slides) takes the
  old path, filtered and halved by default.
- **The status line shows the model.** For example
  `k  3.9 c0 +0.02 d 0.10 keff 1.12 res +0.10 spr 127`: the fitted stiffness (an asterisk if
  the latest fit was rejected and the last good one is held), the centre,
  the offset and effective coefficient,
  the constant force sent, and the spring coefficient (with `~0.4` while
  fading).
- **The spring stiffens.** The wheel's spring is linear, so the bridge
  re-sends its coefficient as the rim turns (`HybridProgressive`) and as the
  game's force rises (`HybridLoadGain`). It is smoothed over about 80 ms and
  still limited to 25 updates a second and changes of 2 counts. `d` and
  `keff` on the status line are the offset from the centre and the wanted
  coefficient before the cap at 1.0 (7F). When `keff` sits above 1 the
  spring is at full and the curve has nothing left to give.
- **Out of the car the spring fades.** That happens whenever the game's
  force is about zero.

**Assetto Corsa EVO ignores the wheel's buttons on its binding screen.** The
axes work, and Windows sees the buttons (`joy.cpl`, or winmm `joyGetPosEx` on
the vJoy device), but EVO's binding screen does not react to them. The cause
is not known. Candidates: EVO reading buttons through a
different API than axes, or disliking the vJoy device's button count (try
setting the vJoy device to 16 or 32 buttons in vJoyConf), or wanting a longer
press than the wheel's report gives. The workaround that works: the virtual
Xbox 360 controller (see [Game menus](#game-menus-the-virtual-xbox-360-controller)).
Bind the buttons in EVO to it (the default `MenuOnly` carries every button)
and keep steering and pedals on vJoy.

**Game menus ignore the wheel.** Install ViGEmBus (see
[Game menus](#game-menus-the-virtual-xbox-360-controller)) and check that the
`run` header's `Pad:` line says "virtual Xbox 360 controller".

**A button acts twice in a game.** The game is reading both vJoy and the
virtual controller. Rebind the action to one device, or hold Back+Start for
1 s to switch the virtual controller off.

**Check the force sign once:** `WheelBridge torque 24 1500` ends with a "Sign
check" line. It must say OK: a positive magnitude moves the steering value up.
The PC-side damper and spring rely on it.

**Small forces do nothing.** Raise `Ffb.MinForcePercent` to 10–20. The motor
needs a minimum drive to move at all. That step around zero also makes an
oscillation more likely (see above), so use the lowest value that works.

**The wheel fights the wrong way.** Set `Ffb.InvertForce` to true, or use the
game's own invert-force-feedback option. Assetto Corsa EVO needs
`InvertForce: true`.

**Games see two wheels.** Install HidHide, hide the physical device, and
allow-list `WheelBridge.exe`.

**`vJoy device 1 is owned by another application`.** Another feeder is running.
Close it, or point `VJoyDeviceId` at a different device.

**The receiver disappears after switching to WinUSB.** Expected — see
[Raw mode](#raw-mode) for how to switch back.

## Sources

- **[X360TrueWireless](https://github.com/NewAbbreviations950/X360TrueWireless)** — mapped the wheel's effect-upload force feedback protocol on hardware. The basis of WheelBridge X360's force feedback.
- **[nixxou/x360wheel-ffb](https://github.com/nixxou/x360wheel-ffb)** — the first Windows WinUSB bridge driving the wheel's force feedback motor; confirmed the protocol independently.
- Microsoft patent US 8,117,364 — effect blocks, the toggle bit, device control and gain
- [Linux xpad driver](https://github.com/torvalds/linux/blob/master/drivers/input/joystick/xpad.c) — wireless packet layout and output packets
- [Understanding the Xbox 360 wired controller's USB data](https://www.partsnotincluded.com/understanding-the-xbox-360-wired-controllers-usb-data/) — output packet conventions
- [XINPUT and controller subtypes](https://learn.microsoft.com/en-us/windows/win32/xinput/xinput-and-controller-subtypes) — the wheel subtype's axis mapping
- [XINPUT_VIBRATION](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_vibration) — the whole of XInput's output surface
- [Force feedback on the Xbox 360 racing wheel via the wireless receiver](https://learn.microsoft.com/en-us/answers/questions/2427669/force-feedback-on-xbox-360-racing-wheel-using-wire) — Microsoft's non-answer on the promised drivers
- [Xbox 360 Wireless Racing Wheel](https://en.wikipedia.org/wiki/Xbox_360_Wireless_Racing_Wheel) — hardware, 270° range, AC adapter requirement
- [vJoy](https://github.com/BrunnerInnovation/vJoy) — virtual device and its FFB interface
- [ViGEmBus](https://github.com/nefarius/ViGEmBus) (BSD-3-Clause) and [ViGEm.NET / Nefarius.ViGEm.Client](https://github.com/nefarius/ViGEm.NET) (MIT) — the virtual Xbox 360 controller
- [Xenia](https://github.com/xenia-project/xenia) — establishes that the console's only controller output call carried two 16-bit magnitudes

## Licence

[MIT](LICENSE). Free and open source. The protocol knowledge comes from
X360TrueWireless and nixxou/x360wheel-ffb (see [Sources](#sources)); no code
was copied from either.

## Support

WheelBridge X360 is free. If it saved your wheel from a drawer, you can support
it on [Ko-fi](https://ko-fi.com/dreadlabs).
