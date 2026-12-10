# Security Policy

## Supported Versions

Only the latest release of **CrossSpace** receives security and reliability updates.

| Version | Supported |
| ------- | --------- |
| 1.0.x   | Yes       |

## Threat Model and Privacy Guarantees

CrossSpace is built as an **offline-first**, standard-user desktop application:

- **Zero background telemetry or analytics:** CrossSpace never transmits hardware metrics, process names, crash dumps, or usage statistics to external servers.
- **Zero listening sockets:** The WPF desktop UI communicates strictly with the in-process router over `CoreWebView2.WebMessageReceived` and Chromium's virtual host mapping (`https://crossspace.local`). No TCP or UDP ports are opened on `localhost` or `0.0.0.0`.
- **Standard-user operation by default:** On first launch, CrossSpace runs unprivileged using WMI, NVML, Windows PDH counters, and Windows Powercfg APIs. Hardware EC register probing is disabled by default unless explicitly opted in inside Settings, and `LibreHardwareMonitorLib 0.9.6` uses the modern **PawnIO** backend rather than legacy `WinRing0`.
- **No silent auto-updates:** `CheckForUpdatesOnStartup` defaults to `false`. Update checks are user-initiated, HTTPS-only (`https://api.github.com/...`), validated against semantic versions, and open only validated `https://github.com/...` release URLs.
- **Sanitized exports and UI:** HTML diagnostic reports encode untrusted process strings via `WebUtility.HtmlEncode`. CSV exports apply formula-injection prefixing (`=`, `+`, `-`, `@`, tab, CR) and full RFC 4180 quoting.

## Reporting a Vulnerability

Please report suspected security issues privately rather than opening a public GitHub issue:

1. Use GitHub's **Security Advisories -> Report a vulnerability** workflow on this repository (`https://github.com/<your-github-username>/CrossSpace/security/advisories/new`).
2. Include the CrossSpace version, Windows build, reproduction steps, and affected file or subsystem if known.
3. Expect an initial acknowledgment within 72 hours. Once verified, a fix and release advisory will be coordinated before public disclosure.
