# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- **Status file**: `status.json` in the log folder holds the current readings, the state and
  a pending restart, updated about once per second, so another local program can show them.
  The monitor still opens no network port.

- **Measurement window**: click the GPU clock or temperature chart to see every recorded
  measurement (clock, load, temperature, power) on one time axis. Zoom with the mouse
  wheel, drag to move in time, hover for exact values. Anomalies are red, outages are gaps,
  and new measurements appear live.

- **Restart countdown in the panel**: while an automatic restart is pending, a red banner
  shows the remaining time with a **Cancel restart** button. The time is also in the window
  title, so it can be read on the taskbar.

### Changed

- The monitoring panel has a taskbar button with its own icon and can be minimized.
- The default anomaly window is **10 s** instead of 5 s, so short low-clock dips no
  longer start an automatic restart countdown. A saved value in Settings is kept.

### Fixed

- Dragging a window to a monitor with a different display scaling kept the old window size
  and cut off the bottom of the content.
- **Exit** did nothing once the monitoring panel had been opened.

## [0.6.0] - 2026-12-25

### Added

- **GPU temperature chart** (60 seconds, fixed 40–100 °C scale) directly above the
  clock chart, on the same time axis.
- **CPU temperature** next to the CPU load, read from the Windows thermal zone
  `THRM`. Not shown on machines without that zone.

## [0.5.0] - 2026-12-25

### Added

- **CPU and RAM** with 60-second charts: CPU load and clock (the counters Task
  Manager uses) and physical memory in use.
- **System uptime** in the panel header.
- **Restarts** button: the last 10 automatic restarts, read from the existing
  logs, so restarts made by earlier versions are listed too.

### Changed

- **More compact panel.** GPU load, temperature and power sit next to the clock;
  GPU memory, P-state and Windows commit share one row; the 24-hour activity is
  one row plus the timeline; the footer is a single row of small buttons. The
  window height follows the content.
- The GPU name and the "No anomalies recorded" line are gone. The last anomaly
  is shown in the tooltip of the status text.
- During an anomaly or early warning the badge replaces the status text.

### Fixed

- Chart and timeline labels were cut off at display scaling above 100 %.

## [0.4.1] - 2026-12-24

### Changed

- **The automatic restart now checks that the GPU is still limited.** On
  2026-12-24 at 21:34 a 6-second low-clock blip started the countdown; the GPU
  then ran normally (~2,400 MHz at 95 % load) for the full two minutes, yet
  Windows was restarted. Now:
  - While the countdown runs, 30 s of normal operation under load (clock above
    the threshold at ≥ the minimum utilization, no loaded low-clock sample in
    between) cancels it, with a notification. Idle samples are neutral: a low
    clock at idle is normal and proves nothing.
  - When the countdown ends, Windows restarts only if the anomaly is still
    active. Otherwise the restart is **held** ("RESTART PENDING" in the tooltip):
    it happens as soon as the anomaly returns, or is cancelled once normal
    operation under load is seen.
- Notification texts say that the restart is conditional.
- Self-test: replays of the 21:34 blip (must cancel) and the 18:23 sustained
  episode (must restart), idle neutrality, streak reset, held deadline.

## [0.4.0] - 2026-12-23

### Added

- **Optional automatic restart after a frequency anomaly** (Settings → "Restart
  Windows automatically after an anomaly", off by default; delay 1–60 min,
  default 5). When an anomaly episode starts, a single countdown begins; when it
  ends, Windows is restarted with `shutdown.exe /r /f /t 0` (open apps are closed
  without saving). The countdown keeps running if the episode recovers, because
  the low-clock state tends to recur.
- Countdown visibility and control: a tray notification at the start and one
  minute before the restart, the remaining time in the tray tooltip, and a bold
  **Cancel automatic restart (m:ss)** item at the top of the tray menu. Pausing
  monitoring or turning the setting off also cancels it.
- **Restart-loop guard:** no automatic restart within 60 minutes of the previous
  one. The time is written to `auto-restart-last.txt` in the log folder *before*
  the restart is issued; if it cannot be written, the restart is aborted.
  A suppressed restart is logged and notified.
- `--restart-drill`: end-to-end rehearsal (every sample counts as an anomaly,
  20 s countdown, the restart is only logged). Runs beside a normal instance,
  uses its own `drill-logs` folder and never touches real logs, statistics,
  settings or the loop-guard marker.
- Self-test coverage for the restart policy (disabled, deadline, single
  countdown, cancel, loop guard, future marker, settings clamping).

### Notes

- Like the alerts, the restart is a response to what the telemetry reports, not
  a diagnosis. Restarting needs no administrator rights.

## [0.3.0] - 2026-12-19

### Added

