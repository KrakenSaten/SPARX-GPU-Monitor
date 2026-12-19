# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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
