<div align="center">

<img src="docs/images/icon.png" width="80" alt="MiniStats icon">

# MiniStats

**A tiny, always-on-top FPS / CPU / RAM / GPU overlay for Windows.**
One small executable. No installer, no runtime to download, no background services.

[![build](https://github.com/byocao/mini-stats/actions/workflows/build.yml/badge.svg)](https://github.com/byocao/mini-stats/actions/workflows/build.yml)
[![release](https://img.shields.io/github/v/release/byocao/mini-stats?display_name=tag&sort=semver)](https://github.com/byocao/mini-stats/releases/latest)
![platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078D6)
[![license](https://img.shields.io/github/license/byocao/mini-stats)](LICENSE)

<img src="docs/images/hero.png" alt="MiniStats docked above the taskbar" width="100%">

</div>

---

## Why

Most hardware overlays are either tied to a GPU vendor's app, need a hotkey before they show up, or drag in a
kernel driver and 100+ MB of RAM just to print four numbers. MiniStats does one thing: it keeps a small,
click-through bar in the corner of your screen with the numbers you actually look at while gaming — and gets out
of the way.

## Features

- **Real FPS** of whatever window is in the foreground — games, emulators, browsers, video players.
  Measured from the same Windows present events that [PresentMon](https://github.com/GameTechDev/PresentMon) uses,
  so it works with DirectX 9/10/11/12 and falls back to kernel-level present events for other graphics APIs.
- **CPU** usage from the same counter as Task Manager (`% Processor Utility`).
- **RAM** usage as a percentage or as `used / total GB`.
- **GPU** load, **VRAM** and **GPU temperature** via NVIDIA NVML (ships with the driver — nothing to install).
- **Always on top & click-through**: it never steals focus or blocks a click. Stays visible over borderless/windowed games.
- **Three layouts**: one compact row, two shorter rows with aligned columns, or one metric per line like a classic in-game OSD.
- **Liquid Glass** (optional): a see-through, blurred glass bar with a thin bright rim, like macOS Tahoe — the
  desktop or game shows through while the numbers stay crisp. With *Real refraction* the edges bend what is
  behind them like a lens (the bar then stays out of screenshots and recordings).
- **Settings window** with a live preview: metrics and their order, themes, colours, font, opacity, corners,
  display, corner or free placement, start with Windows. Every change shows on the real bar instantly.
- **One-click updates**: MiniStats notices new releases on its own, and *Update now* downloads, verifies
  (SHA-256) and installs them, then restarts — no trip to GitHub.
- **Multi-monitor aware**: dock to any corner of any display, per-monitor DPI aware.
- **Featherweight**: around 0.5 % CPU on a typical gaming PC and ~15 MB of RAM in use, a single ~180 KB `.exe`
  built on the .NET Framework that already ships with Windows.

<p align="center"><img src="docs/images/layouts.png" alt="Layouts" width="100%"></p>
<p align="center"><img src="docs/images/themes.png" alt="Themes" width="100%"></p>

## Quick start

1. Download `MiniStats-win-x64.zip` from the [latest release](https://github.com/byocao/mini-stats/releases/latest)
   and extract it anywhere (e.g. `C:\Tools\MiniStats`).
2. Right-click `MiniStats.exe` → **Run as administrator**.
   *(Administrator rights are only needed for the FPS counter — see [FAQ](#faq). Everything else works without.)*
3. The bar appears in the bottom-right corner of your primary screen. Done.

Open **Settings** by double-clicking the tray icon (or just run `MiniStats.exe` again). Under **General → Start with
Windows** MiniStats registers a logon task that launches it elevated, so you will not get a UAC prompt on every boot.

## Settings

<p align="center"><img src="docs/images/settings.png" alt="MiniStats settings window" width="100%"></p>

| Page | What you can change |
| --- | --- |
| **Metrics** | Turn each metric on or off and move it up or down — the bar follows the list order. Refresh rate. |
| **Appearance** | Horizontal, two-row or vertical layout, one-click themes (Midnight, Daylight, Nord, Mono), any installed font, text size, opacity, Liquid Glass and its tint, corner radius, and every colour through a palette or hex code. |
| **Position** | Display, a clickable corner map, *Drag to place* for a free position, and the distance from the screen edge. |
| **General** | Updates (*Check now*, *Update to vX*, what's new, automatic checks), FPS counter status with *Restart as administrator*, *Start with Windows*, the settings file, version info. |

Changes preview live on the overlay. **Save** / **Apply** keep them, **Cancel** (or <kbd>Esc</kbd>) puts the bar back
exactly as it was. <kbd>Ctrl</kbd>+<kbd>S</kbd> saves and closes.

### Updates

MiniStats checks [Releases](https://github.com/byocao/mini-stats/releases) shortly after it starts and then twice a
day. When a newer version is out, the tray icon shows a notification and the settings window shows an
**Update available** banner (above *FPS counter active*) and the release notes under **General → Updates**.
One click on **Update now**:

1. downloads `MiniStats-win-x64.zip` from the release,
2. checks it against the published `.sha256` file **and** GitHub's own asset digest — any mismatch aborts,
3. checks that the unpacked exe really is MiniStats at the new version,
4. swaps the exe (the old one is kept as `MiniStats.exe.old` until the new one is running) and restarts.

If anything fails, the current version stays in place and the error is shown. Your settings file is untouched, and
pending changes in the settings window are saved first. Checks only read public release data from `api.github.com`;
nothing about your PC is sent. Turn them off with **Check for updates automatically** (`check_updates=false`) —
*Check now* still works.

<details>
<summary><b>All four pages</b></summary>
<p align="center"><img src="docs/images/settings-tour.png" alt="Metrics, Appearance, Position and General pages" width="100%"></p>
</details>

### Tray menu

| Item | What it does |
| --- | --- |
| **Settings...** | Opens the settings window (same as double-clicking the tray icon). |
| **Install update vX...** | Only shown when a newer release is available; installs it and restarts. |
| **Unlock to move** / **Lock position** | Makes the bar draggable (yellow outline); locking keeps it where you dropped it. |
| **Exit** | Closes MiniStats and stops its trace session. |

## Configuration file

Everything in the settings window is stored in `MiniStats.ini` next to the executable. You never have to touch it,
but it is plain text and hand edits are picked up automatically.

```ini
# metrics, shown in this order: fps, cpu, ram, ramgb, gpu, vram, gputemp
items=fps,cpu,ram,gpu
interval_ms=1000

# appearance
font=Segoe UI
font_size=10
opacity=0.88
corner_radius=8
glass=false
glass_tint=0.35
glass_refraction=false
layout=horizontal
background=#18181C
color_label=#9696A2
color_fps=#FFDE66
color_cpu=#7CC4FF
color_ram=#8BE28B
color_gpu=#FFB066
color_vram=#FF96C8
color_temp=#FF806E

# updates
check_updates=true

# position
anchor=bottom-right
monitor=primary
margin=10
x=
y=
```

| Key | Default | Notes |
| --- | --- | --- |
| `items` | `fps,cpu,ram,gpu` | Any of `fps`, `cpu`, `ram`, `ramgb`, `gpu`, `vram`, `gputemp`, comma-separated. |
| `interval_ms` | `1000` | Refresh interval (minimum 250). FPS is averaged over this window. |
| `font`, `font_size` | `Segoe UI`, `10` | Any installed font; size in points. |
| `opacity` | `0.88` | `0.2` – `1.0`. |
| `corner_radius` | `8` | `0` for square corners. |
| `glass` | `false` | `true` for the Liquid Glass look: Windows blurs what is behind the bar. `opacity` is not used then. |
| `glass_tint` | `0.35` | `0` (clear glass) – `1` (solid `background` colour). Only with `glass=true`. With refraction it also sets the blur: lower = clearer glass and a more visible bend. |
| `glass_refraction` | `false` | `true` bends what is behind the edges like a lens. MiniStats reads the screen under itself (up to 30 times a second, skipped while nothing changes), so it hides itself from screenshots and recordings. Needs Windows 10 2004 or later; otherwise plain glass is used. |
| `layout` | `horizontal` | `horizontal` (one row), `two-rows` (metrics split over two rows, columns aligned) or `vertical` (one metric per line, values right-aligned). |
| `background`, `color_*` | see above | Hex colours. `color_label` is used for the `FPS` / `CPU` / … captions. |
| `check_updates` | `true` | Look for new releases in the background. Installing always needs your click. |
| `anchor` | `bottom-right` | `top-left`, `top-right`, `bottom-left`, `bottom-right`, or `custom` (uses `x`/`y`). |
| `monitor` | `primary` | `primary` or a display number (`1`, `2`, … in Windows display order). |
| `margin` | `10` | Distance from the screen edge when docked to a corner. |
| `x`, `y` | *(empty)* | Absolute position in pixels for `anchor=custom`; filled in when you drag the bar. The bar is always kept fully on screen (e.g. a tall vertical bar dragged near the bottom edge). |

## How it works

| Metric | Source | Cost |
| --- | --- | --- |
| FPS | Real-time ETW session subscribed to `Microsoft-Windows-DXGI` (Present), `Microsoft-Windows-D3D9` (Present) and `Microsoft-Windows-DxgKrnl` (Present). Events are filtered **in the kernel** by event ID, so only present calls reach the process. Presents are counted per process; the overlay shows the rate of the process that owns the foreground window. | A few hundred tiny callbacks per second |
| CPU | `Processor Information\% Processor Utility\_Total` performance counter | one counter read |
| RAM | `GlobalMemoryStatusEx` | one syscall |
| GPU / VRAM / temp | `nvml.dll` (`nvmlDeviceGetUtilizationRates`, `GetMemoryInfo`, `GetTemperature`) | three driver calls |

The overlay is a layered `WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` popup, so clicks pass straight
through it and it never appears in Alt+Tab or the taskbar. The settings window is WPF (also part of the .NET
Framework) and is only loaded when you open it; its memory is released back to Windows when you close it.

## Build from source

Requirements: Windows 10/11 x64. That's it — the C# compiler and WPF that come with the .NET Framework 4.x are enough.

```bat
git clone https://github.com/byocao/mini-stats.git
cd mini-stats
build.cmd
```

The result is `bin\MiniStats.exe`.

```text
mini-stats/
├─ src/MiniStats.cs          # overlay, config, ETW FPS tracker, NVML, bar renderer
├─ src/SettingsWindow.xaml   # settings window layout and styles (embedded resource)
├─ src/SettingsWindow.cs     # settings window logic
├─ src/Updater.cs            # GitHub release check, download, SHA-256 verify, in-place swap
├─ src/DevTools.cs           # --selftest and --shot-settings
├─ src/AssemblyInfo.cs       # version metadata
├─ assets/                   # app + tray icons (generated by tools/make-icon.ps1)
├─ tools/make-images.ps1     # regenerates docs/images with the app's own renderer
├─ build.cmd                 # one csc call, no SDK needed
└─ .github/workflows/        # CI build + release on tags
```

### Developer switches

| Command | Purpose |
| --- | --- |
| `MiniStats.exe --settings [page]` | Opens the settings window (page `0`–`3`); talks to the running instance if there is one. |
| `MiniStats.exe --selftest [report.txt]` | Drives the settings window against a fake host (themes, colours, sliders, ordering, save/cancel/reset, startup) and writes a PASS/FAIL report. Exit code 0 = all passed. |
| `MiniStats.exe --update-dry-run [report.txt]` | Runs the real update path against GitHub — check, download, checksum, unpack, version check — into `%TEMP%` without replacing anything. Exit code 0 = updates work from this PC. |
| `MiniStats.exe --shot-settings <dir>` | Renders every settings page to PNG. Used for the README images. |
| `MiniStats.exe --render out.png --config my.ini --scale 2` | Renders the bar offscreen with sample values (`--sample fps=144,cpu=23,...`). |
| `MiniStats.exe --probe 5` | Records present events for 5 s and writes `probe.txt` with present rates per process. Useful to check which process a game or emulator presents from. Run elevated. |

## FAQ

**Why does FPS need administrator rights?**
Windows only lets administrators (or members of the *Performance Log Users* group) start a real-time ETW trace
session, which is how present events are observed. Without it MiniStats still runs and shows `FPS n/a` — use
**Settings → General → Restart as administrator**.

**FPS shows `--`.**
The foreground window isn't presenting frames (e.g. a static desktop or a minimised game), or the frames come from
a different process than the one owning the window. Run `MiniStats.exe --probe 5` as administrator while the game
is in front and open an issue with `probe.txt`.

**The bar disappears in some games.**
Exclusive fullscreen games own the whole display and nothing can be drawn on top of them. Switch the game to
*borderless* / *windowed fullscreen* — this is also what most modern games default to.

**GPU shows `--`.**
GPU metrics currently use NVIDIA NVML. AMD / Intel support via the Windows *GPU Engine* counters is on the roadmap.

**An update failed — what now?**
Nothing changed: MiniStats keeps running the version you had. The usual causes are no internet, GitHub
rate-limiting (wait a bit), or MiniStats living in a folder it can't write to (e.g. `Program Files` while not running
as administrator). You can always download the release by hand.

**Is it safe? Does it inject into games?**
No injection, no hooks, no kernel drivers. MiniStats never touches the game process; it only reads public Windows
telemetry (ETW, performance counters) and the NVIDIA driver API — the same sources Task Manager and PresentMon use.

## Roadmap

- [x] Settings window with live preview
- [x] Dock to any corner of any display
- [x] Vertical and two-row layouts
- [x] One-click in-app updates
- [ ] AMD / Intel GPU load via `GPU Engine` performance counters
- [ ] Frame-time graph (1 % low)
- [ ] Optional network up/down speed

## License

[MIT](LICENSE) © byocao
