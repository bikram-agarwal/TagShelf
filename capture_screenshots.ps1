<#
.SYNOPSIS
    Regenerates the six TagShelf README screenshots using the isolated synthetic library.
.PARAMETER Shots
    Screenshot filenames with or without .jpg or .png. Use -Format to choose the output format.
.EXAMPLE
    .\capture_screenshots.ps1
.EXAMPLE
    .\capture_screenshots.ps1 -Shots '2-Gallery-Dark-Details', '3-Photo-Viewer'
.EXAMPLE
    .\capture_screenshots.ps1 -Format Png
#>
[CmdletBinding()]
param(
    [string]$ProjectRoot = $PSScriptRoot,
    [string]$DemoLibrary = (Join-Path $PSScriptRoot 'screenshot-assets/TagShelf-Demo-Library.zip'),
    [string]$OutputDir = '',
    [string[]]$Shots = @(),
    [ValidateSet('Png','Jpeg')]
    [string]$Format = 'Jpeg',
    [switch]$KeepWork
)

$ErrorActionPreference = 'Stop'
$screenshotNames = @(
    '1-Gallery'
    '2-Gallery-Dark-Details'
    '3-Photo-Viewer'
    '4-Filtering-and-Tagging'
    '5-Folder-Compare'
    '6-Photo-Finder'
)
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$scratch = Join-Path $tempRoot ('TagShelf-Screenshots-' + [Guid]::NewGuid().ToString('N'))
$sourceRoot = Join-Path $scratch 'checkout'
$appSource = Join-Path $sourceRoot 'src/TagShelf.App'
$publish = Join-Path $scratch 'app'
$captureDir = Join-Path $scratch 'native'
$exports = Join-Path $scratch 'export'
$profiles = Join-Path $scratch 'profiles'

function Copy-AppSource {
    param([string]$Repo, [string]$Destination)

    $files = git -C $Repo -c core.quotePath=false ls-files --cached --others --exclude-standard -- Directory.Build.props src docs/HELP.md
    if ($LASTEXITCODE -ne 0) { throw 'Could not list the TagShelf source files.' }
    foreach ($file in ($files | Select-Object -Unique)) {
        $original = Join-Path $Repo $file
        if (-not (Test-Path -LiteralPath $original -PathType Leaf)) { continue }
        $target = Join-Path $Destination $file
        [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
        Copy-Item -LiteralPath $original -Destination $target
    }

    $entryPoint = Join-Path $appSource 'App.xaml.cs'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'screenshot-assets/ScreenshotCapture.cs') -Destination $appSource
    $launchMethod = '(protected override void OnLaunched\(LaunchActivatedEventArgs args\)\s*\{)'
    $source = [IO.File]::ReadAllText($entryPoint)
    if ([regex]::Matches($source,$launchMethod).Count -ne 1) { throw 'Could not identify the WinUI launch entry point.' }
    $captureEntry = @'
$1
        if (Environment.GetEnvironmentVariable("TAGSHELF_SCREENSHOT_NAME") is { Length: > 0 })
        {
            _ = ScreenshotCapture.RunAsync();
            return;
        }
'@
    [IO.File]::WriteAllText($entryPoint,($source -replace $launchMethod,$captureEntry))
}

function Expand-DemoLibrary {
    param([string]$Archive, [string]$Destination)

    Expand-Archive -LiteralPath $Archive -DestinationPath $Destination
    $indexes = @(Get-ChildItem -LiteralPath $Destination -Filter 'demo-index.json' -File -Recurse)
    if ($indexes.Count -ne 1) { throw 'Use the TagShelf synthetic demo archive with one demo-index.json.' }
    $root = $indexes[0].DirectoryName
    $manifest = Get-Content -LiteralPath $indexes[0].FullName -Raw | ConvertFrom-Json
    foreach ($folder in @('Weekend Photos','Photo Archive','Reference Photos','Master Library','Shared Export')) {
        if (-not (Test-Path -LiteralPath (Join-Path $root $folder) -PathType Container)) {
            throw "The demo archive is missing $folder."
        }
    }
    $rootPrefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    foreach ($photo in $manifest) {
        $path = [IO.Path]::GetFullPath((Join-Path $root $photo.Path))
        if (-not $path.StartsWith($rootPrefix,[StringComparison]::OrdinalIgnoreCase) -or
            -not (Test-Path -LiteralPath $path -PathType Leaf) -or
            [IO.Path]::GetExtension($path) -ne '.jpg') {
            throw "Invalid photo path in the demo manifest: $($photo.Path)"
        }
        $created = ([DateTimeOffset]$photo.CapturedUtc).UtcDateTime
        [IO.File]::SetCreationTimeUtc($path,$created)
        [IO.File]::SetLastWriteTimeUtc($path,$created.AddDays(1).AddMinutes(32))
    }
    return $root
}

function Save-Export {
    param([string]$Source, [string]$Destination, [string]$Shot, [string]$ImageFormat)

    if ($ImageFormat -eq 'Png' -and $Shot -ne '3-Photo-Viewer') {
        Copy-Item -LiteralPath $Source -Destination $Destination
        return
    }

    $original = [Drawing.Image]::FromFile($Source)
    try {
        $width = if ($Shot -eq '3-Photo-Viewer') { [Math]::Min($original.Width,2400) } else { $original.Width }
        $height = if ($width -eq $original.Width) { $original.Height } else { [int]([Math]::Round($original.Height * $width / $original.Width / 2.0) * 2) }
        $bitmap = [Drawing.Bitmap]::new($width,$height,[Drawing.Imaging.PixelFormat]::Format24bppRgb)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.DrawImage($original,0,0,$width,$height)
            } finally { $graphics.Dispose() }

            if ($ImageFormat -eq 'Png') {
                $bitmap.Save($Destination,[Drawing.Imaging.ImageFormat]::Png)
            } else {
                $encoder = [Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -EQ 'image/jpeg'
                $options = [Drawing.Imaging.EncoderParameters]::new(1)
                try {
                    $options.Param[0] = [Drawing.Imaging.EncoderParameter]::new([Drawing.Imaging.Encoder]::Quality,[long]94)
                    $bitmap.Save($Destination,$encoder,$options)
                } finally { $options.Dispose() }
            }
        } finally { $bitmap.Dispose() }
    } finally { $original.Dispose() }
}

