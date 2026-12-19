using System.Text.Json;
using Microsoft.Data.Sqlite;
using TagShelf.Core.Models;

namespace TagShelf.Core.Storage;

public enum MediaSortField
{
    Name = 0,
    Created = 1,
    Modified = 2,
    Dimension = 3,
    Duration = 4,
    Size = 5
}

/// <summary>One file's index update after its metadata was written. Null <paramref name="Tags"/> / <paramref name="Rating"/>
/// leave that part alone; null size / time leave the file stamp alone.</summary>
/// <param name="RespelledTags">Tags in <paramref name="Tags"/> whose capitalisation was changed on purpose (a rename, or
/// its undo): the stored tag name takes this spelling.</param>
public sealed record IndexedFileEdit(
    string FilePath,
    IReadOnlyList<string>? Tags,
    int? Rating,
    long? SizeBytes,
    DateTime? LastWriteUtc,
    bool IsCloudOnly,
    IReadOnlyList<string>? RespelledTags = null,
    long? SidecarSizeBytes = null,
    long? SidecarLastWriteTicks = null);

public readonly record struct RootUsnCheckpoint(
    long RootFolderId,
    string VolumePath,
    ulong JournalId,
    long LastUsn);

public sealed class IncompatibleDatabaseSchemaException : InvalidOperationException
{
    public string DatabasePath { get; }
    public int DatabaseSchemaVersion { get; }
    public int SupportedSchemaVersion { get; }

    public IncompatibleDatabaseSchemaException(string databasePath, int databaseSchemaVersion, int supportedSchemaVersion)
        : base($"Database '{databasePath}' uses schema version {databaseSchemaVersion}, which is newer than supported version {supportedSchemaVersion}.")
    {
        DatabasePath = databasePath;
        DatabaseSchemaVersion = databaseSchemaVersion;
        SupportedSchemaVersion = supportedSchemaVersion;
    }
}

public sealed class LibraryDatabase : IDisposable
{
    /// <summary>
    /// Increment ONLY when a release introduces a breaking (non-backward-compatible) SQLite schema change.
    /// Additive column migrations do not require bumping this version.
    /// </summary>
    public const int CurrentSchemaVersion = 1;
    private const int PhotoHashVersion = 2;
    private const int CompareCacheVersion = 1;

    private readonly string _connectionString;
    private readonly object _writeLock = new();
    private long _metadataEditVersion;

    public string DatabasePath { get; }

