<p align="center">
  <img src="https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.2.4/docs/logo.png" width="96" height="96" alt="PerfOverlay">
</p>

<h1 align="center">PerfOverlay</h1>

<p align="center">
  One line of live numbers, always on top in the corner. Transparent, borderless, click-through friendly.
</p>

<p align="center">
  <a href="README.md">简体中文</a> · <b>English</b>
</p>

<p align="center">
  <b>Built with</b> C# · WPF · .NET Framework 4.8 &nbsp;|&nbsp; <b>Platform</b> Windows 10 1809+ / 11 · x64 &nbsp;|&nbsp; <b>Size</b> 1.5 MB single file &nbsp;|&nbsp; <b>Version</b> v1.2.6.1 &nbsp;|&nbsp; <b>License</b> MIT
</p>

---

![PerfOverlay control panel and overlay](https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.2.4/docs/screenshot.png)

> Left: control panel. Top right: overlay on a dark background. Bottom right: overlay on a light background.

## Metrics

| Metric | Default | Description |
|---|---|---|
| CPU usage | off | Whole-system, kernel counters |
| Memory usage | off | Whole-system, hover for used / total |
| FPS | **on** | Presentation rate of the foreground app, 1-second window |
| 1% Low | **on** | Average of the slowest 1% of frames over the last 10 s |
| Frame time | off | Median interval between presents, in ms |
| VRAM usage | off | Dedicated memory, same source as Task Manager |
| GPU usage | off | Whole-GPU utilization, NVIDIA / AMD / Intel |
| CT | off | CPU temperature, registers first, ACPI fallback |
| GT | off | GPU temperature, no driver and no admin needed |
| Time | off | Hour:minute, reorderable like any other metric |
| CPU frequency | off | Effective clock in GHz to two decimals (e.g. 3.90); hover for base and percentage |
| Core peak | off | Busiest logical core usage (CTOP); hover for core index and average |

Only **FPS** and **1% Low** are on at first launch — the default is one short line. Metrics you leave off never open a counter and hold no handles.

- **Appearance**: theme Light / Dark / System (instant) · font size S / M / L · text colours = white (default) + the seven panel theme text colours (Sky / Mint / Sakura / Seasalt / Dusk / Latte / Aurora) + a "Theme" chip at the end (follows the current panel theme; Aurora renders per-character gradient text) · text outline · opacity 30–100% · refresh 0.25–2 s · horizontal / vertical layout · panel theme Sky / Mint / Sakura / Seasalt / Dusk / Latte / Aurora (gradient)
- **Language**: Chinese / English, one click in the footer (instant, no restart); follows the Windows display language on first launch
- **Items**: drag to reorder (left column top-down, then the right column) · click the name bubble to rename a metric on the overlay, with one-click restore
- **Interaction**: drag to move (position is remembered) · double-click to open the panel · right-click menu (panel / hide / exit; the overlay menu and tray menu take their background / rim / hover colours from the panel theme by default) · tray double-click opens the panel
- **Behavior**: lock position · click-through · start at login · tray icon · monitor selection · reset to the top-right corner
- **Color shift**: temperature ≥ 80 °C and memory / VRAM ≥ 90% turn the number red, and it reverts when the reading comes back down

<p align="center">
  <img src="https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.2.4/docs/console-dark.png" width="620" alt="Control panel, dark theme">
</p>

## How the numbers are computed

- **FPS**: presents of that app within 1 s divided by the actual elapsed time; at least 4 frames before it reports anything.
- **Frame time**: the **median** interval between consecutive `Present` calls in the same window. It is the reciprocal of FPS: 16.7 ms = 60 FPS, 6.9 ms = 144 FPS. The median ignores one-off hitches and answers "how long is a typical frame"; the slowest 5% lives in the hover text.
- **1% Low**: take the slowest 1% of frame times over the last 10 s, average them, invert — same definition as CapFrameX / MSI Afterburner. Nothing is reported below 100 frames.
- **VRAM**: `\GPU Adapter Memory(*)\Dedicated Usage` matched to the adapter by LUID, identical to Task Manager.
- **GPU**: `\GPU Engine`, busiest engine selected, same source as Task Manager.
- **CT / GT**: CT reads the die registers when the temperature component is installed, otherwise falls back to the firmware ACPI thermal zone; GT uses WDDM adapter performance data.
- **CPU frequency (CS)**: `Processor Frequency × % Processor Performance` (PDH), with the base clock from the registry `~MHz` as fallback. The overlay shows GHz to two decimals (e.g. 3.90) without a unit; an effective clock below base means throttling (power or thermal limit).
- **Core peak (CTOP)**: `NtQuerySystemInformation(SystemProcessorPerformanceInformation)`. The busiest logical core exposes a single-thread-bound game.
- Multiple swapchains: only the busiest one counts, a frame is never counted twice. Electron / Chromium apps fall back to the GPU child process by name, so the overlay doesn't go `N/A` just because the main process doesn't present.

