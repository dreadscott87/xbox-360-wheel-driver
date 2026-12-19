# Bring-up checklist

A run sheet for the first session on the Windows PC. Work down it in order —
each step depends on the one before, and each one produces something worth
reporting back before moving on.

Have ready: the receiver, the wheel, **the wheel's AC adapter**, and somewhere
the wheel can turn freely without being held.

**If the wheel is connected but nothing reacts** (no input in `monitor`,
buttons "dead"): hold Guide about 10 s until the wheel switches off, then
press it to turn it back on. A wheel can get stuck sending status packets but
no input (PROTOCOL.md 2.1.2); `run` and `monitor` print this hint when they
detect it.

**Status (December 2026):** steps 0–2 and the raw-mode steps 1–6 below have
been run on hardware. The force feedback motor answers the effect-upload
protocol (`ffbtest` drove the rim both ways), not the rumble bytes. What is
left: raw step 7 (`torque` and `ffbdemo`, the run-time force path), then steps
5–6 (vJoy and a game) with the receiver on WinUSB.

---

## Step 0 — Build

```powershell
cd src\X360WheelBridge
dotnet publish -c Release
cd bin\Release\net8.0-windows\win-x64\publish
```

Everything below runs from that directory.

**Report:** any build errors, verbatim.

---

## Step 1 — Does Windows see the receiver?

```powershell
powershell -ExecutionPolicy Bypass -File ..\..\..\..\..\..\tools\wheel-setup.ps1
```

Expected: the receiver is found and bound to `xusb22`.

If it is found but has **no driver**, it is a clone — point it at the in-box
driver by hand (Device Manager → Update driver → Browse → Let me pick → Xbox
360 Peripherals → Xbox 360 Wireless Receiver for Windows).

**Report:** the whole output.

---

## Step 2 — Does the wheel report?

```powershell
.\WheelBridge.exe info
```

Expected: one XInput slot connected. The **subtype** line is the interesting
part — `Wheel (0x02)` means Windows recognises it as a racing wheel.

```powershell
.\WheelBridge.exe monitor
```

Turn the wheel, press both pedals, press every button and the D-pad.

**Report:**
- the subtype from `info`
- whether the steering value covers roughly `-32768`..`32767` at full lock
- whether the pedals move **independently** (they should be separate channels)
- any button that does not show up

This step alone confirms whether the input side is sound.

---

## Step 3 — Do the motors do anything at all?

**Plug in the AC adapter.** Nothing below can work without it.

```powershell
.\WheelBridge.exe force 255 0 3000
.\WheelBridge.exe force 0 255 3000
.\WheelBridge.exe force 255 255 3000
```

Hold the wheel lightly for each one.

**Report, for each of the three:** nothing / buzzing in the rim / the wheel got
harder to turn / the wheel actually tried to turn — and if it turned, which way.

This is the question the whole project turns on, and it is the single most
useful thing you can tell me.

