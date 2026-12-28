# CrossSpace

An offline-first Windows hardware telemetry, thermal health diagnostics, cooling studio, and stress-testing suite with zero open network ports.

[![CI](https://img.shields.io/github/actions/workflow/status/devangkachhadiya98/crossspace/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/devangkachhadiya98/crossspace/actions/workflows/ci.yml)
[![Release](https://img.shields.io/badge/release-v1.0.1-2563eb?style=flat-square)](https://github.com/devangkachhadiya98/crossspace/releases/tag/v1.0.1)
[![Stack](https://img.shields.io/badge/.NET_9-WPF_%C2%B7_WebView2-1e293b?style=flat-square)](Directory.Build.props)
[![Platform](https://img.shields.io/badge/platform-Windows_10%2F11_x64-334155?style=flat-square)](https://github.com/devangkachhadiya98/crossspace/releases)

[The Story](#the-story--why-it-exists) · [Why CrossSpace](#why-crossspace-over-typical-monitors) · [Features](#what-it-can-do) · [Architecture](#architecture) · [Download](#download--install) · [Build](#build-from-source)

![CrossSpace Overview Dashboard](docs/screenshots/hero-showcase.png)

## The Story & Why It Exists

CrossSpace began as a personal tool to answer one practical question on my own laptop: *is my cooling actually getting worse over time, or is it just a hot afternoon and a different workload?* Traditional monitoring utilities flood you with raw numbers right now, then forget everything the moment you close them, and many still rely on outdated drivers or local HTTP servers.

What started as a simple thermal log grew into a full desktop hardware lab: automatic multi-resolution history, stress-run baseline filtering, a 6-point cooling curve editor, built-in CPU/GPU/RAM stress diagnostics with TjMax cutoffs, and a compact always-on-top HUD. It remains a personal project first, built carefully for real machines and continuing to evolve as I test it across more hardware workflows.

## Why CrossSpace Over Typical Monitors

- **Zero open network ports:** Even though the dashboard uses modern HTML5/Canvas visuals via WebView2, it runs over virtual host mapping (`https://crossspace.local`) and in-process messaging. No localhost web servers or open TCP/UDP sockets.
- **Safer modern driver stack:** Uses `LibreHardwareMonitorLib 0.9.6` backed by **PawnIO** instead of the legacy vulnerable `WinRing0` driver (`CVE-2020-14979`).
- **Answers "is my cooling drifting?" automatically:** Keeps `1s`, `1m`, and `1h` SQLite WAL rollups, excludes synthetic stress runs from idle baselines, and compares earliest vs. recent thermal windows into a clear `ThermalHealthScore` (`0-100`).
- **Useful without mandatory admin rights:** Standard users get full live telemetry, SQLite history, Stress Lab, power-plan switching, exports, and the Mini HUD. Elevation is strictly opt-in for ACPI/EC fan overrides where supported.

## What It Can Do

| Module | How You Use It |
| :--- | :--- |
| **Live Telemetry Dashboard** | Monitor CPU thermals, per-core clocks, PL1/PL2 power, TjMax margin, dual-GPU loads (NVML + WDDM), NVMe, network, and battery in one clean layout with Dark and Daylight Pro themes |
| **Multi-Resolution Graphs** | Zoom smoothly across recent 1-second bursts or weeks of `1m`/`1h` historical rollups without bloated log files |
| **Thermal Diagnostics** | Track cooling drift over time, compare power plans side by side, run A/B snapshots (before/after repasting or cleaning), and inspect a composite `ThermalHealthScore` |
| **Cooling Studio & Guard** | Shape 6-point fan curves with acoustic dBA estimates (`FanCurveMath`), auto-detect hardware control support, apply optional EC fan overrides, and configure DND overheat alerts |
| **Stress Lab** | Run controlled multi-thread AVX2/FMA CPU, D3D11 compute GPU, memory bandwidth, or combined loads with automatic TjMax safety cutoffs and 15-second cooldown scoring |
| **Tray & Mini HUD** | Keep a live temperature/status icon in the system tray and pin a lightweight always-on-top HUD over games or renders |

<details>
<summary>More screenshots (Cooling Studio, Graphs, Stress Lab, Diagnostics, Daylight Pro theme)</summary>

<br/>

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/cooling-studio.png" alt="Cooling Studio" /><p align="center"><sub>Cooling Studio (6-Point Curve & Guard)</sub></p></td>
    <td width="50%"><img src="docs/screenshots/graphs.png" alt="Multi-Resolution Graphs" /><p align="center"><sub>Multi-Resolution Historical Graphs</sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/stress-lab.png" alt="Stress Lab" /><p align="center"><sub>Stress Lab & Cooldown Replay</sub></p></td>
    <td width="50%"><img src="docs/screenshots/diagnostics.png" alt="Thermal Health Diagnostics" /><p align="center"><sub>Thermal Health Diagnostics & A/B Compare</sub></p></td>
  </tr>
  <tr>
    <td colspan="2" align="center"><img src="docs/screenshots/home-light.png" alt="Daylight Pro Theme" width="70%" /><p align="center"><sub>Daylight Pro Theme</sub></p></td>
  </tr>
</table>

</details>

## Architecture

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/architecture-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="docs/assets/architecture-light.svg" />
  <img alt="CrossSpace zero-port hardware telemetry architecture" src="docs/assets/architecture-light.svg" />
</picture>

- **Clean core separation:** `CrossSpace.Core` (`net9.0`) isolates drift math, fan curve interpolation, rollup logic, and update checks so **69 xUnit tests** run cleanly on Linux CI and Docker.
- **Portable or standard storage:** Keeps data under `%LOCALAPPDATA%\CrossSpace` by default, or inside `portable-data/` when you drop an empty `portable.flag` beside `CrossSpace.exe`.
- **Safe defaults:** Starts with `StartWithWindows = false` and `CheckForUpdatesOnStartup = false`, and validates downloads with SHA-256 checksums plus GitHub build attestations. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Where It's Heading

- Expanded laptop EC fan profile templates and safer read-only verification across additional vendors.
- Shareable before/after repaste diagnostic report cards (HTML/PDF snapshots exported offline).
- Signed Microsoft Store / MSIX packaging to remove Windows 11 SmartScreen prompts.

## Download & Install

- **Installer (Recommended):** Download `CrossSpace-Setup-1.0.1.exe` from [GitHub Releases](https://github.com/devangkachhadiya98/crossspace/releases) (self-contained `win-x64`, optional shortcuts and unchecked-by-default startup task, clean uninstaller).
- **Portable ZIP:** Download `CrossSpace-1.0.1-win-x64.zip`, extract, optionally place an empty `portable.flag` beside `CrossSpace.exe`, and launch.

<details>
<summary>Verification, SmartScreen, privileges & CLI flags</summary>

- **SHA-256 & Provenance:** Compare against `SHA256SUMS.txt` (`Get-FileHash .\CrossSpace-Setup-1.0.1.exe -Algorithm SHA256`) or verify GitHub build provenance (`gh attestation verify CrossSpace-Setup-1.0.1.exe --owner devangkachhadiya98`).
- **Windows SmartScreen / Smart App Control:** Release binaries are currently unsigned. On SmartScreen warnings, click **More info -> Run anyway** after verifying checksums. On strict Windows 11 Smart App Control installs, build from source below.
- **CLI Flags:** `--minimized`, `--data-dir=<path>`, `--smoke-test`, `--capture-dir=<dir>`, `--no-auto-elevate`, `--stop`.

</details>

## Build from Source

Requires Windows 10/11 x64, [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0), WebView2 Runtime, and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
dotnet format whitespace CrossSpace.sln --verify-no-changes
dotnet build CrossSpace.sln -c Release
dotnet test CrossSpace.sln -c Release

# Full self-contained ZIP + Setup EXE + SHA256SUMS + smoke test
powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Release.ps1

# Linux / Docker Core tests
docker build -t crossspace-core-tests .
docker run --rm crossspace-core-tests
```

## Documentation

[Architecture](docs/ARCHITECTURE.md) · [Changelog](CHANGELOG.md) · [Security Policy](SECURITY.md) · [Contributing](CONTRIBUTING.md) · [License](LICENSE) (All Rights Reserved)
