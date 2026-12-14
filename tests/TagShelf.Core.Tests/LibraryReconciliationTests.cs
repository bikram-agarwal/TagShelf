using System.Text;
using Microsoft.Data.Sqlite;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class LibraryReconciliationTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("TagShelf-Reconcile-");
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("Album.2026", "Album.2027", false)]
    [InlineData("Album.jpg", "Album.png", false)]
    [InlineData("Album.2026", "Album.2026", true)]
    public async Task WatchingARenamedOrMovedDottedDirectoryRemovesItsOldRows(
        string originalName, string destinationName, bool moveOut)
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string oldFolder = Directory.CreateDirectory(Path.Combine(rootPath, originalName)).FullName;
        string newFolder = Path.Combine(moveOut ? _folder.FullName : rootPath, destinationName);
        string originalFile = Path.Combine(oldFolder, "photo.jpg");
        File.WriteAllBytes(originalFile, [42]);
        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var scanner = new LibraryScanner(database, new StubMetadata());
        await scanner.ScanRootAsync(root);
        Assert.Equal(originalFile, Assert.Single(database.QueryMedia()).FilePath);

        using var watcher = new LibraryWatcher();
        var changed = new TaskCompletionSource<LibraryChanges>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ChangesDetected += batch =>
        {
            if (batch.Folders.ContainsKey(oldFolder) || batch.Folders.ContainsKey(newFolder))
                changed.TrySetResult(batch);
        };
        watcher.UpdateRoots([root], enabled: true);
        Directory.Move(oldFolder, newFolder);

        var batch = await changed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Contains(oldFolder, batch.Folders.Keys);
        if (!moveOut) Assert.Contains(newFolder, batch.Folders.Keys);
        foreach (var (path, rootId) in batch.Folders) scanner.SyncFolder(rootId, path);
        foreach (var (path, rootId) in batch.Files) scanner.ScanSingleFile(rootId, path);

        if (moveOut) Assert.Empty(database.QueryMedia());
        else Assert.Equal(Path.Combine(newFolder, "photo.jpg"), Assert.Single(database.QueryMedia()).FilePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnicodeCaseOnlyRenameKeepsTheExistingRow(bool withWatcher)
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "\u00c9lodie\U0001F4F7")).FullName;
        string oldPath = Path.Combine(rootPath, "\u00c9t\u00e9.jpg");
        string newPath = Path.Combine(rootPath, "\u00e9t\u00e9.jpg");
        File.WriteAllBytes(oldPath, [42]);
        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var scanner = new LibraryScanner(database, new StubMetadata());
        await scanner.ScanRootAsync(root);
        var original = Assert.Single(database.QueryMedia());

        using var watcher = new LibraryWatcher();
        var changed = new TaskCompletionSource<LibraryChanges>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ChangesDetected += batch =>
        {
            if (batch.Folders.ContainsKey(rootPath) || batch.Files.ContainsKey(newPath))
                changed.TrySetResult(batch);
        };
        if (withWatcher) watcher.UpdateRoots([root], enabled: true);
        File.Move(oldPath, newPath);

        if (withWatcher)
        {
            var batch = await changed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            foreach (var (path, rootId) in batch.Folders) scanner.SyncFolder(rootId, path);
            foreach (var (path, rootId) in batch.Files)
            {
                if (!batch.Folders.Keys.Any(folder => PathNormalizer.IsSameOrInside(folder, path)))
                    scanner.ScanSingleFile(rootId, path);
            }
        }
        else
        {
            await scanner.ScanRootAsync(root);
        }

        var indexed = Assert.Single(database.QueryMedia());
        Assert.Equal(newPath, indexed.FilePath);
        Assert.Equal(original.Id, indexed.Id);
        Assert.Equal(indexed.Id, Assert.Single(database.QueryMedia(onlyPaths: [oldPath])).Id);
        Assert.Equal(indexed.Id, Assert.Single(database.QueryMedia(folderFilter: rootPath.ToLowerInvariant())).Id);
        Assert.Equal(indexed.Id, Assert.Single(database.QueryMedia(folderFilter: rootPath.ToLowerInvariant(), includeSubfolders: true)).Id);
    }

    [Fact]
    public void UpgradingAnExistingIndexDeduplicatesUnicodePathsAndKeepsTheLatestSnapshot()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string oldPath = Path.Combine(rootPath, "\u00c9t\u00e9.jpg");
        string currentPath = Path.Combine(rootPath, "\u00e9t\u00e9.jpg");
        string otherPath = Path.Combine(rootPath, "other.jpg");
        long rootId;
        using (var database = NewDatabase())
        {
            rootId = database.AddRootFolder(rootPath).Id;
            database.UpsertMediaBatch([
                new MediaItem { RootFolderId = rootId, FilePath = oldPath, FileName = Path.GetFileName(oldPath), Extension = ".jpg", Tags = ["old"] },
                new MediaItem { RootFolderId = rootId, FilePath = otherPath, FileName = Path.GetFileName(otherPath), Extension = ".jpg", Tags = ["current"] }
            ]);
        }

        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString()))
        {
            connection.Open();
            connection.CreateCollation("WINDOWS_PATH", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP INDEX IX_MediaFiles_WindowsPath;
                INSERT INTO MediaFiles (RootFolderId, FilePath, FileName, Extension, Kind, FileSizeBytes, LastWriteTimeUtc, Rating)
                VALUES ($root, $path, $name, '.jpg', 0, 42, 0, 5);
                INSERT INTO FileTags (MediaFileId, TagId)
                SELECT last_insert_rowid(), Id FROM Tags WHERE Name = 'current';
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$path", currentPath);
            command.Parameters.AddWithValue("$name", Path.GetFileName(currentPath));
            command.ExecuteNonQuery();
        }

        using var upgraded = NewDatabase();
        Assert.Equal(2, upgraded.QueryMedia().Count);
        var retained = Assert.Single(upgraded.QueryMedia(onlyPaths: [oldPath, currentPath]));
        Assert.Equal(currentPath, retained.FilePath);
        Assert.Equal(5, retained.Rating);
        Assert.Equal(["current"], retained.Tags);
        Assert.DoesNotContain(upgraded.GetAllTagSummaries(), tag => tag.Name == "old");
    }

    [Theory]
    [InlineData("matroska", ".mkv")]
    [InlineData("webm", ".webm")]
    public async Task FixingAnEbmlExtensionUpdatesTheSameLibraryRowWithWatchingOff(string documentType, string extension)
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string oldPath = Path.Combine(rootPath, "video.mp4");
        string collision = Path.Combine(rootPath, "video" + extension);
        string fixedPath = Path.Combine(rootPath, "video (1)" + extension);
        byte[] encoded = MakeEbmlHeader(documentType);
        File.WriteAllBytes(oldPath, encoded);

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var scanner = new LibraryScanner(database, new StubMetadata());
        await scanner.ScanRootAsync(root);
        var original = Assert.Single(database.QueryMedia());
        Assert.Equal(MediaFileIssue.WrongExtension, original.FileIssue);
        File.WriteAllBytes(collision, [77]);

        var operations = new FileOperationsService(database);
        Assert.Equal(fixedPath, operations.RepairWrongExtension(oldPath));

        Assert.False(File.Exists(oldPath));
        Assert.Equal(encoded, File.ReadAllBytes(fixedPath));
        Assert.Equal(new byte[] { 77 }, File.ReadAllBytes(collision));
        var renamed = Assert.Single(database.QueryMedia());
        Assert.Equal(original.Id, renamed.Id);
        Assert.Equal(fixedPath, renamed.FilePath);
        Assert.Equal(extension, renamed.Extension);
        Assert.Equal(MediaKind.Video, renamed.Kind);
        Assert.Equal(original.Tags, renamed.Tags);
        Assert.Equal(original.Rating, renamed.Rating);
        Assert.Equal(MediaFileIssue.None, renamed.FileIssue);
        Assert.Null(renamed.FileIssueDetail);

        await scanner.ScanRootAsync(root);
        Assert.Equal(original.Id, Assert.Single(database.QueryMedia(onlyPaths: [fixedPath])).Id);
    }

    [Fact]
    public void UnknownOrTruncatedEbmlHeaderIsNeverRenamed()
    {
        string path = Path.Combine(_folder.FullName, "unknown.mp4");
        var unknown = MakeEbmlHeader("example");
        var truncated = MakeEbmlHeader("matroska")[..^1];
        foreach (byte[] bytes in new[] { unknown, truncated })
        {
            File.WriteAllBytes(path, bytes);
            Assert.Equal(MediaFileIssue.None, MediaFileHealthService.Inspect(path, false).Issue);
            Assert.Throws<IOException>(() => MediaFileHealthService.RenameWrongExtension(path));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
    }

    private string DatabasePath => Path.Combine(_folder.FullName, "library.db");
    private LibraryDatabase NewDatabase() => new(DatabasePath);

    private static byte[] MakeEbmlHeader(string documentType)
    {
        byte[] type = Encoding.ASCII.GetBytes(documentType);
        int childSize = 3 + type.Length;
        // Non-minimal header size plus a version element, so the DocType is not at a fixed offset.
        return [0x1A, 0x45, 0xDF, 0xA3, 0x40, (byte)(childSize + 4), 0x42, 0x86, 0x81, 1, 0x42, 0x82, (byte)(0x80 | type.Length), .. type];
    }

    private sealed class StubMetadata : IMetadataService
    {
        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly) => new(["Vacation"], null, 1, 1, 0, 4);
        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified) => throw new NotSupportedException();
        public void WriteRating(string filePath, int rating, bool preserveDateModified) => throw new NotSupportedException();
    }
}
