<#
.SYNOPSIS
    Builds TagShelf release packages:
      - msix:     Unsigned self-contained MSIX package for Microsoft Store upload
      - setup:    Self-contained Inno Setup installer (stores data in %LocalAppData%\TagShelf)
      - portable: Self-contained portable .zip (includes .portable marker -> stores data in .\Data\)
      - lite:     Framework-dependent lite .zip (includes .portable marker -> stores data in .\Data\)
      - all:      Builds all four release artifacts
.EXAMPLE
    .\scripts\build-release.ps1                  # Build all four release packages
    .\scripts\build-release.ps1 -Target msix     # Build only Microsoft Store .msix package
    .\scripts\build-release.ps1 -Target setup    # Build only self-contained Inno Setup .exe
    .\scripts\build-release.ps1 -Target portable # Build only self-contained portable .zip
    .\scripts\build-release.ps1 -Target lite     # Build only framework-dependent lite .zip (~12 MB)
#>
param(
    [ValidateSet("all", "msix", "setup", "portable", "lite")]
    [string]$Target = "all",
    [switch]$SkipTests,
    [switch]$LocalDev
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

function Build-ShellExtensionDll {
    param(
        [string]$RepoRoot,
        [string]$OutputDllPath,
        [switch]$LocalDev
    )

    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    $vsInstallPaths = @()
    if (Test-Path $vswhere) {
        $vsInstallPaths = @(& $vswhere -all -prerelease -products * -property installationPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }

    $vcvars = $null
    $clExe = $null
    foreach ($vsPath in $vsInstallPaths) {
        $candidateVcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"
        if (-not $vcvars -and (Test-Path $candidateVcvars)) {
            $vcvars = $candidateVcvars
        }
        if (-not $clExe) {
            $clExe = Get-ChildItem (Join-Path $vsPath "VC\Tools\MSVC\*\bin\Hostx64\x64\cl.exe") -ErrorAction SilentlyContinue |
                Sort-Object FullName -Descending |
                Select-Object -First 1 -ExpandProperty FullName
        }
    }

    if (-not $vcvars -and -not $clExe) {
        throw "MSVC C++ Build Tools (cl.exe) were not found. Install 'Desktop development with C++' or the MSVC x64/x86 build tools component in Visual Studio Installer to compile TagShelf.ShellExtension.dll for -Target msix."
    }

    $srcCpp = Join-Path $RepoRoot "src\TagShelf.ShellExtension\TagShelf.ShellExtension.cpp"
    $srcDef = Join-Path $RepoRoot "src\TagShelf.ShellExtension\TagShelf.ShellExtension.def"
    $objDir = Join-Path $RepoRoot "publish\shell-ext-obj"
    Remove-Item -Recurse -Force $objDir -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $objDir | Out-Null

    $extraDefines = if ($LocalDev) { "/DTAGSHELF_LOCAL_DEV" } else { "" }

    if ($vcvars) {
        $cmdLine = "`"$vcvars`" >nul && cl.exe /nologo /O2 /W4 /EHsc /std:c++17 /LD /MT /DUNICODE /D_UNICODE $extraDefines /Fo`"$objDir\\`" /Fe`"$OutputDllPath`" `"$srcCpp`" /link /DEF:`"$srcDef`" /OUT:`"$OutputDllPath`" shell32.lib ole32.lib shlwapi.lib uuid.lib"
        cmd.exe /c $cmdLine
    }
    else {
        # Minimal BuildTools install without vcvars64.bat: invoke cl.exe directly with MSVC + Windows SDK Include/Lib paths.
        $msvcBinDir = Split-Path -Parent $clExe
        $msvcRootDir = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $msvcBinDir))
        $sdkIncludeRoot = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\Include\10.*" -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty FullName
        $sdkLibRoot = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\Lib\10.*" -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty FullName
        if (-not $sdkIncludeRoot -or -not $sdkLibRoot) {
            throw "Windows 10/11 SDK Include/Lib directories were not found under C:\Program Files (x86)\Windows Kits\10."
        }

        $prevPath = $env:PATH
        $prevInclude = $env:INCLUDE
        $prevLib = $env:LIB
        try {
            $env:PATH = "$msvcBinDir;$prevPath"
            $env:INCLUDE = @(
                (Join-Path $msvcRootDir "include"),
                (Join-Path $sdkIncludeRoot "ucrt"),
                (Join-Path $sdkIncludeRoot "um"),
                (Join-Path $sdkIncludeRoot "shared")
            ) -join ";"
            $env:LIB = @(
                (Join-Path $msvcRootDir "lib\x64"),
                (Join-Path $sdkLibRoot "ucrt\x64"),
                (Join-Path $sdkLibRoot "um\x64")
            ) -join ";"

            $clArgs = @("/nologo", "/O2", "/W4", "/EHsc", "/std:c++17", "/LD", "/MT", "/DUNICODE", "/D_UNICODE")
            if ($LocalDev) { $clArgs += "/DTAGSHELF_LOCAL_DEV" }
            $clArgs += @(
                "/Fo$objDir\",
                "/Fe$OutputDllPath",
                $srcCpp,
                "/link",
                "/DEF:$srcDef",
                "/OUT:$OutputDllPath",
                "shell32.lib",
                "ole32.lib",
                "shlwapi.lib",
                "uuid.lib"
            )
            & $clExe @clArgs
        }
        finally {
            $env:PATH = $prevPath
            $env:INCLUDE = $prevInclude
            $env:LIB = $prevLib
        }
    }

    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $OutputDllPath)) {
        throw "Failed to compile TagShelf.ShellExtension.dll (exit code $LASTEXITCODE)."
    }

    # Remove linker artifacts (.lib/.exp) if emitted next to the DLL
    $outDir = Split-Path -Parent $OutputDllPath
    Remove-Item -Force (Join-Path $outDir "TagShelf.ShellExtension.lib"), (Join-Path $outDir "TagShelf.ShellExtension.exp") -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $objDir -ErrorAction SilentlyContinue
}

