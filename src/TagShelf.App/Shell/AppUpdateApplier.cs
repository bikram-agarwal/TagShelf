using System.Diagnostics;
using System.Text;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Services;

namespace TagShelf.App.Shell;

/// <summary>
/// Stages and launches the downloaded update for Setup (.exe), Portable (.zip), and Lite (.zip)
/// builds, and cleans up leftover staging files on subsequent startups.
/// </summary>
internal static class AppUpdateApplier
{
    private const string TempUpdateFolderName = "TagShelf-Update";
    private const string StagingFolderName = ".update-staging";
    private const string BackupAppFolderName = "app.old";

    public static string GetTempUpdateDirectory()
    {
        return Path.Combine(Path.GetTempPath(), TempUpdateFolderName);
    }

    public static string GetDownloadFilePath(UpdateReleaseInfo release)
    {
        string safeFileName = Path.GetFileName(release.AssetName ?? $"TagShelf-v{release.VersionText}-update");
        return Path.Combine(GetTempUpdateDirectory(), release.VersionText, safeFileName);
    }

    /// <summary>
    /// Best-effort cleanup of leftover staging/backup/temp directories from a previous self-update.
    /// </summary>
    public static void CleanupPreviousUpdateArtifacts()
    {
        try
        {
            string tempDir = GetTempUpdateDirectory();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch
        {
            // Non-fatal: temp files may still be finishing cleanup.
        }

        if (AppVariantDetector.CurrentVariant is AppDistributionVariant.Portable or AppDistributionVariant.Lite)
        {
            string installRoot = AppVariantDetector.GetInstallRootDirectory();
            TryDeleteDirectory(Path.Combine(installRoot, StagingFolderName));
            TryDeleteDirectory(Path.Combine(installRoot, BackupAppFolderName));
        }
    }

    /// <summary>
    /// Prepares the update payload on disk before the app exits.
    /// For Setup: verifies the downloaded installer exists.
    /// For Portable/Lite zips: validates writability and extracts into <c>&lt;InstallRoot&gt;\.update-staging</c>
    /// so the post-exit swap is an atomic same-volume rename.
    /// </summary>
    public static PreparedUpdate PrepareUpdate(AppDistributionVariant variant, string downloadedFilePath)
    {
        if (!File.Exists(downloadedFilePath))
        {
            throw new FileNotFoundException("Downloaded update package was not found.", downloadedFilePath);
        }

        if (variant == AppDistributionVariant.Setup)
        {
            return new PreparedUpdate(variant, downloadedFilePath, InstallRoot: null, StagingDirectory: null);
        }

        if (variant is not (AppDistributionVariant.Portable or AppDistributionVariant.Lite))
        {
            throw new NotSupportedException($"Self-update is not supported for variant '{variant}'.");
        }

        string installRoot = AppVariantDetector.GetInstallRootDirectory();
        if (!AppVariantDetector.HasStandardPortableLayout(installRoot))
        {
            throw new InvalidOperationException("Cannot apply portable zip update outside the standard TagShelf folder layout.");
        }

        if (!AppVariantDetector.IsDirectoryWritable(installRoot))
        {
            throw new UnauthorizedAccessException($"TagShelf does not have write permission to '{installRoot}'.");
        }

        string stagingDir = Path.Combine(installRoot, StagingFolderName);
        TryDeleteDirectory(stagingDir);
        Directory.CreateDirectory(stagingDir);

        try
        {
            AppUpdateService.ExtractZipSafely(downloadedFilePath, stagingDir);

            string stagedLauncher = Path.Combine(stagingDir, "TagShelf.exe");
            string stagedAppExe = Path.Combine(stagingDir, "app", "TagShelf.exe");
            if (!File.Exists(stagedLauncher) || !File.Exists(stagedAppExe))
            {
                throw new InvalidDataException("Update archive is missing expected TagShelf files.");
            }
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }

        return new PreparedUpdate(variant, downloadedFilePath, installRoot, stagingDir);
    }

    /// <summary>
    /// Launches the installer or detached zip-swap helper. Caller should immediately close/exit TagShelf after this returns.
    /// </summary>
    public static void LaunchPreparedUpdate(PreparedUpdate prepared)
    {
        if (prepared.Variant == AppDistributionVariant.Setup)
        {
            DiagnosticLog.Info("Update", $"Launching Inno Setup updater: {prepared.DownloadedFilePath}");
            var startInfo = new ProcessStartInfo
            {
                FileName = prepared.DownloadedFilePath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /SUPPRESSMSGBOXES /NORESTART /RELAUNCH",
                UseShellExecute = true
            };
            Process.Start(startInfo);
            return;
        }

        if (prepared.InstallRoot is null || prepared.StagingDirectory is null)
        {
            throw new InvalidOperationException("Prepared portable update is missing staging paths.");
        }

        string scriptDir = GetTempUpdateDirectory();
        Directory.CreateDirectory(scriptDir);
        string scriptPath = Path.Combine(scriptDir, $"apply-update-{Guid.NewGuid():N}.ps1");

        // Write UTF-8 with BOM so Windows PowerShell 5.1 handles non-ASCII paths reliably.
        File.WriteAllText(scriptPath, BuildZipSwapScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        int currentPid = Environment.ProcessId;
        string powershellExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!File.Exists(powershellExe))
        {
            powershellExe = "powershell.exe";
        }

        string arguments =
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
            $"-ProcessId {currentPid} " +
            $"-InstallRoot \"{EscapePowerShellArg(prepared.InstallRoot)}\" " +
            $"-StagingDir \"{EscapePowerShellArg(prepared.StagingDirectory)}\" " +
            $"-ZipPath \"{EscapePowerShellArg(prepared.DownloadedFilePath)}\" " +
            $"-ScriptPath \"{EscapePowerShellArg(scriptPath)}\"";

        DiagnosticLog.Info("Update", $"Launching portable zip swap helper for PID {currentPid}.");
        var helperStartInfo = new ProcessStartInfo
        {
            FileName = powershellExe,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(helperStartInfo);
    }

    private static string EscapePowerShellArg(string path)
    {
        return path.TrimEnd('\\').Replace("\"", "\\\"");
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static string BuildZipSwapScript()
    {
        return """
            param(
                [Parameter(Mandatory = $true)][int]$ProcessId,
                [Parameter(Mandatory = $true)][string]$InstallRoot,
                [Parameter(Mandatory = $true)][string]$StagingDir,
                [Parameter(Mandatory = $true)][string]$ZipPath,
                [Parameter(Mandatory = $true)][string]$ScriptPath
            )

            $ErrorActionPreference = 'Stop'

            # 1. Wait for TagShelf to exit cleanly so all handles in app\ are released.
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $deadline) {
                $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
                if (-not $proc) { break }
                Start-Sleep -Milliseconds 250
            }
            Start-Sleep -Milliseconds 400

            $appDir = Join-Path $InstallRoot 'app'
            $backupDir = Join-Path $InstallRoot 'app.old'
            $stagedAppDir = Join-Path $StagingDir 'app'
            $launcherExe = Join-Path $InstallRoot 'TagShelf.exe'

            $movedOldApp = $false
            try {
                if (Test-Path -LiteralPath $backupDir) {
                    Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
                }

                # 2. Move current app\ aside (with brief retry for transient AV/indexer locks).
                if (Test-Path -LiteralPath $appDir) {
                    $moved = $false
                    for ($attempt = 0; $attempt -lt 20; $attempt++) {
                        try {
                            Move-Item -LiteralPath $appDir -Destination $backupDir -Force
                            $moved = $true
                            $movedOldApp = $true
                            break
                        } catch {
                            Start-Sleep -Milliseconds 300
                        }
                    }
                    if (-not $moved) {
                        throw "Could not replace locked app folder."
                    }
                }

                # 3. Move staged app\ into place (atomic same-volume rename).
                Move-Item -LiteralPath $stagedAppDir -Destination $appDir -Force

                # 4. Update root-level files without touching Data\ or user files.
                Get-ChildItem -LiteralPath $StagingDir -File -Force | ForEach-Object {
                    $destFile = Join-Path $InstallRoot $_.Name
                    Copy-Item -LiteralPath $_.FullName -Destination $destFile -Force
                }

                # Ensure .portable marker remains present for portable/lite builds.
                $portableMarker = Join-Path $InstallRoot '.portable'
                if (-not (Test-Path -LiteralPath $portableMarker)) {
                    [System.IO.File]::WriteAllBytes($portableMarker, [byte[]]@())
                }
            } catch {
                # Roll back so the user is never left with a broken install.
                if ($movedOldApp -and -not (Test-Path -LiteralPath $appDir) -and (Test-Path -LiteralPath $backupDir)) {
                    try { Move-Item -LiteralPath $backupDir -Destination $appDir -Force } catch { }
                }
            } finally {
                # 5. Best-effort cleanup of backup, staging, and downloaded zip.
                try { if (Test-Path -LiteralPath $backupDir) { Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue } } catch { }
                try { if (Test-Path -LiteralPath $StagingDir) { Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue } } catch { }
                try { if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force -ErrorAction SilentlyContinue } } catch { }

                # 6. Relaunch TagShelf.
                if (Test-Path -LiteralPath $launcherExe) {
                    Start-Process -FilePath $launcherExe -WorkingDirectory $InstallRoot
                }

                # 7. Self-delete helper script.
                try { Remove-Item -LiteralPath $ScriptPath -Force -ErrorAction SilentlyContinue } catch { }
            }
            """;
    }
}

internal sealed record PreparedUpdate(
    AppDistributionVariant Variant,
    string DownloadedFilePath,
    string? InstallRoot,
    string? StagingDirectory);