if (-not $IsWindows -or -not [Environment]::UserInteractive) {
    throw 'Run this script in PowerShell 7 on an unlocked, interactive Windows desktop.'
}
$repo = (Resolve-Path -LiteralPath $ProjectRoot).Path
$demoArchive = (Resolve-Path -LiteralPath $DemoLibrary).Path
$outputPath = if ($OutputDir) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
} elseif ($Format -eq 'Jpeg') {
    Join-Path $repo 'docs/assets'
} else {
    Join-Path $PSScriptRoot 'screenshot-assets/Store-PNGs'
}
$requestedShots = if ($Shots.Count -eq 0) {
    $screenshotNames
} else {
    $Shots | ForEach-Object {
        $requestedName = $_.Trim() -replace '\.(jpe?g|png)$',''
        $match = $screenshotNames | Where-Object { $_ -eq $requestedName }
        if (-not $match) {
            throw "Unknown screenshot filename '$_'. Available filenames: $($screenshotNames -join ', ')."
        }
        $match
    } | Select-Object -Unique
}
Add-Type -AssemblyName System.Drawing

$subst = Join-Path $env:WINDIR 'System32/subst.exe'
$demoDrive = $null
$completed = $false
$appProcess = $null
foreach ($folder in @($scratch,$captureDir,$exports,$profiles)) {
    [IO.Directory]::CreateDirectory($folder) | Out-Null
}
try {
    $demoRoot = Expand-DemoLibrary -Archive $demoArchive -Destination (Join-Path $scratch 'demo')
    $mounted = [IO.DriveInfo]::GetDrives().Name
    foreach ($candidate in @('W:','V:','U:','T:','S:','R:')) {
        if ("$candidate\" -in $mounted) { continue }
        & $subst $candidate $demoRoot
        if ($LASTEXITCODE -eq 0) {
            $demoDrive = $candidate
            break
        }
    }
    if (-not $demoDrive) { throw 'Could not give the synthetic library a temporary drive letter for clean capture paths.' }

    Copy-AppSource -Repo $repo -Destination $sourceRoot
    dotnet publish (Join-Path $appSource 'TagShelf.App.csproj') -c Release -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -r win-x64 --self-contained true -o $publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'The x64 Release screenshot build failed.' }
    New-Item -ItemType File -Path (Join-Path $publish '.portable') | Out-Null

    foreach ($shot in $requestedShots) {
        $data = Join-Path $scratch 'Data'
        if (Test-Path -LiteralPath $data -PathType Container) {
            Move-Item -LiteralPath $data -Destination (Join-Path $profiles $shot)
        }
        $variables = @{
            TAGSHELF_SCREENSHOT_OUTPUT = $captureDir
            TAGSHELF_SCREENSHOT_DEMO = "$demoDrive\"
            TAGSHELF_SCREENSHOT_NAME = $shot
        }
        $appProcess = Start-Process -FilePath (Join-Path $publish 'TagShelf.exe') -WorkingDirectory $publish -Environment $variables -WindowStyle Hidden -PassThru
        if (-not $appProcess.WaitForExit(65000)) { throw "$shot did not complete within 65 seconds." }
        $statusPath = Join-Path $captureDir ($shot + '-capture.txt')
        $status = if (Test-Path -LiteralPath $statusPath) { (Get-Content -LiteralPath $statusPath -Raw).Trim() } else { 'No capture verification was written.' }
        if ($appProcess.ExitCode -ne 0 -or $status -match '^FAILED') { throw "$shot failed. $status" }
        $nativePng = Join-Path $captureDir ($shot + '.png')
        if (-not (Test-Path -LiteralPath $nativePng -PathType Leaf)) { throw "$shot did not write a PNG. $status" }
        $exportExtension = if ($Format -eq 'Png') { '.png' } else { '.jpg' }
        $exportName = $shot + $exportExtension
        Save-Export -Source $nativePng -Destination (Join-Path $exports $exportName) -Shot $shot -ImageFormat $Format
        Write-Host "$shot - $status"
    }

    [IO.Directory]::CreateDirectory($outputPath) | Out-Null
    Get-ChildItem -LiteralPath $exports -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $outputPath $_.Name) -Force
    }
    $completed = $true
    Write-Host "Captured $($requestedShots.Count) screenshot(s) in $outputPath"
} catch {
    throw "$($_.Exception.Message) Working files: $scratch"
} finally {
    if ($appProcess -and -not $appProcess.HasExited) {
        $appProcess.Kill()
        $appProcess.WaitForExit()
    }
    if ($demoDrive) {
        & $subst $demoDrive /D
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove temporary drive $demoDrive. Working files: $scratch" }
    }
    if ($completed -and -not $KeepWork) {
        $resolvedScratch = (Resolve-Path -LiteralPath $scratch).Path
        if ($resolvedScratch -eq $scratch -and $resolvedScratch.StartsWith($tempRoot,[StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
        }
    } elseif ($completed) {
        Write-Host "Working files: $scratch"
    }
}
