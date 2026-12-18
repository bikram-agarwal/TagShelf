using System.Runtime.InteropServices;
using TagShelf.Core.Services;

namespace TagShelf.App.Shell;

/// <summary>
/// Identifies which distribution variant of TagShelf is currently running:
/// - MSIX (Microsoft Store): has Windows package identity (self-update disabled).
/// - Setup (.exe / WinGet): unpackaged, no `.portable` marker.
/// - Portable (.zip): unpackaged, `.portable` marker, self-contained runtime.
/// - Lite (.zip): unpackaged, `.portable` marker, framework-dependent runtime.
/// </summary>
internal static class AppVariantDetector
{
    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    private static AppDistributionVariant? _cachedVariant;

    public static AppDistributionVariant CurrentVariant => _cachedVariant ??= DetectVariant();

    public static bool IsSelfUpdateSupported => CurrentVariant is
        AppDistributionVariant.Setup or
        AppDistributionVariant.Portable or
        AppDistributionVariant.Lite;

    public static bool IsStoreBuild => CurrentVariant == AppDistributionVariant.Msix;

    public static bool IsUpdateCheckSupported => IsSelfUpdateSupported || IsStoreBuild;

    public static Version CurrentVersion
    {
        get
        {
            var version = typeof(AppVariantDetector).Assembly.GetName().Version;
            return AppUpdateService.NormalizeVersion(version);
        }
    }

    public static string CurrentVersionText
    {
        get
        {
            var version = CurrentVersion;
            return $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static string GetInstallRootDirectory()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(Path.GetFileName(baseDir), "app", StringComparison.OrdinalIgnoreCase)
            ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
            : baseDir;
    }

    public static bool HasStandardPortableLayout(string installRoot)
    {
        return Directory.Exists(Path.Combine(installRoot, "app"))
            && File.Exists(Path.Combine(installRoot, "TagShelf.exe"));
    }

    public static bool IsDirectoryWritable(string directoryPath)
    {
        try
        {
            string probePath = Path.Combine(directoryPath, $".tagshelf-write-test-{Guid.NewGuid():N}.tmp");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static AppDistributionVariant DetectVariant()
    {
        if (HasPackageIdentity())
        {
            return AppDistributionVariant.Msix;
        }

        if (!AppPaths.IsPortableMode())
        {
            return AppDistributionVariant.Setup;
        }

#if FRAMEWORK_DEPENDENT
        return AppDistributionVariant.Lite;
#else
        return AppDistributionVariant.Portable;
#endif
    }

    private static bool HasPackageIdentity()
    {
        try
        {
            uint length = 0;
            int result = GetCurrentPackageFullName(ref length, null);
            return result != AppModelErrorNoPackage && (result == 0 || result == ErrorInsufficientBuffer);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, char[]? packageFullName);
}