    /// <summary>
    /// Reads SQLite's <c>PRAGMA user_version</c> without modifying the database file.
    /// Returns 0 if the file does not exist or has not been stamped yet.
    /// </summary>
    public static int ReadSchemaVersion(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
        {
            return 0;
        }

        try
        {
            string cs = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            object? scalar = cmd.ExecuteScalar();
            return scalar is null || scalar is DBNull ? 0 : Convert.ToInt32(scalar);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Creates a consistent, self-contained copy of this SQLite database (including any WAL changes)
    /// at <paramref name="destinationDatabasePath"/> using SQLite's online backup API.
    /// </summary>
    public void CopyDatabaseTo(string destinationDatabasePath)
    {
        string? destDir = Path.GetDirectoryName(destinationDatabasePath);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        lock (_writeLock)
        {
            // Remove any stale WAL/SHM sidecars at the destination before overwriting.
            foreach (string suffix in new[] { "-wal", "-shm" })
            {
                string sidecar = destinationDatabasePath + suffix;
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }

            string destCs = new SqliteConnectionStringBuilder
            {
                DataSource = destinationDatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            using var source = OpenConnection();
            using var destination = new SqliteConnection(destCs);
            destination.Open();
            source.BackupDatabase(destination);
        }
    }

    public LibraryDatabase(string databasePath)
    {
        DatabasePath = databasePath;
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Private cache on purpose. With a shared cache, SQLite locks per table inside the process and a reader that runs
        // while a scan batch is being written fails at once with "database table is locked" — WAL's promise that readers
        // never wait for the writer only holds for connections that each have their own cache. Writers are already
        // serialised by _writeLock, so nothing else needs the sharing.
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.CreateCollation("NATURAL_NOCASE", MediaOrdering.CompareNames);
        connection.CreateCollation("WINDOWS_PATH", StringComparer.OrdinalIgnoreCase.Compare);
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void InitializeSchema()
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS RootFolders (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    FolderPath TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    LastScannedUtc TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS MediaFiles (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    RootFolderId INTEGER NOT NULL REFERENCES RootFolders(Id) ON DELETE CASCADE,
                    FilePath TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    FileName TEXT NOT NULL,
                    Extension TEXT NOT NULL,
                    Kind INTEGER NOT NULL,
                    FileSizeBytes INTEGER NOT NULL,
                    CreationTimeUtc INTEGER NOT NULL DEFAULT 0,
                    LastWriteTimeUtc INTEGER NOT NULL,
                    DateTakenUtc INTEGER NULL,
                    Width INTEGER NOT NULL DEFAULT 0,
                    Height INTEGER NOT NULL DEFAULT 0,
                    DurationSeconds REAL NOT NULL DEFAULT 0,
                    IsCloudOnly INTEGER NOT NULL DEFAULT 0,
                    Rating INTEGER NOT NULL DEFAULT 0,
                    FileIssue INTEGER NOT NULL DEFAULT 0,
                    FileIssueDetail TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_MediaFiles_RootFolderId ON MediaFiles(RootFolderId);
                -- No query orders or filters by date taken; the index only made every insert and update slower.
                DROP INDEX IF EXISTS IX_MediaFiles_DateTaken;

                CREATE TABLE IF NOT EXISTS Tags (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE COLLATE NOCASE
                );

                CREATE TABLE IF NOT EXISTS FileTags (
                    MediaFileId INTEGER NOT NULL REFERENCES MediaFiles(Id) ON DELETE CASCADE,
                    TagId INTEGER NOT NULL REFERENCES Tags(Id) ON DELETE CASCADE,
                    PRIMARY KEY (MediaFileId, TagId)
                );

                CREATE INDEX IF NOT EXISTS IX_FileTags_TagId ON FileTags(TagId);

                CREATE TABLE IF NOT EXISTS Settings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS PhotoHashes (
                    FilePath TEXT PRIMARY KEY COLLATE NOCASE,
                    FileSizeBytes INTEGER NOT NULL,
                    LastWriteTimeUtcTicks INTEGER NOT NULL,
                    Width INTEGER NOT NULL,
                    Height INTEGER NOT NULL,
                    ImageHash INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS CompareMetadataCache (
                    FilePath TEXT PRIMARY KEY COLLATE NOCASE,
                    FileSizeBytes INTEGER NOT NULL,
                    LastWriteTimeUtcTicks INTEGER NOT NULL,
                    IsCloudOnly INTEGER NOT NULL,
                    Width INTEGER NOT NULL,
                    Height INTEGER NOT NULL,
                    Rating INTEGER NOT NULL,
                    TagsDelimited TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS RootUsnState (
                    RootFolderId INTEGER PRIMARY KEY REFERENCES RootFolders(Id) ON DELETE CASCADE,
                    VolumePath TEXT NOT NULL,
                    JournalId INTEGER NOT NULL,
                    LastUsn INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS IndexedFolders (
                    RootFolderId INTEGER NOT NULL REFERENCES RootFolders(Id) ON DELETE CASCADE,
                    FolderFrn INTEGER NOT NULL,
                    FolderPath TEXT NOT NULL,
                    PRIMARY KEY (RootFolderId, FolderFrn)
                );

                CREATE INDEX IF NOT EXISTS IX_IndexedFolders_Path ON IndexedFolders(RootFolderId, FolderPath COLLATE WINDOWS_PATH);
                """;
            command.ExecuteNonQuery();

            // Safe migrations for existing databases
            EnsureColumnExists(connection, "MediaFiles", "Rating", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "MediaFiles", "CreationTimeUtc", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "MediaFiles", "FileIssue", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "MediaFiles", "FileIssueDetail", "TEXT NULL");
            EnsureColumnExists(connection, "MediaFiles", "FileFrn", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "MediaFiles", "SidecarSizeBytes", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "MediaFiles", "SidecarLastWriteTicks", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "PhotoHashes", "AlgorithmVersion", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "CompareMetadataCache", "ReadPolicyVersion", "INTEGER NOT NULL DEFAULT 0");
            EnsureMediaPathIdentity(connection);

            using var indexCmd = connection.CreateCommand();
            indexCmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_MediaFiles_Rating ON MediaFiles(Rating);";
            indexCmd.ExecuteNonQuery();

            // Defensive check: never open or mutate a database stamped by a newer breaking schema version.
            using (var verCheck = connection.CreateCommand())
            {
                verCheck.CommandText = "PRAGMA user_version;";
                int existingSchemaVersion = Convert.ToInt32(verCheck.ExecuteScalar() ?? 0);
                if (existingSchemaVersion > CurrentSchemaVersion)
                {
                    throw new IncompatibleDatabaseSchemaException(DatabasePath, existingSchemaVersion, CurrentSchemaVersion);
                }
            }

            // Older versions stored a library folder that is a whole drive as "D:", which Windows reads as "the current
            // directory on D", not the drive's root. Store it as "D:\" like every other folder is stored in full.
            // (OR IGNORE: if "D:\" is somehow registered already, the old row is simply left as it is.)
            using var driveRootCmd = connection.CreateCommand();
            driveRootCmd.CommandText = """
                UPDATE OR IGNORE RootFolders
                SET FolderPath = FolderPath || char(92)
                WHERE length(FolderPath) = 2 AND substr(FolderPath, 2, 1) = ':';
                """;
            driveRootCmd.ExecuteNonQuery();

            using var stampVersionCmd = connection.CreateCommand();
            stampVersionCmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
            stampVersionCmd.ExecuteNonQuery();
        }
    }

    private static void EnsureMediaPathIdentity(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'IX_MediaFiles_WindowsPath';";
        if (check.ExecuteScalar() is not null) return;

        using var transaction = connection.BeginTransaction();
        using var migrate = connection.CreateCommand();
        migrate.Transaction = transaction;
        // Keep the newest indexed snapshot and its tags. A subsequent scan verifies the spelling on disk.
        migrate.CommandText = """
            DELETE FROM MediaFiles WHERE Id IN (
                SELECT Id FROM (
                    SELECT Id, ROW_NUMBER() OVER (PARTITION BY FilePath COLLATE WINDOWS_PATH ORDER BY Id DESC) AS CopyNumber
                    FROM MediaFiles
                ) WHERE CopyNumber > 1
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_MediaFiles_WindowsPath ON MediaFiles(FilePath COLLATE WINDOWS_PATH);
            """;
        migrate.ExecuteNonQuery();
        CleanupOrphanTags(connection, transaction);
        transaction.Commit();
    }

    private static void EnsureColumnExists(SqliteConnection connection, string tableName, string columnName, string columnDefinition)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1).Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        reader.Close();

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        alter.ExecuteNonQuery();
    }

    public AppSettings LoadSettings()
    {
        var settings = new AppSettings();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key, Value FROM Settings;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var value = reader.GetString(1);
            switch (key)
            {
                case nameof(AppSettings.PreserveDateModified):
                    if (bool.TryParse(value, out var preserve)) settings.PreserveDateModified = preserve;
                    break;
                case nameof(AppSettings.MetadataWriteMode):
                    if (int.TryParse(value, out var writeMode) && Enum.IsDefined(typeof(MetadataWriteMode), writeMode))
                        settings.MetadataWriteMode = (MetadataWriteMode)writeMode;
                    break;
                case nameof(AppSettings.WatchFoldersForChanges):
                    if (bool.TryParse(value, out var watch)) settings.WatchFoldersForChanges = watch;
                    break;
                case nameof(AppSettings.IncludeSubfoldersInFolderView):
                    if (bool.TryParse(value, out var includeSub)) settings.IncludeSubfoldersInFolderView = includeSub;
                    break;
                case nameof(AppSettings.OpenInAppViewerOnDoubleClick):
                    if (bool.TryParse(value, out var inAppViewer)) settings.OpenInAppViewerOnDoubleClick = inAppViewer;
                    break;
                case nameof(AppSettings.RememberLastSession):
                    if (bool.TryParse(value, out var rememberSession)) settings.RememberLastSession = rememberSession;
                    break;
                case nameof(AppSettings.AppTheme):
                    if (int.TryParse(value, out var appTheme)) settings.AppTheme = Math.Clamp(appTheme, 0, 2);
                    break;
                case nameof(AppSettings.BackdropMode):
                    if (int.TryParse(value, out var backdropMode)) settings.BackdropMode = Math.Clamp(backdropMode, 0, 2);
                    break;
                case nameof(AppSettings.LayoutStyle):
                    if (int.TryParse(value, out var layoutStyle)) settings.LayoutStyle = Math.Clamp(layoutStyle, 0, 3);
                    break;
                case nameof(AppSettings.ThumbnailScaling):
                    if (int.TryParse(value, out var thumbScaling)) settings.ThumbnailScaling = Math.Clamp(thumbScaling, 0, 1);
                    break;
                case nameof(AppSettings.CardPrimaryLabel):
                    if (int.TryParse(value, out var primaryLabel))
                    {
                        int clampedPrimary = Math.Clamp(primaryLabel, 0, 9);
                        settings.CardPrimaryLabel = clampedPrimary == 5 ? 0 : clampedPrimary;
                    }
                    break;
                case nameof(AppSettings.CardSecondaryLabel):
                    if (int.TryParse(value, out var secondaryLabel))
                    {
                        int clampedSecondary = Math.Clamp(secondaryLabel, 0, 9);
                        settings.CardSecondaryLabel = clampedSecondary == 5 ? 0 : clampedSecondary;
                    }
                    break;
                case nameof(AppSettings.HoverLabel):
                    if (int.TryParse(value, out var hoverLabel))
                    {
                        int clampedHover = Math.Clamp(hoverLabel, 0, 9);
                        settings.HoverLabel = clampedHover == 5 ? 0 : clampedHover;
                    }
                    break;
                case nameof(AppSettings.GroupByPath):
                    if (bool.TryParse(value, out var groupByPath))
                    {
                        settings.GroupByPath = groupByPath;
                        if (groupByPath && settings.GroupByMode == 0) settings.GroupByMode = 4;
                    }
                    break;
                case nameof(AppSettings.GroupByMode):
                    if (int.TryParse(value, out var groupMode)) settings.GroupByMode = Math.Clamp(groupMode, 0, 6);
                    break;
                case nameof(AppSettings.ThumbnailSize):
                    if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var thumbSz)) settings.ThumbnailSize = Math.Clamp(thumbSz, 112, 320);
                    break;
                case nameof(AppSettings.SortOrderIndex):
                    if (int.TryParse(value, out var sortIdx)) settings.SortOrderIndex = Math.Clamp(sortIdx, 0, 5);
                    break;
                case nameof(AppSettings.SortDescending):
                    if (bool.TryParse(value, out var sortDesc)) settings.SortDescending = sortDesc;
                    break;
                case nameof(AppSettings.TagSortOrderIndex):
                    if (int.TryParse(value, out var tagSortIdx)) settings.TagSortOrderIndex = Math.Clamp(tagSortIdx, 0, 1);
                    break;
                case nameof(AppSettings.TagsPanelHeight):
                    if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var tagsH)) settings.TagsPanelHeight = Math.Clamp(tagsH, 96, 1600);
                    break;
                case nameof(AppSettings.TagsPanelAutoFit):
                    if (bool.TryParse(value, out var tagsFit)) settings.TagsPanelAutoFit = tagsFit;
                    break;
                case nameof(AppSettings.TagsSectionExpanded):
                    if (bool.TryParse(value, out var tagsExp)) settings.TagsSectionExpanded = tagsExp;
                    break;
                case nameof(AppSettings.FoldersPanelHeight):
                    if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var foldersH)) settings.FoldersPanelHeight = Math.Clamp(foldersH, 96, 1600);
                    break;
                case nameof(AppSettings.FoldersPanelAutoFit):
                    if (bool.TryParse(value, out var foldersFit)) settings.FoldersPanelAutoFit = foldersFit;
                    break;
                case nameof(AppSettings.FoldersSectionExpanded):
                    if (bool.TryParse(value, out var foldersExp)) settings.FoldersSectionExpanded = foldersExp;
                    break;
                case nameof(AppSettings.RatingsSectionExpanded):
                    if (bool.TryParse(value, out var ratingsExp)) settings.RatingsSectionExpanded = ratingsExp;
                    break;
                case nameof(AppSettings.LeftSidebarWidth):
                    if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var leftW)) settings.LeftSidebarWidth = Math.Clamp(leftW, 210, 420);
                    break;
                case nameof(AppSettings.RightInspectorWidth):
                    if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var rightW)) settings.RightInspectorWidth = Math.Clamp(rightW, 260, 560);
                    break;
                case nameof(AppSettings.LightboxControlsPosition):
                    if (int.TryParse(value, out var hudPos)) settings.LightboxControlsPosition = Math.Clamp(hudPos, 0, 4);
                    break;
                case nameof(AppSettings.LightboxViewerLayout):
                    if (int.TryParse(value, out var viewerLayout)) settings.LightboxViewerLayout = Math.Clamp(viewerLayout, 0, 1);
                    break;
                case nameof(AppSettings.LightboxFitToWindow):
                    if (bool.TryParse(value, out var fitToWindow)) settings.LightboxFitToWindow = fitToWindow;
                    break;
                case nameof(AppSettings.LightboxFitSmallImages):
                    if (bool.TryParse(value, out var fitSmall)) settings.LightboxFitSmallImages = fitSmall;
                    break;
                case nameof(AppSettings.VideoPlaybackRate):
                    if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var playbackRate))
                        settings.VideoPlaybackRate = Math.Clamp(playbackRate, 0.25, 4.0);
                    break;
                case nameof(AppSettings.LastViewMode):
                    if (int.TryParse(value, out var lastViewMode)) settings.LastViewMode = Math.Clamp(lastViewMode, 0, 4);
                    break;
                case nameof(AppSettings.LastSelectedTags):
                    settings.LastSelectedTags = value;
                    break;
                case nameof(AppSettings.LastExcludedTags):
                    settings.LastExcludedTags = value;
                    break;
                case nameof(AppSettings.LastCollapsedGroups):
                    settings.LastCollapsedGroups = value;
                    break;
                case nameof(AppSettings.LastCollapsedRootFolders):
                    settings.LastCollapsedRootFolders = value;
                    break;
                case nameof(AppSettings.LastSelectedFolderPath):
                    settings.LastSelectedFolderPath = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case nameof(AppSettings.LastSelectedFolderPaths):
                    settings.LastSelectedFolderPaths = value;
                    break;
                case nameof(AppSettings.LastExcludedFolderPaths):
                    settings.LastExcludedFolderPaths = value;
                    break;
                case nameof(AppSettings.LastSelectedRating):
                    settings.LastSelectedRating = int.TryParse(value, out var lastRating) && lastRating >= 0 ? Math.Clamp(lastRating, 0, 5) : null;
                    break;
                case nameof(AppSettings.KindFilterIndex):
                    if (int.TryParse(value, out var kindIdx)) settings.KindFilterIndex = Math.Clamp(kindIdx, 0, 2);
                    break;
                case nameof(AppSettings.CustomExifToolPath):
                    settings.CustomExifToolPath = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case nameof(AppSettings.VerboseLogging):
                    if (bool.TryParse(value, out var verboseLogging)) settings.VerboseLogging = verboseLogging;
                    break;
                case nameof(AppSettings.CompareFolderHistory):
                    settings.CompareFolderHistory = value;
                    break;
                case nameof(AppSettings.CheckForUpdatesAutomatically):
                    if (bool.TryParse(value, out var checkUpdates)) settings.CheckForUpdatesAutomatically = checkUpdates;
                    break;
                case nameof(AppSettings.LastUpdateCheckUtc):
                    settings.LastUpdateCheckUtc = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case nameof(AppSettings.SkippedUpdateVersion):
                    settings.SkippedUpdateVersion = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case nameof(AppSettings.LastUpdateCheckETag):
                    settings.LastUpdateCheckETag = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
            }
        }
        return settings;
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            UpsertSetting(connection, transaction, nameof(AppSettings.PreserveDateModified), settings.PreserveDateModified.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.MetadataWriteMode), ((int)settings.MetadataWriteMode).ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.WatchFoldersForChanges), settings.WatchFoldersForChanges.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.IncludeSubfoldersInFolderView), settings.IncludeSubfoldersInFolderView.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.OpenInAppViewerOnDoubleClick), settings.OpenInAppViewerOnDoubleClick.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.RememberLastSession), settings.RememberLastSession.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.AppTheme), settings.AppTheme.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.BackdropMode), settings.BackdropMode.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LayoutStyle), settings.LayoutStyle.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.ThumbnailScaling), settings.ThumbnailScaling.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.CardPrimaryLabel), settings.CardPrimaryLabel.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.CardSecondaryLabel), settings.CardSecondaryLabel.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.HoverLabel), settings.HoverLabel.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.GroupByPath), (settings.GroupByMode == 4).ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.GroupByMode), settings.GroupByMode.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.ThumbnailSize), settings.ThumbnailSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
            UpsertSetting(connection, transaction, nameof(AppSettings.SortOrderIndex), settings.SortOrderIndex.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.SortDescending), settings.SortDescending.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.TagSortOrderIndex), settings.TagSortOrderIndex.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.TagsPanelHeight), settings.TagsPanelHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
            UpsertSetting(connection, transaction, nameof(AppSettings.TagsPanelAutoFit), settings.TagsPanelAutoFit.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.TagsSectionExpanded), settings.TagsSectionExpanded.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.FoldersPanelHeight), settings.FoldersPanelHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
            UpsertSetting(connection, transaction, nameof(AppSettings.FoldersPanelAutoFit), settings.FoldersPanelAutoFit.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.FoldersSectionExpanded), settings.FoldersSectionExpanded.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.RatingsSectionExpanded), settings.RatingsSectionExpanded.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LeftSidebarWidth), settings.LeftSidebarWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
            UpsertSetting(connection, transaction, nameof(AppSettings.RightInspectorWidth), settings.RightInspectorWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
            UpsertSetting(connection, transaction, nameof(AppSettings.LightboxControlsPosition), settings.LightboxControlsPosition.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LightboxViewerLayout), settings.LightboxViewerLayout.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LightboxFitToWindow), settings.LightboxFitToWindow.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LightboxFitSmallImages), settings.LightboxFitSmallImages.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.VideoPlaybackRate), settings.VideoPlaybackRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
            UpsertSetting(connection, transaction, nameof(AppSettings.LastViewMode), settings.LastViewMode.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedTags), settings.LastSelectedTags ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastExcludedTags), settings.LastExcludedTags ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastCollapsedGroups), settings.LastCollapsedGroups ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastCollapsedRootFolders), settings.LastCollapsedRootFolders ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedFolderPath), settings.LastSelectedFolderPath ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedFolderPaths), settings.LastSelectedFolderPaths ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastExcludedFolderPaths), settings.LastExcludedFolderPaths ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedRating), settings.LastSelectedRating.HasValue ? settings.LastSelectedRating.Value.ToString() : "-1");
            UpsertSetting(connection, transaction, nameof(AppSettings.KindFilterIndex), settings.KindFilterIndex.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.CustomExifToolPath), settings.CustomExifToolPath ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.VerboseLogging), settings.VerboseLogging.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.CompareFolderHistory), settings.CompareFolderHistory ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.CheckForUpdatesAutomatically), settings.CheckForUpdatesAutomatically.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LastUpdateCheckUtc), settings.LastUpdateCheckUtc ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.SkippedUpdateVersion), settings.SkippedUpdateVersion ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastUpdateCheckETag), settings.LastUpdateCheckETag ?? string.Empty);
            transaction.Commit();
        }
    }

    public Dictionary<string, CachedPhotoHash> LoadPhotoHashes(
        IEnumerable<string>? filePaths = null, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, CachedPhotoHash>(StringComparer.OrdinalIgnoreCase);
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$version", PhotoHashVersion);

        const string columns = "PhotoHashes.FilePath, FileSizeBytes, LastWriteTimeUtcTicks, Width, Height, ImageHash";
        if (filePaths is null)
        {
            command.CommandText = $"SELECT {columns} FROM PhotoHashes WHERE AlgorithmVersion = $version;";
            ReadPhotoHashes(command, result, cancellationToken);
        }
        else
        {
            // The virtual table drives indexed path lookups. A bounded batch also avoids SQLite's parameter limit.
            command.CommandText = $"""
                SELECT {columns}
                FROM json_each($paths) AS wanted
                CROSS JOIN PhotoHashes
                WHERE PhotoHashes.FilePath = wanted.value AND AlgorithmVersion = $version;
                """;
            var paths = command.Parameters.Add("$paths", SqliteType.Text);
            foreach (var batch in filePaths.Chunk(512))
            {
                cancellationToken.ThrowIfCancellationRequested();
                paths.Value = JsonSerializer.Serialize(batch);
                ReadPhotoHashes(command, result, cancellationToken);
            }
        }
        return result;
    }

    private static void ReadPhotoHashes(SqliteCommand command, Dictionary<string, CachedPhotoHash> result, CancellationToken cancellationToken)
    {
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string filePath = reader.GetString(0);
            result[filePath] = new CachedPhotoHash(
                filePath,
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                unchecked((ulong)reader.GetInt64(5)));
        }
    }

    public void UpsertPhotoHashes(IReadOnlyList<CachedPhotoHash> entries)
    {
        if (entries.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO PhotoHashes(FilePath, FileSizeBytes, LastWriteTimeUtcTicks, Width, Height, ImageHash, AlgorithmVersion)
                VALUES($p, $s, $t, $w, $h, $hash, $version)
                ON CONFLICT(FilePath) DO UPDATE SET
                    FileSizeBytes = excluded.FileSizeBytes,
                    LastWriteTimeUtcTicks = excluded.LastWriteTimeUtcTicks,
                    Width = excluded.Width,
                    Height = excluded.Height,
                    ImageHash = excluded.ImageHash,
                    AlgorithmVersion = excluded.AlgorithmVersion;
                """;
            command.Parameters.AddWithValue("$version", PhotoHashVersion);

            var pPath = command.Parameters.Add("$p", SqliteType.Text);
            var pSize = command.Parameters.Add("$s", SqliteType.Integer);
            var pTicks = command.Parameters.Add("$t", SqliteType.Integer);
            var pWidth = command.Parameters.Add("$w", SqliteType.Integer);
            var pHeight = command.Parameters.Add("$h", SqliteType.Integer);
            var pHash = command.Parameters.Add("$hash", SqliteType.Integer);

            foreach (var entry in entries)
            {
                pPath.Value = entry.FilePath;
                pSize.Value = entry.FileSizeBytes;
                pTicks.Value = entry.LastWriteTimeUtcTicks;
                pWidth.Value = entry.Width;
                pHeight.Value = entry.Height;
                pHash.Value = unchecked((long)entry.ImageHash);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    public Dictionary<string, CachedCompareMetadata> LoadCompareMetadataCache()
    {
        var result = new Dictionary<string, CachedCompareMetadata>(StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FilePath, FileSizeBytes, LastWriteTimeUtcTicks, IsCloudOnly, Width, Height, Rating, TagsDelimited FROM CompareMetadataCache WHERE ReadPolicyVersion = $version;";
        command.Parameters.AddWithValue("$version", CompareCacheVersion);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string filePath = reader.GetString(0);
            string tagsRaw = reader.GetString(7);
            IReadOnlyList<string> tags = string.IsNullOrEmpty(tagsRaw)
                ? []
                : tagsRaw.Split('\u001F', StringSplitOptions.RemoveEmptyEntries);

            result[filePath] = new CachedCompareMetadata(
                filePath,
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt32(3) != 0,
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                tags);
        }
        return result;
    }

    public void UpsertCompareMetadataCache(IReadOnlyList<CachedCompareMetadata> entries)
    {
        if (entries.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO CompareMetadataCache(FilePath, FileSizeBytes, LastWriteTimeUtcTicks, IsCloudOnly, Width, Height, Rating, TagsDelimited, ReadPolicyVersion)
                VALUES($p, $s, $t, $c, $w, $h, $r, $tags, $version)
                ON CONFLICT(FilePath) DO UPDATE SET
                    FileSizeBytes = excluded.FileSizeBytes,
                    LastWriteTimeUtcTicks = excluded.LastWriteTimeUtcTicks,
                    IsCloudOnly = excluded.IsCloudOnly,
                    Width = excluded.Width,
                    Height = excluded.Height,
                    Rating = excluded.Rating,
                    TagsDelimited = excluded.TagsDelimited,
                    ReadPolicyVersion = excluded.ReadPolicyVersion;
                """;
            command.Parameters.AddWithValue("$version", CompareCacheVersion);

            var pPath = command.Parameters.Add("$p", SqliteType.Text);
            var pSize = command.Parameters.Add("$s", SqliteType.Integer);
            var pTicks = command.Parameters.Add("$t", SqliteType.Integer);
            var pCloud = command.Parameters.Add("$c", SqliteType.Integer);
            var pWidth = command.Parameters.Add("$w", SqliteType.Integer);
            var pHeight = command.Parameters.Add("$h", SqliteType.Integer);
            var pRating = command.Parameters.Add("$r", SqliteType.Integer);
            var pTags = command.Parameters.Add("$tags", SqliteType.Text);

            foreach (var entry in entries)
            {
                pPath.Value = entry.FilePath;
                pSize.Value = entry.FileSizeBytes;
                pTicks.Value = entry.LastWriteTimeUtcTicks;
                pCloud.Value = entry.IsCloudOnly ? 1 : 0;
                pWidth.Value = entry.Width;
                pHeight.Value = entry.Height;
                pRating.Value = entry.Rating;
                pTags.Value = entry.Tags.Count == 0 ? string.Empty : string.Join('\u001F', entry.Tags);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    public void DeleteCompareMetadataCache(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM CompareMetadataCache WHERE FilePath = $p;";
            var pPath = command.Parameters.Add("$p", SqliteType.Text);
            foreach (var path in filePaths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                pPath.Value = Path.GetFullPath(path);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    private static void UpsertSetting(SqliteConnection connection, SqliteTransaction transaction, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Settings(Key, Value) VALUES($k, $v) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;";
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$v", value);
        command.ExecuteNonQuery();
    }

    public DiagnosticLibraryStats GetDiagnosticStats()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM RootFolders),
                (SELECT COUNT(*) FROM MediaFiles),
                (SELECT COUNT(*) FROM MediaFiles m WHERE NOT EXISTS (SELECT 1 FROM FileTags ft WHERE ft.MediaFileId = m.Id)),
                (SELECT COUNT(*) FROM Tags);
            """;
        using var reader = command.ExecuteReader();
        int rootCount = 0;
        int mediaCount = 0;
        int untaggedCount = 0;
        int tagCount = 0;
        if (reader.Read())
        {
            rootCount = reader.GetInt32(0);
            mediaCount = reader.GetInt32(1);
            untaggedCount = reader.GetInt32(2);
            tagCount = reader.GetInt32(3);
        }

        long dbBytes = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0;
        return new DiagnosticLibraryStats(rootCount, mediaCount, untaggedCount, tagCount, dbBytes);
    }

    public RootFolder AddRootFolder(string folderPath)
    {
        var normalized = PathNormalizer.NormalizeFolder(folderPath);
        var normalizedPrefix = PathNormalizer.AsPrefix(normalized);

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            // Load existing roots to detect parent/child overlap
            var existingRoots = new List<(long Id, string Path)>();
            using (var listCmd = connection.CreateCommand())
            {
                listCmd.Transaction = transaction;
                listCmd.CommandText = "SELECT Id, FolderPath FROM RootFolders;";
                using var listReader = listCmd.ExecuteReader();
                while (listReader.Read())
                {
                    existingRoots.Add((listReader.GetInt64(0), listReader.GetString(1)));
                }
            }

            // If an ancestor folder is already registered, return it instead of creating a duplicate child root
            var existingAncestor = existingRoots.FirstOrDefault(root =>
                normalized.StartsWith(PathNormalizer.AsPrefix(root.Path), StringComparison.OrdinalIgnoreCase));

            string targetPath = existingAncestor.Id > 0 ? existingAncestor.Path : normalized;

            if (existingAncestor.Id == 0)
            {
                using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = "INSERT OR IGNORE INTO RootFolders(FolderPath) VALUES($path);";
                    insert.Parameters.AddWithValue("$path", normalized);
                    insert.ExecuteNonQuery();
                }

                long newRootId;
                using (var idCmd = connection.CreateCommand())
                {
                    idCmd.Transaction = transaction;
                    idCmd.CommandText = "SELECT Id FROM RootFolders WHERE FolderPath = $path;";
                    idCmd.Parameters.AddWithValue("$path", normalized);
                    newRootId = Convert.ToInt64(idCmd.ExecuteScalar());
                }

                // Absorb any existing child roots under this new parent folder
                var childRoots = existingRoots
                    .Where(root => root.Path.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var child in childRoots)
                {
                    using (var reassign = connection.CreateCommand())
                    {
                        reassign.Transaction = transaction;
                        reassign.CommandText = "UPDATE MediaFiles SET RootFolderId = $newId WHERE RootFolderId = $oldId;";
                        reassign.Parameters.AddWithValue("$newId", newRootId);
                        reassign.Parameters.AddWithValue("$oldId", child.Id);
                        reassign.ExecuteNonQuery();
                    }

                    using (var removeChild = connection.CreateCommand())
                    {
                        removeChild.Transaction = transaction;
                        removeChild.CommandText = "DELETE FROM RootFolders WHERE Id = $oldId;";
                        removeChild.Parameters.AddWithValue("$oldId", child.Id);
                        removeChild.ExecuteNonQuery();
                    }
                }
            }

            using var select = connection.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = """
                SELECT r.Id, r.FolderPath, r.LastScannedUtc, COUNT(m.Id)
                FROM RootFolders r
                LEFT JOIN MediaFiles m ON m.RootFolderId = r.Id
                WHERE r.FolderPath = $path
                GROUP BY r.Id;
                """;
            select.Parameters.AddWithValue("$path", targetPath);
            using var reader = select.ExecuteReader();
            reader.Read();
            var result = new RootFolder
            {
                Id = reader.GetInt64(0),
                FolderPath = reader.GetString(1),
                LastScannedUtc = reader.IsDBNull(2) ? null : DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                FileCount = reader.GetInt32(3)
            };
            reader.Close();

            transaction.Commit();
            return result;
        }
    }

    public void RemoveRootFolder(long rootFolderId)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM RootFolders WHERE Id = $id;";
                delete.Parameters.AddWithValue("$id", rootFolderId);
                delete.ExecuteNonQuery();
            }
            CleanupOrphanTags(connection, transaction);
            transaction.Commit();
        }
    }

    public List<RootFolder> GetRootFolders()
    {
        var list = new List<RootFolder>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.Id, r.FolderPath, r.LastScannedUtc, COUNT(m.Id)
            FROM RootFolders r
            LEFT JOIN MediaFiles m ON m.RootFolderId = r.Id
            GROUP BY r.Id
            ORDER BY r.FolderPath COLLATE NOCASE;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new RootFolder
            {
                Id = reader.GetInt64(0),
                FolderPath = reader.GetString(1),
                LastScannedUtc = reader.IsDBNull(2) ? null : DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                FileCount = reader.GetInt32(3)
            });
        }
        return list;
    }

    /// <summary>The folder path of a root, or null when that root has been removed.</summary>
    public string? GetRootFolderPath(long rootFolderId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FolderPath FROM RootFolders WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", rootFolderId);
        return command.ExecuteScalar() as string;
    }

    public void UpdateRootLastScanned(long rootFolderId, DateTime utcNow)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE RootFolders SET LastScannedUtc = $ts WHERE Id = $id;";
            command.Parameters.AddWithValue("$ts", utcNow.ToString("O"));
            command.Parameters.AddWithValue("$id", rootFolderId);
            command.ExecuteNonQuery();
        }
    }

    public RootUsnCheckpoint? GetRootUsnCheckpoint(long rootFolderId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT VolumePath, JournalId, LastUsn FROM RootUsnState WHERE RootFolderId = $rootId;";
        command.Parameters.AddWithValue("$rootId", rootFolderId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new RootUsnCheckpoint(
            rootFolderId,
            reader.GetString(0),
            unchecked((ulong)reader.GetInt64(1)),
            reader.GetInt64(2));
    }

    public void SaveRootUsnCheckpoint(long rootFolderId, string volumePath, ulong journalId, long lastUsn)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (!RootFolderExists(connection, transaction, rootFolderId)) return;

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO RootUsnState(RootFolderId, VolumePath, JournalId, LastUsn)
                VALUES($rootId, $volumePath, $journalId, $lastUsn)
                ON CONFLICT(RootFolderId) DO UPDATE SET
                    VolumePath = excluded.VolumePath,
                    JournalId = excluded.JournalId,
                    LastUsn = excluded.LastUsn;
                """;
            command.Parameters.AddWithValue("$rootId", rootFolderId);
            command.Parameters.AddWithValue("$volumePath", volumePath);
            command.Parameters.AddWithValue("$journalId", unchecked((long)journalId));
            command.Parameters.AddWithValue("$lastUsn", lastUsn);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public void ClearRootUsnCheckpoint(long rootFolderId)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using (var clearState = connection.CreateCommand())
            {
                clearState.Transaction = transaction;
                clearState.CommandText = "DELETE FROM RootUsnState WHERE RootFolderId = $rootId;";
                clearState.Parameters.AddWithValue("$rootId", rootFolderId);
                clearState.ExecuteNonQuery();
            }
            using (var clearFolders = connection.CreateCommand())
            {
                clearFolders.Transaction = transaction;
                clearFolders.CommandText = "DELETE FROM IndexedFolders WHERE RootFolderId = $rootId;";
                clearFolders.Parameters.AddWithValue("$rootId", rootFolderId);
                clearFolders.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public void ReplaceIndexedFoldersForRoot(long rootFolderId, IReadOnlyDictionary<ulong, string> folders)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (!RootFolderExists(connection, transaction, rootFolderId)) return;

            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM IndexedFolders WHERE RootFolderId = $rootId;";
                clear.Parameters.AddWithValue("$rootId", rootFolderId);
                clear.ExecuteNonQuery();
            }

            InsertIndexedFoldersInternal(connection, transaction, rootFolderId, folders);
            transaction.Commit();
        }
    }

    public void ReplaceIndexedFoldersUnder(long rootFolderId, string folderPath, IReadOnlyDictionary<ulong, string> folders)
    {
        string trimmed = PathNormalizer.TrimFolder(folderPath);
        string prefix = PathNormalizer.AsPrefix(folderPath);
        string upperBound = prefix[..^1] + (char)(prefix[^1] + 1);

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (!RootFolderExists(connection, transaction, rootFolderId)) return;

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM IndexedFolders
                    WHERE RootFolderId = $rootId
                      AND (FolderPath COLLATE WINDOWS_PATH = $exact
                           OR (FolderPath COLLATE WINDOWS_PATH >= $lower AND FolderPath COLLATE WINDOWS_PATH < $upper));
                    """;
                delete.Parameters.AddWithValue("$rootId", rootFolderId);
                delete.Parameters.AddWithValue("$exact", trimmed);
                delete.Parameters.AddWithValue("$lower", prefix);
                delete.Parameters.AddWithValue("$upper", upperBound);
                delete.ExecuteNonQuery();
            }

            InsertIndexedFoldersInternal(connection, transaction, rootFolderId, folders);
            transaction.Commit();
        }
    }

    public void DeleteIndexedFoldersUnder(long rootFolderId, string folderPath)
    {
        string trimmed = PathNormalizer.TrimFolder(folderPath);
        string prefix = PathNormalizer.AsPrefix(folderPath);
        string upperBound = prefix[..^1] + (char)(prefix[^1] + 1);

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM IndexedFolders
                WHERE RootFolderId = $rootId
                  AND (FolderPath COLLATE WINDOWS_PATH = $exact
                       OR (FolderPath COLLATE WINDOWS_PATH >= $lower AND FolderPath COLLATE WINDOWS_PATH < $upper));
                """;
            command.Parameters.AddWithValue("$rootId", rootFolderId);
            command.Parameters.AddWithValue("$exact", trimmed);
            command.Parameters.AddWithValue("$lower", prefix);
            command.Parameters.AddWithValue("$upper", upperBound);
            command.ExecuteNonQuery();
        }
    }

    public Dictionary<ulong, string> GetIndexedFolders(long rootFolderId)
    {
        var folders = new Dictionary<ulong, string>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FolderFrn, FolderPath FROM IndexedFolders WHERE RootFolderId = $rootId;";
        command.Parameters.AddWithValue("$rootId", rootFolderId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            folders[unchecked((ulong)reader.GetInt64(0))] = reader.GetString(1);
        }
        return folders;
    }

    public Dictionary<ulong, string> GetIndexedFileFrnMap(long rootFolderId)
    {
        var fileMap = new Dictionary<ulong, string>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FileFrn, FilePath FROM MediaFiles WHERE RootFolderId = $rootId AND FileFrn != 0;";
        command.Parameters.AddWithValue("$rootId", rootFolderId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            fileMap[unchecked((ulong)reader.GetInt64(0))] = reader.GetString(1);
        }
        return fileMap;
    }

    private static void InsertIndexedFoldersInternal(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootFolderId,
        IReadOnlyDictionary<ulong, string> folders)
    {
        if (folders.Count == 0) return;

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR REPLACE INTO IndexedFolders(RootFolderId, FolderFrn, FolderPath)
            VALUES($rootId, $frn, $path);
            """;
        insert.Parameters.AddWithValue("$rootId", rootFolderId);
        var frnParam = insert.Parameters.Add("$frn", SqliteType.Integer);
        var pathParam = insert.Parameters.Add("$path", SqliteType.Text);

        foreach (var (folderFrn, folderPath) in folders)
        {
            frnParam.Value = unchecked((long)folderFrn);
            pathParam.Value = PathNormalizer.TrimFolder(folderPath);
            insert.ExecuteNonQuery();
        }
    }

    public Dictionary<string, (long Id, string FilePath, long SizeBytes, long LastWriteTicks, bool IsCloudOnly, long SidecarSizeBytes, long SidecarLastWriteTicks)> GetIndexedFileStamps(long rootFolderId)
    {
        var map = new Dictionary<string, (long, string, long, long, bool, long, long)>(StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, FilePath, FileSizeBytes, LastWriteTimeUtc, IsCloudOnly, SidecarSizeBytes, SidecarLastWriteTicks FROM MediaFiles WHERE RootFolderId = $rootId;";
        command.Parameters.AddWithValue("$rootId", rootFolderId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string storedPath = reader.GetString(1);
            map[storedPath] = (
                reader.GetInt64(0),
                storedPath,
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt32(4) != 0,
                reader.GetInt64(5),
                reader.GetInt64(6));
        }
        return map;
    }

    /// <summary>
    /// Indexed range lookup for stamps under <paramref name="folderPath"/>, avoiding a full-root scan when syncing
    /// individual dirty folders.
    /// </summary>
    public Dictionary<string, (long Id, string FilePath, long SizeBytes, long LastWriteTicks, bool IsCloudOnly, long SidecarSizeBytes, long SidecarLastWriteTicks)> GetIndexedFileStampsUnderFolder(long rootFolderId, string folderPath)
    {
        string prefix = PathNormalizer.AsPrefix(folderPath);
        string upperBound = prefix[..^1] + (char)(prefix[^1] + 1);
        var map = new Dictionary<string, (long, string, long, long, bool, long, long)>(StringComparer.OrdinalIgnoreCase);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, FilePath, FileSizeBytes, LastWriteTimeUtc, IsCloudOnly, SidecarSizeBytes, SidecarLastWriteTicks
            FROM MediaFiles
            WHERE RootFolderId = $rootId
              AND FilePath COLLATE WINDOWS_PATH >= $lower
              AND FilePath COLLATE WINDOWS_PATH < $upper;
            """;
        command.Parameters.AddWithValue("$rootId", rootFolderId);
        command.Parameters.AddWithValue("$lower", prefix);
        command.Parameters.AddWithValue("$upper", upperBound);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string storedPath = reader.GetString(1);
            map[storedPath] = (
                reader.GetInt64(0),
                storedPath,
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt32(4) != 0,
                reader.GetInt64(5),
                reader.GetInt64(6));
        }
        return map;
    }

    /// <summary>
    /// Inserts or updates the items. Items whose root folder has been removed in the meantime (for example while a
    /// scan of that folder was still running) are skipped instead of violating the foreign key.
    /// </summary>
    /// <returns>False when at least one item was skipped because its root folder no longer exists.</returns>
    internal long MetadataEditVersion => Volatile.Read(ref _metadataEditVersion);

    internal bool? TryUpsertScannedMedia(IReadOnlyList<MediaItem> items, long editVersion)
    {
        lock (_writeLock)
        {
            if (_metadataEditVersion != editVersion) return null;
            return UpsertMediaBatch(items);
        }
    }

    public bool UpsertMediaBatch(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0) return true;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            // RemoveRootFolder takes the same lock, so a root that exists here still exists when the rows are written.
            var rootExists = new Dictionary<long, bool>();
            bool allRootsExist = true;

            foreach (var item in items)
            {
                if (!rootExists.TryGetValue(item.RootFolderId, out bool exists))
                {
                    exists = RootFolderExists(connection, transaction, item.RootFolderId);
                    rootExists[item.RootFolderId] = exists;
                }

                if (!exists)
                {
                    allRootsExist = false;
                    continue;
                }

                UpsertMediaItemInternal(connection, transaction, item);
            }

            CleanupOrphanTags(connection, transaction);
            transaction.Commit();
            return allRootsExist;
        }
    }

    private static bool RootFolderExists(SqliteConnection connection, SqliteTransaction transaction, long rootFolderId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM RootFolders WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", rootFolderId);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>Removes every indexed file inside <paramref name="folderPath"/> (any depth). Returns how many rows went.</summary>
    public int DeleteMediaUnderFolder(string folderPath)
    {
        var prefix = PathNormalizer.AsPrefix(folderPath);
        // Index range [prefix, prefix with its last character incremented): every path that starts with the prefix,
        // compared with the same collation as the path index.
        var upperBound = prefix[..^1] + (char)(prefix[^1] + 1);

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            int deleted;
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM MediaFiles WHERE FilePath COLLATE WINDOWS_PATH >= $lower AND FilePath COLLATE WINDOWS_PATH < $upper;";
                delete.Parameters.AddWithValue("$lower", prefix);
                delete.Parameters.AddWithValue("$upper", upperBound);
                deleted = delete.ExecuteNonQuery();
            }

            if (deleted > 0)
            {
                CleanupOrphanTags(connection, transaction);
            }
            transaction.Commit();
            return deleted;
        }
    }

    public void DeleteMediaByPaths(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM MediaFiles WHERE FilePath COLLATE WINDOWS_PATH = $path;";
            var pathParam = delete.Parameters.Add("$path", SqliteType.Text);

            foreach (var path in filePaths)
            {
                pathParam.Value = path;
                delete.ExecuteNonQuery();
            }

            CleanupOrphanTags(connection, transaction);
            transaction.Commit();
        }
    }

    public void UpdateFileTags(string filePath, IReadOnlyList<string> tags, long? updatedFileSizeBytes = null, DateTime? updatedLastWriteUtc = null, bool isCloudOnly = false)
        => ApplyFileEdits([new IndexedFileEdit(filePath, tags, null, updatedFileSizeBytes, updatedLastWriteUtc, isCloudOnly)]);

    public void UpdateFileRating(string filePath, int rating, long? updatedFileSizeBytes = null, DateTime? updatedLastWriteUtc = null, bool isCloudOnly = false)
        => ApplyFileEdits([new IndexedFileEdit(filePath, null, rating, updatedFileSizeBytes, updatedLastWriteUtc, isCloudOnly)]);

    /// <summary>
    /// Records what a batch of metadata writes left on disk — tags, rating, size, modified time, online-only state — in
    /// one transaction on one connection, with one orphan-tag sweep. (Doing this per file made a 500-file edit open 500
    /// connections and sweep the tag table 500 times.) Files that are not in the index are skipped.
    /// </summary>
    public void ApplyFileEdits(IReadOnlyList<IndexedFileEdit> edits)
    {
        if (edits.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using var find = connection.CreateCommand();
            find.Transaction = transaction;
            find.CommandText = "SELECT Id FROM MediaFiles WHERE FilePath COLLATE WINDOWS_PATH = $path;";
            var findPath = find.Parameters.Add("$path", SqliteType.Text);

            using var updateStamp = connection.CreateCommand();
            updateStamp.Transaction = transaction;
            updateStamp.CommandText = "UPDATE MediaFiles SET FileSizeBytes = $size, LastWriteTimeUtc = $mtime, IsCloudOnly = $cloud WHERE Id = $id;";
            var stampSize = updateStamp.Parameters.Add("$size", SqliteType.Integer);
            var stampMtime = updateStamp.Parameters.Add("$mtime", SqliteType.Integer);
            var stampCloud = updateStamp.Parameters.Add("$cloud", SqliteType.Integer);
            var stampId = updateStamp.Parameters.Add("$id", SqliteType.Integer);

            using var updateSidecarStamp = connection.CreateCommand();
            updateSidecarStamp.Transaction = transaction;
            updateSidecarStamp.CommandText = "UPDATE MediaFiles SET SidecarSizeBytes = $sidecarSize, SidecarLastWriteTicks = $sidecarMtime WHERE Id = $id;";
            var sidecarStampSize = updateSidecarStamp.Parameters.Add("$sidecarSize", SqliteType.Integer);
            var sidecarStampMtime = updateSidecarStamp.Parameters.Add("$sidecarMtime", SqliteType.Integer);
            var sidecarStampId = updateSidecarStamp.Parameters.Add("$id", SqliteType.Integer);

            using var updateRating = connection.CreateCommand();
            updateRating.Transaction = transaction;
            updateRating.CommandText = "UPDATE MediaFiles SET Rating = $rating WHERE Id = $id;";
            var ratingValue = updateRating.Parameters.Add("$rating", SqliteType.Integer);
            var ratingId = updateRating.Parameters.Add("$id", SqliteType.Integer);

            using var deleteCompareCache = connection.CreateCommand();
            deleteCompareCache.Transaction = transaction;
            deleteCompareCache.CommandText = "DELETE FROM CompareMetadataCache WHERE FilePath = $path;";
            var compareCachePath = deleteCompareCache.Parameters.Add("$path", SqliteType.Text);

            bool tagsChanged = false;
            foreach (var edit in edits)
            {
                compareCachePath.Value = edit.FilePath;
                deleteCompareCache.ExecuteNonQuery();

                findPath.Value = edit.FilePath;
                var found = find.ExecuteScalar();
                if (found is null) continue;
                long mediaFileId = Convert.ToInt64(found);

                if (edit.SizeBytes.HasValue && edit.LastWriteUtc.HasValue)
                {
                    stampSize.Value = edit.SizeBytes.Value;
                    stampMtime.Value = edit.LastWriteUtc.Value.Ticks;
                    stampCloud.Value = edit.IsCloudOnly ? 1 : 0;
                    stampId.Value = mediaFileId;
                    updateStamp.ExecuteNonQuery();
                }

                if (edit.SidecarSizeBytes.HasValue && edit.SidecarLastWriteTicks.HasValue)
                {
                    sidecarStampSize.Value = edit.SidecarSizeBytes.Value;
                    sidecarStampMtime.Value = edit.SidecarLastWriteTicks.Value;
                    sidecarStampId.Value = mediaFileId;
                    updateSidecarStamp.ExecuteNonQuery();
                }

                if (edit.Rating.HasValue)
                {
                    ratingValue.Value = Math.Clamp(edit.Rating.Value, 0, 5);
                    ratingId.Value = mediaFileId;
                    updateRating.ExecuteNonQuery();
                }

                if (edit.Tags is not null)
                {
                    ReplaceFileTagsInternal(connection, transaction, mediaFileId, edit.Tags);
                    tagsChanged = true;

                    if (edit.RespelledTags is { Count: > 0 })
                    {
                        foreach (var spelling in edit.RespelledTags)
                        {
                            AdoptTagSpelling(connection, transaction, spelling);
                        }
                    }
                }
            }

            if (tagsChanged)
            {
                CleanupOrphanTags(connection, transaction);
            }
            transaction.Commit();
            Interlocked.Increment(ref _metadataEditVersion);
        }
    }

    /// <summary>
    /// A tag name is unique ignoring ASCII case, so renaming "summer" to "Summer" finds the existing row and keeps the
    /// old spelling — the files say "Summer" but the sidebar and every rescan would keep saying "summer". An explicit
    /// rename (or its undo) calls this so the stored spelling follows what the user chose.
    /// </summary>
    private static void AdoptTagSpelling(SqliteConnection connection, SqliteTransaction transaction, string spelling)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // "Name = $name" uses the column's NOCASE collation and finds the row; the BINARY comparison skips rows already spelled this way.
        command.CommandText = "UPDATE Tags SET Name = $name WHERE Name = $name AND Name <> $name COLLATE BINARY;";
        command.Parameters.AddWithValue("$name", spelling);
        command.ExecuteNonQuery();
    }

    public void RenameMediaPath(
        string oldFilePath, string newFilePath, string newFileName, string newExtension, bool clearFileIssue = false)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE MediaFiles SET FilePath = $newPath, FileName = $newName, Extension = $newExt,
                    FileIssue = CASE WHEN $clearIssue THEN 0 ELSE FileIssue END,
                    FileIssueDetail = CASE WHEN $clearIssue THEN NULL ELSE FileIssueDetail END
                WHERE FilePath COLLATE WINDOWS_PATH = $oldPath;
                DELETE FROM CompareMetadataCache WHERE FilePath = $oldPath OR FilePath = $newPath;
                """;
            command.Parameters.AddWithValue("$newPath", newFilePath);
            command.Parameters.AddWithValue("$newName", newFileName);
            command.Parameters.AddWithValue("$newExt", newExtension);
            command.Parameters.AddWithValue("$oldPath", oldFilePath);
            command.Parameters.AddWithValue("$clearIssue", clearFileIssue);
            command.ExecuteNonQuery();
            transaction.Commit();
            Interlocked.Increment(ref _metadataEditVersion);
        }
    }

    public List<RatingSummary> GetRatingSummaries()
    {
        var counts = new Dictionary<int, int>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Rating, COUNT(*) FROM MediaFiles GROUP BY Rating;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            counts[reader.GetInt32(0)] = reader.GetInt32(1);
        }

        var list = new List<RatingSummary>();
        for (int stars = 5; stars >= 1; stars--)
        {
            counts.TryGetValue(stars, out int count);
            list.Add(new RatingSummary(stars, new string('★', stars) + new string('☆', 5 - stars), count));
        }
        counts.TryGetValue(0, out int unratedCount);
        list.Add(new RatingSummary(0, "Unrated", unratedCount));
        return list;
    }

