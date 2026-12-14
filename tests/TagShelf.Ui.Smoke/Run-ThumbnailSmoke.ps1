# Run on an interactive Windows desktop with the x64 Windows App Runtime installed.
# From the repository root: pwsh -File tests/TagShelf.Ui.Smoke/Run-ThumbnailSmoke.ps1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$scratch = Join-Path ([IO.Path]::GetTempPath()) "TagShelf-thumbnail-smoke-$([guid]::NewGuid().ToString('N'))"
$app = Join-Path $scratch 'src/TagShelf.App'
$publish = Join-Path $scratch 'publish'
$files = git -C $repo -c core.quotePath=false ls-files --cached --others --exclude-standard -- Directory.Build.props src docs
if ($LASTEXITCODE -ne 0) { throw 'Could not list the TagShelf source files.' }

foreach ($file in $files | Select-Object -Unique) {
    $source = Join-Path $repo $file
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { continue }
    $destination = Join-Path $scratch $file
    [IO.Directory]::CreateDirectory((Split-Path -Parent $destination)) | Out-Null
    Copy-Item -LiteralPath $source -Destination $destination
}

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ThumbnailSmoke.cs') -Destination $app
$entryPoint = Join-Path $app 'App.xaml.cs'
$source = Get-Content -LiteralPath $entryPoint -Raw
$launchMethod = '(protected override void OnLaunched\(LaunchActivatedEventArgs args\)\s*\{)'
if ($source -notmatch $launchMethod) { throw 'Could not locate the WinUI launch method.' }
$smokeEntry = @(
    '$1'
    '        if (Environment.GetEnvironmentVariable("TAGSHELF_THUMBNAIL_SMOKE") == "1")'
    '        {'
    '            _ = ThumbnailSmoke.RunAsync(Exit);'
    '            return;'
    '        }'
) -join [Environment]::NewLine
Set-Content -LiteralPath $entryPoint -Value ($source -replace $launchMethod, $smokeEntry) -NoNewline

dotnet publish (Join-Path $app 'TagShelf.App.csproj') -c Release -p:Platform=x64 -p:WindowsAppSDKSelfContained=false -r win-x64 --self-contained false -o $publish
if ($LASTEXITCODE -ne 0) { throw "The smoke test build failed. Scratch directory $scratch" }

New-Item -Path (Join-Path $publish '.portable') -ItemType File | Out-Null
$process = Start-Process -FilePath (Join-Path $publish 'TagShelf.exe') -WorkingDirectory $publish -Environment @{ TAGSHELF_THUMBNAIL_SMOKE = '1' } -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw "The thumbnail smoke test timed out. Scratch directory $scratch"
}

$result = Join-Path $publish 'Data/thumbnail-smoke.txt'
if (-not (Test-Path -LiteralPath $result)) {
    throw "The smoke test exited with code $($process.ExitCode) before reporting. Scratch directory $scratch"
}
$summary = Get-Content -LiteralPath $result -Raw
if ($process.ExitCode -ne 0 -or $summary -notmatch '^PASS') {
    throw "$summary Scratch directory $scratch"
}
$summary.Trim()
