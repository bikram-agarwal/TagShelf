$ErrorActionPreference = 'Stop'

$zipPath = 'D:\git\MyProjects\TagShelf\publish\release\TagShelf-v0.1.0-win-x64-lite.zip'
$destinationDir = 'E:\SW\TagShelf'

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
