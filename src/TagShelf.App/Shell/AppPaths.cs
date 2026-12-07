namespace TagShelf.App.Shell;

/// <summary>
/// Resolves the app's data directory (library.db + crash.log) deterministically:
/// - If a `.portable` marker file exists next to TagShelf.exe (either in AppContext.BaseDirectory
///   or its parent install root when launched via <Root>\app\TagShelf.exe), stores data in <Root>\Data\.
/// - Otherwise (installed builds), stores data in %LocalAppData%\TagShelf.
/// </summary>
public static class AppPaths
{
    private const string PortableMarkerFileName = ".portable";
    private static string? _resolvedDataDir;
    private static bool? _isPortable;

    public static bool IsPortableMode()
    {
        if (_isPortable is null)
        {
            GetDataDirectory();
        }
        return _isPortable ?? false;
    }

    public static string GetDataDirectory()
    {
        if (_resolvedDataDir is not null)
        {
            return _resolvedDataDir;
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dataRoot = string.Equals(Path.GetFileName(baseDir), "app", StringComparison.OrdinalIgnoreCase)
            ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
            : baseDir;

        bool isPortable =
            File.Exists(Path.Combine(dataRoot, PortableMarkerFileName)) ||
            File.Exists(Path.Combine(baseDir, PortableMarkerFileName));

        string targetDir = isPortable
            ? Path.Combine(dataRoot, "Data")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TagShelf");

        Directory.CreateDirectory(targetDir);
        _isPortable = isPortable;
        _resolvedDataDir = targetDir;
        return _resolvedDataDir;
    }
}
