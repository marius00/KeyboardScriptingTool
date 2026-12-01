# OpenRGB LED backend — notes

Implementation lives in this folder:
- `ILedProvider.cs` — backend abstraction (Logitech SDK / OpenRGB).
- `OpenRgbLedProvider.cs` — OpenRGB SDK client (connects to `127.0.0.1:6742`).
- `OpenRgbKeyMapping.cs` — KST key name → OpenRGB LED name (`"Key: X"`) table.
- `LedProviderFactory.cs` — picks the backend (OpenRGB preferred if reachable; else Logitech).

Colors are percentages `[0,100]` everywhere in KST; the OpenRGB provider scales to bytes `[0,255]`.

## How it behaves (recap)
- Direct mode is entered **lazily** on first `SetColor`, so the user's normal effect keeps
  running until a script actually paints a key.
- On alt-tab away / exit, `RestoreState()` switches the device back to the mode it was in at
  startup (`_originalModeIndex`) via `UpdateMode`, so the effect resumes.
- On startup, `RescanDevices()` sends a raw OpenRGB rescan packet (id 140) before connecting,
  because OpenRGB.NET 3.1.1 doesn't wrap that command. This works around the G910/G915 getting
  into a "detected but won't render" state that a GUI rescan fixes. See below.

## Known OpenRGB quirks observed on the G910 Orion Spectrum
- OpenRGB sometimes has the keyboard detected but **won't render** until "Rescan Devices" is
  clicked in the GUI. KST pushes frames successfully (no socket error) but nothing lights up.
  The startup rescan is the mitigation. If it still happens, the manual drill is:
  OpenRGB GUI → Rescan Devices → restart KST.
- `Original mode index 0` — on the G910, mode 0 appears to be "Direct". Restoring to it is
  therefore not a colorful effect. Not a problem, just don't be surprised.

---

# TODO / checklist for adding the Logitech G915 (planned ~Sep–Oct 2026)

The G915 should work through the exact same OpenRGB path — it's another per-key Logitech
keyboard. The likely deltas are **LED naming** and **device selection**. Work through this:

1. **Dump the G915's actual LED names.** The mapping is name-based and per-keyboard. Temporarily
   log every `keyboard.Leds[i].Name` in `OpenRgbLedProvider.Start()` (or `ResolveKeyIndices`),
   run KST, and read `log.txt`. Compare against `OpenRgbKeyMapping._ledNames`.
   - Check the "mapped N keys" line: if N is low, names don't match and need fixing.

2. **Fix `OpenRgbKeyMapping` for G915 differences.** Expect:
   - **Macro keys:** G915 has **G1–G5** only (current map has G1–G9; extras just won't resolve,
     which is fine, but confirm G1–G5 names match — may be `"Key: G1"` or similar).
   - **Media keys / volume roller:** G915 exposes media controls the G910 didn't. Add mappings
     only if scripts need them.
   - **TKL variant** (G915 TKL) has **no numpad** — those keys simply won't resolve; harmless.
   - **Logo / brand LED** naming may differ (`"Key: Logo"` guess may be wrong).
   - Consider whether the same table can serve both boards, or whether to key the mapping by
     device name. A single superset table is fine as long as names don't *collide*.

3. **Device selection when both keyboards are present.** `Start()` currently grabs the **first**
   `DeviceType.Keyboard`. With a G910 *and* G915 connected, that's ambiguous. Options:
   - Add a `"LedDeviceName"` setting (substring match against `Device.Name`) alongside the
     existing `"LedBackend"` setting in `SettingsRootNode`.
   - Or prefer an exact/substring name match, falling back to first keyboard.

4. **Confirm Direct mode.** Verify `SetCustomMode` finds a "Direct" (or "Custom") mode on the
   G915; if it throws, check the mode list OpenRGB reports and adjust.

5. **Wireless (Lightspeed) considerations.** The G915 is wireless. Detection/reconnect may be
   flakier than the wired G910 — the startup rescan matters more here. If the device drops and
   reconnects at runtime, KST won't recover (it connects once in `Start()`); a runtime
   reconnect/re-enumerate is a possible future enhancement if this proves annoying.

6. **Re-test the lifecycle** on the G915: colors show → alt-tab restores the effect → alt-tab
   back re-enters Direct → exit restores the effect.

---

# G915 G-keys over Lightspeed (HID++ 2.0), probed 2026-12-01

Found with `Tools/KstHidProbe`: `KstHidProbe hidpp` (read-only discovery) and
`KstHidProbe hidpp-listen [pid] [slot] [--for s]` (G-key software control on, decode, off again).

Implemented in `KST/InputProviders/LogitechHidInputProvider.cs`, on top of the HID++ transport in
`KST/InputProviders/Hidpp/HidppChannel.cs` (the probe links that same file).

