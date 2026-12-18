# Xbox 360 Wireless Racing Wheel bridge

A user-mode driver making the Microsoft Xbox 360 Wireless Racing Wheel
(WRW01/WRW02) work on current Windows through the Xbox 360 Wireless Gaming
Receiver. It presents the wheel to games as a DirectInput wheel with force
feedback via vJoy, and maps the game's force back onto the wheel.

## State

The bridge, the vJoy device and the FFB engine are written and their maths is
tested. On the hardware (Windows PC "cortana", receiver bound to WinUSB): input
works in raw mode, and `ffbtest` drove the rim under motor power both ways.
`run`'s force path on the Raw backend (effect mode) is written but has not yet
run end to end with a game. vJoy is not installed there yet; `torque` and
`ffbdemo` exercise the force path without it. Follow `docs/TESTING.md`.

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
and streams the engine's signed torque into it. XInput can only rumble.
Periodic and condition effects are still collapsed into that one torque on the
host; uploading them natively is future work.

The wheel's **AC adapter must be plugged in** or the motors are unpowered and
every result is a zero.

## Layout

| Path | What |
| --- | --- |
| `src/X360WheelBridge/` | The bridge. C#, .NET 8, x64, Windows. |
| `src/X360WheelBridge/Ffb/FfbEngine.cs` | PID effect set collapsed to one signed torque. The heart. |
| `src/X360WheelBridge/Wheel/XInputBackend.cs` | In-box driver transport. No setup needed. |
| `src/X360WheelBridge/Wheel/RawBackend.cs` | WinUSB transport. Can send arbitrary packets (danger list enforced). |
| `src/X360WheelBridge/Wheel/WheelProtocol.cs` | Effect-protocol packet builders, IN-packet decoder, never-send list. |
| `src/X360WheelBridge/Wheel/EffectForceOutput.cs` | Keeps one constant effect alive and streams torque into it. Raw `run`'s force path. |
| `src/X360WheelBridge/Diagnostics/FfbCommands.cs` | `send`, `ffbtest`, `torque`, `ffbdemo`. |
| `src/X360WheelBridge/Diagnostics/MotorDiscovery.cs` | Closed-loop search for a command that drives the motor. |
| `tests/X360WheelBridge.Tests/` | Maths tests. Run anywhere, no Windows needed. |
| `docs/TESTING.md` | **The hardware run sheet. Start here.** |
| `docs/PROTOCOL.md` | USB protocol, with every claim sourced and graded. |
| `docs/XENIA-TRACE.md` | Capturing a reference force stream from a real 360 game. |
| `tools/wheel-setup.ps1` | Read-only Windows environment check. |
| `tools/bind-clone-receiver.ps1` | Binds the receiver to in-box xusb22 (default) or `-Driver WinUSB` for raw mode. `-WhatIf` for a dry run. |

## Commands

```powershell
cd src\X360WheelBridge
dotnet publish -c Release
# exe lands in bin\Release\net8.0-windows\win-x64\publish\x360wheel.exe

dotnet run --project tests\X360WheelBridge.Tests   # from the repo root
```

## Conventions

- Every factual claim in `docs/PROTOCOL.md` is tagged with its source and how
  far it can be trusted (`[xpad]`, `[pni]`, `[msdn]`, `[unverified]`). Keep that
  up when adding to it — the grading is the point.
- The FFB maths has been cross-checked against Linux `ff-memless.c` (direction
  convention) and OpenFFBoard (condition and periodic formulas). Check changes
  to `FfbEngine` against those rather than reasoning from first principles.
- `discover` must not send anything in the `00 00 08` command family: that
  prefix covers the LED command and the power-off command, and a stray probe
  would switch the wheel off mid-run.
