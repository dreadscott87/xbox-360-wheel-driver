# Capturing what a real game sent to the wheel

Forza Motorsport 2 is the title this wheel was designed alongside, which makes
it the best available reference for what the force stream *should* look like.
The useful thing is not disassembling it — it is watching it run.

[Xenia](https://github.com/xenia-project/xenia) implements
`XamInputSetState`, the single output call an Xbox 360 title had. Logging that
call while driving a lap gives you the exact force values Forza intended,
frame by frame, with no reverse engineering at all.

## Why not just disassemble the game

Worth being clear about what a binary can and cannot answer.

**It can tell you:**

- the value the game passes in `XamInputSetState`'s mystery second parameter
  (see [protocol notes §4.4](PROTOCOL.md#44-a-loose-thread-the-extra-parameter))
- whether it branches on `XINPUT_DEVSUBTYPE_WHEEL` and computes forces
  differently for a wheel than for a pad
- how it maps physics to the two magnitude channels

**It cannot tell you:**

- the wire packet that reaches the wheel. That is produced *below* the game, by
  the console's XAM and wireless stack. The game never sees it, so it cannot be
  recovered from the game.

Everything in the first list is also observable by logging the call at runtime,
in an afternoon rather than a week, and without a PowerPC disassembler or an
XEX decryptor. That is what follows.

## The patch

Xenia's `XamInputSetState` has no logging. Add some:
[`src/xenia/kernel/xam/xam_input.cc`](https://github.com/xenia-project/xenia/blob/master/src/xenia/kernel/xam/xam_input.cc)

```cpp
dword_result_t XamInputSetState_entry(dword_t user_index, dword_t unk,
                                      pointer_t<X_INPUT_VIBRATION> vibration) {
  if (!vibration) {
    return X_ERROR_BAD_ARGUMENTS;
  }

  // ---- trace ----------------------------------------------------------
  XELOGI("FFBTRACE user={} unk={:08X} left={} right={}",
         static_cast<uint32_t>(user_index), static_cast<uint32_t>(unk),
         static_cast<uint16_t>(vibration->left_motor_speed),
         static_cast<uint16_t>(vibration->right_motor_speed));
  // ---------------------------------------------------------------------

  uint32_t actual_user_index = user_index;
  if ((user_index & 0xFF) == 0xFF) {
    actual_user_index = 0;
  }

  auto input_system = kernel_state()->emulator()->input_system();
  return input_system->SetState(user_index, vibration);
}
```

Then filter the log:

```powershell
Select-String -Path xenia.log -Pattern FFBTRACE > ffbtrace.txt
```

Build instructions are in Xenia's own README; it is a `xb setup` / `xb build`
on Windows with Visual Studio.

## What to capture

Four short runs, each maybe twenty seconds, noting what you were doing:

| Run | What to do | What it isolates |
| --- | --- | --- |
| 1 | Sit still in the pits, wheel centred | The idle baseline. Is anything sent at all? |
| 2 | Long steady left-hand corner | Does one channel rise while the other stays at zero? |
| 3 | Long steady right-hand corner | Does the *other* channel rise? |
| 4 | Drive into a wall | Do both channels spike together? |

## What the answers mean

**If runs 2 and 3 light up opposite channels** — that settles it. The two
channels are a signed torque, one per direction, exactly as the wheel behaves in
your hands. `Ffb.OutputMode = Bidirectional` is correct, and the bridge's model
is right.

**If both corners drive the same channel** — the channels are not directional,
and the wheel is deriving direction some other way. That would be a surprise
worth knowing about early.

**If `unk` is anything other than zero** — that is the most interesting possible
outcome. It is the one parameter the Windows API does not have, and if the force
motor was addressed separately from the rumble weights, this is where that
selection most plausibly lived. A non-zero or varying value here is a genuine
find and reshapes the raw-mode search.

**If the magnitudes are quantised to multiples of 256** — the game is thinking
in 8-bit values, which matches the wireless rumble packet carrying one byte per
channel. Useful for knowing the real resolution ceiling.

## The other experiment

Since you will have both the game and the wheel, there is an end-to-end test
worth doing on its own:

1. Set Xenia's HID driver to XInput, with the receiver on the in-box driver.
2. Bind the wheel and drive a lap in Forza 2.

Xenia forwards the game's `X_INPUT_VIBRATION` straight to `XInputSetState` on
Windows, which is the same path `WheelBridge force` uses. So this is the desk test
from [the run sheet](TESTING.md) driven by a real game instead of a synthetic
sweep — with the advantage that Forza is sending the values the wheel was tuned
for. If the wheel comes alive here, the rumble channel reaches the force motor
and everything downstream is tuning.

Xenia's Forza 2 compatibility varies by build, so treat a failure to boot as a
Xenia problem rather than a wheel finding.

## Without patching Xenia: Canary, SDL and the bridge's pad log

A route that needs no Xenia build, using Xenia Canary on the Windows PC with
the wheel on the bridge (raw backend) and the bridge's virtual Xbox 360
controller. What it rests on, read from Xenia's source (not checked here):

- `XamInputSetState(user, flags, X_INPUT_VIBRATION*)` is the title's only
  FFB call. Xenia drops `flags` and passes the left/right 16-bit motor values
  to the host.
- With `hid = "sdl"` and `controller_subtypes = "0:wheel"`, Xenia reports
  subtype WHEEL to the game, so Forza drives it as a wheel. SDL then calls
  `SDL_RumbleGamepad(left, right, 0)` on the host pad: the bridge's ViGEm
  controller.
- `log_level = 3` logs each `XamInputSetState` call's arguments in hex,
  `flags` included.

### Xenia Canary config (`xenia-canary.config.toml`)

```toml
[HID]
hid = "sdl"
controller_subtypes = "0:wheel"   # slot 0 reports as a wheel

[Logging]
log_level = 3
log_file = "xenia.log"
```

Check the key names against your Canary build's own config file; Canary
renames options from time to time.

### Bridge settings

- `"Pad": { "Mode": "Full" }`. Full maps the wheel as a 360 wheel would
  read: steering 1:1 to left stick X, full range, with no deadzone, curve or
  lead (`Input.SteerCurve` and `SteerLeadMs` only touch vJoy); accelerator to
  the right trigger, brake to the left; every button 1:1. Leave
  `Pad.ForwardRumble` off.
- Run with the motor idle, so the capture is only what the game asked:

  ```powershell
  WheelBridge run --no-ffb --pad-rumble-log fm2-idle.csv
  ```

  `--no-ffb` holds the constant at 0 and turns off the on-wheel damper,
  friction, game conditions and rumble texture. vJoy still runs, but Xenia
  reads only the virtual 360 controller. Make sure Xenia picks the ViGEm
  pad as player 1 (the header prints its XInput slot as `user`).

The CSV has a `#` line describing the columns, then
`t_ms,large,small,led,user,steer,accel,brake,pad_lx,buttons`, one line per
ViGEm notification, repeats included, with the steering and pedals at that
moment. ViGEm reports bytes (the high byte of XInput's 16-bit value), so the
low 8 bits are only in Xenia's log; line the two up by time if they matter.

### The four runs

One file each, about 30 s, noting what you did:

1. **idle**: in the car, stationary, hands off. Does Forza send anything at
   rest (a hold force, a centring value)?
2. **left corner**: a steady left-hand corner at speed.
3. **right corner**: the same to the right. With 2, it shows which motor
   carries which direction.
4. **wall**: drive into a wall or barrier at moderate speed. Shows the
   impact path.

Then, for each:

```powershell
WheelBridge rumblelog-summary fm2-left.csv
```

It prints the update rate and interval, the range of each motor, whether
both are ever on at once (never: a signed force split across the two),
the correlation of (large − small) with steering, and the quantisation (a
common step in the byte values). Send the CSVs, the summaries and
`xenia.log`.

## What Forza 2 sent (2026-12) [hw]

Forza Motorsport 2 in Xenia, with Xenia patched to log every
`XamInputSetState` call, on the user's own copy, the game showing the wheel
with force feedback at 100% (2026-12) **[hw]**:

- About 30 calls a second.
- The second parameter (`flags`, Xenia's `unk`) was **always 0**.
- Left and right are both 16-bit. The large value is stepped (common values
  0, 154, 153, 255, 134); the small one varies continuously.
- Over 3350 samples, against the steering (ViGEm high bytes): large vs
  |steer| +0.35, vs signed steer −0.25; small vs |steer| +0.48, vs signed
  −0.43; (large − small) vs signed steer +0.07.
- Stationary: everything 0.

So Forza **never sends a direction**: it sends two magnitudes that grow with
cornering. A centring force must have been made inside the console or the
wheel from those, most likely by setting the strength of a spring or of
the wheel's autocentre, plus vibration **[inference]**. A spring played by
the wheel has no loop delay, which would explain why the console never
wobbled where a host-side constant force does. This is what
`Ffb.Mode = Console` copies.

The same numbers are recorded in PROTOCOL.md 4.4.

## Feeding it back

The trace is directly useful to this project: it is a reference force stream to
check `FfbEngine.ComputeTorque` against. If a game asks for a steady left force
of a given magnitude, the bridge should end up sending roughly what Forza sent
for the same situation. Send `ffbtrace.txt` along with notes on what you were
doing in each run.
