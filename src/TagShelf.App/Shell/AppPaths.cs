namespace TagShelf.App.Shell;

/// <summary>
/// Resolves the app's data directory (library.db + crash.log).
/// Prefers <InstallDir>\Data so both portable zips and per-user installs keep all data self-contained;
/// automatically falls back to %LOCALAPPDATA%\TagShelf if the install directory is read-only (e.g. Program Files).
/// </summary>
public static class AppPaths
{
    private static string? _resolvedDataDir;

    public static string GetDataDirectory()
    {
        if (_resolvedDataDir is not null)
        {
            return _resolvedDataDir;
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // When installed under <InstallDir>\app\TagShelf.exe, store user data cleanly at <InstallDir>\Data\
        string dataRoot = string.Equals(Path.GetFileName(baseDir), "app", StringComparison.OrdinalIgnoreCase)
            ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
            : baseDir;

        string localDataDir = Path.Combine(dataRoot, "Data");
        if (TryEnsureWritableDirectory(localDataDir))
        {
            _resolvedDataDir = localDataDir;
            return _resolvedDataDir;
        }

        string fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TagShelf");
        Directory.CreateDirectory(fallbackDir);
        _resolvedDataDir = fallbackDir;
        return _resolvedDataDir;
    }

    private static bool TryEnsureWritableDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            string probeFile = Path.Combine(directoryPath, $".write_test_{Environment.ProcessId}.tmp");
            File.WriteAllBytes(probeFile, [0]);
            File.Delete(probeFile);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