    /// <summary>
    /// How many indexed files sit directly in each folder (folder path without trailing separator, drive roots as
    /// <c>D:\</c>; case-insensitive keys). Counted in SQL, so a library of 100,000 files transfers one row per folder
    /// instead of every path.
    /// </summary>
    public Dictionary<string, int> GetFolderFileCounts()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        // rtrim(path, path-without-backslashes) strips everything after the last backslash: the file name.
        command.CommandText = """
            SELECT rtrim(FilePath, replace(FilePath, char(92), '')) AS Folder, COUNT(*)
            FROM MediaFiles
            GROUP BY Folder;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var folder = PathNormalizer.TrimFolder(reader.GetString(0));
            if (folder.Length == 0) continue;
            int count = reader.GetInt32(1);
            counts[folder] = counts.TryGetValue(folder, out var existing) ? existing + count : count;
        }
        return counts;
    }

    public List<TagSummary> GetAllTagSummaries()
    {
        var list = new List<TagSummary>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.Name, COUNT(ft.MediaFileId) AS FileCount
            FROM Tags t
            INNER JOIN FileTags ft ON ft.TagId = t.Id
            GROUP BY t.Id
            ORDER BY FileCount DESC, t.Name COLLATE NOCASE ASC;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TagSummary(reader.GetString(0), reader.GetInt32(1)));
        }

        // SQLite's NOCASE only folds ASCII, so "Élodie" and "élodie" are two rows here, yet everywhere else in the app
        // (OrdinalIgnoreCase) they are one tag. Report them as one, keeping the most-used spelling, so no caller ever
        // sees two names that compare equal.
        return MergeTagSpellings(list);
    }

    private static List<TagSummary> MergeTagSpellings(List<TagSummary> summaries)
    {
        var byName = new Dictionary<string, TagSummary>(StringComparer.OrdinalIgnoreCase);
        bool merged = false;
        foreach (var summary in summaries)   // rows arrive most-used first, so the first spelling seen wins
        {
            if (byName.TryGetValue(summary.Name, out var existing))
            {
                byName[summary.Name] = existing with { FileCount = existing.FileCount + summary.FileCount };
                merged = true;
            }
            else
            {
                byName[summary.Name] = summary;
            }
        }

        if (!merged) return summaries;

        return byName.Values
            .OrderByDescending(summary => summary.FileCount)
            .ThenBy(summary => summary.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// All stored spellings that the app treats as the same tag as <paramref name="tag"/>. For ASCII-only names the
    /// NOCASE column already does this; names with other letters can be stored under several spellings (see
    /// <see cref="GetAllTagSummaries"/>), and the tag filter has to match all of them.
    /// </summary>
    private static List<string> ResolveTagSpellings(SqliteConnection connection, string tag)
    {
        var spellings = new List<string> { tag };
        if (tag.All(character => character < 128)) return spellings;

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name FROM Tags;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            if (string.Equals(name, tag, StringComparison.OrdinalIgnoreCase) && !spellings.Contains(name, StringComparer.Ordinal))
            {
                spellings.Add(name);
            }
        }
        return spellings;
    }

    public (int TotalCount, int UntaggedCount) GetLibraryCounts()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                COUNT(*),
                SUM(CASE WHEN NOT EXISTS (SELECT 1 FROM FileTags ft WHERE ft.MediaFileId = m.Id) THEN 1 ELSE 0 END)
            FROM MediaFiles m;
            """;
        using var reader = command.ExecuteReader();
        if (reader.Read())
        {
            int total = reader.GetInt32(0);
            int untagged = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            return (total, untagged);
        }
        return (0, 0);
    }

    public int GetFileIssuesCount()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM MediaFiles WHERE FileIssue != 0;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public List<MediaItem> QueryMedia(
        IReadOnlyList<string>? requiredTags = null,
        bool untaggedOnly = false,
        int? ratingFilter = null,
        string? folderFilter = null,
        bool includeSubfolders = false,
        string? searchQuery = null,
        MediaKind? kindFilter = null,
        MediaSortField sortField = MediaSortField.Name,
        bool sortDescending = false,
        IReadOnlyCollection<string>? onlyPaths = null,
        bool fileIssuesOnly = false,
        IReadOnlyCollection<string>? excludedTags = null,
        IReadOnlyList<string>? folderFilters = null,
        IReadOnlyList<string>? excludedFolders = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        var whereClauses = new List<string>();

        if (onlyPaths is not null)
        {
            // Restrict the query to these files (used to re-check just the files an edit touched against the current view).
            // Chunked so one IN list never gets long; the chunks are ORed together.
            if (onlyPaths.Count == 0) return [];

            var chunks = new List<string>();
            int pathIndex = 0;
            foreach (var chunk in onlyPaths.Chunk(500))
            {
                var names = new List<string>(chunk.Length);
                foreach (var path in chunk)
                {
                    var name = $"$path{pathIndex++}";
                    names.Add(name);
                    command.Parameters.AddWithValue(name, path);
                }
                chunks.Add($"m.FilePath COLLATE WINDOWS_PATH IN ({string.Join(", ", names)})");
            }
            whereClauses.Add("(" + string.Join(" OR ", chunks) + ")");
        }

        if (fileIssuesOnly)
        {
            whereClauses.Add("m.FileIssue != 0");
        }

        if (untaggedOnly)
        {
            whereClauses.Add("NOT EXISTS (SELECT 1 FROM FileTags ft WHERE ft.MediaFileId = m.Id)");
        }
        else if (requiredTags is { Count: > 0 })
        {
            for (int index = 0; index < requiredTags.Count; index++)
            {
                var spellings = ResolveTagSpellings(connection, requiredTags[index]);
                var paramNames = new List<string>(spellings.Count);
                for (int spelling = 0; spelling < spellings.Count; spelling++)
                {
                    var paramName = $"$tag{index}_{spelling}";
                    paramNames.Add(paramName);
                    command.Parameters.AddWithValue(paramName, spellings[spelling]);
                }

                whereClauses.Add(
                    $"m.Id IN (SELECT ft.MediaFileId FROM FileTags ft INNER JOIN Tags t ON t.Id = ft.TagId WHERE t.Name IN ({string.Join(", ", paramNames)}))");
            }
        }

        if (excludedTags is { Count: > 0 })
        {
            int excludedIndex = 0;
            foreach (var excludedTag in excludedTags)
            {
                var spellings = ResolveTagSpellings(connection, excludedTag);
                var paramNames = new List<string>(spellings.Count);
                for (int spelling = 0; spelling < spellings.Count; spelling++)
                {
                    var paramName = $"$excludedTag{excludedIndex}_{spelling}";
                    paramNames.Add(paramName);
                    command.Parameters.AddWithValue(paramName, spellings[spelling]);
                }

                whereClauses.Add(
                    $"NOT EXISTS (SELECT 1 FROM FileTags ft INNER JOIN Tags t ON t.Id = ft.TagId WHERE ft.MediaFileId = m.Id AND t.Name IN ({string.Join(", ", paramNames)}))");
                excludedIndex++;
            }
        }

        if (ratingFilter.HasValue)
        {
            whereClauses.Add("m.Rating = $rating");
            command.Parameters.AddWithValue("$rating", ratingFilter.Value);
        }

        var includedFolders = new List<string>();
        if (folderFilters is { Count: > 0 })
        {
            foreach (var folder in folderFilters)
            {
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    includedFolders.Add(folder);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(folderFilter))
        {
            includedFolders.Add(folderFilter);
        }

        if (includedFolders.Count > 0)
        {
            var folderOrClauses = new List<string>(includedFolders.Count);
            for (int folderIndex = 0; folderIndex < includedFolders.Count; folderIndex++)
            {
                var prefix = PathNormalizer.AsPrefix(includedFolders[folderIndex]);
                var upperBound = prefix[..^1] + (char)(prefix[^1] + 1);
                string prefixParam = $"$incFolderPrefix{folderIndex}";
                string upperParam = $"$incFolderUpper{folderIndex}";
                command.Parameters.AddWithValue(prefixParam, prefix);
                command.Parameters.AddWithValue(upperParam, upperBound);

                if (includeSubfolders)
                {
                    folderOrClauses.Add($"(m.FilePath COLLATE WINDOWS_PATH >= {prefixParam} AND m.FilePath COLLATE WINDOWS_PATH < {upperParam})");
                }
                else
                {
                    folderOrClauses.Add($"(m.FilePath COLLATE WINDOWS_PATH >= {prefixParam} AND m.FilePath COLLATE WINDOWS_PATH < {upperParam} AND instr(substr(m.FilePath, length({prefixParam}) + 1), char(92)) = 0)");
                }
            }
            whereClauses.Add($"({string.Join(" OR ", folderOrClauses)})");
        }

        if (excludedFolders is { Count: > 0 })
        {
            for (int excludedIndex = 0; excludedIndex < excludedFolders.Count; excludedIndex++)
            {
                var excludedPath = excludedFolders[excludedIndex];
                if (string.IsNullOrWhiteSpace(excludedPath)) continue;

                var prefix = PathNormalizer.AsPrefix(excludedPath);
                var upperBound = prefix[..^1] + (char)(prefix[^1] + 1);
                string prefixParam = $"$excFolderPrefix{excludedIndex}";
                string upperParam = $"$excFolderUpper{excludedIndex}";
                command.Parameters.AddWithValue(prefixParam, prefix);
                command.Parameters.AddWithValue(upperParam, upperBound);
                whereClauses.Add($"NOT (m.FilePath COLLATE WINDOWS_PATH >= {prefixParam} AND m.FilePath COLLATE WINDOWS_PATH < {upperParam})");
            }
        }

        if (kindFilter.HasValue)
        {
            whereClauses.Add("m.Kind = $kind");
            command.Parameters.AddWithValue("$kind", (int)kindFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            whereClauses.Add(
                "(m.FileName LIKE $search ESCAPE '\\' OR EXISTS (SELECT 1 FROM FileTags ft INNER JOIN Tags t ON t.Id = ft.TagId WHERE ft.MediaFileId = m.Id AND t.Name LIKE $search ESCAPE '\\'))");
            var escaped = searchQuery.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            command.Parameters.AddWithValue("$search", $"%{escaped}%");
        }

        string dir = sortDescending ? "DESC" : "ASC";
        string whereSql = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : string.Empty;
        string orderSql = sortField switch
        {
            MediaSortField.Created => $"ORDER BY CASE WHEN m.CreationTimeUtc > 0 THEN m.CreationTimeUtc ELSE m.LastWriteTimeUtc END {dir}, m.FileName COLLATE NATURAL_NOCASE ASC",
            MediaSortField.Modified => $"ORDER BY m.LastWriteTimeUtc {dir}, m.FileName COLLATE NATURAL_NOCASE ASC",
            MediaSortField.Dimension => $"ORDER BY (m.Width * m.Height) {dir}, m.FileName COLLATE NATURAL_NOCASE ASC",
            MediaSortField.Duration => $"ORDER BY m.DurationSeconds {dir}, m.FileName COLLATE NATURAL_NOCASE ASC",
            MediaSortField.Size => $"ORDER BY m.FileSizeBytes {dir}, m.FileName COLLATE NATURAL_NOCASE ASC",
            _ => $"ORDER BY m.FileName COLLATE NATURAL_NOCASE {dir}"
        };

        command.CommandText = $"""
            SELECT m.Id, m.RootFolderId, m.FilePath, m.FileName, m.Extension, m.Kind,
                   m.FileSizeBytes, m.CreationTimeUtc, m.LastWriteTimeUtc, m.DateTakenUtc, m.Width, m.Height,
                   m.DurationSeconds, m.IsCloudOnly, m.Rating,
                   (SELECT GROUP_CONCAT(t.Name, char(31))
                    FROM FileTags ft
                    INNER JOIN Tags t ON t.Id = ft.TagId
                    WHERE ft.MediaFileId = m.Id) AS TagList,
                   m.FileIssue, m.FileIssueDetail
            FROM MediaFiles m
            {whereSql}
            {orderSql};
            """;

        var results = new List<MediaItem>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var tagConcat = reader.IsDBNull(15) ? null : reader.GetString(15);
            var tags = string.IsNullOrEmpty(tagConcat)
                ? new List<string>()
                : tagConcat.Split('\u001f', StringSplitOptions.RemoveEmptyEntries).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();

            long createdTicks = reader.GetInt64(7);
            long modifiedTicks = reader.GetInt64(8);

            results.Add(new MediaItem
            {
                Id = reader.GetInt64(0),
                RootFolderId = reader.GetInt64(1),
                FilePath = reader.GetString(2),
                FileName = reader.GetString(3),
                Extension = reader.GetString(4),
                Kind = (MediaKind)reader.GetInt32(5),
                FileSizeBytes = reader.GetInt64(6),
                CreationTimeUtc = new DateTime(createdTicks > 0 ? createdTicks : modifiedTicks, DateTimeKind.Utc),
                LastWriteTimeUtc = new DateTime(modifiedTicks, DateTimeKind.Utc),
                DateTakenUtc = reader.IsDBNull(9) ? null : new DateTime(reader.GetInt64(9), DateTimeKind.Utc),
                Width = reader.GetInt32(10),
                Height = reader.GetInt32(11),
                DurationSeconds = reader.GetDouble(12),
                IsCloudOnly = reader.GetInt32(13) != 0,
                Rating = reader.GetInt32(14),
                Tags = tags,
                FileIssue = (MediaFileIssue)reader.GetInt32(16),
                FileIssueDetail = reader.IsDBNull(17) ? null : reader.GetString(17)
            });
        }

        return results;
    }

    public void UpdateFileIssue(string filePath, MediaFileIssue issue, string? detail)
        => UpdateFileIssues([new FileIssueRecord(filePath, false, issue, detail)]);

    public List<FileIssueRecord> GetFileIssueRecords()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FilePath, IsCloudOnly, FileIssue, FileIssueDetail FROM MediaFiles;";

        var records = new List<FileIssueRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            records.Add(new FileIssueRecord(
                reader.GetString(0),
                reader.GetInt32(1) != 0,
                (MediaFileIssue)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return records;
    }

    public void UpdateFileIssues(IReadOnlyList<FileIssueRecord> updates)
    {
        if (updates.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE MediaFiles SET FileIssue = $issue, FileIssueDetail = $detail WHERE FilePath COLLATE WINDOWS_PATH = $path;";
            var issueParameter = command.Parameters.Add("$issue", SqliteType.Integer);
            var detailParameter = command.Parameters.Add("$detail", SqliteType.Text);
            var pathParameter = command.Parameters.Add("$path", SqliteType.Text);

            foreach (var update in updates)
            {
                issueParameter.Value = (int)update.Issue;
                detailParameter.Value = update.Detail is null ? DBNull.Value : update.Detail;
                pathParameter.Value = update.FilePath;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    private static void UpsertMediaItemInternal(SqliteConnection connection, SqliteTransaction transaction, MediaItem item)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO MediaFiles(
                RootFolderId, FilePath, FileName, Extension, Kind, FileSizeBytes,
                CreationTimeUtc, LastWriteTimeUtc, DateTakenUtc, Width, Height, DurationSeconds, IsCloudOnly, Rating, FileIssue, FileIssueDetail, FileFrn, SidecarSizeBytes, SidecarLastWriteTicks)
            VALUES(
                $rootId, $path, $name, $ext, $kind, $size,
                $ctime, $mtime, $taken, $w, $h, $dur, $cloud, $rating, $issue, $issueDetail, $fileFrn, $sidecarSize, $sidecarMtime)
            ON CONFLICT(FilePath COLLATE WINDOWS_PATH) DO UPDATE SET
                RootFolderId = excluded.RootFolderId,
                FilePath = excluded.FilePath,
                FileName = excluded.FileName,
                Extension = excluded.Extension,
                Kind = excluded.Kind,
                FileSizeBytes = excluded.FileSizeBytes,
                CreationTimeUtc = excluded.CreationTimeUtc,
                LastWriteTimeUtc = excluded.LastWriteTimeUtc,
                DateTakenUtc = excluded.DateTakenUtc,
                Width = excluded.Width,
                Height = excluded.Height,
                DurationSeconds = excluded.DurationSeconds,
                IsCloudOnly = excluded.IsCloudOnly,
                Rating = excluded.Rating,
                FileIssue = excluded.FileIssue,
                FileIssueDetail = excluded.FileIssueDetail,
                FileFrn = CASE WHEN excluded.FileFrn != 0 THEN excluded.FileFrn ELSE MediaFiles.FileFrn END,
                SidecarSizeBytes = excluded.SidecarSizeBytes,
                SidecarLastWriteTicks = excluded.SidecarLastWriteTicks
            RETURNING Id;
            """;
        command.Parameters.AddWithValue("$rootId", item.RootFolderId);
        command.Parameters.AddWithValue("$path", item.FilePath);
        command.Parameters.AddWithValue("$name", item.FileName);
        command.Parameters.AddWithValue("$ext", item.Extension);
        command.Parameters.AddWithValue("$kind", (int)item.Kind);
        command.Parameters.AddWithValue("$size", item.FileSizeBytes);
        command.Parameters.AddWithValue("$ctime", item.CreationTimeUtc.Ticks);
        command.Parameters.AddWithValue("$mtime", item.LastWriteTimeUtc.Ticks);
        command.Parameters.AddWithValue("$taken", item.DateTakenUtc.HasValue ? item.DateTakenUtc.Value.Ticks : DBNull.Value);
        command.Parameters.AddWithValue("$w", item.Width);
        command.Parameters.AddWithValue("$h", item.Height);
        command.Parameters.AddWithValue("$dur", item.DurationSeconds);
        command.Parameters.AddWithValue("$cloud", item.IsCloudOnly ? 1 : 0);
        command.Parameters.AddWithValue("$rating", Math.Clamp(item.Rating, 0, 5));
        command.Parameters.AddWithValue("$issue", (int)item.FileIssue);
        command.Parameters.AddWithValue("$issueDetail", item.FileIssueDetail is null ? DBNull.Value : item.FileIssueDetail);
        command.Parameters.AddWithValue("$fileFrn", unchecked((long)item.FileFrn));
        command.Parameters.AddWithValue("$sidecarSize", item.SidecarSizeBytes);
        command.Parameters.AddWithValue("$sidecarMtime", item.SidecarLastWriteTicks);

        long mediaFileId = Convert.ToInt64(command.ExecuteScalar());
        item.Id = mediaFileId;
        ReplaceFileTagsInternal(connection, transaction, mediaFileId, item.Tags);
    }

    private static void ReplaceFileTagsInternal(SqliteConnection connection, SqliteTransaction transaction, long mediaFileId, IReadOnlyList<string> tags)
    {
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM FileTags WHERE MediaFileId = $mediaId;";
            clear.Parameters.AddWithValue("$mediaId", mediaFileId);
            clear.ExecuteNonQuery();
        }

        if (tags.Count == 0) return;

        using var insertTag = connection.CreateCommand();
        insertTag.Transaction = transaction;
        insertTag.CommandText = "INSERT OR IGNORE INTO Tags(Name) VALUES($name);";
        var insertTagName = insertTag.Parameters.Add("$name", SqliteType.Text);

        using var selectTagId = connection.CreateCommand();
        selectTagId.Transaction = transaction;
        selectTagId.CommandText = "SELECT Id FROM Tags WHERE Name = $name;";
        var selectTagName = selectTagId.Parameters.Add("$name", SqliteType.Text);

        using var link = connection.CreateCommand();
        link.Transaction = transaction;
        link.CommandText = "INSERT OR IGNORE INTO FileTags(MediaFileId, TagId) VALUES($mediaId, $tagId);";
        link.Parameters.AddWithValue("$mediaId", mediaFileId);
        var linkTagId = link.Parameters.Add("$tagId", SqliteType.Integer);

        foreach (var rawTag in tags)
        {
            var tag = rawTag.Trim();
            if (tag.Length == 0) continue;

            insertTagName.Value = tag;
            insertTag.ExecuteNonQuery();

            selectTagName.Value = tag;
            long tagId = Convert.ToInt64(selectTagId.ExecuteScalar());

            linkTagId.Value = tagId;
            link.ExecuteNonQuery();
        }
    }

    private static void CleanupOrphanTags(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var cleanup = connection.CreateCommand();
        cleanup.Transaction = transaction;
        cleanup.CommandText = "DELETE FROM Tags WHERE NOT EXISTS (SELECT 1 FROM FileTags ft WHERE ft.TagId = Tags.Id);";
        cleanup.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