- **Early warning: power reading lost under load.** A second, independent
  detector watches for the reported GPU power draw collapsing below 1.5 W while
  the GPU is still at ≥ 90 % utilization and ≥ 1500 MHz, sustained for 10 s. On
  the reference machine this state preceded 7 of 8 observed frequency-limit
  episodes by between one minute and several hours. The warning shows as an
  amber tray icon, an amber `EARLY WARNING` badge and status line in the panel,
  a tray notification, an `EARLY WARNING` line in `app.log` and the status
  value `PREWARN` in the telemetry CSV.
- The warning latches: idle samples and the low-clock state neither raise nor
  clear it. It clears only when a loaded sample shows the power reading alive
  again (≥ 5 W, three samples in a row) or when monitoring is paused. An idle GPU at ~1 W never
  triggers, and a missing power reading (`[N/A]`) never triggers.
- Self-test coverage for the early warning (trigger window, idle neutrality,
  latching, clearing, interrupted streaks, missing fields, reset).

### Notes

- Like the anomaly alert, the early warning is an observation of what the
  telemetry reports, not a diagnosis of a hardware cause.

## [0.2.0] - 2026-12-16

### Added

- **GPU activity — last 24 hours** section in the monitoring panel: the rolling
  24 h accumulated time above 1000 MHz, above 2000 MHz and at ≥ 80 % GPU
  utilization, plus total monitoring coverage — each shown as `Xh Ym` and as a
  percentage of the 24 h window — with a two-strip activity timeline (96
  segments of 15 minutes: clock activity on top, load below, `-24 h` … `now`).
- The statistics are computed from the existing rotating `gpu-telemetry*.csv`
  files: no additional GPU polling, no additional `nvidia-smi` processes and no
  additional storage. Application downtime, Windows sleep and telemetry outages
  (intervals > 3 s) count as missing coverage, never as idle GPU time; the
  trailing interval is only attributed while the last sample is fresh.
  Refreshed when the panel is shown and once a minute while visible; the
  numbers survive application restarts because the CSV logs are the source.
- Self-test coverage for the activity computation (steady cadence, gap →
  missing coverage, null fields, threshold boundaries, unsorted/out-of-window
  input, stale trailing samples, timeline segment accumulation) and for the
  telemetry CSV loader (BOM, header, junk lines, truncation).

### Changed

- The monitoring panel grew from 400×540 to 400×680 design pixels to host the
  new section; the activity timeline row is an absolute band that is re-scaled
  on every DPI change, like the 60 s chart row.

## [0.1.0] - 2026-12-13

### Added

- First public release of SPARX GPU Monitor: a lightweight, offline, read-only
  system-tray GPU monitor for Windows 11 ARM64 with NVIDIA graphics.
- System tray application with a dynamic, colour-coded clock icon (GHz notation) and an
  exact-MHz tooltip; left-click opens a compact dark monitoring panel, right-click opens
  the tray menu (Settings…, Show Monitor, Pause Monitoring, Open Logs, Exit).
- Monitoring panel: prominent GPU clock, 60-second clock history chart with threshold
  line, GPU utilization, temperature, power draw, GPU memory usage, Windows committed
  memory / commit limit, performance state, monitoring status, anomaly summary, optional
  always-on-top mode and pause/resume.
- Configurable frequency anomaly detection (defaults: clock ≤ 700 MHz with utilization
  ≥ 80 %, sustained ≥ 5 s) with one Windows notification per episode and start, duration
  and recovery recorded in `anomalies.csv`. Idle clocks can never trigger an alert and
  short fluctuations cannot trigger; the detection is an observation, never a hardware
  diagnosis.
- Local-only rotating CSV telemetry (`gpu-telemetry.csv`, ≈ 35 MB cap), anomaly log and
  application log under `%LOCALAPPDATA%\SPARX-GPU-Monitor\logs`, with one-click access
  to the log directory. No network access, no telemetry uploads, no analytics.
- Single persistent hidden `nvidia-smi` loop process (~1 Hz sampling) with a supervisor:
  restart with exponential backoff, stall detection, sleep/resume handling and clean
  shutdown.
- Optional "Start with Windows" (HKCU Run key, disabled by default).
- Single-instance enforcement; read-only monitoring; no administrator privileges needed.
- Headless self-test (`--selftest`) covering the telemetry parser and the anomaly
  detector with synthetic data.
- Native ARM64 self-contained Release build (`win-arm64`), portable ZIP distribution.

### Known limitations

- Windows 11 ARM64 is the supported and tested platform; other platforms can be built
  from source but are not verified.
- Monitors the first NVIDIA GPU reported by `nvidia-smi`.
- Some drivers/GPUs report `clocks.mem` and `power.limit` as `[N/A]`; they are shown as
  `n/a`.
- Anomaly detection is heuristic and does not identify root causes.
