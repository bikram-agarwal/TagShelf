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

public sealed class LibraryDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public string DatabasePath { get; }

    public LibraryDatabase(string databasePath)
    {
        DatabasePath = databasePath;
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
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
                    Rating INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS IX_MediaFiles_RootFolderId ON MediaFiles(RootFolderId);
                CREATE INDEX IF NOT EXISTS IX_MediaFiles_DateTaken ON MediaFiles(DateTakenUtc DESC, LastWriteTimeUtc DESC);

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
                """;
            command.ExecuteNonQuery();

            // Safe migrations for existing databases
            EnsureColumnExists(connection, "MediaFiles", "Rating", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(connection, "MediaFiles", "CreationTimeUtc", "INTEGER NOT NULL DEFAULT 0");

            using var indexCmd = connection.CreateCommand();
            indexCmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_MediaFiles_Rating ON MediaFiles(Rating);";
            indexCmd.ExecuteNonQuery();
        }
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
                case nameof(AppSettings.LightboxFitToWindow):
                    if (bool.TryParse(value, out var fitToWindow)) settings.LightboxFitToWindow = fitToWindow;
                    break;
                case nameof(AppSettings.LightboxFitSmallImages):
                    if (bool.TryParse(value, out var fitSmall)) settings.LightboxFitSmallImages = fitSmall;
                    break;
                case nameof(AppSettings.LastViewMode):
                    if (int.TryParse(value, out var lastViewMode)) settings.LastViewMode = Math.Clamp(lastViewMode, 0, 4);
                    break;
                case nameof(AppSettings.LastSelectedTags):
                    settings.LastSelectedTags = value;
                    break;
                case nameof(AppSettings.LastSelectedFolderPath):
                    settings.LastSelectedFolderPath = string.IsNullOrWhiteSpace(value) ? null : value;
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
            UpsertSetting(connection, transaction, nameof(AppSettings.LightboxFitToWindow), settings.LightboxFitToWindow.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LightboxFitSmallImages), settings.LightboxFitSmallImages.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LastViewMode), settings.LastViewMode.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedTags), settings.LastSelectedTags ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedFolderPath), settings.LastSelectedFolderPath ?? string.Empty);
            UpsertSetting(connection, transaction, nameof(AppSettings.LastSelectedRating), settings.LastSelectedRating.HasValue ? settings.LastSelectedRating.Value.ToString() : "-1");
            UpsertSetting(connection, transaction, nameof(AppSettings.KindFilterIndex), settings.KindFilterIndex.ToString());
            UpsertSetting(connection, transaction, nameof(AppSettings.CustomExifToolPath), settings.CustomExifToolPath ?? string.Empty);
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

    public RootFolder AddRootFolder(string folderPath)
    {
        var normalized = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPrefix = normalized + Path.DirectorySeparatorChar;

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
                normalized.StartsWith(root.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase));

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

    public Dictionary<string, (long Id, long SizeBytes, long LastWriteTicks, bool IsCloudOnly)> GetIndexedFileStamps(long rootFolderId)
    {
        var map = new Dictionary<string, (long, long, long, bool)>(StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, FilePath, FileSizeBytes, LastWriteTimeUtc, IsCloudOnly FROM MediaFiles WHERE RootFolderId = $rootId;";
        command.Parameters.AddWithValue("$rootId", rootFolderId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(1)] = (
                reader.GetInt64(0),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt32(4) != 0);
        }
        return map;
    }

    public void UpsertMediaBatch(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0) return;

        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            foreach (var item in items)
            {
                UpsertMediaItemInternal(connection, transaction, item);
            }

            CleanupOrphanTags(connection, transaction);
            transaction.Commit();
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
            delete.CommandText = "DELETE FROM MediaFiles WHERE FilePath = $path;";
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

    public void UpdateFileTags(string filePath, IReadOnlyList<string> tags, long? updatedFileSizeBytes = null, DateTime? updatedLastWriteUtc = null)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            long mediaFileId;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT Id FROM MediaFiles WHERE FilePath = $path;";
                find.Parameters.AddWithValue("$path", filePath);
                var result = find.ExecuteScalar();
                if (result is null)
                {
                    transaction.Commit();
                    return;
                }
                mediaFileId = Convert.ToInt64(result);
            }

            if (updatedFileSizeBytes.HasValue && updatedLastWriteUtc.HasValue)
            {
                using var updateFile = connection.CreateCommand();
                updateFile.Transaction = transaction;
                updateFile.CommandText = "UPDATE MediaFiles SET FileSizeBytes = $size, LastWriteTimeUtc = $mtime, IsCloudOnly = 0 WHERE Id = $id;";
                updateFile.Parameters.AddWithValue("$size", updatedFileSizeBytes.Value);
                updateFile.Parameters.AddWithValue("$mtime", updatedLastWriteUtc.Value.Ticks);
                updateFile.Parameters.AddWithValue("$id", mediaFileId);
                updateFile.ExecuteNonQuery();
            }

            ReplaceFileTagsInternal(connection, transaction, mediaFileId, tags);
            CleanupOrphanTags(connection, transaction);
            transaction.Commit();
        }
    }

    public void UpdateFileRating(string filePath, int rating, long? updatedFileSizeBytes = null, DateTime? updatedLastWriteUtc = null)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            if (updatedFileSizeBytes.HasValue && updatedLastWriteUtc.HasValue)
            {
                command.CommandText = "UPDATE MediaFiles SET Rating = $rating, FileSizeBytes = $size, LastWriteTimeUtc = $mtime, IsCloudOnly = 0 WHERE FilePath = $path;";
                command.Parameters.AddWithValue("$size", updatedFileSizeBytes.Value);
                command.Parameters.AddWithValue("$mtime", updatedLastWriteUtc.Value.Ticks);
            }
            else
            {
                command.CommandText = "UPDATE MediaFiles SET Rating = $rating WHERE FilePath = $path;";
            }
            command.Parameters.AddWithValue("$rating", Math.Clamp(rating, 0, 5));
            command.Parameters.AddWithValue("$path", filePath);
            command.ExecuteNonQuery();
        }
    }

    public void RenameMediaPath(string oldFilePath, string newFilePath, string newFileName, string newExtension)
    {
        lock (_writeLock)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE MediaFiles SET FilePath = $newPath, FileName = $newName, Extension = $newExt WHERE FilePath = $oldPath;";
            command.Parameters.AddWithValue("$newPath", newFilePath);
            command.Parameters.AddWithValue("$newName", newFileName);
            command.Parameters.AddWithValue("$newExt", newExtension);
            command.Parameters.AddWithValue("$oldPath", oldFilePath);
            command.ExecuteNonQuery();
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

    public List<string> GetAllFilePaths()
    {
        var list = new List<string>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FilePath FROM MediaFiles;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
        }
        return list;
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
        return list;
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

    public List<MediaItem> QueryMedia(
        IReadOnlyList<string>? requiredTags = null,
        bool untaggedOnly = false,
        int? ratingFilter = null,
        string? folderFilter = null,
        bool includeSubfolders = false,
        string? searchQuery = null,
        MediaKind? kindFilter = null,
        MediaSortField sortField = MediaSortField.Name,
        bool sortDescending = false)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        var whereClauses = new List<string>();

        if (untaggedOnly)
        {
            whereClauses.Add("NOT EXISTS (SELECT 1 FROM FileTags ft WHERE ft.MediaFileId = m.Id)");
        }
        else if (requiredTags is { Count: > 0 })
        {
            for (int index = 0; index < requiredTags.Count; index++)
            {
                var paramName = $"$tag{index}";
                whereClauses.Add(
                    $"EXISTS (SELECT 1 FROM FileTags ft INNER JOIN Tags t ON t.Id = ft.TagId WHERE ft.MediaFileId = m.Id AND t.Name = {paramName})");
                command.Parameters.AddWithValue(paramName, requiredTags[index]);
            }
        }

        if (ratingFilter.HasValue)
        {
            whereClauses.Add("m.Rating = $rating");
            command.Parameters.AddWithValue("$rating", ratingFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(folderFilter))
        {
            var normalizedFolder = folderFilter.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var prefix = normalizedFolder + Path.DirectorySeparatorChar;
            var escapedPrefix = prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            if (includeSubfolders)
            {
                whereClauses.Add("m.FilePath LIKE $folderPrefix ESCAPE '\\'");
                command.Parameters.AddWithValue("$folderPrefix", escapedPrefix + "%");
            }
            else
            {
                whereClauses.Add("m.FilePath LIKE $folderPrefix ESCAPE '\\' AND instr(substr(m.FilePath, $prefixLen), '\\') = 0");
                command.Parameters.AddWithValue("$folderPrefix", escapedPrefix + "%");
                command.Parameters.AddWithValue("$prefixLen", prefix.Length + 1);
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
            MediaSortField.Created => $"ORDER BY CASE WHEN m.CreationTimeUtc > 0 THEN m.CreationTimeUtc ELSE m.LastWriteTimeUtc END {dir}, m.FileName COLLATE NOCASE ASC",
            MediaSortField.Modified => $"ORDER BY m.LastWriteTimeUtc {dir}, m.FileName COLLATE NOCASE ASC",
            MediaSortField.Dimension => $"ORDER BY (m.Width * m.Height) {dir}, m.FileName COLLATE NOCASE ASC",
            MediaSortField.Duration => $"ORDER BY m.DurationSeconds {dir}, m.FileName COLLATE NOCASE ASC",
            MediaSortField.Size => $"ORDER BY m.FileSizeBytes {dir}, m.FileName COLLATE NOCASE ASC",
            _ => $"ORDER BY m.FileName COLLATE NOCASE {dir}"
        };

        command.CommandText = $"""
            SELECT m.Id, m.RootFolderId, m.FilePath, m.FileName, m.Extension, m.Kind,
                   m.FileSizeBytes, m.CreationTimeUtc, m.LastWriteTimeUtc, m.DateTakenUtc, m.Width, m.Height,
                   m.DurationSeconds, m.IsCloudOnly, m.Rating,
                   (SELECT GROUP_CONCAT(t.Name, char(31))
                    FROM FileTags ft
                    INNER JOIN Tags t ON t.Id = ft.TagId
                    WHERE ft.MediaFileId = m.Id) AS TagList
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
                Tags = tags
            });
        }

        return results;
    }

    private static void UpsertMediaItemInternal(SqliteConnection connection, SqliteTransaction transaction, MediaItem item)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO MediaFiles(
                RootFolderId, FilePath, FileName, Extension, Kind, FileSizeBytes,
                CreationTimeUtc, LastWriteTimeUtc, DateTakenUtc, Width, Height, DurationSeconds, IsCloudOnly, Rating)
            VALUES(
                $rootId, $path, $name, $ext, $kind, $size,
                $ctime, $mtime, $taken, $w, $h, $dur, $cloud, $rating)
            ON CONFLICT(FilePath) DO UPDATE SET
                RootFolderId = excluded.RootFolderId,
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
                Rating = excluded.Rating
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
        cleanup.CommandText = "DELETE FROM Tags WHERE Id NOT IN (SELECT DISTINCT TagId FROM FileTags);";
        cleanup.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
