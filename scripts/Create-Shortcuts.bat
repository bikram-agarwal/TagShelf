@echo off
setlocal EnableExtensions

title TagShelf - Shortcut Manager

set "TAGSHELF_DIR=%~dp0"
if "%TAGSHELF_DIR:~-1%"=="\" set "TAGSHELF_DIR=%TAGSHELF_DIR:~0,-1%"
set "TAGSHELF_EXE=%TAGSHELF_DIR%\TagShelf.exe"

if not exist "%TAGSHELF_EXE%" (
    echo.
    echo [ERROR] Could not find TagShelf.exe in:
    echo   %TAGSHELF_DIR%
    echo.
    echo Please run this script from the extracted TagShelf folder.
    echo.
    pause
    exit /b 1
)

echo.
echo ============================================
echo   TagShelf - Shortcut Manager
echo ============================================
echo.
echo   Location: %TAGSHELF_DIR%
echo.
echo   [1] Create Desktop + Start Menu shortcuts
echo   [2] Create Desktop shortcut only
echo   [3] Create Start Menu shortcut only
echo   [4] Remove TagShelf shortcuts
echo   [0] Exit
echo.
choice /c 12340 /n /m "Select an option [1/2/3/4/0]: "
set "MENU_CHOICE=%ERRORLEVEL%"

if "%MENU_CHOICE%"=="5" exit /b 0
if "%MENU_CHOICE%"=="1" set "TAGSHELF_ACTION=both"
if "%MENU_CHOICE%"=="2" set "TAGSHELF_ACTION=desktop"
if "%MENU_CHOICE%"=="3" set "TAGSHELF_ACTION=startmenu"
if "%MENU_CHOICE%"=="4" set "TAGSHELF_ACTION=remove"

echo.
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command ^
    "$ErrorActionPreference = 'Stop';" ^
    "$appDir = $env:TAGSHELF_DIR;" ^
    "$exePath = $env:TAGSHELF_EXE;" ^
    "$action = $env:TAGSHELF_ACTION;" ^
    "$desktopLink = Join-Path ([Environment]::GetFolderPath('Desktop')) 'TagShelf.lnk';" ^
    "$startMenuLink = Join-Path ([Environment]::GetFolderPath('Programs')) 'TagShelf.lnk';" ^
    "if ($action -eq 'remove') {" ^
    "    foreach ($linkPath in @($desktopLink, $startMenuLink)) {" ^
    "        if (Test-Path -LiteralPath $linkPath) {" ^
    "            Remove-Item -LiteralPath $linkPath -Force;" ^
    "            Write-Host ('[Removed]   ' + $linkPath);" ^
    "        } else {" ^
    "            Write-Host ('[Not found] ' + $linkPath);" ^
    "        }" ^
    "    }" ^
    "} else {" ^
    "    $shell = New-Object -ComObject WScript.Shell;" ^
    "    $targets = @();" ^
    "    if ($action -eq 'both' -or $action -eq 'desktop') { $targets += $desktopLink }" ^
    "    if ($action -eq 'both' -or $action -eq 'startmenu') { $targets += $startMenuLink }" ^
    "    foreach ($linkPath in $targets) {" ^
    "        $shortcut = $shell.CreateShortcut($linkPath);" ^
    "        $shortcut.TargetPath = $exePath;" ^
    "        $shortcut.WorkingDirectory = $appDir;" ^
    "        $shortcut.IconLocation = ($exePath + ',0');" ^
    "        $shortcut.Description = 'TagShelf Media Organizer';" ^
    "        $shortcut.Save();" ^
    "        Write-Host ('[Created]   ' + $linkPath);" ^
    "    }" ^
    "}"

if errorlevel 1 (
    echo.
    echo [ERROR] Failed to update shortcuts.
    echo.
    pause
    exit /b 1
)

echo.
echo Done!
echo.
pause
exit /b 0
