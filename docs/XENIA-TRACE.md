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

## Feeding it back

The trace is directly useful to this project: it is a reference force stream to
check `FfbEngine.ComputeTorque` against. If a game asks for a steady left force
of a given magnitude, the bridge should end up sending roughly what Forza sent
for the same situation. Send `ffbtrace.txt` along with notes on what you were
doing in each run.
