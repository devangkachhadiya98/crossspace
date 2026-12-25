# CrossSpace

Offline-first Windows hardware telemetry, thermal analytics, cooling studio, and stress diagnostics suite with zero open network ports.

[![CI](https://img.shields.io/github/actions/workflow/status/devangkachhadiya98/crossspace/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/devangkachhadiya98/crossspace/actions/workflows/ci.yml)
[![Release](https://img.shields.io/badge/release-v1.0.1-2563eb?style=flat-square)](https://github.com/devangkachhadiya98/crossspace/releases/tag/v1.0.1)
[![Stack](https://img.shields.io/badge/.NET_9-WPF_%C2%B7_WebView2-1e293b?style=flat-square)](Directory.Build.props)
[![Platform](https://img.shields.io/badge/platform-Windows_10%2F11_x64-334155?style=flat-square)](https://github.com/devangkachhadiya98/crossspace/releases)

[Capabilities](#capabilities) · [Architecture](#architecture) · [Download](#download--install) · [Build](#build-from-source) · [Docs](#documentation)

![CrossSpace Overview Dashboard](docs/screenshots/hero-showcase.png)

## Capabilities

| Module | Details |
| :--- | :--- |
| **Zero-Port WebView2 UI** | Serves the HTML5/Canvas dashboard over `https://crossspace.local` via virtual host mapping and `WebMessageReceived` (zero TCP/UDP sockets opened) |
| **Multi-Vendor Telemetry** | CPU thermals, per-core clocks, PL1/PL2 power, TjMax margin, NVML + WDDM dual-GPU loads, NVMe, network, and battery via `LibreHardwareMonitorLib 0.9.6` (**PawnIO**, zero WinRing0) |
| **Thermal Diagnostics** | Automatic `1m`/`1h` SQLite WAL rollups, stress-run baseline exclusion, earliest vs. recent drift windows, power-plan matrix, and `ThermalHealthScore` (`0-100`) |
| **Cooling Studio & Guard** | Interactive 6-point fan curve editor (`FanCurveMath`) with acoustic dBA estimates, safe capability detection, optional EC fan overrides, and DND overheat alerts |
| **Stress Lab** | Multi-thread AVX2/FMA CPU, D3D11 compute GPU, memory bandwidth, and combined stress runs with TjMax cutoffs and 15-second cooldown scoring |
| **Mini HUD & Tray** | Dynamic tray temperature/status icon plus customizable always-on-top overlay; offline by default with opt-in manual update checks |

<details>
<summary>More screenshots (Cooling Studio, Graphs, Stress Lab, Diagnostics, Daylight theme)</summary>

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

```mermaid
flowchart LR
    UI["WebView2 UI (https://crossspace.local)"] <--> Bus["In-Process Message Bus"]
    Bus <--> App["CrossSpace.App (WPF, Collectors, Stress Lab)"]
    App --> Core["CrossSpace.Core (net9.0, Analytics, Math, Updater)"]
    Core --> DB["SQLite WAL (1s / 1m / 1h rollups)"]
```

Separating `CrossSpace.Core` (`net9.0`) from the Windows desktop host enables cross-platform unit testing (**69 xUnit tests**) on Linux CI and Docker while keeping runtime data cleanly under `%LOCALAPPDATA%\CrossSpace` (or `portable-data/` with `portable.flag`). See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Download & Install

- **Installer (Recommended):** Download `CrossSpace-Setup-1.0.1.exe` from [GitHub Releases](https://github.com/devangkachhadiya98/crossspace/releases) (self-contained `win-x64`, optional shortcuts and unchecked-by-default startup task, clean uninstaller).
- **Portable ZIP:** Download `CrossSpace-1.0.1-win-x64.zip`, extract, optionally place an empty `portable.flag` beside `CrossSpace.exe`, and launch.

<details>
<summary>Verification, SmartScreen, privileges & CLI flags</summary>

- **SHA-256 & Provenance:** Compare against `SHA256SUMS.txt` (`Get-FileHash .\CrossSpace-Setup-1.0.1.exe -Algorithm SHA256`) or verify GitHub build provenance (`gh attestation verify CrossSpace-Setup-1.0.1.exe --owner devangkachhadiya98`).
- **Windows SmartScreen / Smart App Control:** Release binaries are currently unsigned. On SmartScreen warnings, click **More info -> Run anyway** after verifying checksums. On strict Windows 11 Smart App Control installs, build from source below.
- **Privileges:** Standard users get full CPU/GPU/RAM/storage/battery telemetry, Stress Lab, SQLite history, exports, Power Plan switching, and Mini HUD. Optional opt-in Administrator mode unlocks direct ACPI thermal zones and EC fan controls where supported.
- **Driver Posture:** Uses `LibreHardwareMonitorLib 0.9.6` (PawnIO backend) instead of legacy `WinRing0` (`CVE-2020-14979`).
- **Network Defaults & CLI Flags:** `StartWithWindows = false` and `CheckForUpdatesOnStartup = false` by default. Flags: `--minimized`, `--data-dir=<path>`, `--smoke-test`, `--capture-dir=<dir>`, `--no-auto-elevate`, `--stop`.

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
