# SPARX GPU Monitor

Lightweight, read-only GPU frequency monitoring for Windows 11 **ARM64** machines with
NVIDIA graphics. The app lives in the system tray, samples telemetry about once per
second through a single persistent hidden `nvidia-smi` process, and watches for sustained
low-clock / high-utilization episodes.

Developed and validated on an ASUS ProArt P14 (NVIDIA RTX Spark N1X, Windows 11 ARM64,
128 GB unified memory). It runs on any Windows 11 ARM64 system whose NVIDIA driver
provides `nvidia-smi`.

No PowerShell window needs to stay open. No administrator privileges. No network access —
everything stays on the local machine.

| Monitoring panel | Settings |
|---|---|
| ![Monitoring panel](docs/screenshots/monitor-panel.png) | ![Settings dialog](docs/screenshots/settings.png) |

## Features

- **System tray application** with a dynamic icon showing the current GPU clock in GHz
  notation (e.g. `0.66`), colour-coded: green = normal, red = anomaly, amber = paused,
  grey = no telemetry. The tooltip shows the exact MHz value.
- **Left-click** opens the compact monitoring panel; **right-click** opens the menu:
  Settings…, Show Monitor, Pause Monitoring, Open Logs, Exit.
- **Compact dark monitoring panel** with the current GPU clock (prominently), GPU load,
  temperature and power, a 60-second GPU temperature chart, a 60-second clock chart (threshold line + anomaly segments in
  red), **CPU (with temperature) and RAM with 60-second charts**, GPU memory, P-state, Windows commit,
  **system uptime** and a **24-hour GPU activity** section (see below). The **Restarts**
  button lists the last 10 automatic restarts. The last anomaly is in the tooltip of the
  status text. Optional always-on-top mode.
- **Measurement window**: click the GPU clock or temperature chart to see all recorded
  measurements (clock, load, temperature, power; ≈ 6 days). Mouse wheel or `+`/`-` zooms,
  dragging or the arrow keys move in time, hovering shows the exact values, `End` returns
  to the live view.
- **Frequency anomaly detection** with configurable thresholds (see below).
- **Local CSV telemetry** with rotation and a hard disk cap; one-click access to the
  log directory.
- **Optional start with Windows** (registry HKCU Run key, disabled by default).
- **Single instance enforcement**; the telemetry process is terminated cleanly on exit.
- **Scales correctly at any Windows display scaling** (100–200 % tested, per-monitor DPI
  aware, including moving the panel between monitors with different scaling).

## Installation

