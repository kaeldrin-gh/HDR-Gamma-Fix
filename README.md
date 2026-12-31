# HDR Gamma Fix

A lightweight Windows tray app that fixes washed-out SDR content on HDR displays with one click or hotkey.

<div align="center">
  <img src="ui-v1.4.png" alt="HDR Gamma Fix tray menu" />
</div>

## Why

With HDR enabled, Windows maps SDR content (the desktop, apps, and SDR videos/games) with a piecewise sRGB curve instead of pure gamma 2.2, making shadows look lifted and washed out. HDR Gamma Fix applies a 1D sRGB-to-gamma 2.2 correction curve (based on [win11hdr-srgb-to-gamma2.2-icm](https://github.com/dylanraga/win11hdr-srgb-to-gamma2.2-icm) by Dylan Raga) and keeps it active automatically.

## Features

- **One-click or hotkey toggle:** left-click the tray icon, or bind Apply, Revert, and/or a single Toggle shortcut (or disable hotkeys).
- **Automatic brightness tracking:** generates each monitor's curve live from Windows' **SDR content brightness** slider.
- **Stays applied:** automatically recovers after Display Settings, sign-in, unlock, or sleep/wake resets.
- **HDR-aware:** skips displays in SDR mode and pauses automatically when HDR is turned off.
- **Optional MHC2 Color Profile mode:** applies the curve via Windows 11's native MHC2 HDR pipeline to avoid NVIDIA/Chromium MPO flicker while preserving your Windows HDR Calibration profile.
- **Per-monitor Pause for Apps:** pauses only the monitor hosting a listed HDR game/app while keeping other monitors corrected.
- **Multi-monitor ready:** target all monitors or a specific physical display, with optional per-monitor Gamma and Black Floor overrides.
- **Standalone & lightweight:** runs entirely in-process via Windows APIs with no external helper executables.

## Installation

**Requirements:** Windows 10 or 11 with HDR enabled, and [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/9.0).

1. Download and extract the latest zip from [Releases](../../releases).
2. Run `HDRGammaFix.exe` (the fix applies immediately).
3. Optionally enable **Run at Startup** from the tray menu.

`HDRGammaFix.exe` has no external helper dependencies. `Resources` holds fallback icons and `lut.cal` (only needed if you choose **Use lut.cal File**), and `HDRGammaFix.pdb` is only for crash diagnostics.

## Usage

### Tray icon

| Icon | Meaning |
|------|---------|
| Monitor outline | **Off:** Windows' default curve |
| Blue monitor | **On:** gamma curve is applied |
| Blue outline with pause bars | **Paused:** HDR is off, the target monitor is disconnected, or a **Pause for Apps** window is in front (resumes automatically) |

Hover over the icon for live status and target monitor info; left-click toggles the fix on and off.

### Menu

| Item | What it does |
|------|--------------|
| Apply sRGB to Gamma / Revert to Default | Turn the fix on or off (configured shortcuts shown next to them) |
| Apply to Monitor | Target all monitors or one specific physical display |
| Gamma Curve | Live SDR brightness readout, base HDR profile (MHC2), and curve settings |
| Only Apply When HDR Is On | Skip displays in SDR mode (on by default) |
| Pause for Apps... | Pause the fix on the monitor hosting a listed app (e.g. HDR games) |
| Run at Startup | Launch with Windows |
| Remember State on Startup | Keep the last On/Off state across restarts (off by default) |
| Revert on Exit | Restore the default curve when exiting (off by default) |
| Show Notifications | Show brief notifications on state changes |
| Configure Hotkeys... | Set, unbind (`None`), or disable Apply, Revert, and Toggle hotkeys |

### Gamma curve

**Match SDR Brightness (Automatic)** *(recommended)* generates each monitor's curve directly from Windows' **SDR content brightness** slider (using the same formula as Dylan Raga's [LUT generator](https://dylanraga.github.io/gen-srgb-to-gamma-lut/)) and updates automatically when you move the slider. Only switch to **Use lut.cal File** if you specifically want to load a custom `Resources/lut.cal` (existing customized `scripts/lut.cal` files from older versions are still picked up automatically).

Under **Gamma Curve** you can also adjust:

- **Gamma 2.2** (default) or **Gamma 2.4** (darker, for dim rooms)
- **Black Floor** to lift crushed near-black detail
- **Per-Monitor Overrides** for independent Gamma and Black Floor per display (e.g. OLED + IPS)
- **GPU Method** (NVIDIA or AMD, auto-detected in GDI mode)
- **Apply Method** (see below)

**Which Apply Method to choose:**

- **Gamma Ramp (GDI)** *(default)*: works on all Windows 10/11 setups, leaves Windows Color Management untouched, and switches almost instantaneously. Keep this if you don't see window flicker.
- **MHC2 Color Profile** *(Windows 11 HDR)*: uses a 1024-entry native Windows HDR LUT instead of a 256-entry GDI ramp, eliminates NVIDIA/Chromium MPO flicker, and isn't reset by Windows Calibration Loader. Automatically clones your existing Windows HDR Calibration profile (luminance limits, primaries, and matrix) and restores it on revert.

### HDR games and videos

Native HDR games and videos don't need SDR gamma correction—leaving the curve on darkens their shadows and mid-tones. Add them under **Pause for Apps...** (pick a running app or browse to its `.exe`). The fix pauses only on the monitor hosting that window and resumes when you Alt+Tab away, move the window to another monitor, or quit. Pressing the Apply hotkey while in a listed app keeps the fix on until you switch away.

## Troubleshooting

- **Crushed shadows:** raise **Gamma Curve → Black Floor**, or switch from Gamma 2.4 back to 2.2.
- **No visible change:** verify HDR is on (the icon shows paused if off) and the right display is chosen under **Apply to Monitor**.
- **AMD graphics:** in GDI mode, make sure **Gamma Curve → GPU Method** is AMD (less tested than NVIDIA). In **MHC2 Color Profile** mode, GPU Method isn't needed because Windows applies the curve in PQ space on all GPUs.
- **Wrong colors with HDR off:** keep **Only Apply When HDR Is On** enabled.
- **Window flickers on NVIDIA (Chrome, Discord, Electron apps):** caused by GDI gamma ramps interacting with multi-plane overlays (MPO). Try in order:
  1. Switch **Gamma Curve → Apply Method** to **MHC2 Color Profile (HDR, no MPO flicker)** (Windows 11 HDR).
  2. Update your NVIDIA driver.
  3. Disable hardware acceleration in the flickering app.
  4. Add the app to **Pause for Apps...** (stops flicker while focused, at the cost of washed-out SDR in that window).
  5. Disable MPO system-wide: set DWORD `OverlayTestMode` = `5` under `HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\Dwm` and reboot (delete the value and reboot to undo; may not apply on newest Windows 11 builds).
- **Missing monitor:** reopen the tray menu after connecting it to refresh the list.
- **Hotkey conflict:** another app already uses that shortcut; pick another under **Configure Hotkeys...**.
- **No notifications even when enabled:** check **Windows Settings → System → Notifications** for `HDRGammaFix`. If it isn't listed, move the app to a new folder name (e.g. `HDRGammaFix-v2`) so Windows re-registers it—**Run at Startup** updates its path automatically on launch.

## Settings and uninstalling

Settings live in `HKEY_CURRENT_USER\SOFTWARE\HDRGammaFix`. In **MHC2 Color Profile** mode, temporary `HDRGammaFix_*.icm` profiles in `%SystemRoot%\System32\spool\drivers\color` are removed automatically (restoring your original HDR profile) when you click **Revert to Default**.

To uninstall: disable **Run at Startup**, click **Revert to Default**, exit, delete the app folder, and optionally delete the registry key.

## License & Acknowledgements

MIT License — see [LICENSE](LICENSE). Built on [Dylan Raga](https://github.com/dylanraga)'s sRGB-to-gamma research and LUT formula.
