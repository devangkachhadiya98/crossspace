# Changelog

All notable changes to **CrossSpace** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-02

### Added
- **CrossSpace Core (`CrossSpace.Core`):** Cross-platform `net9.0` domain library featuring WAL-backed SQLite telemetry persistence (`TelemetryDatabase`), 1-minute and 1-hour automatic rollups, multi-point fan curve interpolation and acoustic estimation (`FanCurveMath`), thermal diagnostics and health scoring (`DiagnosticsEngine`), path resolution (`CrossSpacePaths`), settings normalization (`SettingsNormalizer`), and opt-in GitHub release checking (`UpdateChecker`).
- **Desktop Application (`CrossSpace.App`):** Native WPF and WebView2 desktop shell served over Chromium virtual-host mapping (`https://crossspace.local`) with zero open network ports and an in-process message-bus API router.
- **Live System Telemetry & Hardware Controls:** Multi-vendor CPU temperature/load/clock/power tracking, NVML and WDDM GPU engine telemetry, SSD and battery sensors, Quick Power Controls, RAM trim utility, floating always-on-top Mini HUD, thermal alert banner, and dynamic tray temperature/status icon.
- **Cooling Studio & Stress Lab:** Visual 6-point CPU/GPU fan curve editor (with safe capability detection and optional MSI EC controller support), multi-thread CPU / compute GPU / combined thermal stress runner with TjMax safety cutoffs and 15-second cooldown scoring.
- **Settings & Opt-In Updates:** Interactive First-Run Setup Wizard defaulting to Standard User mode, 4 visual themes (Crimson Forge, Obsidian Lab, Neon Pulse, Daylight Pro), HTML/CSV export with XSS and spreadsheet formula sanitization, and manual update checking via Settings -> Application Updates.
- **Packaging & Automation:** Self-contained `win-x64` ZIP archive, Inno Setup 6 Windows installer with Desktop/Start Menu/Admin options (`CrossSpace-Setup-1.0.0.exe`), `SHA256SUMS.txt` generator, headless `--smoke-test` verification mode, GitHub Actions CI/Release workflows, and Linux Docker test container.
