# CrossSpace

**Offline-first Windows hardware telemetry, multi-vendor thermal analytics, cooling studio, and stress diagnostics suite built with .NET 9, WPF, WebView2, and SQLite.**

CrossSpace monitors CPU/GPU thermals, per-core frequencies, dual-GPU WDDM/NVML loads, storage/NVMe activity, power schemes, and cooling responsiveness on any Windows 10/11 x64 PC without background telemetry, adware, cloud accounts, or open localhost ports.

![CrossSpace Overview Dashboard](docs/screenshots/hero-showcase.png)

## Key Capabilities

- **Zero-Port WebView2 Architecture:** Renders the interactive HTML5/Canvas dashboard over `https://crossspace.local` via Chromium's virtual host mapping and `CoreWebView2.WebMessageReceived`. Zero TCP/UDP sockets are opened.
- **Multi-Vendor Hardware Telemetry:** Tracks CPU package temperature, sustained clocks, per-thread utilization, PL1/PL2 power, TjMax thermal margin, NVIDIA NVML + WDDM integrated/discrete GPU engines, storage throughput, network rates, battery state, and Windows power plans.
- **Longitudinal Thermal Health Diagnostics:** Automatically rolls raw telemetry into `1m` and `1h` SQLite WAL buckets, excludes recorded stress runs from idle/work baselines, compares earliest vs. recent thermal windows, builds a per-power-plan baseline matrix, and computes a `ThermalHealthScore` (`0` to `100`).
- **Cooling Studio & Thermal Guard:** Interactive 6-point fan curve editor (`FanCurveMath`) with acoustic dBA estimation via Fan Affinity Laws, safe capability detection (Windows Power Plan cooling for standard users; optional opt-in EC fan curve overrides on supported hardware), and non-intrusive Do-Not-Disturb overheat protection alerts.
- **CPU, Compute GPU & Combined Stress Lab:** Runs multi-thread AVX2/FMA vector workloads, GPU D3D11 compute shaders, memory bandwidth tests, or full-system simultaneous stress tests with automatic TjMax safety cutoffs and 15-second cooldown scoring.
- **Always-On-Top Mini HUD & Dynamic Tray Icon:** Live temperature/status tray icon plus a customizable compact overlay window for monitoring metrics without leaving fullscreen applications.
- **Standard-User Safe & Offline by Default:** Runs cleanly without Administrator privileges on first launch, stores runtime data in `%LOCALAPPDATA%\CrossSpace` (or `portable-data/` when `portable.flag` is present), never dials out automatically, and keeps update checks strictly user-controlled (`Settings -> Application Updates`).

## Visual Tour

| View | Screenshot |
| :--- | :--- |
| **Cooling Studio (6-Point Curve & Guard)** | ![Cooling Studio](docs/screenshots/cooling-studio.png) |
| **Multi-Resolution Historical Graphs** | ![Graphs View](docs/screenshots/graphs.png) |
| **Stress Lab & Cooldown Replay** | ![Stress Lab](docs/screenshots/stress-lab.png) |
| **Thermal Health Diagnostics & A/B Compare** | ![Diagnostics View](docs/screenshots/diagnostics.png) |
| **Daylight Pro Theme** | ![Daylight Pro Theme](docs/screenshots/home-light.png) |

## Installation

### Option 1: Windows Installer (Recommended)