1. Download `SPARX-GPU-Monitor-v0.6.0-win-arm64.zip` from the
   [releases page](https://github.com/KrakenSaten/SPARX-GPU-Monitor/releases).
2. Extract it anywhere (for example `C:\Tools\SPARX-GPU-Monitor`).
3. Run `SPARX-GPU-Monitor.exe`.

The app is **self-contained**: no .NET runtime installation is required. It starts
minimized to the system tray (no window, no taskbar entry). Left-click the tray icon to
open the monitoring panel; use the tray menu to pause, configure, open logs or exit.

Requirements: Windows 11 on ARM64 and an NVIDIA driver that provides `nvidia-smi` (it
ships with the standard driver and is found via `PATH`, like any normal command).

## Anomaly detection — an observation, not a diagnosis

**Motivation.** On the development machine an intermittent behavior was observed in
which the graphics clock stays around **663 MHz despite sustained high GPU utilization**.
SPARX GPU Monitor was built to make that pattern visible, recordable and exportable.

An anomaly is recorded when **all** of the following hold for **consecutive samples**:

| Parameter | Default | Meaning |
|---|---|---|
| Threshold | 700 MHz | GPU clock **at or below** this value |
| Min utilization | 80 % | GPU utilization **at or above** this value |
| Sustained | 10 s | qualifying samples must span at least this long |

Design guarantees:

- **Idle clocks can never trigger an alert** — the utilization gate rejects low-load
  states regardless of how low the clock is.
- **Short fluctuations cannot trigger** — a single non-qualifying sample breaks the
  streak, and the streak must span the sustained window before anything fires.
- Exactly **one Windows notification per anomaly episode** (worded as an observation,
  never as a diagnosis). Start, duration and recovery of each episode are recorded in
  `anomalies.csv`.
- The app **never claims a hardware root cause** based only on clock readings. Similar
  readings can have many causes (driver power management, thermal constraints, other
  software); the detection is a heuristic over clock and utilization values only.

All three parameters are configurable in Settings and take effect immediately.

## Early warning — power reading lost under load

On the development machine most frequency-limit episodes were preceded by a distinct
state: the **reported GPU power draw collapses to ~0 W while the GPU is still fully
loaded at a normal clock**, and it stays there until the machine is restarted. The
frequency limit followed between one minute and several hours later (7 of 8 observed
cases).

An early warning is raised when **all** of the following hold for consecutive loaded
samples:

| Parameter | Value | Meaning |
|---|---|---|
| Min utilization | 90 % | GPU utilization at or above this value |
| Min clock | 1500 MHz | GPU clock at or above this value (the low-clock state belongs to the anomaly detector) |
| Dead power | 1.5 W | reported power draw **below** this value |
| Sustained | 10 s | qualifying samples must span at least this long |

- **An idle GPU never triggers** — ~1 W at idle is normal, so idle samples are neutral:
  they neither raise nor clear the warning.
- **The warning latches.** It clears only when a loaded sample shows the power reading
  alive again (≥ 5 W, three samples in a row) or when monitoring is paused.
- A missing power reading (`[N/A]`) never triggers.
- Shown as an amber tray icon, an amber `POWER READING LOST` badge in the panel, one
  Windows notification, an `EARLY WARNING` line in `app.log`, and the status value
  `PREWARN` in the telemetry CSV.
- Like the anomaly alert, this is an observation of reported telemetry, not a diagnosis.

## Automatic restart after an anomaly (optional, v0.4.0)

Off by default. Turn it on in **Settings → Restart Windows automatically after an anomaly**.

| Step | Behaviour |
|---|---|
| Anomaly starts | One countdown begins (default **5 min**, 1–60). Notification + tooltip show the restart time |
| GPU runs normally under load for 30 s | Countdown **cancelled** (clock above the threshold at ≥ the minimum utilization; idle samples are neutral) |
| 1 min left | Second notification |
| Countdown ends, anomaly still active | `shutdown.exe /r /f /t 0`: Windows restarts, **open apps are closed without saving** |
| Countdown ends, anomaly not active (e.g. idle) | Restart **held**: it happens as soon as the anomaly returns, or is cancelled once the GPU runs normally under load |

- **Countdown:** the panel shows a red banner with the remaining time, also in the window title.
- **Cancel:** **Cancel restart** in the panel, or right-click the tray icon → **Cancel automatic restart (m:ss)** (top of the menu).
  Pausing monitoring or turning the setting off also cancels.
- **Restart-loop guard:** no automatic restart within 60 minutes of the previous one
  (`auto-restart-last.txt` in the log folder, written before the restart; if it cannot be
  written, the restart is aborted). A suppressed restart is logged and notified.
- **Rehearsal:** `SPARX-GPU-Monitor.exe --restart-drill` treats every sample as an anomaly,
  counts down 20 s, logs the restart command instead of running it and exits. It runs beside
  a normal instance and writes only to `%LOCALAPPDATA%\SPARX-GPU-Monitor\drill-logs`.

## GPU activity — last 24 hours

The monitoring panel shows how much of the previous 24 hours the GPU spent at
elevated clocks and under heavy load:

| Measurement | Threshold |
|---|---|
| Clock > 1000 MHz | strictly above 1000 MHz |
| Clock > 2000 MHz | strictly above 2000 MHz |
| GPU load ≥ 80 % | utilization at or above 80 % |
| Monitored | any interval with telemetry |

Each value is shown as accumulated `Xh Ym` plus the percentage of the 24 h
window. The measurements are independent and may overlap. Below the rows, a
two-strip timeline divides the window into 96 segments of 15 minutes
(`-24 h` … `now`): the top strip shades each segment by its share of time
above 1000 MHz (grey → green), the bottom strip by its share of time at
≥ 80 % load (grey → amber). Segments without telemetry stay empty, so "not
monitored" is visually distinct from "monitored and idle".

How the numbers are computed:

- **Source**: the existing rotating `gpu-telemetry*.csv` files only. No
  additional GPU polling, no additional `nvidia-smi` processes, no additional
  storage — the statistics survive restarts and stay bounded by the existing
  log rotation (≈ 6 days of history at 1 Hz, so the 24 h window is always
  fully retained).
- **Elapsed time, not sample counting**: the interval between two consecutive
  samples (≈ 1 s apart) is attributed to the state of the earlier sample; the
  trailing interval up to *now* is attributed only while the last sample is
  fresh (within 3 s).
- **Missing coverage, never idle time**: intervals longer than 3 s —
  application downtime, Windows sleep, telemetry outages — are not attributed
  at all; they reduce monitoring coverage instead of counting as GPU idle.
- Fields the driver reports as `[N/A]` contribute coverage time but never
  count towards the clock/load thresholds.

The computation runs on a background thread when the panel is shown and once
a minute while it is visible; a slow scan can never overwrite a newer result.

## Logging

Everything is local, under `%LOCALAPPDATA%\SPARX-GPU-Monitor\logs`:

| File | Content | Rotation |
|---|---|---|
| `gpu-telemetry.csv` | timestamp, clock, utilization, temperature, power, memory, P-state, status | 5 MB/file, 6 rotated files (≈ 35 MB cap) |
| `anomalies.csv` | one row per anomaly episode (start, end, duration, min clock, avg utilization) | 1 MB, single generation |
| `app.log` | diagnostics: lifecycle, restarts, errors, user actions | 512 KB, single generation |
| `status.json` | the current readings, state, a pending restart and the last automatic restarts, for other local programs; replaced about once per second | one small file |

"Open Logs" (panel button or tray menu) opens the directory in Explorer.
No telemetry uploads, analytics or external network requests — ever.

## Build from source

Requirements: the **.NET 10 SDK** on ARM64 Windows (a per-user install works without
admin rights, e.g. via Microsoft's official `dotnet-install` script).

```powershell
# from the repository root
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

`build.ps1` locates the SDK (on `PATH`, or a per-user install at
`%LOCALAPPDATA%\dotnet-sdk-10`) and publishes a self-contained `win-arm64` Release build
to `publish\`. Or manually:

```powershell
dotnet publish . -c Release -r win-arm64 --self-contained true -o publish
```

Output: `publish\SPARX-GPU-Monitor.exe` (self-contained native ARM64, Release).

### Self-test (simulated anomalies)

```powershell
.\publish\SPARX-GPU-Monitor.exe --selftest
```

Runs the anomaly detector, the nvidia-smi line parser and the 24 h activity
statistics against **synthetic** telemetry: idle clocks, normal load, short
fluctuations, a sustained anomaly with recovery, boundary values, missing
fields, threshold changes, telemetry gaps (downtime/sleep → missing coverage),
unsorted and out-of-window samples, stale trailing samples, timeline segment
accumulation and the telemetry CSV loader (BOM, header, junk lines). It never
touches the GPU, never reproduces a real fault and performs no stress tests.
Results are printed and written to `%TEMP%\sparx-selftest-result.txt`
(exit code 0 = all passed).

## How it works

- C# / Windows Forms, **.NET 10 (LTS)**, published as a **self-contained native ARM64
  (`win-arm64`)** application. No third-party dependencies.
- Telemetry comes from the installed `nvidia-smi` through **one persistent hidden loop
  process** (`nvidia-smi --query-gpu=… --format=csv,noheader,nounits -lms 1000`), i.e.
  sampling ≈ 1 Hz without spawning a process per sample. CPU/memory overhead is minimal.
- A supervisor restarts the loop process with exponential backoff if it dies, detects
  stalls (no output for 6 s), restarts it after system sleep/resume (WM_POWERBROADCAST +
  stall watchdog), and supports pause/resume.
- Unsupported fields (some drivers report `[N/A]` for `clocks.mem` and `power.limit`)
  are parsed as "not available" and shown as `n/a` everywhere.
- All UI state changes are marshalled onto the UI thread; exceptions are caught and
  logged instead of crashing the tray app.

## Reliability and security

- Runs without administrator privileges; **read-only** GPU monitoring.
- Never modifies GPU clocks, power limits, drivers, firmware, Windows memory
  configuration or any system setting other than the optional HKCU Run key you enable
  yourself. The only system action is the optional automatic restart (off by default).
- Single instance (named mutex); a second launch exits immediately.
- Terminates the nvidia-smi process cleanly on graceful exit. If the app is hard-killed
  (Task Manager), the loop process may briefly outlive it; end it with
  `taskkill /IM nvidia-smi.exe /F` if that ever happens.
- Handles missing/unsupported telemetry fields, process failures (restart with
  backoff), stalls and sleep/resume.

## Troubleshooting

- **`nvidia-smi not found`** — the NVIDIA driver/tools are missing or broken; the app
  retries automatically every 15 s and shows the status in the panel.
- **`n/a` for GPU memory clock / power limit** — some drivers do not expose these
  fields; this is expected and handled.
- **Log files** — see the Logging table above; "Open Logs" opens the folder.

## Project layout

```
SPARX-GPU-Monitor.csproj   net10.0-windows, ARM64, WinForms
Program.cs                 entry point, single-instance mutex, --selftest dispatch
AppController.cs           tray, menu, notifications, wiring, shutdown
MainForm.cs                compact dark monitoring panel
SettingsForm.cs            threshold/behavior settings dialog
DpiScaledForm.cs           explicit per-monitor DPI scaling for both forms
NativeTitleBar.cs          native dark title bar (DWM immersive dark mode)
HistoryForm.cs             window with all recorded measurements
HistoryView.cs             zoomable chart: clock, load, temperature, power (GDI+)
MeasurementHistory.cs      CSV log reader and zoom/pan range (pure logic)
HistoryChart.cs            60 s clock history chart (GDI+)
ActivityStats.cs           rolling 24 h activity statistics (pure logic)
ActivityTimeline.cs        24 h activity timeline, two GDI+ strips
NvSmiMonitor.cs            persistent hidden nvidia-smi loop process + supervisor
NvSmiLineParser.cs         CSV parsing incl. [N/A] handling
AnomalyDetector.cs         pure detection logic (unit-testable)
AutoRestartPolicy.cs       countdown + restart-loop guard for the optional auto restart (pure logic)
TelemetryLogger.cs         rotating CSV telemetry + anomaly/app logs
MiniChart.cs               60 s CPU / RAM / GPU temperature charts (GDI+)
SystemMetrics.cs           CPU load, clock and temperature (PDH), physical memory, uptime format
RestartHistory.cs          last automatic restarts, read from the app logs
StatusFile.cs              status.json: the current state for other local programs
MemoryInfo.cs              commit charge and physical memory (GlobalMemoryStatusEx)
StartupManager.cs          HKCU Run key (start with Windows)
TrayIconFactory.cs         dynamic GHz tray icon
PowerBroadcastWindow.cs    hidden window: sleep/resume + UI marshalling
Theme.cs                   shared dark palette
SelfTest.cs                headless simulated-anomaly verification
build.ps1                  one-command ARM64 Release publish
```

## Known limitations

- **Windows 11 ARM64** is the supported and tested platform. Other platforms can be
  built from source (change the RID) but are not verified.
- **Single GPU**: the first device reported by `nvidia-smi` is monitored.
- Some drivers/GPUs report `clocks.mem` and `power.limit` as `[N/A]`; they are displayed
  and logged as unavailable.
- The CPU temperature comes from the ACPI thermal zone `THRM`, which Windows does not label
  as CPU. On the RTX Spark N1X it also follows the GPU temperature. Machines without the zone
  show no CPU temperature.
- The anomaly notification is an **observation, not a diagnosis**; it does not identify
  a hardware cause.
- Hard-killing the app (instead of using Exit) can briefly orphan the nvidia-smi loop
  process (see Reliability and security).
- The 60-second history is kept in memory only; long-term data lives in the rotated CSV
  logs.
- The 24 h activity statistics depend on telemetry retention: at the default ≈ 35 MB
  cap the retained history is ≈ 6 days at 1 Hz, so the 24 h window is fully covered.
  With a heavily paused monitor or a much smaller cap, older parts of the window can
  fall out of retention and show up as reduced monitoring coverage.

## License

MIT — see [LICENSE](LICENSE).
