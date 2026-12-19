using System.Runtime.InteropServices;

namespace TagShelf.App.Shell;

/// <summary>
/// Resolves the app's data directory (library.db + crash.log) deterministically:
/// - Default location: if a `.portable` marker exists next to TagShelf.exe (or its parent install root),
///   uses &lt;Root&gt;\Data\; otherwise uses %LocalAppData%\TagShelf (virtualized on MSIX).
/// - Custom location: if a `data-location.txt` pointer file exists in the default directory and points to
///   a valid rooted folder, uses that folder instead — allowing Store (MSIX) and GitHub builds to share
///   a single data directory outside %LocalAppData% without MSIX virtualization.
/// </summary>
public static class AppPaths
{
    private const string PortableMarkerFileName = ".portable";
    private const string CustomLocationPointerFileName = "data-location.txt";

    private static string? _resolvedDataDir;
    private static string? _defaultDataDir;
    private static bool? _isPortable;
    private static bool? _isLocalDevMsix;
    private static bool _isUsingCustomDataDir;

    public static bool IsLocalDevMsix => _isLocalDevMsix ??= IsLocalDevMsixPackage();

    public static bool IsPortableMode()
    {
        if (_isPortable is null)
        {
            GetDefaultDataDirectory();
        }
        return _isPortable ?? false;
    }

    public static bool IsUsingCustomDataDirectory
    {
        get
        {
            GetDataDirectory();
            return _isUsingCustomDataDir;
        }
    }

    public static string GetDefaultDataDirectory()
    {
        if (_defaultDataDir is not null)
        {
            return _defaultDataDir;
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dataRoot = string.Equals(Path.GetFileName(baseDir), "app", StringComparison.OrdinalIgnoreCase)
            ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
            : baseDir;

        bool isPortable =
            File.Exists(Path.Combine(dataRoot, PortableMarkerFileName)) ||
            File.Exists(Path.Combine(baseDir, PortableMarkerFileName));

        string defaultFolderName = IsLocalDevMsix ? "TagShelf.Local" : "TagShelf";
        string targetDir = isPortable
            ? Path.Combine(dataRoot, "Data")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                defaultFolderName);

        Directory.CreateDirectory(targetDir);
        _isPortable = isPortable;
        _defaultDataDir = targetDir;
        return _defaultDataDir;
    }

    public static string GetCustomLocationPointerPath() =>
        Path.Combine(GetDefaultDataDirectory(), CustomLocationPointerFileName);

    public static string? GetConfiguredCustomDataDirectory()
    {
        try
        {
            string pointerPath = GetCustomLocationPointerPath();
            if (!File.Exists(pointerPath))
            {
                return null;
            }

            string raw = File.ReadAllText(pointerPath).Trim();
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathRooted(raw))
            {
                return null;
            }

            return Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }

    public static string GetDataDirectory()
    {
        if (_resolvedDataDir is not null)
        {
            return _resolvedDataDir;
        }

        string defaultDir = GetDefaultDataDirectory();
        string? customDir = GetConfiguredCustomDataDirectory();

        if (!string.IsNullOrEmpty(customDir) && !PathsEqual(customDir, defaultDir))
        {
            try
            {
                Directory.CreateDirectory(customDir);
                _isUsingCustomDataDir = true;
                _resolvedDataDir = customDir;
                return _resolvedDataDir;
            }
            catch
            {
                // Fall back to default directory if custom path is unavailable (e.g. disconnected drive).
            }
        }

        _isUsingCustomDataDir = false;
        _resolvedDataDir = defaultDir;
        return _resolvedDataDir;
    }

    /// <summary>
    /// Updates (or clears, when null/default) the custom data folder pointer stored in the default data directory.
    /// Clears the cached path so the next resolution picks up the change.
    /// </summary>
    public static void SetCustomDataDirectory(string? folderPath)
    {
        string defaultDir = GetDefaultDataDirectory();
        string pointerPath = GetCustomLocationPointerPath();

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            if (File.Exists(pointerPath))
            {
                File.Delete(pointerPath);
            }
            _resolvedDataDir = null;
            _isUsingCustomDataDir = false;
            return;
        }

        string normalized = Path.GetFullPath(folderPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (PathsEqual(normalized, defaultDir))
        {
            if (File.Exists(pointerPath))
            {
                File.Delete(pointerPath);
            }
            _resolvedDataDir = null;
            _isUsingCustomDataDir = false;
            return;
        }

        Directory.CreateDirectory(normalized);
        File.WriteAllText(pointerPath, normalized);
        _resolvedDataDir = null;
        _isUsingCustomDataDir = true;
    }

    public static bool PathsEqual(string first, string second)
    {
        string a = Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string b = Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLocalDevMsixPackage()
    {
        try
        {
            uint length = 0;
            int result = GetCurrentPackageFullName(ref length, null);
            if (result != 122 /* ERROR_INSUFFICIENT_BUFFER */ || length == 0)
            {
                return false;
            }

            char[] buffer = new char[length];
            if (GetCurrentPackageFullName(ref length, buffer) != 0)
            {
                return false;
            }

            string fullName = new string(buffer, 0, (int)Math.Max(0, length - 1));
            int underscore = fullName.IndexOf('_');
            string packageName = underscore > 0 ? fullName[..underscore] : fullName;
            return packageName.EndsWith(".Local", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, char[]? packageFullName);
}
