# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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
