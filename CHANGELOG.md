# Changelog

## v1.4.0 - 2026-11-28

### Added
- **Two-row layout** (`layout=two-rows`): the metrics are split over two rows with aligned columns - shorter than
  one long row, wider than the vertical list. Pick *Two rows* under **Settings → Appearance → Layout**.

## Unreleased

### Added
- **Liquid Glass** look (*Appearance › Liquid Glass*, `glass=true`): Windows blurs whatever is behind the bar, a
  light tint of the background colour lies over it (*Glass tint*, `glass_tint`), and a thin specular rim — bright
  from the top-left, a faint reflection at the bottom-right — follows the rounded corners, after the WacOS / macOS
  Tahoe glass. Text stays crisp with a soft shadow on dark glass.
- **Real refraction** (*Appearance › Real refraction*, `glass_refraction=true`): the glass edges bend what is behind
  them like a lens — the WacOS lens ported over: a convex squircle bezel through Snell's law (n = 1.5), 180 %
  saturation and a slight chromatic fringe. MiniStats reads the screen under itself up to 30 times a second (a frame
  whose screen did not change is skipped; about 2.4 ms per redrawn frame) and therefore excludes itself from
  screenshots and recordings.
- `--render ... --behind picture.png` renders the bar over a picture, refracted when `glass_refraction=true`.

## v1.3.1 - 2026-11-20

### Fixed
- Running `MiniStats.exe` again could fail to open Settings when the running copy was still starting (for example
  right after an update while the new exe is scanned). The second launch now keeps trying for up to 15 seconds.

### Changed
- The bar appears about twice as fast at start-up: counters, NVML and the FPS trace session are opened in the
  background.

## v1.3.0 - 2026-11-20

### Added
- **In-app updates.** MiniStats checks GitHub Releases shortly after start and twice a day. A newer version shows a
  tray notification, an *Update available* banner in the settings sidebar and an **Updates** card under General with
  the release notes. *Update now* downloads the release, verifies it against the published SHA-256 checksum and
  GitHub's asset digest, checks the unpacked exe, swaps it in and restarts — keeping elevation, settings and pending
  changes. Any failure keeps the current version.
- *Check for updates automatically* switch (`check_updates`), *Check now* button and a tray menu entry.
- `--update-dry-run` developer switch: exercises the real update path without installing.

## v1.2.0 - 2026-11-20

### Added
- **Vertical layout** (`layout=vertical`): one metric per line, captions in a column and values right-aligned,
  like a classic in-game OSD. Pick it under **Settings → Appearance → Layout**; the preview grows to fit.

### Fixed
- A bar at a custom (dragged) position could hang partly off the screen, e.g. a tall vertical bar near the bottom
  edge. It is now kept fully on screen; the saved position is unchanged.

## v1.1.1 - 2026-11-06

### Fixed
- The overlay could be closed by Windows as "not responding" when a metric source (GPU driver, performance
  counter, another process) answered slowly. Sampling now runs on a background thread and the UI thread never
  waits on anything.

### Changed
- *Start with Windows* restarts MiniStats automatically if it ever exits unexpectedly (turn the switch off and on
  once to update an existing task).

## v1.1.0 - 2026-11-06

### Added
- **Settings window** (WPF, dark Windows 11 style) with a live preview strip; every change is previewed on the real
  overlay and only saved on Save / Apply. Cancel or Esc restores the previous look.
  - Metrics: on/off switches and up/down ordering, refresh rate.
  - Appearance: theme presets (Midnight, Daylight, Nord, Mono), font, text size, opacity, corner radius,
    colour chips with a palette / hex input.
  - Position: display picker, clickable corner map, drag-to-place, edge distance.
  - General: FPS status with *Restart as administrator*, *Start with Windows*, settings file, about.
- Dock to any corner (`anchor=`) of any display (`monitor=`).
- Running `MiniStats.exe` again (or `--settings [page]`) opens the settings of the running instance, even when it
  runs elevated.
- `--selftest` and `--shot-settings` developer switches.

### Changed
- Tray menu reduced to *Settings...*, *Unlock to move* and *Exit*; double-clicking the tray icon opens Settings.
- Memory used by the settings window is handed back to Windows when it closes.
- Existing v1.0 configs keep their dragged position (`x`/`y` without `anchor` is read as `anchor=custom`).

## v1.0.0 - 2026-11-05

First public release.

- Always-on-top, click-through overlay docked to the bottom-right corner of the primary screen.
- Metrics: FPS (ETW present events of the foreground process), CPU, RAM (% or GB), GPU load, VRAM, GPU temperature (NVIDIA NVML).
- `MiniStats.ini` configuration with live reload: items, order, font, colours, opacity, corner radius, position.
- Tray menu: move/lock, reset position, edit config, start with Windows (elevated logon task), exit.
- Per-monitor DPI awareness.
- Developer switches: `--probe` (present-event diagnostics) and `--render` (offscreen PNG).
