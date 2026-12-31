# HDR Gamma Fix

A small Windows tray app that fixes washed-out SDR content on HDR displays, with one click or hotkey.

<div align="center">
  <img src="ui-v1.4.png" alt="HDR Gamma Fix tray menu" />
</div>

## Why

With HDR enabled, Windows displays SDR content (the desktop, most apps, videos and games that aren't HDR) using the piecewise sRGB curve instead of the pure gamma 2.2 that SDR content is usually mastered for. Shadows come out lifted and grayish, and the whole picture looks washed out compared with HDR off.

HDR Gamma Fix loads a correction curve (a 1D LUT) into the GPU that maps SDR content from sRGB to gamma 2.2. It's based on [win11hdr-srgb-to-gamma2.2-icm](https://github.com/dylanraga/win11hdr-srgb-to-gamma2.2-icm) by Dylan Raga, wrapped in a tray app that keeps the curve applied.

## Features

- **One-click toggle:** left-click the tray icon, or use configurable global hotkeys (Apply, Revert, and/or a single Toggle shortcut, or disable them)
- **Curve matched to your brightness:** the curve is generated per monitor from Windows' SDR content brightness slider and follows it automatically when you move it
- **Stays applied:** reapplies automatically when Windows resets the curve, e.g. after opening Display Settings, signing in, unlocking, or waking from sleep
- **HDR-aware:** only affects displays with HDR on, and pauses by itself when you turn HDR off
- **Optional MHC2 Color Profile mode:** apply the curve as a native Windows 11 MHC2 HDR color profile (preserving your Windows HDR Calibration limits) to avoid NVIDIA/Chromium MPO flicker
- **Pauses for HDR games (per-monitor):** list your HDR games and the fix steps aside on the monitor running the game while keeping secondary monitors corrected, then comes back when you switch away
- **Multi-monitor:** apply to all monitors or pick one; the choice follows the physical monitor even when Windows renumbers displays
- **Lightweight & standalone:** monitor detection, LUT generation, and gamma ramp updates all run in-process via Windows APIs, with no external helper executables

## Requirements

- Windows 10 or 11 with an HDR display and HDR enabled
- [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/9.0)

## Installation

1. Download the latest zip from the [Releases](../../releases) page
2. Extract it to a folder of your choice, keeping the files together
3. Run `HDRGammaFix.exe`; the fix is applied straight away
4. Optionally, enable **Run at Startup** from the tray menu

`HDRGammaFix.exe` has no external helper tools and applies curves directly in-process. `Resources` holds fallback icons and `lut.cal` (only needed if you switch to **Use lut.cal File**), and `HDRGammaFix.pdb` is only needed to diagnose crashes.

## Usage

### Tray icon

| Icon | Meaning |
|------|---------|
| Monitor outline | Off: Windows' default curve |
| Blue monitor | On: the gamma curve is applied |
| Blue outline with pause bars | On but paused: HDR is off, the selected monitor isn't connected, or an app from **Pause for Apps** is in front. It resumes by itself. |

Hover over the icon for details, including which monitor is targeted. Left-click toggles the fix on and off.

### Menu

| Item | What it does |
|------|--------------|
| Apply sRGB to Gamma / Revert to Default | Turn the fix on or off (hotkeys shown next to them) |
| Apply to Monitor | All monitors, or one specific monitor |
| Gamma Curve | Current SDR brightness per monitor (and base HDR profile in MHC2 mode), plus the curve settings below |
| Only Apply When HDR Is On | Skip displays in SDR mode (on by default) |
| Pause for Apps... | Apps (such as HDR games) that pause the fix while they're in front |
| Run at Startup | Start with Windows |
| Remember State on Startup | Keep the last On/Off state across restarts instead of always turning on (off by default) |
| Revert on Exit | Restore the default curve when you exit (off by default) |
| Show Notifications | Brief notifications when the state changes |
| Configure Hotkeys... | Change, unbind, or disable the global hotkeys (Apply, Revert, Toggle) |

### Gamma curve

The right curve depends on the **SDR content brightness** slider in Windows HDR settings. By default the app generates the curve itself for each monitor from that slider, using the same formula as Dylan Raga's [LUT generator](https://dylanraga.github.io/gen-srgb-to-gamma-lut/), and regenerates it within a couple of seconds when you move the slider.

Under **Gamma Curve** you can:

- choose **Gamma 2.2** (default) or **Gamma 2.4** (darker; suits a dim room)
- raise the **Black Floor** if dark detail is crushed to black
- set **Per-Monitor Overrides** to customize Gamma or Black Floor individually per display (e.g. an OLED alongside an IPS)
- override the **GPU Method** (NVIDIA or AMD), which is normally detected from your graphics card
- choose **Apply Method → MHC2 Color Profile (HDR, no MPO flicker)** to apply the curve through Windows' native MHC2 HDR pipeline instead of the GDI gamma ramp
- choose **Use lut.cal File** to load `Resources/lut.cal` instead (existing customized `scripts/lut.cal` files are still recognized automatically when upgrading)

**Which Apply Method to choose:**

- **Gamma Ramp (GDI)** *(default)*: works on all Windows 10/11 setups, leaves Windows Color Management untouched, and switches almost instantaneously. Stick with this if you don't experience window flicker.
- **MHC2 Color Profile** *(Windows 11 HDR)*: uses a 1024-entry native Windows HDR LUT instead of a 256-entry GDI ramp, eliminates NVIDIA/Chromium MPO flicker, and isn't reset by Windows Calibration Loader. Preserves your existing Windows HDR Calibration profile (luminance limits, primaries, and matrix) and restores it automatically on revert.

The bundled `lut.cal` is the generator's output for 300 nits (slider 55), gamma 2.2 and the NVIDIA method. If you've edited `lut.cal`, the app keeps using it after upgrading.

### HDR games and videos

Native HDR games and videos don't have the washed-out problem, but the correction curve applies to everything on screen: it leaves highlights above SDR white alone but darkens HDR shadows and mid-tones. Add your HDR games under **Pause for Apps...**, either picking them while they're running or browsing to their `.exe`. The fix then pauses only on the monitor hosting that app (leaving other monitors corrected) and comes back when you Alt+Tab out, move the window to another monitor, or quit. To keep the fix on in a listed game anyway, press the apply hotkey while you're in it; it stays on until you switch away.

## Troubleshooting

- **Shadows look crushed or too dark:** raise **Gamma Curve → Black Floor**, or switch to Gamma 2.2 if you chose 2.4.
- **No visible change:** make sure HDR is on for that monitor (the icon shows paused if it isn't) and that the right monitor is selected under **Apply to Monitor**.
- **AMD graphics:** in GDI mode, check that **Gamma Curve → GPU Method** is AMD (the AMD method follows the generator but has had less testing than NVIDIA). In **MHC2 Color Profile** mode, GPU Method isn't needed because Windows applies the curve in PQ space on all GPUs.
- **Colors look wrong with HDR off:** keep **Only Apply When HDR Is On** checked; the curve is designed for HDR mode.
- **One app's window flickers while the fix is on (NVIDIA):** this mostly affects Chromium/Electron apps such as Chrome, Discord or Claude. It's caused by the GDI gamma ramp itself interacting with the driver's multi-plane overlay (MPO) handling. In order of preference:
  1. Switch **Gamma Curve → Apply Method** to **MHC2 Color Profile (HDR, no MPO flicker)** (Windows 11 HDR).
  2. Update the NVIDIA driver.
  3. Turn off hardware acceleration in the flickering app, if it has that setting.
  4. Add the app under **Pause for Apps...**. It won't flicker while it's in front, but its SDR content looks washed out again there.
  5. Disable MPO system-wide with NVIDIA's workaround: create the DWORD `OverlayTestMode` = `5` under `HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\Dwm` and reboot. Delete the value and reboot to undo. It may not take effect on the newest Windows 11 builds.
- **Monitor missing from the menu:** open the menu again after connecting it (the list refreshes automatically).
- **Hotkey doesn't work:** another app may already use it; pick another under **Configure Hotkeys...**
- **No notifications even though Show Notifications is on:** Windows can switch off notifications for an app's exe path, and replacing the exe in the same folder keeps that setting. First check **Settings → System → Notifications** for HDRGammaFix and switch it on. If it isn't listed, move the app to a new folder (e.g. `HDRGammaFix-v2`); Windows then treats it as a new app with notifications on. If **Run at Startup** was on, the app updates it to the new folder the first time you start it from there.

## Settings and uninstalling

Settings are stored in the registry under `HKEY_CURRENT_USER\SOFTWARE\HDRGammaFix`. When using **MHC2 Color Profile** mode, temporary `HDRGammaFix_*.icm` profiles are placed in `%SystemRoot%\System32\spool\drivers\color` and removed automatically (restoring your original HDR profile) when you choose **Revert to Default**.

To uninstall, turn off **Run at Startup**, choose **Revert to Default** and exit, then delete the app folder. Optionally delete the registry key too.

## License

MIT License. See [LICENSE](LICENSE).

## Acknowledgements

- [Dylan Raga](https://github.com/dylanraga) for the sRGB-to-gamma research, the method and the LUT generator this app builds on
