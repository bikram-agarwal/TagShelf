<#
.SYNOPSIS
    Builds TagShelf release packages:
      - setup:    Self-contained Inno Setup installer (stores data in %LocalAppData%\TagShelf)
      - portable: Self-contained portable .zip (includes .portable marker -> stores data in .\Data\)
      - lite:     Framework-dependent lite .zip (includes .portable marker -> stores data in .\Data\)
      - all:      Builds all three release artifacts
.EXAMPLE
    .\scripts\build-release.ps1                  # Build all three release packages
    .\scripts\build-release.ps1 -Target setup    # Build only self-contained Inno Setup .exe
    .\scripts\build-release.ps1 -Target portable # Build only self-contained portable .zip
    .\scripts\build-release.ps1 -Target lite     # Build only framework-dependent lite .zip (~12 MB)
#>
param(
    [ValidateSet("all", "setup", "portable", "lite")]
    [string]$Target = "all",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

function Remove-UnusedSatelliteLocales {
    param([string]$AppPublishDir)

    Get-ChildItem -Path $AppPublishDir -Directory |
        Where-Object { $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -notmatch '^en(-us)?$' } |
        Remove-Item -Recurse -Force
}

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

    if ($Target -in @("all", "lite")) {
        Write-Host "`nBuilding framework-dependent lite zip..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force "publish\lite" -ErrorAction SilentlyContinue
        dotnet publish src\TagShelf.App\TagShelf.App.csproj `
            -c Release -r win-x64 --self-contained false `
            -p:Platform=x64 -p:WindowsAppSDKSelfContained=false `
            -o publish\lite\app
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Remove-UnusedSatelliteLocales -AppPublishDir "publish\lite\app"
        Copy-Item "publish\TagShelf-Launcher.exe" "publish\lite\TagShelf.exe"
        Copy-Item "scripts\Create-Shortcuts.bat" "publish\lite\Create-Shortcuts.bat"
        [System.IO.File]::WriteAllBytes((Join-Path $repoRoot "publish\lite\.portable"), [byte[]]@())

        $liteZipPath = "publish\release\TagShelf-v$version-win-x64-lite.zip"
        $liteItems = Get-ChildItem -Path "publish\lite" -Force | Select-Object -ExpandProperty FullName
        Compress-Archive -Path $liteItems -DestinationPath $liteZipPath -CompressionLevel Optimal -Force
        Write-Host ("Created $liteZipPath ({0:N1} MB)" -f ((Get-Item $liteZipPath).Length / 1MB)) -ForegroundColor Green
    }

    $needsSelfContained = $Target -in @("all", "portable", "setup")
    if ($needsSelfContained) {
        Write-Host "`nPublishing self-contained win-x64 runtime..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force "publish\self-contained" -ErrorAction SilentlyContinue
        dotnet publish src\TagShelf.App\TagShelf.App.csproj `
            -c Release -r win-x64 --self-contained true `
            -p:Platform=x64 -p:WindowsAppSDKSelfContained=true `
            -o publish\self-contained\app
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Remove-UnusedSatelliteLocales -AppPublishDir "publish\self-contained\app"
        Copy-Item "publish\TagShelf-Launcher.exe" "publish\self-contained\TagShelf.exe"
    }

    if ($Target -in @("all", "portable")) {
        Write-Host "`nPackaging self-contained portable zip..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force "publish\portable" -ErrorAction SilentlyContinue
        Copy-Item -Recurse -Force "publish\self-contained" "publish\portable"
        Copy-Item "scripts\Create-Shortcuts.bat" "publish\portable\Create-Shortcuts.bat"
        [System.IO.File]::WriteAllBytes((Join-Path $repoRoot "publish\portable\.portable"), [byte[]]@())

        $portableZipPath = "publish\release\TagShelf-v$version-win-x64-portable.zip"
        $portableItems = Get-ChildItem -Path "publish\portable" -Force | Select-Object -ExpandProperty FullName
        Compress-Archive -Path $portableItems -DestinationPath $portableZipPath -CompressionLevel Optimal -Force
        Write-Host ("Created $portableZipPath ({0:N1} MB)" -f ((Get-Item $portableZipPath).Length / 1MB)) -ForegroundColor Green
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
                    throw "Inno Setup 6 is required for -Target $Target. Re-run with -Target portable or -Target lite to build zips only."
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

        Write-Host "`nBuilding self-contained Inno Setup installer (no .portable marker)..." -ForegroundColor Yellow
        Remove-Item -Force "publish\self-contained\.portable" -ErrorAction SilentlyContinue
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
