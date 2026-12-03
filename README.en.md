<p align="center">
  <img src="https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.0.2/docs/logo.png" width="96" height="96" alt="PerfOverlay">
</p>

<h1 align="center">PerfOverlay</h1>

<p align="center">
  One line of live numbers, always on top in the corner. Transparent, borderless, click-through friendly.
</p>

<p align="center">
  <a href="README.md">简体中文</a> · <b>English</b>
</p>

<p align="center">
  <b>Built with</b> C# · WPF · .NET Framework 4.8 &nbsp;|&nbsp; <b>Platform</b> Windows 10 1809+ / 11 · x64 &nbsp;|&nbsp; <b>Size</b> 1.3 MB single file &nbsp;|&nbsp; <b>Version</b> v1.0.2 &nbsp;|&nbsp; <b>License</b> MIT
</p>

---

![PerfOverlay control panel and overlay](https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.0.2/docs/screenshot.png)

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
| Time | off | Hour:minute, pinned to the far right |

Only **FPS** and **1% Low** are on at first launch — the default is one short line. Metrics you leave off never open a counter and hold no handles.

- **Appearance**: theme Light / Dark / System (instant) · font size S / M / L · six text colors · text outline · opacity 30–100% · refresh 0.25–2 s
- **Language**: Chinese / English, one click in the footer (instant, no restart); follows the Windows display language on first launch
- **Interaction**: drag to move (position is remembered) · double-click to open the panel · right-click menu (panel / hide / exit) · tray double-click opens the panel
- **Behavior**: lock position · click-through · start at login · tray icon · reset to the top-right corner

<p align="center">
  <img src="https://testingcf.jsdelivr.net/gh/cjx2022/PerfOverlay@v1.0.2/docs/console-dark.png" width="620" alt="Control panel, dark theme">
</p>

## How the numbers are computed

- **FPS**: presents of that app within 1 s divided by the actual elapsed time; at least 4 frames before it reports anything.
- **Frame time**: the **median** interval between consecutive `Present` calls in the same window. It is the reciprocal of FPS: 16.7 ms = 60 FPS, 6.9 ms = 144 FPS. The median ignores one-off hitches and answers "how long is a typical frame"; the slowest 5% lives in the hover text.
- **1% Low**: take the slowest 1% of frame times over the last 10 s, average them, invert — same definition as CapFrameX / MSI Afterburner. Nothing is reported below 100 frames.
- **VRAM**: `\GPU Adapter Memory(*)\Dedicated Usage` matched to the adapter by LUID, identical to Task Manager.
- **GPU**: `\GPU Engine`, busiest engine selected, same source as Task Manager.
- **CT / GT**: CT reads the die registers when the temperature component is installed, otherwise falls back to the firmware ACPI thermal zone; GT uses WDDM adapter performance data.
- Multiple swapchains: only the busiest one counts, a frame is never counted twice. Electron / Chromium apps fall back to the GPU child process by name, so the overlay doesn't go `N/A` just because the main process doesn't present.

## Known limitations

- **Not visible in exclusive fullscreen**: this is a non-injected overlay, nothing hooks the game's frame. Windows does not compose overlay windows over exclusive fullscreen, so use borderless / windowed fullscreen instead.
- **Frame time is not display latency**: it excludes render queueing, composition, scan-out and panel response. Do not use it as input or end-to-end latency.
- **Anti-cheat / security software** may block ETW and make FPS unavailable. The panel says "capture blocked" and recovers automatically when you leave the game, or you can press "Recover" to rebuild the session.
- **`N/A` when the foreground app stops presenting**: paused, minimized or a static desktop — expected, not a capture failure.
- **Multi-GPU**: the adapter with the largest dedicated memory is used, no per-adapter switching.
- **Primary monitor only**: the overlay will not move to a secondary display.
- **CT needs administrator**: the PawnIO device is only granted to SYSTEM and Administrators. If you decline elevation, CT shows `--` and every other metric keeps working.
- **ACPI placeholder values**: a constant reading from the board is treated as a dead value and the other path is tried; when only ACPI is readable and it does not move, an exclamation mark appears next to CT — meaning "don't trust this number", not "driver missing".

## Download and usage

1. Grab `PerfOverlay-1.0.2.exe` from [Releases](https://github.com/cjx2022/PerfOverlay/releases/latest).
2. Run it. First launch asks for administrator once (needed for frame capture).
3. The overlay appears in the top-right corner. Double-click it, or click the tray icon, to open the control panel.

Settings live in `%APPDATA%\PerfOverlay\settings.json`; the capture binaries are unpacked to `%LOCALAPPDATA%\PerfOverlay\bin\{version}\`; update staging files go to `%LOCALAPPDATA%\PerfOverlay\update\`. A `tools\PresentMon.exe` next to the exe takes priority. To uninstall, delete those three folders and the exe.

**Updates**　When *Version & updates* finds a newer release, *Update now* downloads it, verifies it against the SHA-256 published in the release, replaces the running executable and restarts. If the new build fails to start, the previous file is restored.

**Compatibility**　PerMonitorV2 DPI aware — corner snapping and font sizes match at 125% / 150% · works on the primary monitor's work area and avoids the taskbar · portable, writes nothing to system folders and installs no service

**Permissions**　Frame capture relies on ETW DXGI events. If elevation is declined the app still runs: CPU / memory / VRAM work, FPS and 1% Low show `N/A`, and nothing is faked. Accounts already in the local **Performance Log Users** group can capture without elevation.

## Third-party components

| Component | Version | License | Purpose |
|---|---|---|---|
| [PresentMon](https://github.com/GameTechDev/PresentMon) | 2.6.0 | MIT (Intel Corporation) | Reads GPU present events for FPS and 1% Low |
| [PawnIO module AMDFamily17](https://github.com/namazso/PawnIO.Modules) | 0.2.11 | LGPL-2.1 | AMD SMN registers for CPU temperature (optional) |
| [PawnIO module IntelMSR](https://github.com/namazso/PawnIO.Modules) | 0.2.11 | LGPL-2.1 | Intel MSR temperature registers for CPU temperature (optional) |

All three ship inside the exe as embedded resources; copyright and full license texts are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). The PawnIO driver itself is not redistributed here — it is fetched from the official source only after you click "download and install". Beyond these, only the WPF / Windows Forms / System.Drawing that ship with .NET Framework are used; no third-party NuGet runtime dependency.

## License

[MIT](LICENSE) © 2026 BillChen · changelog in [Releases](https://github.com/cjx2022/PerfOverlay/releases)
