using TagShelf.Core.Diagnostics;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;

namespace TagShelf.App.Shell;

/// <summary>
/// Describes a temporary TagShelf window opened from File Explorer for a non-library folder or specific file(s).
/// Backed by a disposable SQLite database in %TEMP%\TagShelf\sessions\ that is deleted when the window closes.
/// </summary>
public sealed record TemporaryWindowSession(
    string? FolderPath,
    IReadOnlyList<string>? FilePaths)
{
    public bool IsFolderMode => !string.IsNullOrWhiteSpace(FolderPath);
    public bool IsFilesMode => !IsFolderMode && FilePaths is { Count: > 0 };

    public static TemporaryWindowSession ForFolder(string folderPath) =>
        new(PathNormalizer.TrimFolder(Path.GetFullPath(folderPath)), null);

    public static TemporaryWindowSession ForFiles(IReadOnlyList<string> filePaths) =>
        new(null, filePaths.ToList());

    public static string SessionsDirectory => Path.Combine(Path.GetTempPath(), "TagShelf", "sessions");

    public static string CreateTempDatabasePath()
    {
        Directory.CreateDirectory(SessionsDirectory);
        return Path.Combine(SessionsDirectory, $"session-{Guid.NewGuid():N}.db");
    }

    public static void DeleteTempDatabaseFiles(string? databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return;
        foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            string target = databasePath + suffix;
            try
            {
                if (File.Exists(target)) File.Delete(target);
            }
            catch
            {
                // Best-effort cleanup; startup sweep removes any stragglers.
            }
        }
    }

    /// <summary>Best-effort removal of orphaned temp session DBs left behind by an earlier crash or forced kill.</summary>
    public static void CleanupStaleSessionDatabases()
    {
        try
        {
            if (!Directory.Exists(SessionsDirectory)) return;
            foreach (string file in Directory.EnumerateFiles(SessionsDirectory, "session-*"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// Reads a snapshot of the user's current <see cref="AppSettings"/> from the main library database
    /// (without modifying it) so the temporary window matches theme, layout, thumbnail size, and metadata preferences.
    /// </summary>
    public static AppSettings LoadSettingsSnapshotFromMainLibrary()
    {
        try
        {
            string mainDbPath = Path.Combine(AppPaths.GetDataDirectory(), "library.db");
            if (File.Exists(mainDbPath))
            {
                using var mainDb = new LibraryDatabase(mainDbPath);
                var settings = mainDb.LoadSettings();
                // Always start a temporary window with a clean navigation state.
                settings.LastViewMode = 0;
                settings.LastSelectedTags = string.Empty;
                settings.LastExcludedTags = string.Empty;
                settings.LastSelectedFolderPath = null;
                settings.LastSelectedRating = null;
                settings.LastCollapsedGroups = string.Empty;
                settings.LastCollapsedRootFolders = string.Empty;
                return settings;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Shell", "Failed to read settings snapshot from main library; using defaults.", ex);
        }

        return new AppSettings();
    }

    /// <summary>
    /// Returns true if <paramref name="folderPath"/> is equal to or inside any configured root folder
    /// in the main library database.
    /// </summary>
    public static bool IsFolderInMainLibrary(string folderPath)
    {
        try
        {
            string mainDbPath = Path.Combine(AppPaths.GetDataDirectory(), "library.db");
            if (!File.Exists(mainDbPath)) return false;

            string normalized = PathNormalizer.TrimFolder(Path.GetFullPath(folderPath));
            using var mainDb = new LibraryDatabase(mainDbPath);
            foreach (var root in mainDb.GetRootFolders())
            {
                string rootPath = PathNormalizer.TrimFolder(root.FolderPath);
                if (normalized.Equals(rootPath, StringComparison.OrdinalIgnoreCase)) return true;
                if (normalized.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch
        {
        }

        return false;
    }

    /// <summary>
    /// Returns true if every non-empty file path in <paramref name="filePaths"/> resides inside
    /// a configured root folder in the main library database.
    /// </summary>
    public static bool AreAllFilesInMainLibrary(IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0) return false;

        try
        {
            string mainDbPath = Path.Combine(AppPaths.GetDataDirectory(), "library.db");
            if (!File.Exists(mainDbPath)) return false;

            using var mainDb = new LibraryDatabase(mainDbPath);
            var roots = mainDb.GetRootFolders()
                .Select(r => PathNormalizer.TrimFolder(r.FolderPath))
                .ToList();
            if (roots.Count == 0) return false;

            bool checkedAny = false;
            foreach (string rawPath in filePaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(rawPath));
                if (string.IsNullOrEmpty(dir)) return false;
                string normalizedDir = PathNormalizer.TrimFolder(dir);
                checkedAny = true;

                bool insideAnyRoot = roots.Any(rootPath =>
                    normalizedDir.Equals(rootPath, StringComparison.OrdinalIgnoreCase) ||
                    normalizedDir.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                if (!insideAnyRoot) return false;
            }

            return checkedAny;
        }
        catch
        {
            return false;
        }
    }
}
