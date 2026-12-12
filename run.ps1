$ErrorActionPreference = 'Stop'

$destinationDir = 'E:\SW\TagShelf'
$zipPath = Get-ChildItem -Path 'D:\git\MyProjects\TagShelf\publish\release' -Filter 'TagShelf-v*-win-x64-lite.zip' |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $zipPath) { throw 'No TagShelf lite zip found in publish\release. Run .\scripts\build-release.ps1 -Target lite first.' }

$runningProcesses = Get-Process -ErrorAction SilentlyContinue | Where-Object {
    $_.ProcessName -eq 'TagShelf' -or ($_.Path -and $_.Path.StartsWith($destinationDir, [System.StringComparison]::OrdinalIgnoreCase))
}
if ($runningProcesses) {
    $runningProcesses | Stop-Process -Force -ErrorAction SilentlyContinue
    $runningProcesses | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}

Expand-Archive -LiteralPath $zipPath -DestinationPath $destinationDir -Force

Start-Process -FilePath (Join-Path $destinationDir 'TagShelf.exe') -WorkingDirectory $destinationDir