function Remove-UnusedSatelliteLocales {
    param([string]$AppPublishDir)

    Get-ChildItem -Path $AppPublishDir -Directory |
        Where-Object { $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -notmatch '^en(-us)?$' } |
        Remove-Item -Recurse -Force
}

function New-MsixLogoAsset {
    param(
        [System.Drawing.Image]$SourceImage,
        [string]$DestinationPath,
        [int]$Width,
        [int]$Height
    )

    $bitmap = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.Clear([System.Drawing.Color]::Transparent)
            $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

            $iconSize = [Math]::Min($Width, $Height)
            $offsetX = [int][Math]::Floor(($Width - $iconSize) / 2.0)
            $offsetY = [int][Math]::Floor(($Height - $iconSize) / 2.0)
            $graphics.DrawImage($SourceImage, $offsetX, $offsetY, $iconSize, $iconSize)
        }
        finally {
            $graphics.Dispose()
        }

        $bitmap.Save($DestinationPath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $bitmap.Dispose()
    }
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

    $needsSelfContained = $Target -in @("all", "portable", "setup", "msix")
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

    if ($Target -in @("all", "msix")) {
        Write-Host "`nPackaging unsigned MSIX for Microsoft Store..." -ForegroundColor Yellow

        $makeAppx = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending |
            Select-Object -First 1 -ExpandProperty FullName
        if (-not $makeAppx) {
            $makeAppxCmd = Get-Command makeappx.exe -ErrorAction SilentlyContinue
            if ($makeAppxCmd) {
                $makeAppx = $makeAppxCmd.Source
            }
        }
        if (-not $makeAppx) {
            throw "makeappx.exe (Windows 10/11 SDK) was not found. Install the Windows SDK to build -Target msix."
        }

        $sdkBinDir = Split-Path -Parent $makeAppx
        $makePri = Join-Path $sdkBinDir "makepri.exe"
        if (-not (Test-Path $makePri)) {
            $makePriCmd = Get-Command makepri.exe -ErrorAction SilentlyContinue
            if ($makePriCmd) {
                $makePri = $makePriCmd.Source
            }
        }
        if (-not (Test-Path $makePri)) {
            throw "makepri.exe (Windows 10/11 SDK) was not found. Install the Windows SDK to build -Target msix."
        }

        $msixRelDir = if ($LocalDev) { "publish\msix-local" } else { "publish\msix" }
        $msixDir = Join-Path $repoRoot $msixRelDir
        $msixAssetsDir = Join-Path $msixDir "Assets"

        # Never call Remove-AppxPackage on -LocalDev: Add-AppxPackage -Register -ForceUpdateFromAnyVersion
        # updates in-place and preserves the local package's LocalCache\Local\TagShelf.Local\ data!
        if ($LocalDev -and (Test-Path $msixDir)) {
            # If File Explorer still holds a handle on TagShelf.ShellExtension.dll, move it aside so the new DLL can be written.
            $existingShellDll = Join-Path $msixDir "TagShelf.ShellExtension.dll"
            if (Test-Path $existingShellDll) {
                try {
                    Remove-Item -Force $existingShellDll -ErrorAction Stop
                }
                catch {
                    $staleName = "TagShelf.ShellExtension.old.$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()).dll"
                    Move-Item -Force $existingShellDll (Join-Path $msixDir $staleName) -ErrorAction SilentlyContinue
                }
            }
            # Best-effort cleanup of any previous .old DLLs that Explorer has since released.
            Get-ChildItem -Path $msixDir -Filter "TagShelf.ShellExtension.old.*.dll" -ErrorAction SilentlyContinue |
                Remove-Item -Force -ErrorAction SilentlyContinue
        }
        else {
            Remove-Item -Recurse -Force $msixDir -ErrorAction SilentlyContinue
        }

        New-Item -ItemType Directory -Force -Path $msixAssetsDir | Out-Null
        Copy-Item -Recurse -Force "publish\self-contained\app\*" $msixDir

        Write-Host "Building native Windows 11 Explorer shell extension (TagShelf.ShellExtension.dll)..." -ForegroundColor Yellow
        Build-ShellExtensionDll -RepoRoot $repoRoot -OutputDllPath (Join-Path $msixDir "TagShelf.ShellExtension.dll") -LocalDev:$LocalDev

        # Generate Store visual assets (base, high-DPI scales, and unplated taskbar targetsize variants)
        Add-Type -AssemblyName System.Drawing
        $sourceIconPath = Join-Path $repoRoot "src\TagShelf.App\Assets\AppIcon.png"
        $sourceIcon = [System.Drawing.Image]::FromFile($sourceIconPath)
        try {
            $scaledLogos = @(
                @{ Name = "StoreLogo";       BaseW = 50;  BaseH = 50  },
                @{ Name = "Square44x44Logo"; BaseW = 44;  BaseH = 44  },
                @{ Name = "Square150x150Logo"; BaseW = 150; BaseH = 150 },
                @{ Name = "Wide310x150Logo"; BaseW = 310; BaseH = 150 }
            )
            $scales = @(100, 125, 150, 200, 400)
            foreach ($logo in $scaledLogos) {
                New-MsixLogoAsset -SourceImage $sourceIcon -DestinationPath (Join-Path $msixAssetsDir "$($logo.Name).png") -Width $logo.BaseW -Height $logo.BaseH
                foreach ($scale in $scales) {
                    $scaledW = [int][Math]::Ceiling($logo.BaseW * $scale / 100.0)
                    $scaledH = [int][Math]::Ceiling($logo.BaseH * $scale / 100.0)
                    New-MsixLogoAsset -SourceImage $sourceIcon -DestinationPath (Join-Path $msixAssetsDir "$($logo.Name).scale-$scale.png") -Width $scaledW -Height $scaledH
                }
            }

            # Unplated taskbar / Start / Alt+Tab icons (eliminates the Windows accent-color square plate)
            foreach ($targetSize in @(16, 24, 32, 48, 256)) {
                New-MsixLogoAsset -SourceImage $sourceIcon -DestinationPath (Join-Path $msixAssetsDir "Square44x44Logo.targetsize-$targetSize.png") -Width $targetSize -Height $targetSize
                New-MsixLogoAsset -SourceImage $sourceIcon -DestinationPath (Join-Path $msixAssetsDir "Square44x44Logo.targetsize-${targetSize}_altform-unplated.png") -Width $targetSize -Height $targetSize
                New-MsixLogoAsset -SourceImage $sourceIcon -DestinationPath (Join-Path $msixAssetsDir "Square44x44Logo.targetsize-${targetSize}_altform-lightunplated.png") -Width $targetSize -Height $targetSize
            }
        }
        finally {
            $sourceIcon.Dispose()
        }

        # MSIX requires a 4-part version (Major.Minor.Build.0 for Microsoft Store)
        $versionParts = ($version -split '-')[0] -split '\.'
        while ($versionParts.Count -lt 3) { $versionParts += "0" }
        $version4Part = "$($versionParts[0]).$($versionParts[1]).$($versionParts[2]).0"

        $manifestTemplate = Get-Content -Path "packaging\msix\AppxManifest.xml" -Raw
        $manifestContent = $manifestTemplate -replace '\{\{VERSION_4PART\}\}', $version4Part

        if ($LocalDev) {
            $manifestContent = $manifestContent `
                -replace 'Name="WizardWork\.TagShelf"', 'Name="WizardWork.TagShelf.Local"' `
                -replace '<DisplayName>TagShelf</DisplayName>', '<DisplayName>TagShelf (Local)</DisplayName>' `
                -replace 'DisplayName="TagShelf"', 'DisplayName="TagShelf (Local)"' `
                -replace 'Name="tagshelfmedia"', 'Name="tagshelfmedialocal"' `
                -replace '6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C01', '6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C11' `
                -replace '6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C02', '6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C12'
        }

        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        $msixManifestPath = Join-Path $msixDir "AppxManifest.xml"
        [System.IO.File]::WriteAllText($msixManifestPath, $manifestContent, $utf8NoBom)

        # Merge TagShelf.pri (WinUI XAML resources) + Assets\* (high-DPI scales & altform-unplated taskbar icons)
        # into resources.pri using explicit resfiles lists so WinUI's pre-merged .pri files don't collide.
        $priListPath = Join-Path $repoRoot "publish\msix-pri-files.resfiles"
        $assetListPath = Join-Path $repoRoot "publish\msix-asset-files.resfiles"
        $priConfigPath = Join-Path $repoRoot "publish\priconfig.xml"
        $tempResourcesPriPath = Join-Path $repoRoot "publish\resources.pri"
        $msixResourcesPriPath = Join-Path $msixDir "resources.pri"

        [System.IO.File]::WriteAllText($priListPath, "TagShelf.pri`r`n", $utf8NoBom)
        $assetRelPaths = Get-ChildItem $msixAssetsDir -Recurse -File | ForEach-Object {
            $_.FullName.Substring($msixDir.Length + 1)
        }
        [System.IO.File]::WriteAllText($assetListPath, ($assetRelPaths -join "`r`n") + "`r`n", $utf8NoBom)

        $priConfigXml = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<resources targetOsVersion="10.0.0" majorVersion="1">
  <index root="\" startIndexAt="$priListPath">
    <default>
      <qualifier name="Language" value="en-US"/>
      <qualifier name="Contrast" value="standard"/>
      <qualifier name="Scale" value="100"/>
      <qualifier name="HomeRegion" value="001"/>
      <qualifier name="TargetSize" value="256"/>
      <qualifier name="LayoutDirection" value="LTR"/>
      <qualifier name="Theme" value="dark"/>
      <qualifier name="AlternateForm" value=""/>
      <qualifier name="DXFeatureLevel" value="DX9"/>
      <qualifier name="Configuration" value=""/>
      <qualifier name="DeviceFamily" value="Universal"/>
      <qualifier name="Custom" value=""/>
    </default>
    <indexer-config type="resfiles" qualifierDelimiter="."/>
    <indexer-config type="PRI"/>
    <indexer-config type="priinfo" emitStrings="true" emitPaths="true" emitEmbeddedData="true"/>
  </index>
  <index root="\" startIndexAt="$assetListPath">
    <default>
      <qualifier name="Language" value="en-US"/>
      <qualifier name="Contrast" value="standard"/>
      <qualifier name="Scale" value="100"/>
      <qualifier name="HomeRegion" value="001"/>
      <qualifier name="TargetSize" value="256"/>
      <qualifier name="LayoutDirection" value="LTR"/>
      <qualifier name="Theme" value="dark"/>
      <qualifier name="AlternateForm" value=""/>
      <qualifier name="DXFeatureLevel" value="DX9"/>
      <qualifier name="Configuration" value=""/>
      <qualifier name="DeviceFamily" value="Universal"/>
      <qualifier name="Custom" value=""/>
    </default>
    <indexer-config type="resfiles" qualifierDelimiter="."/>
  </index>
</resources>
"@
        [System.IO.File]::WriteAllText($priConfigPath, $priConfigXml, $utf8NoBom)
        $makePriOutput = & $makePri new /pr $msixDir /cf $priConfigPath /mn $msixManifestPath /of $tempResourcesPriPath /o 2>&1
        if ($LASTEXITCODE -ne 0) {
            $makePriOutput | ForEach-Object { Write-Host $_ }
            exit $LASTEXITCODE
        }
        Move-Item -Path $tempResourcesPriPath -Destination $msixResourcesPriPath -Force

        if ($LocalDev) {
            Write-Host "Staged local dev MSIX in $msixDir (WizardWork.TagShelf.Local)." -ForegroundColor Green
        }
        else {
            $msixPath = "publish\release\TagShelf-v$version-win-x64.msix"
            $makeAppxOutput = & $makeAppx pack /o /d $msixDir /p $msixPath 2>&1
            if ($LASTEXITCODE -ne 0) {
                $makeAppxOutput | ForEach-Object { Write-Host $_ }
                exit $LASTEXITCODE
            }
            Write-Host ("Created $msixPath ({0:N1} MB)" -f ((Get-Item $msixPath).Length / 1MB)) -ForegroundColor Green
        }
    }

    Write-Host "`nOutput directory: $repoRoot\publish\release" -ForegroundColor Cyan
    Get-ChildItem -Path "publish\release" | Format-Table Name, @{Label="Size (MB)"; Expression={[math]::Round($_.Length / 1MB, 1)}}
}
finally {
    Pop-Location
}