Download `CrossSpace-Setup-1.0.0.exe` from the [GitHub Releases](https://github.com/<your-github-username>/crossspace/releases) page:

- Installs cleanly to Program Files (or per-user directory) without requiring external `.NET` downloads (self-contained `win-x64`).
- Optional Desktop icon, Start Menu shortcuts, and opt-in Windows Startup task (unchecked by default).
- User databases, settings, logs, and exports are written cleanly under `%LOCALAPPDATA%\CrossSpace`.
- Includes standard Windows **Add or Remove Programs** uninstaller.

### Option 2: Portable ZIP Archive

Download `CrossSpace-1.0.0-win-x64.zip`, extract anywhere, optionally create an empty `portable.flag` file beside `CrossSpace.exe` to keep data in `portable-data/`, and launch `CrossSpace.exe`.

### Verifying Release Checksums

Verify downloads against the published `SHA256SUMS.txt`:

```powershell
Get-FileHash .\CrossSpace-Setup-1.0.0.exe -Algorithm SHA256
Get-FileHash .\CrossSpace-1.0.0-win-x64.zip -Algorithm SHA256
```

### Windows SmartScreen & Verification

Pre-built GitHub Release binaries are currently **unsigned** (no commercial Authenticode certificate). On another PC:

- **Windows Defender SmartScreen:** If Windows shows *"Windows protected your PC"*, click **More info -> Run anyway** after verifying `SHA256SUMS.txt` or checking the GitHub build provenance (`gh attestation verify CrossSpace-Setup-1.0.0.exe --owner <your-github-username>`).
- **Windows 11 Smart App Control:** On clean Windows 11 installations with Smart App Control in **Evaluation** or **On** mode, unsigned executables may be blocked outright. In that case, build and run directly from source using `dotnet run --project src/CrossSpace.App/CrossSpace.App.csproj -c Release`.
- **Driver Posture (Zero WinRing0):** CrossSpace uses `LibreHardwareMonitorLib 0.9.6` (**PawnIO** backend) instead of the legacy `WinRing0` driver (`CVE-2020-14979`). Standard-user telemetry (WMI, NVML, PDH, WDDM) works out of the box without any kernel driver installed.

## Hardware & Privilege Compatibility

| Capability | Standard User | Administrator (Opt-In) |
| :--- | :---: | :---: |
| CPU load, clocks, threads, RAM, storage, battery | Yes | Yes |
| Discrete & integrated GPU telemetry (NVML + WDDM) | Yes | Yes |
| Stress Lab (CPU, iGPU/dGPU compute, RAM, Combined) | Yes | Yes |
| SQLite WAL history, A/B comparator, HTML/CSV export | Yes | Yes |
| Windows Power Plan switching & Mini HUD overlay | Yes | Yes |
| Direct ACPI thermal zone & optional EC fan tachometer/curve | Fallback (`BIOS Managed`) | Supported where hardware permits |

## Updates & Network Posture

- `StartWithWindows` defaults to `false`.
- `CheckForUpdatesOnStartup` defaults to `false`.
- Manual update checks in **Settings -> Application Updates** query GitHub Releases over HTTPS only (`UpdateChecker`), validate semantic versions and `https://github.com/...` URLs before opening the browser, and remain offline when the repository slug is left as a placeholder.
- **CLI Flags:** `--minimized`, `--data-dir=<path>`, `--smoke-test`, `--capture-dir=<dir>`, `--no-auto-elevate`, `--stop`.

## Building from Source

### Prerequisites

- Windows 10 / 11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- Microsoft Edge WebView2 Runtime
- Optional: [Inno Setup 6](https://jrsoftware.org/isinfo.php) (to build `CrossSpace-Setup-1.0.0.exe`)

### Build, Test & Package

```powershell
# Verify whitespace formatting
dotnet format whitespace CrossSpace.sln --verify-no-changes

# Build Release solution (warnings as errors enabled)
dotnet build CrossSpace.sln -c Release

# Run cross-platform core tests
dotnet test CrossSpace.sln -c Release

# Build self-contained ZIP, Inno Setup installer, SHA256SUMS.txt, and run live --smoke-test
powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Release.ps1
```

### Linux / Container Verification for `CrossSpace.Core`

`CrossSpace.Core` targets `net9.0` and can be built and tested on Linux or inside Docker:

```bash
docker build -t crossspace-core-tests .
docker run --rm crossspace-core-tests
```

## Repository Structure

```text
CrossSpace/
|-- .github/                 # CI/Release workflows, Dependabot, Issue & PR templates
|-- docs/
|   |-- ARCHITECTURE.md      # Component design, IPC flow, and data tiers
|   `-- screenshots/         # Rendered UI showcase PNGs
|-- installer/
|   `-- CrossSpace.iss       # Inno Setup 6 installer script
|-- scripts/
|   `-- Publish-Release.ps1  # End-to-end build, smoke test, ZIP, Setup & SHA-256 pipeline
|-- src/
|   |-- CrossSpace.Core/     # Cross-platform models, SQLite store, math, analytics & updater
|   `-- CrossSpace.App/      # WPF/WebView2 desktop host, hardware collectors & WebUI
|-- tests/
|   `-- CrossSpace.Tests/    # xUnit test suite for CrossSpace.Core
|-- CHANGELOG.md
|-- CONTRIBUTING.md
|-- Dockerfile
|-- LICENSE
`-- SECURITY.md
```

## Documentation & Policies

- [System Architecture](docs/ARCHITECTURE.md)
- [Security Policy](SECURITY.md)
- [Contributing Guide](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)

## License

Copyright (c) 2026 Devang Kachhadiya. All Rights Reserved. See [LICENSE](LICENSE) for full terms.
