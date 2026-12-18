<#
.SYNOPSIS
    Stops TagShelf, builds (unless -SkipBuild), deploys/registers, and launches either the MSIX (Store) or Lite build.
.EXAMPLE
    .\run.ps1                         # Build MSIX, register, and launch
    .\run.ps1 -SkipBuild              # Re-register and launch existing publish\msix\
    .\run.ps1 -RunTests               # Run Core tests, then build MSIX, register, and launch
    .\run.ps1 -Target lite            # Build lite zip, extract to E:\SW\TagShelf, and launch
    .\run.ps1 -Target lite -SkipBuild # Extract existing lite zip to E:\SW\TagShelf and launch
#>
param(
    [ValidateSet('msix', 'lite')]
    [string]$Target = 'msix',
    [switch]$RunTests,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$liteDestinationDir = 'E:\SW\TagShelf'
$msixStagingDir = Join-Path $repoRoot 'publish\msix'

Push-Location $repoRoot
try {
    $runningProcesses = Get-Process -Name 'TagShelf' -ErrorAction SilentlyContinue | Where-Object {
        $procPath = $_.Path
        if (-not $procPath) { return $false }
        if ($Target -eq 'msix') {
            $procPath.StartsWith($msixStagingDir, [System.StringComparison]::OrdinalIgnoreCase) -or
            $procPath -match '\\WindowsApps\\WizardWork\.TagShelf_'
        }
        else {
            $procPath.StartsWith($liteDestinationDir, [System.StringComparison]::OrdinalIgnoreCase)
        }
    }
    if ($runningProcesses) {
        Write-Host "Stopping running TagShelf ($Target)..." -ForegroundColor Yellow
        $runningProcesses | Stop-Process -Force -ErrorAction SilentlyContinue
        $runningProcesses | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 500
    }

    if (-not $SkipBuild) {
        $buildArgs = @{ Target = $Target }
        if (-not $RunTests) {
            $buildArgs.SkipTests = $true
        }
        & (Join-Path $repoRoot 'scripts\build-release.ps1') @buildArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    if ($Target -eq 'msix') {
        $manifestPath = Join-Path $repoRoot 'publish\msix\AppxManifest.xml'
        if (-not (Test-Path $manifestPath)) {
            throw "MSIX manifest not found at $manifestPath. Run without -SkipBuild first."
        }

        Write-Host 'Registering MSIX package...' -ForegroundColor Cyan
        Add-AppxPackage -Register $manifestPath -ForceUpdateFromAnyVersion

        [xml]$manifest = Get-Content -Path $manifestPath
        $identityName = $manifest.Package.Identity.Name
        $pkg = Get-AppxPackage -Name $identityName | Select-Object -First 1
        if (-not $pkg) {
            throw "Registered package '$identityName' was not found via Get-AppxPackage."
        }

        $appUserModelId = "$($pkg.PackageFamilyName)!App"
        Write-Host "Launching $appUserModelId..." -ForegroundColor Green
        Start-Process 'explorer.exe' "shell:AppsFolder\$appUserModelId"
    }
    else {
        $zipPath = Get-ChildItem -Path (Join-Path $repoRoot 'publish\release') -Filter 'TagShelf-v*-win-x64-lite.zip' |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1 -ExpandProperty FullName
        if (-not $zipPath) {
            throw 'No TagShelf lite zip found in publish\release. Run .\run.ps1 -Target lite first.'
        }

        Expand-Archive -LiteralPath $zipPath -DestinationPath $liteDestinationDir -Force
        Start-Process -FilePath (Join-Path $liteDestinationDir 'TagShelf.exe') -WorkingDirectory $liteDestinationDir
    }
}
finally {
    Pop-Location
}
