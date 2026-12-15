using System.Diagnostics;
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
    /// Launches the installer or a detached copy of <c>TagShelf.exe</c> from <c>%TEMP%</c> to swap the staged update
    /// without invoking PowerShell or cmd.exe. Caller should immediately close/exit TagShelf after this returns.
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

        string updaterDir = GetTempUpdateDirectory();
        Directory.CreateDirectory(updaterDir);
        string updaterExePath = Path.Combine(updaterDir, $"TagShelf-Updater-{Guid.NewGuid():N}.exe");

        // Copy the current install's launcher to %TEMP% so the updater holds zero handles inside InstallRoot or app\
        // and is guaranteed to support --apply-update even when updating to an older release archive.
        string currentLauncherPath = Path.Combine(prepared.InstallRoot, "TagShelf.exe");
        string sourceLauncherPath = File.Exists(currentLauncherPath)
            ? currentLauncherPath
            : Path.Combine(prepared.StagingDirectory, "TagShelf.exe");
        File.Copy(sourceLauncherPath, updaterExePath, overwrite: true);

        int currentPid = Environment.ProcessId;
        DiagnosticLog.Info("Update", $"Launching zero-shell portable updater for PID {currentPid}.");
        var helperStartInfo = new ProcessStartInfo
        {
            FileName = updaterExePath,
            WorkingDirectory = updaterDir,
            UseShellExecute = false
        };
        helperStartInfo.ArgumentList.Add("--apply-update");
        helperStartInfo.ArgumentList.Add(currentPid.ToString());
        helperStartInfo.ArgumentList.Add(prepared.InstallRoot);
        helperStartInfo.ArgumentList.Add(prepared.StagingDirectory);
        helperStartInfo.ArgumentList.Add(prepared.DownloadedFilePath);
        Process.Start(helperStartInfo);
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
}

internal sealed record PreparedUpdate(
    AppDistributionVariant Variant,
    string DownloadedFilePath,
    string? InstallRoot,
    string? StagingDirectory);