The Xbox 360 had exactly one output call for controllers, carrying two 16-bit
magnitudes — enough for a signed torque, one channel per direction (see
[the protocol notes](PROTOCOL.md#4-the-force-feedback-command)). Those are the
same two numbers `force` is sending here. But the wheel has *three* actuators:
two rumble weights and a separate force feedback motor. So this test is asking
which of them the rumble bytes actually reach.

- **The wheel pushes or resists, and `255 0` opposes `0 255`** — that is the
  answer. The firmware routes these bytes to the force motor, everything works
  from plain XInput, and the rest is tuning `Ffb.OutputMode` and gains.
- **Buzzing only** — the bytes reach the rumble weights but not the force
  motor, so the console used a different wire packet. That is what raw mode and
  `discover` are for, and the unused rumble payload bytes are the first place to
  look.
- **Nothing at all** — check the AC adapter before concluding anything.

---

## Step 3b — Is there a hidden Windows entry point?

```powershell
.\WheelBridge.exe exports
```

Thirty seconds, no hardware needed. The Xbox 360's output call carried a DWORD
that Windows' `XInputSetState` does not have, and XInput has always shipped
exports reachable only by ordinal. This dumps the table and flags any unnamed
export that is not already accounted for.

### What to expect

Wine reimplements XInput and matches Microsoft's ordinals for compatibility, so
its
[`xinput1_4.spec`](https://github.com/wine-mirror/wine/blob/master/dlls/xinput1_4/xinput1_4.spec)
is a good preview of the real table:

| Ordinal | Export |
| --- | --- |
| 1 | `DllMain` |
| 2 | `XInputGetState` |
| 3 | **`XInputSetState(long ptr)`** — two parameters |
| 4 | `XInputGetCapabilities` |
| 5 | `XInputEnable` |
| 7 | `XInputGetBatteryInformation` |
| 8 | `XInputGetKeystroke` |
| 10 | `XInputGetAudioDeviceIds` |
| 100 | `XInputGetStateEx` |
| 108 | `XInputGetCapabilitiesEx` |

Ordinal 3 takes two arguments — no extra DWORD. Wine lists no set-state variant
at all, which is most of the answer already.

Wine only declares what it implements, though, so the real DLL has more:
ordinals 101–104 are documented by the reverse-engineering community
(`XInputWaitForGuideButton`, `XInputCancelGuideButtonWait`,
`XInputPowerOffController`, `XInputGetBaseBusInformation`). Note also the gaps
at 6 and 9 — the tool reports those as unused ordinal slots rather than as
mystery exports.

So: expect every real unnamed export to be one of 100–104 or 108, and expect the
closing line to read "No unknown entry point here." Anything else — especially
something live at ordinal 9 or 105–107 — would be a genuine find.

**Report:** the output, especially any line marked `UNKNOWN`.

## Step 4 — Automatic discovery

Centre the wheel. Take your hands off it.

```powershell
.\WheelBridge.exe discover
```

Then, hands on this time, answering after each candidate:

```powershell
.\WheelBridge.exe discover --interactive
```

**Report:** `discover-results.json`, written next to the executable. It contains
every candidate and its measured deflection, which is what makes two runs
comparable.

---

## Step 5 — The vJoy chain

Install vJoy 2.2.2.0 and configure device 1 in vJoyConf: axes X, Y, Z, at least
15 buttons, one discrete 4-way POV, and **Enable Effects** ticked.

```powershell
.\WheelBridge.exe info
```

Expected: device 1 exists, has the axes, and force feedback is enabled.

```powershell
.\WheelBridge.exe run
```

With the receiver on WinUSB, the header should say
`Force: wheel force feedback motor (constant-force effect)`. On XInput it says
rumble only: XInput cannot drive the steering motor.

Open `joy.cpl` and select the vJoy device. Turn the wheel and press the pedals.

**Report:** whether the vJoy axes track the wheel, and whether the steering is
smooth or steppy.

---

## Step 6 — Forces from a real game

With `WheelBridge run --verbose` running, start a game that has force feedback,
bind the vJoy device, and drive.

Use the raw backend (receiver on WinUSB), which is what `Auto` picks when it
is available. The status line's `mm` is the magnitude currently sent to the
wheel (−127…127, + = right).

**Report:**
- whether `pkts` in the status line climbs once you are driving (that is the
  game uploading effects)
- whether `mm` moves, and whether the wheel pushes **against** the corner
  (self-aligning). If it pulls *into* the corner, set `Ffb.InvertForce`: games
  differ in the sign convention of DirectInput constant force
- what the `--verbose` log says the game is creating — constant force, spring,
  damper, periodic
- what the wheel actually does
- **rumble texture** (`Ffb.RumbleMode`, `Auto` by default): `rmb s/b` in the
  status line is the two rumble bytes, and `upd N/s` is how many force
  updates per second the game really sends. Report that number. Drive over
  kerbs and rough surfaces, and hit something. Report:
  - whether the rumble is felt;
  - whether it is too much (`Ffb.RumbleGain`) or too faint
    (`Ffb.RumbleFloorPercent`);
  - whether smooth road stays silent (if not, raise
    `Ffb.RumbleTextureThreshold`, default 0.03);
  - whether the steering force feels the same as with `"RumbleMode": "Off"`.
- **virtual controller** (needs ViGEmBus; `info` says whether it is there):
  the `run` header's `Pad:` line. In `joy.cpl` an "Xbox 360 Controller"
  should appear next to vJoy. Report:
  - whether AC EVO's menus can be driven with the wheel's buttons and D-pad;
  - whether anything acts twice in-car;
  - whether holding Back+Start for 1 s prints the toggle and `pad off`.
- **buttons**: with `Input.ButtonDebounceMs` at 20, tap X (the contact that
  bounced) in `joy.cpl` and check it gives one press per tap. If it still
  doubles up, try 40
- **stability on a straight** (`Ffb.BridgeDamping` 0.15, `Ffb.MaxSlewPerSecond`
  8, `OverallGain` 1.0, `MinForcePercent` 0):
  - First, with no game running, run `run` and flick the rim by hand. It
    should feel heavier the faster it moves, and come to rest. If it speeds
    up or buzzes, the damper sign is wrong; set `BridgeDamping` to 0 and
    report it.
  - In the game, drive straight with a light grip, then let go briefly.
    Report whether steer and force still flip sign every status sample.
  - If it still swings, try `BridgeDamping` 0.25, then 0.4, and report the
    lowest value that stops it.
  - Try `MaxSlewPerSecond` 0 (off) against 8 and say which is calmer. A slew
    limit can also add lag.
  - Report whether kerbs and impacts still feel sharp.
- **on-wheel damper** (`Ffb.WheelDamper`, raw mode):
  - Before a game, run `WheelBridge torque 24 1500` and report its "Sign
    check" line.
  - Run `WheelBridge damper 0.3`, then `damper 0.6`, then `damper 1`. Flick
    the rim each time and report whether it feels heavier and stops sooner.
  - Run `WheelBridge spring 0.5` and turn the rim off centre: it should pull
    back.
  - In AC EVO, with `BridgeDamping` unset (the `Damping:` header line says
    "automatic: off while the wheel damps"), drive straight hands-off.
    Report the lowest `WheelDamper` that stops the swing. Only then raise
    `OverallGain` for more corner force.
- **steering lead** (`Input.SteerLeadMs`, 35 by default; the header's
  `Input:` line shows it). In EVO, hands-off on a straight and
  braking-and-letting-go: compare 0, 35 and 50 and report whether the 2 Hz
  bounce goes. Watch for the steering feeling twitchy or overshooting on
  quick corrections (then lower it).
- **latency** (`run --latency`): one Direct session and one Hybrid Fit
  session in EVO. Steer slowly left and right for 20 s, then drive. Send
  the `latency ms med/p95` lines. `loop` needs 10 s of steering before it
  shows anything. Then try Fit with `"HybridResidualHz": 0` and with 10,
  and report whether it still bounces.
- **kicks and clunks**: upshift and downshift with telemetry, then with
  `"Telemetry": { "Enabled": false }` on the paddles. `bridge-log.txt` should
  have one `kick up g3→g4` / `kick down g4→g3` line per shift. Up should be
  a sharp jolt with a high buzz, down a heavier double clunk with a deep one.
- **speed weight**: crawl in the pits: lighter rim, status `spd 12 wt 0.36`;
  at speed `wt 1.00`.
- **telemetry** (EVO): the header's `Telemetry:` line, then on track the
  status shows `tel evo g… …rpm` and a `Telemetry: … connected` line. With
  the automatic gearbox: a kick on each shift? With paddles: one kick per
  shift, not two? A line saying `implausible data` means the layout is
  wrong for this EVO version: report it with the game version. Then try
  `"Telemetry": { "RevBuzz": true, "KerbRumble": true }`.
- **presets**: `WheelBridge preset` lists them; `WheelBridge preset
  more-fight`, restart `run`, compare with `preset baseline` and `light`.
  Check the rest of `config.json` (e.g. `InvertForce`) was left alone.
- **release defaults** (delete `config.json` or run `init` first): EVO at
  270°, FFB 70%, dynamic damping 50. Does it feel as good as the tuned
  config with no settings? Watch `p95 … gain …` settle over a few laps and
  check `learned.json` appears. (`DeviceGain` with the autocentre on swung
  the rim in a menu: Effect stays the default.)
- **nudges and centre** (hands off): `WheelBridge centrecheck`. If it says
  MISMATCH, set the `SpringCentreTrim` it prints and run it again until
  aligned. Then in EVO: are the nudges near centre gone? Try
  `"ConsoleDirectDeadband"` 0.08 (default), 0.12, and
  `"ConsoleDirectChangeOnly": true`; and `"KeepWheelAutocentre": false` with
  `"ConsoleSpringCount": 4` (no second centre).
- **fight back**: `ConsoleSpringCentreLead` 0.7 (default), then 0.9 and 0.4:
  does the wheel push back on turn-in? Any chatter at centre or on straights?
- **shift kick and kerbs**: shift up and down with the paddles: a short
  jolt each time? Too much: `ShiftKickForce` 0.1 or 0 (rumble only), or
  lower `ShiftKickRumble`. Ride a kerb: a burst? If it fires on ordinary
  corners, raise `ImpactThreshold` to 0.4.
- **stacking**: `WheelBridge damper 1 10000 1`, then `… 2`, `… 3`: is
  each heavier? If yes, try `Ffb.WheelDamperCount` 2–3 in Console mode
  against the hands-off wobble, then `ConsoleSpringCount` 2 for more
  centring. Report the header's `Slots:` line and any `98` (memory full).
- **Console mode** (`"Mode": "Console"`): first feel the native autocentre
  range with `WheelBridge autocentre 0`, `0.5`, `1` (does `0` still pull?).
  Then EVO with `ConsoleSpringSource` `Effect`, then `Autocentre`: hands-off
  on a straight and after a dab (any wobble?), and whether corners load up.
  Send the status lines (`cons ks … src …`). If it feels too light in
  corners raise `ConsoleGain`; too stiff at rest, lower `ConsoleBase`.
- **onset and braking** (Fit): brake hard on a straight and watch `spr`; it
  should stay steady (no 127 → 0 → 127). Dab left/right and let go, and
  accelerate hands-off: the force should build, not nudge. If it feels
  vague, try `Ffb.ForceRiseLimitPerSecond` 6; if still abrupt, 2. The spring
  should fade only in the pits or menus, after about 1.5 s.
- **steering curve** (`Input.SteerCurve`, `SteerCurveMix`): EVO at 840° on
  a ~270° wheel is about 3× quick. Hands-off on a straight with a small
  nudge, compare curve 1 (linear), 1.5 mix 1, 2.0 mix 0.6 and 2.0 mix 1;
  report whether the rim still "goes mental", and whether corner turn-in
  feels late or vague.
- **output budget** (`run --latency`, Fit, `UpdateHz` 40): send the `out/s`
  lines with `Ffb.MaxPacketsPerSecond` 60, then 40 and 90, and with
  `Ffb.MaxInFlight` 2, then 0. Watch `in-interval` (it should stay near 8 ms)
  and `out->ack`. The `9-acks a/b sent` pair settles whether a bare `08 01 MM`
  is answered: if `a` stays well below `b` while constants go out, it is not,
  and `MaxInFlight` 2 holds the constant back (use 0). Also check that the
  damper still plays after a minute (duration `00`); if it fades, set
  `"InfiniteConditions": false` and report it.
- Spring bench, 2026-12-19 **[hw]**: centre 0 snapped to the centre (OK),
  and centre +0.5 settled at +0.516 (sign right, scale about 1.03).
- **spring centre sign and scale, before any more Hybrid.** Track once
  pinned the rim at the left lock. With no game, run each of these, holding
  the rim well to the other side of the target and letting go as it
  starts, and send the "Spring verdict" lines:
  - `WheelBridge spring 0.3 6000 0` (does the spring itself centre?)
  - `WheelBridge spring 0.3 6000 0.5` (hold the rim left first)
  - `WheelBridge spring 0.3 6000 -0.5` (hold the rim right first)

  If a verdict says mirrored, set `"SpringCentreSign": -1` and repeat. If
  it gives a `SpringCentreScale`, set that and repeat. Then try Track
  again. A `SAFETY: spring runaway` line in `run` means the guard switched
  the spring off for that session.
- **hybrid Track** (experimental, `"HybridStyle": "Track"`; it ratcheted
  the rim to the lock on hardware, see the README; skip unless asked). Hands-off on a straight, throw-and-let-go, and corners, as below.
  Report whether straights feel nearly free and corners heavy, and give the
  `ks`/`c`/`tau` readings mid-corner. Watch for "dropping to 25/s" in the
  log (the wheel rejecting 50 blocks a second). If corners feel weak, raise
  `HybridTrackLoadGain`. If straights bounce, lower `HybridTrackBase` or
  try `HybridTrackResidualGain` 0. Compare with `"HybridStyle": "Fit"`.
- **hybrid mode** (`"Mode": "Hybrid"` under `Ffb`, raw mode). Check that
  the header's `Force:` line says Hybrid. Then:
  - **Menus and pits.** The rim should be light and the status line should
    show `spr 0`.
  - **Hands-off on a straight.** Report whether the 5 Hz wobble is gone.
    Read `k` off the status line (EVO is expected near 4).
  - **Throw the wheel and let go.** Report whether it settles in one or two
    swings.
  - **Corners.** Report how heavy they feel against Direct. Then try
    `HybridResidualGain` 1.0, and `HybridLimitSum` false, one at a time.
    Report any clunk, buzz or sudden flip at full lock with the sum limit
    off: that would mean the wheel wraps the sum (PROTOCOL.md 4.0.10).
  - **If the wheel itself buzzes or oscillates** (fast, small, with no game
    loop involved), lower `HybridSpringGain` to 0.5, then 0.25. The wheel's
    spring may be stiffer than assumed.
  - **Progressive spring** (`HybridProgressive` 1.5 by default). Turn the
    rim slowly towards the lock in a slow corner and report whether it gets
    harder smoothly or in steps, and whether you hear the steps. Compare
    `HybridProgressive` 0, 1.5 and 3. Then compare a fast corner with a
    slow one for `HybridLoadGain` (0 vs 0.5 vs 1). Read `d` and `keff` off
    the status line: when `keff` is above 1.00 the spring is at its cap.
  - Run with `--dump-in hybrid.log` once and send it: it has every spring
    block sent (`04 07 …`).
  - Report whether the rumble texture is still there (`RumbleMode` Auto).
- **restart under a running game**: with the game in a session, stop the
  bridge with Ctrl+C, start it again, and drive. Then do the same closing
  the window instead of Ctrl+C. Report whether the wheel comes back without
  a power cycle, and whether `run` printed "Trying a gentle re-init" and then
  "Input is back" or the power-cycle hint. If it goes silent, leave
  `monitor --backend Raw --verbose` running for 30 s, move the wheel, and
  send the packet list: it shows whether the receiver sends anything at all
  in that state.

If packets arrive but the wheel is silent, the game side is correct and
everything left is the output mapping. If no packets arrive, the game is not
talking to the vJoy device and it is a binding or "Enable Effects" problem.

---

## If step 3 was buzzing only

That is the expected outcome, and the point at which raw mode earns its keep.

1. Switch the receiver to WinUSB. From an elevated PowerShell in the repo:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1 -Driver WinUSB -WhatIf
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1 -Driver WinUSB
   ```

   That binds the in-box `winusb.inf` "WinUsb Device" entry, sets the device's
   `DeviceInterfaceGUIDs` to the project's WinUSB interface GUID
   `{7E1C4F2A-3B60-4E5D-9A21-5C0F1B8D2E47}` (without it in-box WinUSB exposes
   nothing to open), restarts the device if needed, and then opens the
   receiver exactly the way raw mode does, so a green result means step 2 will
   pass. Alternatively use [Zadig](https://zadig.akeo.ie) (Options → List All
   Devices → the receiver → WinUSB → Replace Driver); raw mode also finds the
   GUID Zadig generates.
2. `.\WheelBridge.exe info` — it should now report WinUSB access as available.
   If not, it says why: still on xusb22, or on WinUSB but with no interface
   GUID (re-run the script above).
3. `.\WheelBridge.exe monitor --backend Raw` — confirm input still works. If it
   does, the raw protocol decode is correct and the output side can be trusted
   to reach the wheel. The wheel only reports changes, so when you let go the
   line freezes with "(no change Ns)" — that is normal. Any status packets
   that are not input reports are printed once each as "non-input packet";
   `--verbose` prints every packet. Note them in your results.
4. `.\WheelBridge.exe discover --backend Raw` — the unused bytes of the rumble
   packet get swept here, which XInput cannot reach. It asks you to tap the
   brake once first, so it has the real resting position. Each candidate shows
   how many new reports arrived while it was applied: `0 reports` means nothing
   on the wheel moved at all.
   If the wheel disconnects mid-run, discover waits up to 10 s for it to reconnect, asks for another
   brake tap, and offers to carry on from the next candidate. The results file
   marks `Lost` and `Tried` per candidate.
5. `.\WheelBridge.exe discover --backend Raw --deep --interactive` — undocumented
   command bytes as well. Packets on the never-send list (PROTOCOL.md 4.0.8)
   are skipped, including "command byte 0x03", whose delayed reset was what
   dropped the wheel after "command byte 0x04" in the first run.
6. **The effect-upload force feedback protocol** (PROTOCOL.md section 4.0,
   found by two other projects). AC adapter in, space around the wheel, a light
   hand near the rim:

   ```powershell
   .\WheelBridge.exe ffbtest
   ```

   It resets the wheel's effects, sets full gain, switches the autocentre off,
   uploads a constant force at index 1 and plays `+32` (of 127), then `-32`,
   then `0`, 1.5 s each, tracing the steering position every 100 ms. Every
   packet sent and every reply (`ACK block load: accepted`, …) is printed. It
   always stops the effect and turns the autocentre back on at the end, on
   Ctrl+C, and on errors; if the program is killed outright, the effect still
   stops by itself within a few seconds (finite duration), but the autocentre
   stays off until the next `ffbtest`, `send 00000B20` or power cycle.

   **Expect:** the rim turns right in the `+` phase and left in the `-` phase,
   and the results show `moved +…` then `moved -…`. If it is too gentle to see,
   try `--force 64`; `--ms` sets the phase length (200–2000).

   To poke at single packets:

   ```powershell
   .\WheelBridge.exe send 00000B7F 00000B10        # gain full, autocentre off
   .\WheelBridge.exe send 00000B20                 # autocentre back on
   ```

   `send` prints each packet as sent (including the automatic toggle bit on
   repeats) and the wheel's replies for `--gap` ms (300) after it. It refuses
   the never-send list unless given `--unsafe`.

7. **The run-time force path, without vJoy.** `run` drives the wheel through
   one long-lived constant-force effect: it is set up once per connection and
   each torque change is a single `08 01 MM` update (PROTOCOL.md 4.0.3).
   `torque` and `ffbdemo` use exactly that output:

   ```powershell
   .\WheelBridge.exe torque 32 3000       # hold +32 for 3 s: rim goes right
   .\WheelBridge.exe torque -32 3000      # rim goes left
   .\WheelBridge.exe torque 32 10000      # 10 s: longer than the effect's own
                                        # duration, so this proves the keepalive
   .\WheelBridge.exe ffbdemo              # sine, amplitude 32, period 4 s, 20 s
   .\WheelBridge.exe ffbdemo --force 64 --period 2 --seconds 10
   ```

   `torque` bypasses the config. `ffbdemo` goes through the same mapping as
   `run` (`MinForcePercent`, `MaxForcePercent`, `OutputSmoothing`,
   `WheelDeviceGain`). Each prints the steering every 250 ms, every reply from
   the wheel, and at the end the counts of setups, updates and rejections.

   **Expect:** `torque` holds the rim to one side for the whole time,
   including the 10 s run (if the force fades after ~3-4 s, the keepalive is not
   working). `ffbdemo` swings the rim slowly left and right. Both end with
   `setups 1` and `rejections 0`. Afterwards the wheel's own centring should be
   back. Also try switching the wheel off and on during an `ffbdemo`: it should
   pick up again by itself (`setups 2`).

Send me the full `ffbtest` output from step 6, the `torque` and `ffbdemo` output
from step 7, and `discover-results.json` from
step 4 and from each raw run. Between the
deflection numbers and what you felt, that is enough to work out what the wheel
responds to and to widen the search in the right direction.

## Bisect: which command stops B, X and Y? (PROTOCOL.md 2.1.3)

> Done on hardware. No single command, nor the full setup, reproduced it,
> and the effect hypothesis is not supported (PROTOCOL.md 2.1.3). The steps
> are kept here in case the symptom returns.

Close `run` and anything else that has the receiver open; only one program
can hold it. For each step below:

1. Power-cycle the wheel (hold Guide about 10 s, then press it).
2. Check the baseline: `WheelBridge monitor --buttons`. Press B, X and Y.
   You should get `+B -B`, `+X -X`, `+Y -Y`. Then Ctrl+C.
3. Run the step's `send`.
4. `WheelBridge monitor --buttons` again. Press A, B, X and Y three times
   each, and leave the D-pad alone. Report which buttons appear, and any
   `packet` lines or D-pad events you didn't cause.

The steps:

| Step | Command |
| --- | --- |
| reset alone | `WheelBridge send 00000B04` |
| gain alone | `WheelBridge send 00000B7F` |
| autocentre off alone | `WheelBridge send 00000B10` (afterwards `send 00000B20` turns it back on) |
| zero-force effect: create, magnitude 0, envelope, start | `WheelBridge send 00010FC002010501FFFF0001 00010FC0080100 00010FC00301 00010FC00B080001` |
| all of run's setup, in order | `WheelBridge send 00000B04 00000B7F 00000B10 00010FC002010501FFFF0001 00010FC0080100 00010FC00301 00010FC00B080001 --gap 50` |

Notes:

- `send` waits 300 ms after each packet (`--gap`) and prints the IN packets
  in that time. That includes the ACKs (`00 00 00 9S` / `AS`).
- The effect has the finite duration `FF`, so it ends by itself after a few
  seconds.
- Every program that opens the receiver (`send` and `monitor` too) sends the
  presence inquiry and the LED first. `monitor` alone leaves every button
  working, so those two are not the suspects.
- The toggle bit (bit 7 of the effect report type) is handled per process.
  A repeat within one `send` goes out flipped. A new process starts with it
  clear. That only matters if a `send` starts with the very effect packet
  the previous one ended with, which none of the lines above do. The
  `00 00 0B` device controls are not on the effect channel and take no
  toggle.
- If none of the single steps reproduces it, the next suspect is the
  constant stream itself: `WheelBridge ffbtest`, or `WheelBridge torque 0 5000`.

## Reverting

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\bind-clone-receiver.ps1
```

puts the receiver back on the Xbox 360 driver from WinUSB (or from no driver at
all) and removes the `DeviceInterfaceGUIDs` value. By hand: Device Manager → the receiver → Update driver → Browse → Let me pick → Xbox 360
Peripherals → Xbox 360 Wireless Receiver for Windows. Or uninstall the device
with "delete the driver software" ticked and re-plug it.
