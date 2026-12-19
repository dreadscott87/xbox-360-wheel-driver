# Changelog

## v1.0.0 — 2026-12

The first release of WheelBridge X360, for the Xbox 360 Wireless Racing Wheel
(WRW01/WRW02) through the Xbox 360 Wireless Gaming Receiver. The force
feedback protocol was mapped by
[X360TrueWireless](https://github.com/NewAbbreviations950/X360TrueWireless) and
[nixxou/x360wheel-ffb](https://github.com/nixxou/x360wheel-ffb); this is an
independent implementation from their documented findings.

### Features

- **DirectInput wheel with force feedback** via vJoy: steering, separate
  throttle and brake, buttons, paddles and D-pad; a full PID effect engine.
- **Real torque on the steering motor** over WinUSB (raw mode), through the
  wheel's effect-upload protocol.
- **Console mode** (the default): the game's load sets the stiffness of
  springs the wheel plays itself, plus a load-dependent **corner fight** (the
  centre lead) and a deadbanded direct path for road detail. No hands-off
  wobble in Assetto Corsa EVO, unlike streaming the game's force.
- **On-wheel effects:** stacked springs, dampers and friction run on the
  wheel, so they act without the radio and game loop's delay.
- **Auto-gain:** learns each game's force level (p95) and remembers it per
  game in `%APPDATA%\WheelBridge\learned.json`.
- **Game telemetry** from shared memory for AC EVO, Assetto Corsa, ACC and
  AC Rally: an upshift kick and a downshift clunk from the real gear
  (automatics too), with the paddles as the fallback.
- **Speed-sensitive weight:** lighter at parking speed, full from 80 km/h.
- **Rumble:** road texture extracted from the game's force, kerb and impact
  bursts, shift rumble on the motors.
- **Low-latency output scheduler:** a writer thread, latest value only, with
  urgent edges first, after the radio was found to saturate.
- **Presets:** `WheelBridge preset baseline | more-fight | light`, merged into
  your config with a `.bak` kept.
- **Virtual Xbox 360 controller** (ViGEmBus, optional) for menus that only
  take XInput.
- Diagnostics: `info`, `monitor`, `torque`, `ffbtest`, `centrecheck`,
  `run --latency`, and more.

### Known limitations

- Windows only (10/11, 64-bit).
- Force feedback needs the receiver bound to WinUSB (`tools\bind-clone-receiver.ps1
  -Driver WinUSB`, or Zadig). While WinUSB owns it, the receiver is not an
  XInput device. Genuine and clone receivers both work.
- The wheel's AC adapter must be plugged in, or the motors do nothing.
- Tuned and tested on Assetto Corsa EVO. Other games should work, but the
  defaults may need tuning (`InvertForce` is per game; EVO needs `true`).
- Telemetry is read only for the AC family named above.
- `ConsoleSpringSource: DeviceGain` is experimental.
- `Ffb.Mode` Hybrid and Direct are alternatives to Console. Direct
  wobbles hands-off in EVO; Hybrid needs tuning per car.
- Periodic effects are collapsed into one torque on the PC, not played on
  the wheel.
