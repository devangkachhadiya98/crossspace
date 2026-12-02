# Contributing to CrossSpace

Thank you for your interest in improving **CrossSpace**.

## Development Prerequisites

- Windows 10 or Windows 11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (9.0+)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11 and modern Windows 10)
- Optional: [Inno Setup 6](https://jrsoftware.org/isinfo.php) to build the Windows installer locally

## Local Build & Verification

Run all builds and tests from the repository root (`CrossSpace/`):

```powershell
# Verify formatting
dotnet format whitespace CrossSpace.sln --verify-no-changes

# Build Release solution (warnings are treated as errors)
dotnet build CrossSpace.sln -c Release

# Run the unit and integration test suite
dotnet test CrossSpace.sln -c Release
```

To build the complete self-contained ZIP archive, Inno Setup installer, live WebView2 smoke test, and SHA-256 checksum manifest:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Release.ps1
```

## Code Quality & Architecture Rules

1. **Preserve offline and zero-port guarantees:** Never open an HTTP listener on localhost or add background outbound requests. Keep update checks strictly opt-in via HTTPS.
2. **Respect multi-vendor hardware portability:** Guard optional vendor-specific probes (such as MSI EC fan control or NVML) behind explicit feature/capability checks and provide graceful fallback behavior on generic Intel/AMD systems.
3. **Keep `CrossSpace.Core` cross-platform:** Shared models, database persistence, thermal analytics, fan curve math, and update checking live in `src/CrossSpace.Core` (`net9.0`) so unit tests run cleanly on Linux CI as well as Windows.
4. **Never leave build artifacts behind:** `.gitignore` ignores `bin/`, `obj/`, `TestResults/`, `dist/`, and temporary capture folders. Ensure clean git status before submitting a PR.
5. **Follow `.editorconfig` and analyzers:** All projects enable `TreatWarningsAsErrors` and `EnableNETAnalyzers`.

## Pull Request Process

1. Fork the repository and create a branch from `main` (`feat/...` or `fix/...`).
2. Add or update unit tests in `tests/CrossSpace.Tests` for any change to core logic.
3. Verify `dotnet format whitespace`, `dotnet build`, `dotnet test`, and `--smoke-test` pass cleanly.
4. Open a pull request using the repository template.