## Known limitations

- **No "auto-hide in games / auto-show on exit"**: Windows exposes no public, reliable way to tell whether the foreground app is a game. Guessing by process name only covers default install paths, guessing by fullscreen cannot separate a game from a video, and windowed games slip through. If it cannot be dependable, the switch is not offered.
- **In-place update needs a writable folder**: if the exe sits in Program Files without elevation, the app opens the download page instead; MSIX / Store builds update through the Store.
- **Not visible in exclusive fullscreen**: this is a non-injected overlay, nothing hooks the game's frame. Windows does not compose overlay windows over exclusive fullscreen, so use borderless / windowed fullscreen instead.
- **Frame time is not display latency**: it excludes render queueing, composition, scan-out and panel response. Do not use it as input or end-to-end latency.
- **Anti-cheat / security software** may block ETW and make FPS unavailable. The panel says "capture blocked" and recovers automatically when you leave the game, or you can press "Recover" to rebuild the session.
- **`N/A` when the foreground app stops presenting**: paused, minimized or a static desktop — expected, not a capture failure.
- **Multi-GPU**: the adapter with the largest dedicated memory is used, no per-adapter switching.
- **Multi-monitor**: you pick which display to follow; if that display is unplugged the overlay falls back to the primary one.
- **CT needs administrator**: the PawnIO device is only granted to SYSTEM and Administrators. If you decline elevation, CT shows `--` and every other metric keeps working.
- **ACPI placeholder values**: a constant reading from the board is treated as a dead value and the other path is tried; when only ACPI is readable and it does not move, an exclamation mark appears next to CT — meaning "don't trust this number", not "driver missing".

## Download and usage