## What this unit reports
- **Receiver:** PID **0xC547** ("USB Receiver"), not the 0xC539 that web sources list for the G915.
  The keyboard is in **slot 0x01**. Receiver pairing register: `"G915 KEYBOARD"`, wpid 0x407C.
- **Protocol:** HID++ 4.2. Name via feature 0x0005: `G915 WIRELESS RGB MECHANICAL GAMING KEYBOARD`.
- **HID interface:** the receiver's `mi_02` interface. `col02` is the 20-byte long-report
  collection (usage page 0xFF00 / usage 0x0002), `col01` is the 7-byte short collection.
  The G910 used usage page 0xFF43 / usage 0x0602 instead, so filter on report length, not usage.

| Feature | ID | G910 index | G915 index |
| --- | --- | --- | --- |
| G-keys | 0x8010 | 0x08 | 0x11 (count 5) |
| M-keys | 0x8020 | 0x09 | 0x12 (count 3) |
| MR | 0x8030 | 0x0A | 0x13 |
| Wireless device status | 0x1D4B | n/a | 0x04 |

Feature indexes differ per board. The provider must look them up with root `getFeature`
(feature index 0x00, function 0) and never hardcode them.

## Activation
- Request: `11 01 11 2A 01 00 ..` = long report, device 0x01, feature index 0x11,
  function 2 (`setSwControl`) with software id 0xA, parameter 1. Answer: `11 01 11 2A 01 ..`.
- The G910 packet `11 FF 08 2E 01` is the same call: device 0xFF (wired), index 0x08, sw id 0xE.
- Right after enable the G915 sent one empty G-key notification: `11 01 11 00 00 00 ..`.
  Treat it as "no change", not as a key release.
- Off again: same call with parameter 0. KstHidProbe does this on exit.

## Notification layout (confirmed by key presses, 2026-12-01)
Same layout as the G910. Every press gives a down report AND an up (all-zero) report, so
"hold" behaviour works on G915 G-keys too.

    11 01 11 00 <lo> <hi>   G-keys: lo 0x01..0x10 = G1..G5, all-zero = release
    11 01 12 00 <m>         M-keys: 0x01 = M1, 0x02 = M2, 0x04 = M3, all-zero = release
    11 01 13 00 <r>         MR: 0x01 = pressed, 0x00 = release

## Reconnect (confirmed with the power switch, 2026-12-01)
- **Power off:** nothing arrives. The receiver sent no `10 01 41` link-down report.
- **Power on:** `11 01 04 00 01 01 01` = wireless device status (0x1D4B) notification, sw id 0.
  This is the reconnect signal.
- **G-key software control is lost** on reconnect: pressing G1 after power on gave no report.
  The provider must re-send `setSwControl(1)` when the 0x1D4B notification arrives.
- Because power off is silent, a G-key held at power off never gets its release. On reconnect,
  emit "up" for every key still in the last mask and reset the mask to 0.
- Other notifications with sw id 0 also arrive and must be ignored by feature index:
  `11 01 0A 10 ..` (RGB effects 0x8071, around power on) and `11 01 07 00 ..` (battery 0x1001).
- If the keyboard is off when KST starts, the slot answers with an error. Retry slowly
  (same 2 s backoff as the G910 path) until the device answers.

## Other traffic on the same collection
With OpenRGB running, the read loop also sees OpenRGB's answers on the per-key lighting
feature (index 0x0B = 0x8081), for example `11 01 0B 57 ..`, `11 01 0B 67 ..`, `11 01 0B 77 ..`.
OpenRGB uses software id 7. Rules for the provider:
- Only treat a report as a key event when byte 3 is `00` (software id 0 = notification) and
  byte 2 is the G/M/MR feature index.
- Use a software id other than 7 for KST's own requests (the probe uses 0xA, the G910 code 0xE).

## Still to confirm by hand
Run this, then do the steps below. Ctrl+C turns software control off again.

    dotnet run -c Release --project Tools/KstHidProbe -- hidpp-listen C547 1

1. Whether M-keys still switch onboard lighting/profiles while G-key software control is on.
   If they do, try software control on 0x8020 too (function 2 is a guess for that feature).
2. Real sleep (idle timeout) should take the same reconnect path as the power switch.
   Check it once with the finished provider.
3. The same over the USB-C cable (expected: PID 0xC541, device index 0xFF).

## Before shipping (applies to both boards)
- `SetColor` and `Flush` currently log at **INFO** (kept for live debugging). Drop them back to
  **Debug** before release so `log.txt` isn't spammed on every key/frame. Keep the
  "Entered OpenRGB Direct mode" / rescan / init lines at INFO.
- The provider assumes little-endian (x64) for the raw rescan packet — fine for this app.
