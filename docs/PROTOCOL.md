# Xbox 360 wireless protocol, as used by this project

What the bridge needs to know to talk to the Xbox 360 Wireless Racing Wheel
through the Xbox 360 Wireless Gaming Receiver.

**Scope.** This documents the **USB** protocol between the host and the
receiver. It does not document the 2.4 GHz radio link between the receiver and
the wheel — that is a proprietary Microsoft PHY and is not publicly specified.
The receiver is the only practical way to reach the wheel; see
[the README](../README.md#requirements).

**Confidence.** Each item below is marked:

- **[xpad]** — implemented by the Linux
  [xpad driver](https://github.com/torvalds/linux/blob/master/drivers/input/joystick/xpad.c).
  Treat as reliable; it is the reference implementation and has run on this
  hardware for years.
- **[pni]** — from
  [Parts Not Included's wired controller writeup](https://www.partsnotincluded.com/understanding-the-xbox-360-wired-controllers-usb-data/).
- **[msdn]** — Microsoft documentation.
- **[hw]** — observed on this project's own hardware (WRW wheel on a clone
  `0x0291` receiver, raw WinUSB mode). One unit, so solid for this setup but
  not proven general.
- **[unverified]** — inferred or community-reported, not confirmed here.

---

## 1. The receiver on USB

| | |
| --- | --- |
| Vendor ID | `0x045E` (Microsoft) **[xpad]** |
| Product ID | `0x0719` genuine, `0x0291` common third-party **[xpad]** |
| Transfers | Interrupt IN and interrupt OUT, one pair per pad slot |

The receiver handles four pads. Each pad slot gets its own USB interface, and
each interface carries one interrupt IN and one interrupt OUT endpoint.

| Pad slot | USB interface | IN endpoint | OUT endpoint |
| --- | --- | --- | --- |
| 0 | 0 | `0x81` | `0x01` |
| 1 | 2 | `0x83` | `0x03` |
| 2 | 4 | `0x85` | `0x05` |
| 3 | 6 | `0x87` | `0x07` |

**[unverified]** — the interface/endpoint numbering above is the widely
observed layout, but the bridge does not rely on it: `RawBackend` queries the
descriptors and takes whichever interrupt pipes the interface actually reports.
The odd-numbered interfaces belong to the headset/audio channel and are not
used here.

Packets are 32 bytes on the wire; the meaningful content is shorter.

---

## 2. Input: receiver to host

Every IN packet begins with a two-byte receiver header, and a controller report
is nested inside it starting at byte 4. **[xpad]**

```
 byte   0     1     2     3     4 ......................... 
      +-----+-----+-----+-----+---------------------------+
      | hdr | sts |  -  |  -  | controller report         |
      +-----+-----+-----+-----+---------------------------+
```

### 2.1 Receiver header

| Field | Meaning |
| --- | --- |
| byte 0, bit 3 (`0x08`) | A presence change occurred; bits in byte 1 are valid **[xpad]** |
| byte 1, bit 7 (`0x80`) | Controller is present **[xpad]** |
| byte 1, bit 6 (`0x40`) | Headset is present **[xpad]** |
| byte 1 == `0x01` | This packet carries a controller report at byte 4 **[xpad]** |

A packet whose byte 1 is not `0x01` carries no control data and must be
discarded — presence notifications arrive this way.

### 2.2 Controller report

Offsets below are relative to the start of the report (byte 4 of the USB
packet). This is the same layout the wired controller uses. **[xpad]**

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | Message type, `0x00` for an input report |
| 1 | 1 | Report length |
| 2 | 1 | Buttons, first byte |
| 3 | 1 | Buttons, second byte |
| 4 | 1 | Left trigger, `0`–`255` |
| 5 | 1 | Right trigger, `0`–`255` |
| 6 | 2 | Left stick X, signed 16-bit little-endian |
| 8 | 2 | Left stick Y, signed 16-bit little-endian |
| 10 | 2 | Right stick X, signed 16-bit little-endian |
| 12 | 2 | Right stick Y, signed 16-bit little-endian |

A report whose byte 0 is not `0x00` is not an input report and must be
discarded.

On the wheel, offset 1 is **not** a usable length: real input reports arrive
as `00 01 00 F0 00 02 …` with byte 5 (report offset 1) reading `0x02` while the
steering at bytes 10–11 is valid **[hw]**. A filter on that byte dropped every
report, so the bridge checks only byte 1 = `0x01` and report type `0x00`.

### 2.1.1 Other packets seen on the wire

On the project's receiver and wheel, besides input reports **[hw]**:

| Packet (first bytes) | When | Meaning |
| --- | --- | --- |
| `08 80` | on connect, and in answer to the presence inquiry | pad present (section 2.1) **[xpad]** |
| `00 F8 01 00 …`, `00 F8 02 00 …` | each time the device is opened | unknown |
| `00 05 00 F0 00 12 3F FF …` | periodically | unknown |
| `00 05 00 80 F1 10 7F 28 7F 0C 12 01 00 16 …` | periodically | unknown |
| `00 00 00 F0 00 …` | about every 2 s | unknown; byte 1 = `0x00`, so no controller data |

None of the unknown ones has byte 1 = `0x01`, so none is decoded as input.
`x360wheel monitor --backend Raw` prints each distinct one the first time it
appears, with a timestamp.

### 2.2.1 Reports are sent only on change

Over the receiver, the wheel sends an input report only when a control changes.
A wheel left alone is silent, possibly for minutes, and its last report remains
its current state **[hw]**. Silence therefore means "unchanged", never "zero"
or "gone": anything that samples the position must hold the last report. The
only reliable disconnect signal is a presence packet with bit 7 of byte 1 clear
(section 2.1). After opening, nothing is known until the first report; tapping
a pedal makes the wheel send a full report, steering included, without turning
the wheel.

The wheel also drops and reconnects by itself now and then — reliably after the
`--deep` candidate `00 04 0F C0 00 FF FF …` ("command byte 0x04") **[hw]**. After
a reconnect it has to be sent the LED command again (section 3.2), and its
position is unknown until it sends a fresh report.

### 2.3 Button bits

| Byte 2 | Bit | Button | | Byte 3 | Bit | Button |
| --- | --- | --- | --- | --- | --- | --- |
| `0x01` | 0 | D-pad up | | `0x01` | 0 | Left shoulder |
| `0x02` | 1 | D-pad down | | `0x02` | 1 | Right shoulder |
| `0x04` | 2 | D-pad left | | `0x04` | 2 | Guide |
| `0x08` | 3 | D-pad right | | `0x08` | 3 | unused |
| `0x10` | 4 | Start | | `0x10` | 4 | A |
| `0x20` | 5 | Back | | `0x20` | 5 | B |
| `0x40` | 6 | Left stick click | | `0x40` | 6 | X |
| `0x80` | 7 | Right stick click | | `0x80` | 7 | Y |

**[xpad]** for every bit.

Usefully, these two bytes use the same bit order and the same order of bytes as
XInput's `wButtons` field, so they can be concatenated little-endian straight
into an XInput button word. The bridge relies on this so that both backends
produce identical button data:

```csharp
Buttons = (ushort)(p[2] | (p[3] << 8));
```

### 2.4 How the wheel uses those fields

The racing wheel is an ordinary controller as far as the protocol is concerned;
it just populates a subset of the fields. **[msdn]**

| Protocol field | Wheel control |
| --- | --- |
| Left stick X | Steering, across a 270° range |
| Left trigger | Brake pedal |
| Right trigger | Accelerator pedal |
| Left / right shoulder | Paddles |
| Buttons, D-pad | As labelled on the wheel face |
| Left stick Y, right stick | Unused |

This is what `XINPUT_DEVSUBTYPE_WHEEL` describes, and it is why the wheel shows
up as a gamepad with the steering on a thumbstick axis unless something
re-presents it — which is the bridge's main job.

---

## 3. Output: host to receiver

Output packets are 12 bytes on the wireless link. The first four bytes are a
receiver header selecting what the packet is for; the payload follows. **[xpad]**

### 3.1 Rumble

```
 00 01 0F C0 00 LL RR 00 00 00 00 00
             ^  ^  ^
             |  |  +-- right motor, 0-255 (small weight, high frequency)
             |  +----- left motor, 0-255 (large weight, low frequency)
             +-------- always zero
```

**[xpad]**. The wired equivalent is `00 08 00 LL RR 00 00 00`, where byte 0 is
the packet type and byte 1 the length **[pni]**.

### 3.2 LED

```
 00 00 08 4n 00 00 00 00 00 00 00 00
          ^
          +-- 0x40 + command
```

**[xpad]** (`xpad_send_led_command`, `XTYPE_XBOX360W` case: byte 3 is
`0x40 + (command % 0x0e)`). The command codes, from the table in xpad's
comments:

| Code | Ring |
| --- | --- |
| 0 | off |
| 1 | all blink, then previous setting |
| 2–5 | quadrant 1–4 flashes, then on |
| 6–9 | quadrant 1–4 on |
| 10 | rotate |
| 11 | blink, based on previous setting |
| 12 | slow blink, based on previous setting |
| 13 | rotate with two lights |

xpad itself sends `(pad_nr % 4) + 2` (flash, then on) when a pad connects. The
bridge sends `6 + slot` (byte 3 = `0x46`–`0x49`, quadrant on) after opening and
again on every connect, because in raw mode nothing else does and the wheel's
ring otherwise keeps flashing as if still searching **[hw]**. The helper
refuses any other byte, so it can never emit `0xC0` (section 3.3).

The wired equivalent is `01 03 nn` **[pni]**.

### 3.3 Power off

```
 00 00 08 C0 00 00 00 00 00 00 00 00
```

**[xpad]**. Switches the controller off. Note that this shares the `00 00 08`
prefix with the LED command, which is why the discovery sweep in
[`MotorDiscovery.cs`](../src/X360WheelBridge/Diagnostics/MotorDiscovery.cs)
leaves that command family alone — a stray probe there would switch the wheel
off mid-run.

### 3.4 Presence inquiry

```
 08 00 0F C0 00 00 00 00 00 00 00 00
```

**[xpad]** (`xpad_inquiry_pad_presence`, sent when a wireless pad's input is
started). Asks the receiver to report whether a pad is bound to this slot; the
answer is a presence packet (section 2.1). It does not make the pad send its
input state — there is no known way to poll for that. Raw mode sends it once on
open so a connected-but-idle wheel is not mistaken for an absent one. It starts
with `0x08`, so it is **not** in the `00 00 08` LED / power-off family.

---

## 4. The force feedback command

Everything above is settled. This is the part that is not — but the search space
is far narrower than it first appears, and it is worth setting out why.

### 4.1 What a console game could actually send

The Xbox 360 emulator [Xenia](https://github.com/xenia-project/xenia) implements
the kernel exports that real titles import. Its complete set of input-related
`XamInput` exports is:

| Export | Direction |
| --- | --- |
| `XamInputGetCapabilities`, `...Ex` | read |
| `XamInputGetState` | read |
| `XamInputGetKeystroke`, `...Ex` | read |
| **`XamInputSetState`** | **write — the only one** |

And `XamInputSetState` takes exactly one payload:

```cpp
struct X_INPUT_VIBRATION {
  be<uint16_t> left_motor_speed;
  be<uint16_t> right_motor_speed;
};
static_assert_size(X_INPUT_VIBRATION, 4);
```

*(from [`src/xenia/hid/input.h`](https://github.com/xenia-project/xenia/blob/master/src/xenia/hid/input.h)
and [`src/xenia/kernel/xam/xam_input.cc`](https://github.com/xenia-project/xenia/blob/master/src/xenia/kernel/xam/xam_input.cc))*

So on the console, **a game could not send a racing wheel anything except two
16-bit magnitudes.** There was no wheel-specific force feedback API, no
directional torque call, no effect upload. Whatever the wheel did on an Xbox
360 — including getting heavier as you loaded up a corner — was produced from
those two numbers plus whatever the wheel's own firmware does with them.

### 4.2 What follows from that — and what does not

Two 16-bit magnitudes sound like a poor vehicle for force feedback, but they are
**exactly enough to encode a signed torque**: one channel per direction, 16 bits
of magnitude each. So the narrow API surface does *not* mean the wheel could
only buzz.

Owner reports confirm as much: on a console the wheel pushed **against** the
corner you were turning into, and collisions produced varying sensations. That
is directional torque under game control, varying in magnitude — which fits
"left channel pushes left, right channel pushes right" precisely.

What the API surface does tell us:

1. **The information content of any wheel force command is capped at two
   magnitudes**, one per direction. There was never an effect-upload protocol,
   an envelope, or a spring coefficient — the game recomputed a torque every
   frame and pushed it out as a pair of numbers. This is why the bridge's job is
   to *collapse* the rich PID effect set a modern game uploads down to a single
   signed torque, which is what `FfbEngine.ComputeTorque` does.
2. **A richer hidden protocol almost certainly does not exist**, because no game
   could have driven it.

### 4.3 What is inside the wheel

A [teardown of the wheel](https://newscrewdriver.com/2018/12/01/xbox-360-steering-wheel-teardown/)
reports three actuators and a sensor, not two motors:

- **Two vibration motors** in the bottom left and right corners, "appearing
  identical but having different sized weights affixed to their output shafts"
  — the ordinary rumble pair, large weight and small weight, matching XInput's
  low-frequency/high-frequency motor convention.
- **A separate force feedback motor** on the steering shaft, on its own wire
  bundle from the control board.
- **A steering angle sensor**, also on its own bundle.

**[unverified]** — this is a third-party teardown, not a schematic, but it is
consistent with the rest of the picture.

This matters: the force feedback motor is a **third actuator**, distinct from the
two rumble weights. So a command reaching the wheel has to route to it somehow.
Either the firmware interprets the standard rumble bytes as FFB motor drive on
this device, or the console emitted a wheel-specific packet. Both remain open.

### 4.3b Evidence from other Xbox 360 force feedback wheels

The Microsoft wheel was not the only force feedback wheel on the 360, and the
third-party ones are informative because they had to receive force through the
same channel.

The **Logitech DriveFX** is a *wired* Xbox 360 force feedback wheel, with "a
powerful motor built into the base of the steering column"
([Logitech](https://news.logitech.com/press-releases/news-details/2006/Realistic-Racing-for-Xbox-360-Gamers-Logitech-Unveils-DriveFX-Wheel-High-Quality-Design-Axial-Feedback-Technology-Delivers-Exceptional-Racing-Experience/default.aspx)).
A wired 360 device receives exactly one output packet shape — the 8-byte rumble
command `00 08 00 LL RR 00 00 00`, two magnitude bytes and nothing else. So
whatever the DriveFX does, it does from those two bytes.

A contemporary review states plainly how:

> "The Axial Feedback system detects rumble signals that would normally be
> translated into a shaky control pad and instead, attempts to translate that
> into wheel feedback."
> — [GamingShogun, 2008](https://gamingshogun.com/2008/02/05/logitech-drivefx-review/)

**This is the strongest available evidence that the rumble channel is the force
channel on Xbox 360.** A shipping, licensed force feedback wheel of the same
generation produced axial wheel force from the two rumble magnitudes, because
there was nothing else to produce it from.

One caveat cuts the other way, from the same review: Microsoft "restricted its
Force Feedback technology," which is why Logitech developed Axial Feedback as an
alternative. That restriction may have been purely commercial — partners could
not license Microsoft's mapping and had to infer one, which "attempts to
translate" hints at. But it leaves open the possibility that the Microsoft wheel
had a privileged path that third parties could not use. If so,
[the extra parameter below](#44-a-loose-thread-the-extra-parameter) is the most
likely shape of it.

**[unverified]** — the DriveFX quote is a review, not a datasheet.

### 4.4 A loose thread: the extra parameter

The console's output call is not quite the PC's. Compare:

```cpp
// Windows
DWORD XInputSetState(DWORD dwUserIndex, XINPUT_VIBRATION *pVibration);

// Xbox 360, per Xenia
dword_result_t XamInputSetState_entry(dword_t user_index, dword_t unk,
                                      pointer_t<X_INPUT_VIBRATION> vibration);
```

The console version carries an **extra DWORD** between the user index and the
vibration payload. Xenia names it `unk` and ignores it. Its purpose is unknown;
a flags word or an actuator selector would both fit the shape. If the wheel's
force motor was addressed separately from its rumble weights, this parameter is
the most plausible place that selection was expressed — and it is invisible from
the Windows API, which would explain neatly why the PC has rumble but no force.

**[unverified]**, and not something this project can resolve from the host side
alone. Recorded here because it is the best remaining lead.

Partial answer already: Wine's
[`xinput1_4.spec`](https://github.com/wine-mirror/wine/blob/master/dlls/xinput1_4/xinput1_4.spec),
which matches Microsoft's ordinals for binary compatibility, declares ordinal 3
as `XInputSetState(long ptr)` — two parameters — and lists no set-state variant
of any kind. Windows appears never to have exposed the extra parameter, even
privately. `x360wheel exports` checks this against the DLL actually on the
machine, since Wine only declares what it implements.

### 4.5 What is worth probing

`x360wheel discover` walks the space, cheapest first:

1. **The rumble command's two bytes.** Tests whether the firmware routes them to
   the force motor. Needs no special setup — reachable from plain XInput, and
   the first thing to try.
2. **Unused bytes of the rumble packet.** The wireless rumble command has payload
   bytes that are always zero (offsets 7–11, plus offset 4). If a wheel-specific
   field rides along in the packet the wheel already receives, this is where it
   would be. Swept by default in raw mode.
3. **Undocumented command bytes and header variants.** Byte 1 selects the command
   (`0x00` and `0x01` are accounted for); byte 2 is `0x0F` for rumble and `0x08`
   for the LED family. Swept by `--deep`. This is also where a separate
   force-motor command would live if the `unk` parameter above mapped onto a
   distinct wire command.

Detection is closed-loop: the wheel reports its own steering position, so
applying a candidate to a released wheel and watching for movement identifies a
command that produces torque without a human in the loop. `--interactive` covers
commands that produce resistance rather than motion.

If a candidate wins, its packet shape is written to `Ffb.RawForcePacket` and the
bridge uses it from then on. `discover-results.json` records the measured
deflection of every candidate either way.

---

## 5. Sources

- [Linux xpad driver](https://github.com/torvalds/linux/blob/master/drivers/input/joystick/xpad.c) — the reference implementation for both directions
- [Understanding the Xbox 360 wired controller's USB data](https://www.partsnotincluded.com/understanding-the-xbox-360-wired-controllers-usb-data/) — wired packet conventions
- [XINPUT and controller subtypes](https://learn.microsoft.com/en-us/windows/win32/xinput/xinput-and-controller-subtypes) — the wheel subtype's control mapping
- [XINPUT_VIBRATION](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_vibration) — the whole of XInput's output surface
- [Xenia](https://github.com/xenia-project/xenia) — `xam_input.cc` and `hid/input.h` establish the console's input API surface
- [Xbox 360 steering wheel teardown](https://newscrewdriver.com/2018/12/01/xbox-360-steering-wheel-teardown/) — two rumble weights plus a separate force feedback motor
- [Logitech DriveFX press release](https://news.logitech.com/press-releases/news-details/2006/Realistic-Racing-for-Xbox-360-Gamers-Logitech-Unveils-DriveFX-Wheel-High-Quality-Design-Axial-Feedback-Technology-Delivers-Exceptional-Racing-Experience/default.aspx) and [review](https://gamingshogun.com/2008/02/05/logitech-drivefx-review/) — a wired 360 FFB wheel driven from the rumble channel

### Reference implementations worth reading

Not sources for the 360 protocol, but for turning a PID effect set into motor
torque — the other half of getting force feedback to feel right:

- [OpenFFBoard](https://github.com/Ultrawipf/OpenFFBoard) — open source HID PID force feedback controller; its effects calculator is the closest analogue to `FfbEngine`
- [`hid-pidff`](https://github.com/torvalds/linux/blob/master/drivers/hid/usbhid/hid-pidff.c) and [hid-universal-pidff](https://github.com/JacKeTUs/universal-pidff) — Linux's HID PID implementations
- [`ff-memless.c`](https://github.com/torvalds/linux/blob/master/drivers/input/ff-memless.c) — the kernel's memoryless effect combiner, the canonical "sum the effects" reference
- [vJoyIOFeederWithFFB](https://github.com/njz3/vJoyIOFeederWithFFB) — receives FFB from vJoy and converts it to constant-torque commands, the same shape as this project