1. Grab `PerfOverlay-1.2.6.1.exe` from [Releases](https://github.com/cjx2022/PerfOverlay/releases/latest).
2. Run it. First launch asks for administrator once (needed for frame capture).
3. The overlay appears in the top-right corner. Double-click it, or click the tray icon, to open the control panel.

Settings live in `%APPDATA%\PerfOverlay\settings.json`; the capture binaries are unpacked to `%LOCALAPPDATA%\PerfOverlay\bin\{version}\`. A `tools\PresentMon.exe` next to the exe takes priority. To uninstall, delete those two folders and the exe.

**Compatibility**　PerMonitorV2 DPI aware — corner snapping and font sizes match at 125% / 150% · works on the selected monitor's work area and avoids the taskbar · portable, writes nothing to system folders and installs no service

**Permissions**　Frame capture relies on ETW DXGI events. If elevation is declined the app still runs: CPU / memory / VRAM work, FPS and 1% Low show `N/A`, and nothing is faked. Accounts already in the local **Performance Log Users** group can capture without elevation.

## Changelog

### v1.2.6.1 (vs v1.2.6)

**Fixes**

- The FPS sparkline ceiling is no longer permanently raised by a single outlier reading (such as a launcher spiking to 500+ fps), which used to flatten a 160→30 drop: isolated spikes are excluded from the scale, and the ceiling drops back to the matching step once the old peak scrolls out of the 5-minute window.

### v1.2.6 (vs v1.2.5.2)

**New**

- **FPS sparkline**: an optional FPS trend line under the overlay text, as wide as the text, covering roughly the last 5 minutes; coloured and outlined like the text (white line with black outline by default), switching to the theme's aurora gradient when following the theme.
- A small sparkline button on the FPS row in Settings → Display items (grey off / blue on), kept in sync with the "FPS sparkline" switch under Appearance.

![FPS sparkline](https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.2.6/docs/sparkline-showcase.png)

### v1.2.5.2 (vs v1.2.5.1)

- The "Reset" confirmation is now a themed in-app dialog that follows the current panel theme (light and dark modes adapt automatically); "Cancel" is the default button, so Enter and Esc never reset by accident.

### v1.2.5.1 (vs v1.2.5)

- Reset now asks for confirmation before restoring defaults.

### v1.2.5 (vs v1.2.4)

**Monitoring**

- New **CPU frequency** (GHz, two decimals) and **core peak** (busiest logical core usage); hover for details.

**UI**

- **New themes**: Sky / Mint / Sakura / Seasalt / Dusk / Latte / Aurora (gradient); the panel and context menus follow the theme.
- **Text colour**: white + the seven theme text colours + "Theme" follow mode; Aurora renders as per-character gradient text.

### v1.2.4 (vs v1.2.3.1)

**Improved**

- **Lower resident memory usage**, and the settings panel now releases its memory when collapsed.

**Fixed**

- **Tray menu selection highlight didn't fill the row.**
- **Position button labels were clipped on the English UI.**


### v1.2.3.1 (vs v1.2.3)

**Fixed**

- **The control panel could stop opening after long fullscreen sessions**: the topmost guard called an API that requires a privilege this process cannot obtain, every 250 ms. Each failed call still consumed a system handle — about 4 per second during fullscreen games — until the window-manager limit was hit and no new handle could be created, so the panel stopped opening and the process crashed. The API is now disabled after its first failure.
- Opening the panel before the overlay exists threw a null reference exception; it now returns early.
- **The update installed, but the version label still showed the old number** and the update was offered again on every launch; the fourth segment is now displayed too.

### v1.2.3 (vs v1.2.2)

**Fixed**

- Metric name bubbles did not follow the theme: starting in dark and switching to light (or the reverse) left the bubble background and text on the old palette. The colours were captured as fixed brushes when the bubble was created, so swapping the resource dictionary never reached them. They now use resource references and follow both directions instantly.
- The monitor icons in the overlay-position row were frozen the same way; they now use resource references too.
- Three more spots used the same pattern (language switch, layout switch, hotkey error state) and were corrected as well.

**Changed**

- Bubbles moved next to their own metric name: they used to stretch to the right edge, leaving only 7 DIP to the next column's switch, so a bubble read like a label for the wrong row. They now have a fixed width and sit left-aligned — closer to their own name, 12 DIP further from the next column.
- The CPU-temperature warning dot moved to the right of the bubble (11 DIP gap): it used to share the switch cell with the label and got covered once the bubble moved left.
- The dot no longer appears once the temperature driver is installed — it only flags a missing component; "installed but not elevated" is covered by the note at the bottom of the panel.

**Other**

- The theme check now asserts the bubble and position-segment background/text colours in both directions (light→dark and dark→light).
- The layout check now measures both the name-to-bubble gap and the bubble's distance to the module's right edge, in Chinese and English; the temperature dot is lit up and measured separately.

### v1.2.2 (vs v1.2.1)

**Fixed**

- Settings panel freezing after long runs: each DPI-scaled tray-icon refresh leaked one icon handle; once the per-process limit was reached the panel could no longer open. Old handles are now released.
- Added a handle health check every 60 seconds (logged to `%TEMP%\perfoverlay-handles.log`) to make similar leaks easy to diagnose.

### v1.2.1 (vs v1.2.0)

Version-number-only release: identical to v1.2.0 in behaviour. It exists so a real cross-version update (v1.2.0 → v1.2.1) can be exercised.

### v1.2.0 (vs v1.1.0)

**Added**

- Reorderable metrics: arrange all ten freely, left column top-down then the right column; applied and remembered on drop. The clock can be reordered like any other item.
- Custom metric names: rename via the name bubble, mirrored to the overlay instantly, with one-click restore.
- One-click update: "Auto update" downloads, verifies, swaps the exe in place and restarts; the always-visible "Download" button just opens the release page.

**Improved**

- Overlay labels truncate to the available width with an ellipsis, so a long name no longer squeezes its neighbours.
- The settings list is now a module grid — switch and name on one row, with a larger hit area.

**Fixed**

- Overlay sat slightly inside the right edge: the right margin was subtracted twice; it now snaps to the work area correctly.

**Notes**

- No "auto-hide in games"; see [Known limitations](#known-limitations).
- The download is checked against the asset size and the sha256 published in the release notes; anything that fails is deleted immediately.
- Store (MSIX) builds and folders that are not writable skip the in-place swap, open the download page, and say why.
- The exe name follows the version: installing `PerfOverlay-1.2.0.exe` and updating to 1.2.1 leaves `PerfOverlay-1.2.1.exe` on disk. The old file is renamed `.old` and removed on the next start.
- Because the name changes, old shortcuts on the desktop, public desktop, Start menu and taskbar are re-pointed to the new file automatically (only those whose target is exactly "this program's folder + the old file name"); entries in public locations need admin and are reported by count. The startup entry follows the new path too.
- An "Update complete" window appears after a successful update, naming both versions, the new file name and how many shortcuts were re-pointed, with an "Open folder" button. It can be dragged and must be dismissed manually.

## Third-party components

| Component | Version | License | Purpose |
|---|---|---|---|
| [PresentMon](https://github.com/GameTechDev/PresentMon) | 2.6.0 | MIT (Intel Corporation) | Reads GPU present events for FPS and 1% Low |
| [PawnIO module AMDFamily17](https://github.com/namazso/PawnIO.Modules) | 0.2.11 | LGPL-2.1 | AMD SMN registers for CPU temperature (optional) |
| [PawnIO module IntelMSR](https://github.com/namazso/PawnIO.Modules) | 0.2.11 | LGPL-2.1 | Intel MSR temperature registers for CPU temperature (optional) |

All three ship inside the exe as embedded resources; copyright and full license texts are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). The PawnIO driver itself is not redistributed here — it is fetched from the official source only after you click "download and install". Beyond these, only the WPF / Windows Forms / System.Drawing that ship with .NET Framework are used; no third-party NuGet runtime dependency.

## License

[MIT](LICENSE) © 2026 BillChen · changelog in [Releases](https://github.com/cjx2022/PerfOverlay/releases)
