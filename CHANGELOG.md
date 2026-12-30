# Changelog

All notable changes to **CrossSpace** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.2] - 2026-12-30

### Improved
- **Live iGPU Telemetry During dGPU D3 Sleep:** On hybrid dual-GPU systems, the Overview GPU card, Live Stage Strip, and Mini-HUD now display active integrated GPU telemetry (hex gauge utilization %, 3D/Video engine breakdown, shared memory, and last-known dGPU session min/max) while the discrete NVIDIA GPU remains in RTD3 D3 Sleep (0W) without waking it.

### Fixed
- **GPU Temperature Averages During D3 Sleep:** Excluded RTD3 D3 Sleep (`<= 10 °C`) samples from `ComputeWindowSummary` GPU temperature averages/P95 and 1-minute/1-hour rollup averages so sleeping dGPU intervals no longer pull averages below ambient.
- **Ambient-Adjusted Thermal Resistance (`°C/W`):** Switched CPU and GPU thermal resistance across A/B Comparison and Diagnostics from raw `T / P` (`> 8 W`) to power-weighted `ΔT / P` (`max(0, T - 25 °C) / P` for loads `>= 12 W`) so lighter workloads no longer inflate `°C/W`.

## [1.0.1] - 2026-12-25

### Fixed & Improved
- **Updater & Security Hardening (`UpdateChecker`):** Enforced strict repository slug validation, HTTPS GitHub release URL allow-listing, direct download link blocking, and safer JSON/User-Agent handling.
- **Database & Export Hardening (`TelemetryDatabase`):** Added schema v2 migration, fixed rollup window boundary leakage, guarded against duplicate-timestamp inflation, switched window summaries to nearest-rank P95, and strengthened CSV formula neutralization.
- **Settings & Fan Curve Safety (`SettingsNormalizer`, `FanCurveMath`):** Clamped non-finite numeric values, trimmed string inputs, added independent settings cloning, and handled tied fan-curve knots cleanly.
- **Thermal Diagnostics (`DiagnosticsEngine`):** Guarded empty databases and unavailable CPU power sensors, excluded synthetic benchmarks from baseline drift matrices, and fixed sub-minute/sub-second duration formatting.
- **Installer & Release Pipeline:** Added graceful `--stop` shutdown before install/uninstall, `HKA` startup registration with `runasoriginaluser` launch, best-effort scheduled task removal, `-RequireInstaller` enforcement, smoke-test timeout handling, least-privilege `contents: read` CI permissions, and strict tag validation.
- **Test Coverage:** Added 24 new xUnit unit tests (69 total passing).

## [1.0.0] - 2026-12-02

### Added
- **CrossSpace Core (`CrossSpace.Core`):** Cross-platform `net9.0` domain library featuring WAL-backed SQLite telemetry persistence (`TelemetryDatabase`), 1-minute and 1-hour automatic rollups, multi-point fan curve interpolation and acoustic estimation (`FanCurveMath`), thermal diagnostics and health scoring (`DiagnosticsEngine`), path resolution (`CrossSpacePaths`), settings normalization (`SettingsNormalizer`), and opt-in GitHub release checking (`UpdateChecker`).
- **Desktop Application (`CrossSpace.App`):** Native WPF and WebView2 desktop shell served over Chromium virtual-host mapping (`https://crossspace.local`) with zero open network ports and an in-process message-bus API router.
- **Live System Telemetry & Hardware Controls:** Multi-vendor CPU temperature/load/clock/power tracking, NVML and WDDM GPU engine telemetry, SSD and battery sensors, Quick Power Controls, RAM trim utility, floating always-on-top Mini HUD, thermal alert banner, and dynamic tray temperature/status icon.
- **Cooling Studio & Stress Lab:** Visual 6-point CPU/GPU fan curve editor (with safe capability detection and optional MSI EC controller support), multi-thread CPU / compute GPU / combined thermal stress runner with TjMax safety cutoffs and 15-second cooldown scoring.
- **Settings & Opt-In Updates:** Interactive First-Run Setup Wizard defaulting to Standard User mode, 4 visual themes (Crimson Forge, Obsidian Lab, Neon Pulse, Daylight Pro), HTML/CSV export with XSS and spreadsheet formula sanitization, and manual update checking via Settings -> Application Updates.
- **Packaging & Automation:** Self-contained `win-x64` ZIP archive, Inno Setup 6 Windows installer with Desktop/Start Menu/Admin options (`CrossSpace-Setup-1.0.0.exe`), `SHA256SUMS.txt` generator, headless `--smoke-test` verification mode, GitHub Actions CI/Release workflows, and Linux Docker test container.
