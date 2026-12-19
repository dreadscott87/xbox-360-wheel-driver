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
- **[x360tw]** — [X360TrueWireless](https://github.com/NewAbbreviations950/X360TrueWireless),
  `docs/protocol.md`: a Linux driver whose author mapped the wheel's force
  feedback by probing a real WRW01, with captures. Measured, but on their unit.
- **[nixxou]** — [x360wheel-ffb](https://github.com/nixxou/x360wheel-ffb),
  `x360wheel_ffb.py`: a Windows WinUSB bridge (the same setup as this project)
  driving the wheel with that protocol. Where it and [x360tw] agree byte for
  byte, treat the claim as reliable.
- **[patent]** — Microsoft US 8,117,364, which names this wheel and describes
  its force feedback protocol in general terms (no byte values).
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
| `00 F8 01 00 …`, `00 F8 02 00 …` | each time the device is opened, and alternating 01/02 about every 2 s on a healthy link **[hw]** | unknown; [x360tw] sees them when input happens but is not reported; see 2.1.2 |
| `00 05 00 F0 00 12 3F FF …` | periodically, and after LED changes | register 10 reply **[x360tw]** |
| `00 05 00 80 F1 10 7F 28 7F 0C 12 01 00 16 …` | periodically | device state report: byte 4 is register 8 (section 4.0.6) **[x360tw]** |
| `00 00 00 F0 00 …` | about every 2 s | unknown keep-alive **[x360tw]**; byte 1 = `0x00`, so no controller data |
| `00 00 00 9S CC`, `00 00 00 AS CC` | after effect-channel packets | acknowledgements (section 4.0.5) **[x360tw]** |

None of these has byte 1 = `0x01`, so none is decoded as input.
`WheelBridge monitor --backend Raw` prints each distinct one the first time it
appears, with a timestamp.

### 2.1.2 Connected but silent

A wheel state seen on the project's hardware **[hw]**:

- **Symptom.** The wheel is connected: presence and status packets keep
  arriving and nothing reports it gone. But it sends **no input reports**.
  Pressing buttons is followed by `00 F8 01` / `00 F8 02` packets instead of
  reports. F8 alone proves nothing, because it also alternates about every 2 s
  on a healthy link.
- **What cleared it.** Only a wheel power cycle: hold Guide about 10 s until
  it switches off, then press it to turn it back on. Reopening the device did
  not help.
- **Trigger.** Unknown **[unverified]**. Seen again after restarting `run`
  under a running game (AC EVO) **[hw]**, and then the 60 s hint did not fire,
  so the wheel probably sent no status packets either. Suspects: the device
  being opened and closed repeatedly by short-lived processes (a burst of
  quick CLI runs), a packet from a deep `discover` run, or the old exit
  sequence. That sequence sent six packets back to back: param 0, stop,
  `0B 03` stop-all, free, `0B 20` autocentre on, rumble off. The handle was
  then closed at once. Closing the console window skipped it altogether.
  What the bridge sends on start: the presence inquiry `08 00 0F C0` and the
  LED, a second LED when the presence answer arrives, and nothing on the
  effect channel until the first input report. So in this state it never
  got as far as `0B 04` reset or effect creation.
- **Mitigations in the bridge [unverified, untested]:**
  - The exit sequence is now spaced 20 ms apart and drops stop-all: param 0,
    stop, free, autocentre on, rumble off.
  - Closing the window (CTRL_CLOSE_EVENT) runs the same exit as Ctrl+C.
  - When the receiver reports the pad present, no input arrives for 5 s and
    the game is already sending FFB, `run` tries one gentle re-init: presence
    inquiry, LED, `0B 20`, rumble off. Nothing from the reset or power-off
    families. It then reports whether input came back. If it did not, it
    gives the power-cycle hint 10 s later.
  - The 60 s hint now also fires when the receiver said "present" and then
    went quiet, with no status packets at all.
- **Side effect.** This state produced early reports of "dead" buttons (Y)
  that work fine after a power cycle. Captures that ended early added to that.

`run` and `monitor` (raw backend) print a one-time hint when they see this,
via `Wheel/InputStallDetector.cs`. The detector is conservative and only gives
the hint while the link is alive and the pad is not reported gone. It fires
on either of two triggers:

1. No input report at all for 60 s after start or reconnect, with status
   packets still arriving or the receiver having reported the pad present.
   This can also be an untouched wheel, and the hint says so.
2. No input report for 10 s while F8 packets come faster than their 2 s rhythm
   (three or more gaps under 1 s within 10 s).

The hint is printed again only after the wheel recovers or reconnects.

### 2.1.3 B, X and Y missing during AC EVO sessions (not reproduced)

- **What was seen [hw].** During `run` sessions with Assetto Corsa EVO, a
  `run --dump-in` capture of every raw IN packet showed no B (`0x2000`),
  X (`0x4000`) or Y (`0x8000`).
  - No input report carried those bits, and no other packet appeared when
    they were pressed.
  - A, LB/RB and the D-pad arrived normally.
  - The bridge's button log matched the dump, so the bridge lost nothing:
    the wheel did not send them.
- **The effect hypothesis is not supported [hw].** The suspicion was that
  part of `run`'s effect setup stops B/X/Y until a power cycle. A long
  bisect with `send` and `monitor --buttons` could not reproduce it:
  - With the full setup loaded (reset `0B 04`, gain `0B 7F`, autocentre off
    `0B 10`, create, constant, envelope, start), every button reported
    cleanly for 45 s.
  - With `run` bridging and the bridge damper driving the motor (no game),
    every button worked: B 21, Y 25, A 22 and X 14 presses.
  - These variants made no difference: block control `06`/`07`, effect
    index 2, a spring effect type, `0B 01`/`0B 06`, register reads, and
    autocentre on or off.
- **Cause unknown [unverified].** Most likely the wheel switched itself off
  during idle gaps in those sessions, or was in the connected-but-silent
  state (2.1.2). If it comes back, the next capture should note whether the
  wheel's ring was lit, and include `monitor --buttons` straight after.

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

On the **wheel** the two bytes are swapped compared with a controller: byte 5
drives the small, high-pitched motor and byte 6 the big, deep one
**[x360tw] [nixxou]**. Rumble never turns or stiffens the rim **[x360tw]**,
which matches this project's step 3 result (vibration only) **[hw]**. Byte 4 is
not "always zero" in general: it is the effect channel's report type, and `00`
selects rumble (section 4.0).

A level of about 25% on one motor alone is not felt; 50% is **[hw]**. The
bridge's rumble texture (`Ffb.RumbleMode = Texture`) therefore lifts any
non-zero level to at least `Ffb.RumbleFloorPercent` (40% by default).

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

**Update (2026-12):** the force feedback protocol has been found by two other
projects, independently of this one, and they agree byte for byte. It is an
effect-upload protocol of exactly the kind section 4.2 below argued could not
exist. Section 4.0 documents it; it has **not yet been verified on this
project's wheel** — `WheelBridge ffbtest` is the test. Sections 4.1–4.5 are kept
as the reasoning that led here, with the wrong conclusions marked.

### 4.0 The effect-upload protocol

The wheel stores effects and plays them itself; the host uploads an effect
block, its parameter blocks, and then sends start/stop and device commands
**[patent]**. The byte values below are from **[x360tw]** (mapped by probing,
2026-10-16 to 10-18) and **[nixxou]** (a working Windows bridge), which agree.

#### 4.0.1 Framing

Two packet shapes, both 12 bytes on the same OUT endpoint as rumble:

```
 00 00 0B xx  00 00 00 00 00 00 00 00     device control / device gain (header only)
 00 01 0F C0  kk  p1 p2 p3 p4 p5 p6 p7     effect channel: report type kk + 7 bytes
```

The effect channel is the rumble packet: `kk` = `00` is rumble **[x360tw]**.
Only `00 01 0F C0` reaches it **[x360tw]**.

- **Toggle bit.** Bit 7 of `kk` is ignored (`82` ≡ `02`), and the wheel drops a
  packet identical to the one before it, treating it as a retransmission. To
  repeat a packet, flip bit 7 of `kk` **[x360tw]**; the patent describes a toggle
  bit in every message **[patent]**. `RawBackend` does this automatically for
  effect-channel packets.
- **Rumble and the toggle.** Whether the wheel compares a packet with the
  previous packet of any kind or only with the previous one of the same kind
  is not known **[unverified]**. `RawBackend` never flips rumble (`kk` = `00`),
  and compares each effect packet only with the last *effect* packet. So a
  repeat is flipped even when rumble went out in between, which is correct
  under either rule, because a flipped packet never equals an unflipped one.

#### 4.0.2 Device control (`00 00 0B xx`)

| `xx` | Meaning |
| --- | --- |
| `40`–`7F` | device gain; scales every force, the autocentre's included. `7F` = full **[x360tw] [nixxou]**. `Ffb.Mode = Console` with `ConsoleSpringSource: Autocentre` uses it as the autocentre's strength, `40 \| round(ks × 63)`; whether `40` is zero or some minimum, and how strong the range feels, is not yet measured (`WheelBridge autocentre <0-1>`) **[unverified]** |
| `02` | disable motors **[x360tw]** |
| `03` | stop all effects **[x360tw]** |
| `04` | reset: enables the motors, clears effect memory, and turns the autocentre back on **[x360tw]** |
| `05` | pause the play list **[x360tw]** |
| `10` | autocentre (the wheel's built-in spring) off **[x360tw] [nixxou]** |
| `20` | autocentre on **[x360tw] [nixxou]** |

Low 3 bits are the patent's standard device control (0 none, 1 enable motors, 2
disable, 3 stop all, 4 reset, 5 pause, 6 continue) and bits 3–5 the native
(autocentre) control **[x360tw]**, matching the patent's layout **[patent]**.
On AC power the wheel runs its autocentre with no host packets at all
**[x360tw]**.

Device gain against the autocentre **[hw]**, one observation: in a game menu
(no game force), Console mode's `DeviceGain` source with the autocentre on
and the device gain at its floor (`40 | 22`, ~0.35) let the rim swing side
to side by itself. The likely reading is that the device gain weakened the
on-wheel dampers (and springs) while the native autocentre kept its
strength, leaving an underdamped autocentre. So the device gain apparently
does **not** scale the autocentre, despite the line above
**[unverified]** — not measured directly. The bridge therefore never lowers
the gain with the autocentre on. Whether the autocentre's centre matches a
spring's centre byte 0 is measured by `WheelBridge centrecheck`
**[unverified]** until reported.

#### 4.0.3 Constant force

```
 00 01 0F C0 02 01 05 01 DD GG 00 01   create: index 01, block control 05, type 01 (constant),
                                       duration DD, gain GG, start delay 00, loops 01
 00 01 0F C0 08 01 MM 00 00 00 00 00   constant parameters: MM = signed 8-bit force
 00 01 0F C0 03 01 00 00 00 00 00 00   envelope - REQUIRED, all zero works
 00 01 0F C0 0B 08 00 01 00 00 00 00   start index 01
```

**[x360tw] [nixxou]**. Details:

- **Index 0 is rejected**; use 1 and up **[x360tw]**.
- **Direction:** `MM` positive turns the rim right (steering +), negative left.
  `20` sweeps it slowly, `40`–`7F` snaps it to the lock in about a second with
  the autocentre off **[x360tw]**.
- **Without the envelope block the effect never plays.** That is why earlier
  probing (theirs and, implicitly, ours) never moved the rim **[x360tw]**.
- **Duration** is in roughly 10 ms units; `00` plays until stopped **[x360tw]**.
  The longest finite value, `FF`, lasted about 2.7 s for [x360tw] and about
  4.5 s for [nixxou] — they disagree. A finite duration makes the wheel stop by
  itself if the host dies, which is why [nixxou] uses `FF` and restarts the
  effect (stop + start; a start while playing does not reset the timer) every
  3 s.
- **Gain** (create byte `GG`) scales the force **[x360tw]**.
- **Live update:** resend only `08 01 MM`; the force changes at once, with no
  new start **[x360tw] [nixxou]**.
- **Stop:** `0B 04 00 01` (stop index 1), device control `00 00 0B 03` (stop
  all), or `0C 01` (free) **[x360tw]**.

#### 4.0.4 Other effects

Create types follow the patent's list: `01` constant, `03`–`07` the five
periodic waves, `08`–`0B` spring, damper, inertia, friction **[x360tw]
[patent]**. Parameter report types: `03` envelope, `04` condition
(`04 ii CP PC NC PS NS DB`: centre, coefficients, saturations, deadband, in the
patent's order), `07` periodic, `08` constant **[x360tw]**. The spring holds the
rim firmly; damper, inertia and friction resist only weakly. Periodic and ramp
blocks are not mapped yet; a ramp can be done by the host with live constant
updates **[x360tw]**.

Effect operation `0B AA xx I1 I2 I3 …`: 2-bit actions in `AA` for up to three
effect indices; action 2 (`08` for the first) is start, action 1 (`04`) stop
**[x360tw]**.

Condition effects in detail:

- **Create:** `02 ii 05 tt FF FF 00 01`, with `tt` = `08` spring, `09`
  damper, `0A` inertia, `0B` friction. This is the constant force's layout
  **[x360tw] [nixxou]**. No envelope is needed: create, the condition block,
  then start **[x360tw]**.
- **Condition block:** `04 ii CP PC NC PS NS DB`, all signed bytes with `7F`
  as full scale **[nixxou]**.
  - nixxou names the fields centre, right coefficient, left coefficient,
    right saturation, left saturation, dead band. It fills them from
    DirectInput's positive/negative coefficient and saturation, each
    −1..1 × 127.
  - With the rim left of centre, only the left pair (`NC`/`NS`) pulled it
    back. A positive coefficient resists, and `FF` (−1) let the rim fall.
    A positive centre offset moves the spring's centre to the right
    **[x360tw]**.
- **Strength:** the spring at `20`–`7F` held a weighted rim completely. The
  damper only slowed a falling rim, from 1.07–1.21 s to 1.31–1.60 s at
  coefficients `20`–`7F` **[x360tw]**. So the wheel's damper is weak even at
  full scale.
- **Several effects play at once:** a constant force at index 1 and a spring
  at index 2 load together **[x360tw]**. x360wheel-ffb plays the game's
  conditions alongside its constant force, each refreshed every 2 s
  **[nixxou]**.

#### 4.0.5 Acknowledgements (IN)

Effect-channel packets with `kk` = `02`–`05`, `07`–`09`, `0B`, `0C` are answered
with `00 00 00 9S CC` (`AS CC` for `0B`) **[x360tw]**; rumble is not.

| `S` | Meaning |
| --- | --- |
| `0` | accepted |
| `1` | parameter block accepted |
| `2` | accepted (after a free) |
| `4` | rejected |
| `5` | parameter block rejected |
| `8` | effect memory full |

`CC` is a linear checksum of the 7 payload bytes. For `0B` replies the status
bit `8` is a sequence toggle, and `CC` carries per-slot "not ready" bits (`01`,
`02`, `04`) and `20` = play list paused; `80` means the started effects were
complete **[x360tw]**. Effect memory fills after roughly 55–110 creates even
with frees in between; a reset (`0B 04`) clears it **[x360tw]**.

On hardware, with `run --latency` at `UpdateHz` 100 and no output limit, each
OUT write blocked about 8 ms, ACK round trips grew from tens of ms to 430 ms,
and the input report interval rose from 8 ms to 40–107 ms: the radio link was
saturated and OUT traffic delayed IN traffic **[hw]**. Whether a bare `08 ii MM`
constant update is answered is not yet confirmed on hardware **[unverified]**;
`--latency` now prints `9-acks received/sent` to settle it. The bridge paces
output (`OutputScheduler`, see 4.0.9).

On hardware, a start (`0B 08 00 01`) was answered `A8` and the force still
applied. So `A8` is "ok, toggle set", not "memory full". Read status `8` as
memory full only in a `9S` reply to a create **[hw]**.

#### 4.0.6 Registers and device state

`00 00 0R R0`-style reads return `00 00 00 [reg]X YY` **[x360tw]**. Register 5
is the device type, `82` for the wheel (`01` for a controller); register 1 is
battery. Register 8 is the patent's device state report **[x360tw] [patent]**:

| Bit | Meaning |
| --- | --- |
| `80` | toggle |
| `40` | autocentre (native effect) running |
| `20` | motors enabled |
| `10` | effect pool empty |
| `08` | effect pool full |

The periodic `00 05 00 80 F1 …` packets carry it in byte 4 **[x360tw]**.

#### 4.0.7 After a drop-out

When the wheel drops and rejoins (by itself, or after a reset), it has lost all
host state: send the LED, `0B 04`, the gain and the autocentre setting again,
and recreate the effects **[x360tw] [nixxou]**. A wheel can also rejoin on a
different slot after a power cycle **[x360tw]**.

#### 4.0.8 Never send

`WheelProtocol.WhyDangerous` refuses these everywhere (`RawBackend.SendRawPacket`,
`discover`, `send` without `--unsafe`):

| Packet | Effect |
| --- | --- |
| `00 00 08 C0`, `00 01 08 C0` | power the wheel off **[xpad] [x360tw]** |
| any other `00 xx 08 yy` outside the LED codes `40`–`4D` | the LED / power-off family, kept off-limits as a whole |
| `00 00 09 41` | stops all input reports until a power cycle **[x360tw]** |
| `00 03 0F C0 …` | resets the wheel, about **2 s later** **[x360tw]** |
| `00 00 0F 81`–`BF` | resets the wheel **[x360tw]** |

The delayed `00 03` reset explains this project's own `discover --deep` result:
the wheel dropped after "command byte 0x04", which was really the reset from
"command byte 0x03" arriving two seconds late **[hw]**, consistent with
[x360tw]'s finding that delayed resets get blamed on later probes.

#### 4.0.9 How the bridge uses it

`run` on the raw backend (`Wheel/EffectForceOutput.cs`):

- **On connect and reconnect**, packets go out about 10 ms apart, with 50 ms
  after the reset: `0B 04` reset, `0B` gain (`Ffb.WheelDeviceGain`, default
  `7F`), `0B 10` autocentre off (or `0B 20` with `Ffb.KeepWheelAutocentre`),
  then create constant index 1 with duration `FF`, parameters, a zero
  envelope, and start.
- **Every FFB tick:** `08 01 MM` only when `MM` changes (or every
  `Ffb.ResendIntervalMs` while non-zero), at most one every 8 ms. Every 2 s a
  stop and start restarts the finite duration (as x360wheel-ffb does), so a
  crashed bridge lets go within seconds.
- **Output scheduling (`Wheel/OutputScheduler.cs`):** in `run`, packets go
  through a queue drained by a writer thread, so a write (about 8 ms on the
  125 Hz pipe **[hw]**) never delays input reading or the vJoy update. At most
  `Ffb.MaxPacketsPerSecond` (60) packets a second, constant first, then the
  Hybrid spring (index 7), then setup/start/stop/free in order, then other
  condition blocks, then rumble. A queued `08 ii`, `04 ii` or rumble update is
  replaced by a newer one. Updates wait behind a queued create or device
  control, and behind a control for the same index. At most `Ffb.MaxInFlight`
  (2) answered packets are un-ACKed at once; ACKs are matched oldest-first per
  class (`9S` or `AS`), and an entry older than `Ffb.AckTimeoutMs` (150, as
  x360wheel-ffb's ACK timeout) is dropped as lost. 50 ms follow a reset
  **[unverified on hardware]**.
- **Conditions play until stopped (`Ffb.InfiniteConditions`, default on):**
  the damper, friction and game conditions are created with duration `00`
  and never restarted, saving a stop and start per effect every 2 s. `00` is
  verified for the constant **[x360tw]**, not for conditions
  **[unverified]**. The constant and the Hybrid spring stay `FF` with the
  restart, so a crashed bridge still lets go of the strong forces.
- **On exit**, 20 ms apart: `08 01 00`, stop 1, then stop and free of each
  condition effect, free 1, `0B 20` autocentre on, rumble off.
- **On-wheel damper (`Ffb.WheelDamper`, default 0.3):** a damper is created at
  index 2 on the tick after setup, with a symmetric block (coefficient
  round(0.3 × 127) = `26`, saturations `7F`). It is started, restarted every
  2 s like the constant, and re-created after any reconnect or setup
  **[unverified on hardware]**.
- **Game conditions (`Ffb.NativeConditions`, default on):** playing spring,
  damper, inertia and friction effects from vJoy go to indexes 3–6, one per
  type. They are summed as x360wheel-ffb does: coefficients add, saturations
  take the largest. A block is sent on change, at most every 20 ms. The
  effect is stopped when the game stops it, and the PC adds no torque for it
  **[unverified on hardware]**.
- **Hybrid spring (`Ffb.Mode = Hybrid`):** a spring at index 7 (create type
  `08`) whose block comes from an online fit of the game's centring law,
  tau = −k (theta − theta0): coefficient bytes round(k × `HybridSpringGain`
  × 127), capped at `7F`, centre byte round(theta0 × 127), saturations
  round(`HybridSpringSaturation` × 127), dead band 0. A new block goes out
  at most 25 times a second, and only for a change of 2 counts or more (a
  smaller one once it has stood 200 ms). The bridge then 20 ms-limits it
  again. When the fade takes the coefficient to 0 the effect is stopped, not
  freed **[unverified on hardware]**.
- **Hybrid Track (`HybridStyle`, default):** the same spring at index 7,
  coefficient round(k_s × 127) with k_s = base + load × |force| (≤ 1). Its
  centre byte is round(c × 127), c = theta + force / k_s, clamped to ±1. A
  block goes out on any change of 1 count, at most 50 a second (25 after any
  reject). That is the busiest condition traffic yet. Whether the wheel
  keeps up is not known **[unverified on hardware]**. The bridge's own
  minimum gap between condition blocks is 18 ms.
- **On-wheel friction (`Ffb.WheelFriction`, default 0.2):** index 8, create
  type `0B`, symmetric block, kept like the damper, in both modes
  **[unverified on hardware]**.
- A `9S` ACK with `S` = 4 or 5 triggers a fresh setup, at most once every 5 s.

`MM` = round(torque × 127), where torque is `FfbEngine.ComputeTorque` passed
through the `ForceMapper` window. +MM turns the rim right **[hw]**.

**Sign chain of the PC-side damper:**

- **The chain in code.** Raw steering rising gives a positive
  `WheelMotion.Velocity`, which gives a negative bridge-damper torque. That
  becomes a negative `MM`, which pushes toward steering −. So the damper
  opposes motion, provided that +MM moves the raw steering value up.
- **What supports that.** It is stated for this wheel by **[x360tw]**
  ("positive turns the rim right (steering +)"). Locally only "+MM = rim
  right" is **[hw]**. `WheelBridge torque 24 1500` now prints a sign check
  that settles it.
- **InvertForce.** AC EVO needing `InvertForce` is DirectInput's convention:
  x360wheel-ffb notes that a negative DirectInput force means right, and
  inverts by default **[nixxou]**. It says nothing about the steering sign.
- **Hardware result [hw].** With no game and `BridgeDamping` 0.55, a flick
  kept the rim oscillating on its own. The dump showed the output torque
  with the wheel's motion 168 times and against it 153 times. A sign error
  would be lopsided, nearly always with the motion. An even split is what a
  delayed damper looks like.
- **The delay.** Input report over the radio, the 100 Hz force tick, the
  velocity smoothing and the 12 Hz filter, the slew limit, the 8 ms update
  limit, then the output over the radio. Together that is tens of
  milliseconds. At about 5 Hz that is a large part of a quarter period, and
  a high-gain velocity feedback that late pumps energy in. The on-wheel
  damper has no such loop.

#### 4.0.10 Several effects at once

- **Bench feel [hw].** `WheelBridge spring 1` (all coefficients and
  saturations `7F`, autocentre off) felt "fairly firm" but passive: it
  holds the rim towards the centre and adds nothing on its own.
  `WheelBridge torque 127` (the constant at full) felt "not a massive
  fight". So neither effect alone reaches the force remembered from the
  console. Keeping the wheel's own autocentre on while bridging
  (`Ffb.KeepWheelAutocentre`) was tried briefly, with no verdict yet.
- **Hybrid Track drove the rim to full left lock [hw].** On the first
  run (28627db, AC EVO), the rim went to the left lock on its own and
  stayed there. The status showed steering −1.00, tau +1.00, ks 1.00,
  c 0.00, spr 127. That is a block of centre 0 and coefficients `7F`,
  under which the model says the rim is pushed right, and the game asked
  for right too. So at least one of these is wrong: the centre byte's sign
  or scale (it moves with the rim in Track, so a mirrored centre runs
  away), the coefficient's sign, or the wheel keeping an older block at 50
  updates a second **[unverified]**. Next: `WheelBridge spring 0.3 6000
  0.5` and `-0.5`, which print a verdict. `Ffb.SpringCentreSign` /
  `SpringCentreScale` take the measured result, and `Ffb.SpringRunawayMs`
  guards the session meanwhile.
- **Spring centre measured [hw]** (2026-12-19, `spring 0.3 9000 0.5`):
  the rim settled at +0.516 for centre byte `40` (+0.5). So the sign is as
  assumed, and the scale is about 1.03, within the friction of the test.
  With centre 0 the rim snapped to the centre. The Track runaway was
  therefore not a mirrored centre. It was the design: with the force near
  zero the centre is the rim itself, and a slightly outward centre walks
  the rim to the lock (−0.73 to −0.98 in about 9 s, coefficient 13, twice,
  from the dump). Track is now experimental, and Fit is the default.
- **Loop delay [hw]:** in two Direct EVO sessions, cross-correlating the
  steering (IN) with the constant magnitude (OUT `08 01`) puts the force
  about 30–45 ms after the steering, with a broad peak. `run --latency`
  splits that up.
- **The spring's linearity** is assumed from the condition block's
  DirectInput layout **[unverified]**. Hybrid mode's progressive spring
  does not rely on the wheel having a curve. It re-sends the coefficient as
  the offset changes, at most 25 times a second.

- **Known.** More than one effect can be loaded and started: a constant at
  index 1 and a spring at 2 both answer a start, and a constant created at
  index 2 plays **[x360tw]**. x360wheel-ffb runs many game effects at once,
  at indexes up to 250 **[nixxou]**. The bridge has run the constant at 1
  with the damper at 2 on hardware with no rejects **[hw]**.
- **Stacking** (`Ffb.WheelDamperCount`, `ConsoleSpringCount`, up to 3
  copies each; the bridge uses at most 16 slots, indexes 1–12): if the
  wheel sums effects, copies multiply damping or spring force. How many
  effects the pool holds at once is not known: x360wheel-ffb used indexes
  up to 250 **[nixxou]**, the device state has "pool full"/"pool empty" bits
  (4.0.6) and a create answers `98` when memory is full **[x360tw]**. Feel it
  with `WheelBridge damper 1 10000 1` against `… 3` **[unverified]**.
- **Not known: how the wheel combines them.** Whether the motor command is
  the plain sum, whether that sum is clipped at one effect's full scale,
  clipped at some higher motor limit, or wraps around like an int8 would
  (a violent sign flip) **[unverified]**. Hybrid mode therefore clamps the
  constant force so that the spring's expected force plus the constant stays
  within ±1 (`Ffb.HybridLimitSum`, on by default). If the sum is clipped
  rather than wrapped, turning that off may give more force in corners:
  there is a hint that the motor can do more than one constant effect at
  `7F`, which on hardware is "not a massive fight", while the spring at `20`
  already "held the rim completely" against a weight **[x360tw]**.
- **Not known: the spring's scale.** The bridge assumes the DirectInput
  meaning: coefficient `7F` gives full force at a full-lock offset, centre
  `7F` is full right lock. **[x360tw]** only shows that byte 2 is a centre
  offset (all bytes `7F` pulled the rim past centre to the right) and that
  even `20` is strong. If the wheel's spring is stiffer than assumed,
  `Ffb.HybridSpringGain` is the calibration: about 1 / (true stiffness at
  `7F`). The residual is computed with the same gain, so the game's law
  stays whole either way **[unverified]**.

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
2. ~~**A richer hidden protocol almost certainly does not exist**, because no
   game could have driven it.~~ **Wrong** — see section 4.0: the wheel has a full
   effect-upload protocol **[x360tw] [nixxou] [patent]**. How console games
   reached it, given that `XamInputSetState` carries only two magnitudes, is
   still open; the console's own driver may have built effects from those
   magnitudes, or titles may have used an interface Xenia does not implement.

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

**Answered for one game:** Forza Motorsport 2 in Xenia, with Xenia patched to log every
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
That `flags` is 0 settles it for Forza 2: the extra parameter selects nothing
there. How the console turned the two magnitudes into the wheel's spring is
still unknown **[unverified]**; see docs/XENIA-TRACE.md for the capture.

Partial answer already: Wine's
[`xinput1_4.spec`](https://github.com/wine-mirror/wine/blob/master/dlls/xinput1_4/xinput1_4.spec),
which matches Microsoft's ordinals for binary compatibility, declares ordinal 3
as `XInputSetState(long ptr)` — two parameters — and lists no set-state variant
of any kind. Windows appears never to have exposed the extra parameter, even
privately. `WheelBridge exports` checks this against the DLL actually on the
machine, since Wine only declares what it implements.

### 4.5 What is worth probing

*Superseded by section 4.0. `discover` remains useful for rumble-channel
questions, and now skips everything on the never-send list.*

`WheelBridge discover` walks the space, cheapest first:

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
- [X360TrueWireless](https://github.com/NewAbbreviations950/X360TrueWireless) — `docs/protocol.md` ("Force found 2026-10-18") and `crates/daemon/src/wheel_ff.rs`: the wheel's effect-upload protocol, mapped on hardware. No licence file; only facts are used here, no code
- [x360wheel-ffb](https://github.com/nixxou/x360wheel-ffb) — `x360wheel_ffb.py`: a WinUSB bridge using the same protocol on Windows. No licence for its own code; only facts are used here
- US patent 8,117,364 (Microsoft) — names this wheel; describes effect blocks, the toggle bit, device control/gain and the device state report
- [Logitech DriveFX press release](https://news.logitech.com/press-releases/news-details/2006/Realistic-Racing-for-Xbox-360-Gamers-Logitech-Unveils-DriveFX-Wheel-High-Quality-Design-Axial-Feedback-Technology-Delivers-Exceptional-Racing-Experience/default.aspx) and [review](https://gamingshogun.com/2008/02/05/logitech-drivefx-review/) — a wired 360 FFB wheel driven from the rumble channel

### Reference implementations worth reading

Not sources for the 360 protocol, but for turning a PID effect set into motor
torque — the other half of getting force feedback to feel right:

- [OpenFFBoard](https://github.com/Ultrawipf/OpenFFBoard) — open source HID PID force feedback controller; its effects calculator is the closest analogue to `FfbEngine`
- [`hid-pidff`](https://github.com/torvalds/linux/blob/master/drivers/hid/usbhid/hid-pidff.c) and [hid-universal-pidff](https://github.com/JacKeTUs/universal-pidff) — Linux's HID PID implementations
- [`ff-memless.c`](https://github.com/torvalds/linux/blob/master/drivers/input/ff-memless.c) — the kernel's memoryless effect combiner, the canonical "sum the effects" reference
- [vJoyIOFeederWithFFB](https://github.com/njz3/vJoyIOFeederWithFFB) — receives FFB from vJoy and converts it to constant-torque commands, the same shape as this project
