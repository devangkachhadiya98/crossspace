# CrossSpace

An offline-first Windows hardware telemetry, thermal health diagnostics, cooling studio, and stress-testing suite with zero open network ports.

[![CI](https://img.shields.io/github/actions/workflow/status/devangkachhadiya98/crossspace/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/devangkachhadiya98/crossspace/actions/workflows/ci.yml)
[![Release](https://img.shields.io/badge/release-v1.0.1-2563eb?style=flat-square)](https://github.com/devangkachhadiya98/crossspace/releases/tag/v1.0.1)
[![Stack](https://img.shields.io/badge/.NET_9-WPF_%C2%B7_WebView2-1e293b?style=flat-square)](Directory.Build.props)
[![Platform](https://img.shields.io/badge/platform-Windows_10%2F11_x64-334155?style=flat-square)](https://github.com/devangkachhadiya98/crossspace/releases)

[Visual Tour](#visual-tour) · [Architecture](#architecture) · [Download](#download--install) · [Build](#build-from-source) · [Docs](#documentation)

![CrossSpace Overview Dashboard](docs/screenshots/hero-showcase.png)

## Why I Built It

Most hardware monitors dump raw live numbers and forget everything once closed, and many still rely on outdated drivers or local web servers. CrossSpace started as a personal tool to answer a real question on my own laptop: *is my cooling degrading over time, or is it just a heavier workload?* It evolved into a full offline thermal lab and keeps growing across more hardware workflows.

- **Zero open ports:** Serves its HTML5/Canvas dashboard over WebView2 virtual host mapping (`https://crossspace.local`) and in-process IPC with zero listening TCP/UDP sockets.
- **Safer driver stack:** Uses `LibreHardwareMonitorLib 0.9.6` with **PawnIO** instead of the legacy vulnerable `WinRing0` driver (`CVE-2020-14979`).
- **Drift-aware diagnostics:** Automatic `1s`/`1m`/`1h` SQLite WAL rollups exclude stress runs from idle baselines and compute earliest-vs-recent drift into a `ThermalHealthScore` (`0-100`).
- **Standard-user friendly:** Full live sensors, SQLite history, Stress Lab, power-plan switching, and Mini HUD work without elevation; admin mode is strictly opt-in for ACPI/EC fan control.

## Visual Tour

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/cooling-studio.png" alt="Cooling Studio" /><p align="center"><sub>Cooling Studio · 6-point fan curve editor, dBA estimates & DND overheat guard</sub></p></td>
    <td width="50%"><img src="docs/screenshots/graphs.png" alt="Multi-Resolution Graphs" /><p align="center"><sub>Multi-Resolution History · 1s/1m/1h SQLite WAL rollups across CPU, GPU & RPM</sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/stress-lab.png" alt="Stress Lab" /><p align="center"><sub>Stress Lab · AVX2/FMA CPU & D3D11 GPU loads with TjMax cutoffs & cooldown trace</sub></p></td>
    <td width="50%"><img src="docs/screenshots/diagnostics.png" alt="Thermal Health Diagnostics" /><p align="center"><sub>Thermal Health · stress-filtered drift baselines & A/B window compare</sub></p></td>
  </tr>
  <tr>
    <td colspan="2" align="center"><img src="docs/screenshots/home-light.png" alt="Daylight Pro Theme" width="76%" /><p align="center"><sub>Daylight Pro Theme · switchable zero-port WebView2 UI</sub></p></td>
  </tr>
</table>

## Architecture

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/architecture-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="docs/assets/architecture-light.svg" />
  <img alt="CrossSpace zero-port hardware telemetry architecture" src="docs/assets/architecture-light.svg" />
</picture>

- `CrossSpace.Core` (`net9.0`) decouples drift math, fan curves, and rollups from WPF so **69 xUnit tests** run on Linux CI and Docker.
- Stores data in `%LOCALAPPDATA%\CrossSpace` by default, or `portable-data/` when an empty `portable.flag` sits beside `CrossSpace.exe`.
- **Next up:** Expanded vendor EC fan profiles, offline HTML/PDF repaste comparison reports, and signed MSIX packaging.

## Download & Install

- **Installer (Recommended):** `CrossSpace-Setup-1.0.1.exe` from [GitHub Releases](https://github.com/devangkachhadiya98/crossspace/releases) (self-contained `win-x64`, optional shortcuts & unchecked-by-default startup task).
- **Portable ZIP:** `CrossSpace-1.0.1-win-x64.zip` (extract and optionally add `portable.flag`).

<details>
<summary>Verification, SmartScreen & CLI flags</summary>

- **Checksums & Provenance:** Compare against `SHA256SUMS.txt` (`Get-FileHash .\CrossSpace-Setup-1.0.1.exe -Algorithm SHA256`) or `gh attestation verify CrossSpace-Setup-1.0.1.exe --owner devangkachhadiya98`.
- **SmartScreen / Smart App Control:** Release binaries are currently unsigned. Click **More info -> Run anyway** after verifying checksums, or build from source below.
- **Defaults & CLI Flags:** `StartWithWindows = false`, `CheckForUpdatesOnStartup = false`. Flags: `--minimized`, `--data-dir=<path>`, `--smoke-test`, `--capture-dir=<dir>`, `--no-auto-elevate`, `--stop`.

</details>

## Build from Source

Requires Windows 10/11 x64, [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0), WebView2 Runtime, and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
dotnet format whitespace CrossSpace.sln --verify-no-changes
dotnet build CrossSpace.sln -c Release
dotnet test CrossSpace.sln -c Release

# Self-contained ZIP + Setup EXE + SHA256SUMS + smoke test (or Docker Core tests)
powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Release.ps1
docker build -t crossspace-core-tests . && docker run --rm crossspace-core-tests
```

## Documentation

[Architecture](docs/ARCHITECTURE.md) · [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md) · [License](LICENSE) (All Rights Reserved)
