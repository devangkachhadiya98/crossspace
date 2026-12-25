<#
.SYNOPSIS
    Builds, tests, verifies, and packages CrossSpace for Windows x64 distribution.
.DESCRIPTION
    Reads the semantic version from Directory.Build.props, runs a clean Release build with warnings as
    errors, executes unit tests, publishes a self-contained win-x64 executable, runs an isolated
    GUI WebView2 smoke test, compiles an Inno Setup 6 installer if ISCC.exe is installed, packages a
    portable ZIP archive, and writes SHA256SUMS.txt.
#>
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$SkipGuiSmoke,
    [switch]$SkipInstaller,
    [switch]$RequireInstaller
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("crossspace-release-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$ArtifactsBuildDir = Join-Path $TempRoot 'build-artifacts'
$PublishArtifactsDir = Join-Path $TempRoot 'publish-artifacts'

try {
    [xml]$PropsXml = Get-Content (Join-Path $RepoRoot 'Directory.Build.props')
    $Version = ($PropsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw 'Could not determine <Version> from Directory.Build.props.'
    }

    $OutputDir = Join-Path $RepoRoot 'artifacts'
    $PublishDir = Join-Path $TempRoot 'publish-win-x64'
    $StagingDir = Join-Path $TempRoot 'zip-staging'
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    Get-ChildItem -Path $OutputDir -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like 'CrossSpace-*.zip' -or $_.Name -like 'CrossSpace-Setup-*.exe' -or $_.Name -eq 'SHA256SUMS.txt' } |
        Remove-Item -Force
    New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
    New-Item -ItemType Directory -Path $StagingDir -Force | Out-Null

    Write-Host "==> Building CrossSpace $Version (Release)" -ForegroundColor Cyan
    dotnet build .\CrossSpace.sln -c Release --artifacts-path $ArtifactsBuildDir
    if ($LASTEXITCODE -ne 0) { throw "Release build failed with exit code $LASTEXITCODE." }

    if (-not $SkipTests) {
        Write-Host '==> Running xUnit unit test suite' -ForegroundColor Cyan
        dotnet test .\tests\CrossSpace.Tests\CrossSpace.Tests.csproj -c Release --artifacts-path $ArtifactsBuildDir --no-build --verbosity normal
        if ($LASTEXITCODE -ne 0) { throw "Unit tests failed with exit code $LASTEXITCODE." }
    }

    Write-Host '==> Publishing self-contained win-x64 CrossSpace application' -ForegroundColor Cyan
    dotnet publish .\src\CrossSpace.App\CrossSpace.App.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:ContinuousIntegrationBuild=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        --artifacts-path $PublishArtifactsDir `
        -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "Self-contained publish failed with exit code $LASTEXITCODE." }

    # Remove debug symbols from end-user distribution packages
    Get-ChildItem -Path $PublishDir -Filter '*.pdb' -Recurse | Remove-Item -Force

    if (-not $SkipTests -and -not $SkipGuiSmoke) {
        $PublishedExe = Join-Path $PublishDir 'CrossSpace.exe'
        if (-not (Test-Path $PublishedExe)) {
            throw "Expected published executable at $PublishedExe."
        }

        Write-Host '==> Running self-contained GUI --smoke-test' -ForegroundColor Cyan
        $GuiProc = Start-Process -FilePath $PublishedExe -ArgumentList '--smoke-test' -PassThru
        if (-not $GuiProc.WaitForExit(90000)) {
            try { $GuiProc.Kill() } catch { }
            throw 'Published GUI smoke test timed out after 90 seconds.'
        }
        if ($GuiProc.ExitCode -ne 0) { throw "Published GUI smoke test failed with exit code $($GuiProc.ExitCode)." }
    }

    Write-Host '==> Packaging portable ZIP archive' -ForegroundColor Cyan
    $ZipName = "CrossSpace-$Version-win-x64.zip"
    $ZipPath = Join-Path $OutputDir $ZipName
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }

    Copy-Item -Path (Join-Path $PublishDir '*') -Destination $StagingDir -Recurse -Force
    Copy-Item -Path (Join-Path $RepoRoot 'README.md') -Destination $StagingDir -Force
    Copy-Item -Path (Join-Path $RepoRoot 'LICENSE') -Destination $StagingDir -Force
    Compress-Archive -Path (Join-Path $StagingDir '*') -DestinationPath $ZipPath -CompressionLevel Optimal
    Remove-Item $StagingDir -Recurse -Force

    $PackagedArtifacts = @($ZipPath)

    if (-not $SkipInstaller) {
        $CandidateList = New-Object System.Collections.Generic.List[string]
        $IsccCmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue
        if ($IsccCmd) { $CandidateList.Add($IsccCmd) }
        if ($env:LOCALAPPDATA) { $CandidateList.Add((Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')) }
        if (${env:ProgramFiles(x86)}) { $CandidateList.Add((Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')) }
        if ($env:ProgramFiles) { $CandidateList.Add((Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')) }
        $IsccCandidates = $CandidateList | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

        if ($IsccCandidates) {
            Write-Host "==> Compiling Inno Setup 6 installer ($IsccCandidates)" -ForegroundColor Cyan
            $IssPath = Join-Path $RepoRoot 'installer\CrossSpace.iss'
            & $IsccCandidates "/DMyAppVersion=$Version" "/DPublishDir=$PublishDir" "/DOutputDir=$OutputDir" $IssPath
            if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed with exit code $LASTEXITCODE." }

            $SetupPath = Join-Path $OutputDir "CrossSpace-Setup-$Version.exe"
            if (Test-Path $SetupPath) {
                $PackagedArtifacts += $SetupPath
            }
            elseif ($RequireInstaller) {
                throw "Expected compiled installer at $SetupPath."
            }
        }
        elseif ($RequireInstaller) {
            throw 'Inno Setup 6 (ISCC.exe) was not found, but -RequireInstaller was specified.'
        }
        else {
            Write-Warning 'Inno Setup 6 (ISCC.exe) was not found; skipping Setup EXE compilation.'
        }
    }

    Write-Host '==> Writing SHA256SUMS.txt' -ForegroundColor Cyan
    $ChecksumsPath = Join-Path $OutputDir 'SHA256SUMS.txt'
    $HashLines = foreach ($Artifact in $PackagedArtifacts) {
        $Hash = (Get-FileHash -Path $Artifact -Algorithm SHA256).Hash.ToLowerInvariant()
        "$Hash  $([System.IO.Path]::GetFileName($Artifact))"
    }
    [System.IO.File]::WriteAllLines($ChecksumsPath, $HashLines, [System.Text.UTF8Encoding]::new($false))

    Write-Host '==> Packaging complete:' -ForegroundColor Green
    Get-ChildItem $OutputDir | Where-Object { -not $_.PSIsContainer } | Select-Object Name, Length | Format-Table -AutoSize
}
finally {
    if (Test-Path $TempRoot) {
        Remove-Item $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
