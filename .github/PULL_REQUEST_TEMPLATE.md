## Summary

Briefly describe what this pull request changes and why.

## Related Issue

- Closes #(issue)

## Verification

- [ ] `dotnet format whitespace CrossSpace.sln --verify-no-changes`
- [ ] `dotnet build CrossSpace.sln -c Release` (zero C# warnings)
- [ ] `dotnet test CrossSpace.sln -c Release`
- [ ] Verified in built app (`CrossSpace.exe --smoke-test`)

## Checklist

- [ ] No hardcoded hardware vendor or workstation paths added
- [ ] Standard user (non-admin) mode remains fully functional
- [ ] Offline by default (no background network calls without user opt-in)
- [ ] Documentation updated if behavior or settings changed
