# CrossSpace Architecture

CrossSpace separates cross-platform telemetry analysis, persistence, mathematical modeling, and update verification (`CrossSpace.Core`) from the Windows desktop shell, native hardware collectors, and WebView2 dashboard (`CrossSpace.App`).

## 1. High-Level System Architecture

```mermaid
flowchart TB
    UI["WebUI Dashboard (HTML5 / Canvas / CSS / JS)<br/>Hosted via https://crossspace.local"]
    WV["DashboardWindow (WPF + WebView2)<br/>Zero TCP/UDP Ports via WebMessageReceived"]
    Tray["TrayApplicationContext &amp; MiniHudWindow<br/>Dynamic Tray Icon &amp; Priority DND Banner"]
    API["LocalApiServer (In-Process API Router)"]

    subgraph AppServices ["CrossSpace.App Services (net9.0-windows)"]
        Collector["HardwareCollector<br/>(NVML, WDDM PDH, WMI, ACPI, SMART)"]
        Bench["BenchmarkRunner &amp; GpuComputeStress"]
        FanEC["MsiEcFanController (Opt-in EC)"]
        Quick["SystemQuickControls &amp; MemoryOptimizer"]
        Power["PowerPlanTracker &amp; AdminTaskScheduler"]
    end

    subgraph CoreLib ["CrossSpace.Core (net9.0 Cross-Platform)"]
        DB["TelemetryDatabase (SQLite WAL)<br/>samples, samples_1m, samples_1h, benchmarks"]
        Diag["DiagnosticsEngine<br/>(Drift, Power Matrix, ThermalHealthScore)"]
        Curve["FanCurveMath (Interpolation &amp; dBA)"]
        Paths["CrossSpacePaths &amp; SettingsNormalizer"]
        Upd["UpdateChecker (Opt-in HTTPS GitHub Releases)"]
    end

    UI <-->|window.chrome.webview.postMessage| WV
    WV <-->|HandleInMemoryApi| API
    Tray -->|Polls Live Sample| Collector
    Tray -->|Controls| WV
    API --> Collector
    API --> Bench
    API --> FanEC
    API --> Quick
    API --> Power
    API --> DB
    API --> Diag
    API --> Upd
    Collector --> Curve
    Diag --> DB
    Bench --> DB
    AppServices --> Paths
```

## 2. Zero-Port Virtual-Host Communication Flow

Rather than binding an HTTP socket on localhost, `DashboardWindow` maps the embedded `WebUI` folder to the virtual HTTPS origin `https://crossspace.local` and routes every `fetch()` call through WebView2's in-memory message channel into `LocalApiServer.HandleInMemoryApi`.

```mermaid
sequenceDiagram
    participant JS as WebUI (app.js)
    participant Bridge as WebView2 Bridge
    participant Win as DashboardWindow
    participant Router as LocalApiServer
    participant Store as TelemetryDatabase / HardwareCollector

    JS->>Bridge: window.chrome.webview.postMessage({ id, method, path, body })
    Bridge->>Win: CoreWebView2.WebMessageReceived
    Win->>Router: HandleInMemoryApi(method, pathAndQuery, body)
    Router->>Store: Query/Mutate Telemetry or Hardware State
    Store-->>Router: Domain Record / Tuple
    Router-->>Win: (StatusCode, JSON Payload)
    Win-->>Bridge: PostWebMessageAsJson(response)
    Bridge-->>JS: Resolves in-memory apiFetch() Promise
```

## 3. Telemetry Pipeline, Rollup Tiers & Diagnostics

`HardwareCollector` samples CPU, GPU, memory, NVMe/disk, fan RPM, battery, and active power scheme metrics on a configurable timer (`SampleIntervalMs`). `TelemetryDatabase` writes samples in a single WAL transaction, automatically aggregates `samples_1m` (1-minute) and `samples_1h` (1-hour) rollups, and enforces retention pruning.

```mermaid
flowchart LR
    Hw["Live Hardware Probes<br/>WMI / NVML / WDDM / SMART"] --> HC["HardwareCollector.CollectSample()"]
    HC --> Ring["In-Memory Live Ring Buffer"]
    HC --> Raw["SQLite: samples (2s raw tier)"]
    Raw --> M1["SQLite: samples_1m (rollup tier)"]
    M1 --> H1["SQLite: samples_1h (rollup tier)"]

    Raw --> DE["DiagnosticsEngine.BuildReport()"]
    BenchTbl["SQLite: benchmarks"] -->|Excludes stress windows| DE
    DE --> Out["DiagnosticsReport<br/>ThermalHealthScore + Findings + Plan Matrix"]
```

## Key Design Decisions

1. **Zero Open Ports & Origin Isolation:** `SetVirtualHostNameToFolderMapping("crossspace.local", ...)` serves static frontend assets inside the Chromium sandbox without exposing loopback ports to local processes.
2. **Standard-User Safe Storage:** `CrossSpacePaths.Resolve` writes runtime databases, settings, WebView2 profiles, exports, and logs to `%LOCALAPPDATA%\CrossSpace` unless overridden via `--data-dir=` or `portable.flag`.
3. **Graceful Hardware Fallbacks:** Optional vendor probes such as `MsiEcFanController` are gated behind `EnableMsiHardwareSupport` (off by default) and elevation checks, falling back to generic Windows power-plan cooling and thermal headroom analytics on non-MSI systems.
4. **Sanitized Data Portability:** HTML reports escape process/event strings via `WebUtility.HtmlEncode`, and CSV exports neutralize formula-injection prefixes while quoting according to RFC 4180.
5. **Strict Opt-In Network Posture:** `CheckForUpdatesOnStartup` defaults to `false`; update checks run only on explicit request or user-enabled policy, validate HTTPS `github.com` release URLs via `UpdateChecker.IsAllowedReleaseUrl`, and skip when the repository slug is unconfigured.
