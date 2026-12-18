# Xbox 360 Wireless Racing Wheel bridge

A user-mode driver making the Microsoft Xbox 360 Wireless Racing Wheel
(WRW01/WRW02) work on current Windows through the Xbox 360 Wireless Gaming
Receiver. It presents the wheel to games as a DirectInput wheel with force
feedback via vJoy, and maps the game's force back onto the wheel.

## State

Everything testable without hardware is written, built and verified. **Nothing
has ever run against the physical wheel.** The next session is the hardware
bring-up: follow `docs/TESTING.md` step by step rather than improvising.

## The one open question

The wheel has three actuators: two rumble weights and a **separate force
feedback motor** on the steering shaft. The Xbox 360's only controller output
call carried two 16-bit magnitudes — enough for a signed torque, one channel per
direction — and the owner confirms that on a console the wheel pushed *against*
the corner being turned into, with collisions varying the sensation. So
directional force under game control is real and is the target.

What is unknown is **which command reaches that third motor**. Either the
firmware routes the standard rumble bytes to it, or the console sent a
wheel-specific packet the PC stack never emits.

The decisive test is step 3 of `docs/TESTING.md`:

```powershell
.\x360wheel.exe force 255 0 3000
.\x360wheel.exe force 0 255 3000
```

If those push opposite ways, plain XInput is sufficient and the rest is tuning.
If it is buzzing only, raw (WinUSB) mode and `x360wheel discover` take over.

The wheel's **AC adapter must be plugged in** or the motors are unpowered and
every result is a zero.

## Layout

| Path | What |
| --- | --- |
| `src/X360WheelBridge/` | The bridge. C#, .NET 8, x64, Windows. |
| `src/X360WheelBridge/Ffb/FfbEngine.cs` | PID effect set collapsed to one signed torque. The heart. |
| `src/X360WheelBridge/Wheel/XInputBackend.cs` | In-box driver transport. No setup needed. |
| `src/X360WheelBridge/Wheel/RawBackend.cs` | WinUSB transport. Can send arbitrary packets. |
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
