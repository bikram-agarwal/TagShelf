<#
.SYNOPSIS
    Builds TagShelf release packages locally (minimal portable .zip and/or self-contained Inno Setup .exe).
.EXAMPLE
    .\scripts\build-release.ps1                 # Build both minimal .zip and setup .exe
    .\scripts\build-release.ps1 -Target minimal # Build only minimal portable .zip (~12 MB)
    .\scripts\build-release.ps1 -Target setup   # Build only self-contained Inno Setup .exe
#>
param(
    [ValidateSet("all", "minimal", "setup")]
    [string]$Target = "all",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    [xml]$props = Get-Content -Path "Directory.Build.props"
    $version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($version)) {
        throw "Could not parse <Version> from Directory.Build.props"
    }
    Write-Host "=== TagShelf local release build (v$version, target: $Target) ===" -ForegroundColor Cyan

    if (-not $SkipTests) {
        dotnet test tests\TagShelf.Core.Tests\TagShelf.Core.Tests.csproj -c Release -p:Platform=x64
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    New-Item -ItemType Directory -Force -Path "publish\release" | Out-Null

    # Build tiny root launcher (TagShelf.exe -> app\TagShelf.exe)
    $csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    & $csc /nologo /target:winexe /platform:x64 /optimize+ `
        /win32icon:src\TagShelf.App\Assets\AppIcon.ico `
        /out:publish\TagShelf-Launcher.exe `
        src\TagShelf.Launcher\Launcher.cs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    if ($Target -in @("all", "minimal")) {
        Write-Host "`nBuilding minimal portable zip (framework-dependent)..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force "publish\minimal" -ErrorAction SilentlyContinue
        dotnet publish src\TagShelf.App\TagShelf.App.csproj `
            -c Release -r win-x64 --self-contained false `
            -p:Platform=x64 -p:WindowsAppSDKSelfContained=false `
            -o publish\minimal\app
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Get-ChildItem -Path "publish\minimal\app" -Directory |
            Where-Object { $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -notmatch '^en(-|$)' } |
            Remove-Item -Recurse -Force

        Copy-Item "publish\TagShelf-Launcher.exe" "publish\minimal\TagShelf.exe"

        $zipPath = "publish\release\TagShelf-v$version-win-x64-minimal.zip"
        Compress-Archive -Path "publish\minimal\*" -DestinationPath $zipPath -CompressionLevel Optimal -Force
        Write-Host ("Created $zipPath ({0:N1} MB)" -f ((Get-Item $zipPath).Length / 1MB)) -ForegroundColor Green
    }

    if ($Target -in @("all", "setup")) {
        $isccPaths = @(
            "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
            "C:\Program Files\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        )
        $iscc = $isccPaths | Where-Object { Test-Path $_ } | Select-Object -First 1

        if (-not $iscc) {
            if ($env:CI -eq "true") {
                Write-Host "Installing Inno Setup 6 via Chocolatey (CI)..." -ForegroundColor Yellow
                choco install innosetup -y --no-progress
                if ($LASTEXITCODE -ne 0) {
                    throw "choco failed to install Inno Setup 6 (exit code $LASTEXITCODE)."
                }
            } else {
                $answer = Read-Host "Inno Setup 6 (ISCC.exe) is required to build the installer. Install it now via winget? [Y/n]"
                if ($answer -match '^(n|no)$') {
                    throw "Inno Setup 6 is required for -Target $Target. Re-run with -Target minimal to build only the portable zip."
                }

                Write-Host "Installing Inno Setup 6 via winget..." -ForegroundColor Yellow
                winget install --id JRSoftware.InnoSetup --exact --accept-package-agreements --accept-source-agreements
                if ($LASTEXITCODE -ne 0) {
                    throw "winget failed to install Inno Setup 6 (exit code $LASTEXITCODE)."
                }
            }

            $iscc = $isccPaths | Where-Object { Test-Path $_ } | Select-Object -First 1
            if (-not $iscc) {
                throw "Inno Setup 6 installed, but ISCC.exe was not found in standard paths."
            }
        }

        Write-Host "`nBuilding self-contained Inno Setup installer..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force "publish\self-contained" -ErrorAction SilentlyContinue
        dotnet publish src\TagShelf.App\TagShelf.App.csproj `
            -c Release -r win-x64 --self-contained true `
            -p:Platform=x64 -p:WindowsAppSDKSelfContained=true `
            -o publish\self-contained\app
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Get-ChildItem -Path "publish\self-contained\app" -Directory |
            Where-Object { $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -notmatch '^en(-|$)' } |
            Remove-Item -Recurse -Force

        Copy-Item "publish\TagShelf-Launcher.exe" "publish\self-contained\TagShelf.exe"

        & $iscc /Qp "/DAppVersion=$version" "/DPublishDir=..\publish\self-contained" "/DOutputDir=..\publish\release" installer\TagShelf.iss
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        $setupPath = "publish\release\TagShelf-v$version-win-x64-setup.exe"
        Write-Host ("Created $setupPath ({0:N1} MB)" -f ((Get-Item $setupPath).Length / 1MB)) -ForegroundColor Green
    }

    Write-Host "`nOutput directory: $repoRoot\publish\release" -ForegroundColor Cyan
    Get-ChildItem -Path "publish\release" | Format-Table Name, @{Label="Size (MB)"; Expression={[math]::Round($_.Length / 1MB, 1)}}
}
finally {
    Pop-Location
}
