using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class UsnIncrementalSyncTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("TagShelf-Usn-");
    private string DatabasePath => Path.Combine(_folder.FullName, "library.db");
    private LibraryDatabase NewDatabase() => new(DatabasePath);

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task RealNtfs_InitialScanSeedsCheckpointAndUnchangedRescanReadsNothing()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string subA = Directory.CreateDirectory(Path.Combine(rootPath, "AlbumA")).FullName;
        File.WriteAllBytes(Path.Combine(subA, "one.jpg"), [1, 2, 3, 4]);

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var metadata = new CountingMetadataService();
        var scanner = new LibraryScanner(database, metadata);

        var first = await scanner.ScanRootAsync(root);
        Assert.Equal(1, first.AddedOrUpdated);
        Assert.Equal(1, metadata.ReadCount);

        var checkpoint = database.GetRootUsnCheckpoint(root.Id);
        Assert.True(checkpoint.HasValue);
        Assert.NotEmpty(database.GetIndexedFolders(root.Id));
        Assert.NotEmpty(database.GetIndexedFileFrnMap(root.Id));

        metadata.Reset();
        var second = await scanner.ScanRootAsync(root);
        Assert.False(second.IndexChanged);
        Assert.Equal(0, metadata.ReadCount);
    }

    [Fact]
    public async Task RealNtfs_AddDeleteAndSubfolderRenameAreDetectedIncrementally()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string folderA = Directory.CreateDirectory(Path.Combine(rootPath, "FolderA")).FullName;
        string folderB = Directory.CreateDirectory(Path.Combine(rootPath, "FolderB")).FullName;
        string fileA = Path.Combine(folderA, "keep.jpg");
        string fileB = Path.Combine(folderB, "remove.jpg");
        File.WriteAllBytes(fileA, [10, 20, 30]);
        File.WriteAllBytes(fileB, [40, 50, 60]);

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var metadata = new CountingMetadataService();
        var scanner = new LibraryScanner(database, metadata);

        await scanner.ScanRootAsync(root);
        Assert.Equal(2, database.QueryMedia().Count);

        // Make changes while scanner is idle (simulating app closed).
        File.Delete(fileB);
        string addedInA = Path.Combine(folderA, "added.jpg");
        File.WriteAllBytes(addedInA, [70, 80, 90]);
        string nestedDir = Directory.CreateDirectory(Path.Combine(folderB, "Sub2026")).FullName;
        string nestedFile = Path.Combine(nestedDir, "nested.jpg");
        File.WriteAllBytes(nestedFile, [99, 100]);

        metadata.Reset();
        var delta = await scanner.ScanRootAsync(root);
        Assert.True(delta.IndexChanged);
        Assert.Equal(2, delta.AddedOrUpdated);
        Assert.Equal(1, delta.Removed);
        Assert.Equal(2, metadata.ReadCount); // Only addedInA and nestedFile were read; keep.jpg was skipped.

        var paths = database.QueryMedia().Select(item => item.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fileA, paths);
        Assert.Contains(addedInA, paths);
        Assert.Contains(nestedFile, paths);
        Assert.DoesNotContain(fileB, paths);

        // Now rename the nested subfolder and verify USN catches it too.
        string renamedDir = Path.Combine(folderB, "Sub2027");
        Directory.Move(nestedDir, renamedDir);

        var renameDelta = await scanner.ScanRootAsync(root);
        Assert.True(renameDelta.IndexChanged);
        var afterRename = database.QueryMedia().Select(item => item.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.Combine(renamedDir, "nested.jpg"), afterRename);
        Assert.DoesNotContain(nestedFile, afterRename);
    }

    [Fact]
    public async Task RealNtfs_PreservedTimestampSameSizeEditIsDetectedViaUsn()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string photoPath = Path.Combine(rootPath, "preserved.jpg");
        File.WriteAllBytes(photoPath, [1, 2, 3, 4, 5, 6, 7, 8]);
        DateTime originalWriteUtc = File.GetLastWriteTimeUtc(photoPath);

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var metadata = new CountingMetadataService { TagsToReturn = ["Before"] };
        var scanner = new LibraryScanner(database, metadata);

        await scanner.ScanRootAsync(root);
        Assert.Equal(["Before"], Assert.Single(database.QueryMedia()).Tags);

        // Overwrite with the EXACT same byte length and restore the EXACT same LastWriteTimeUtc.
        metadata.TagsToReturn = ["After"];
        metadata.Reset();
        File.WriteAllBytes(photoPath, [8, 7, 6, 5, 4, 3, 2, 1]);
        File.SetLastWriteTimeUtc(photoPath, originalWriteUtc);

        var delta = await scanner.ScanRootAsync(root);
        Assert.Equal(1, delta.AddedOrUpdated);
        Assert.Equal(1, metadata.ReadCount);
        Assert.Equal(["After"], Assert.Single(database.QueryMedia()).Tags);
    }

    [Fact]
    public async Task JournalWrapOrReadFailureFallsBackCleanlyToFullScan()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string firstFile = Path.Combine(rootPath, "a.jpg");
        File.WriteAllBytes(firstFile, [1, 2, 3]);

        var fakeUsn = new FakeUsnJournal();
        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var metadata = new CountingMetadataService();
        var scanner = new LibraryScanner(database, metadata, fakeUsn);

        // Initial scan seeds checkpoint at NextUsn = 100.
        await scanner.ScanRootAsync(root);
        Assert.Equal(100, database.GetRootUsnCheckpoint(root.Id)?.LastUsn);

        // Simulate journal wrap: FirstUsn moved past 100, and a new file appeared on disk.
        string secondFile = Path.Combine(rootPath, "b.jpg");
        File.WriteAllBytes(secondFile, [4, 5, 6]);
        fakeUsn.FirstUsn = 200;
        fakeUsn.NextUsn = 300;

        var afterWrap = await scanner.ScanRootAsync(root);
        Assert.Equal(1, afterWrap.AddedOrUpdated);
        Assert.Equal(2, database.QueryMedia().Count);
        Assert.Equal(300, database.GetRootUsnCheckpoint(root.Id)?.LastUsn);

        // Simulate ReadChanges error (e.g. journal reset mid-read) and another new file.
        string thirdFile = Path.Combine(rootPath, "c.jpg");
        File.WriteAllBytes(thirdFile, [7, 8, 9]);
        fakeUsn.FailReads = true;
        fakeUsn.NextUsn = 400;

        var afterReadError = await scanner.ScanRootAsync(root);
        Assert.Equal(1, afterReadError.AddedOrUpdated);
        Assert.Equal(3, database.QueryMedia().Count);
        Assert.Equal(400, database.GetRootUsnCheckpoint(root.Id)?.LastUsn);
    }

    [Fact]
    public async Task ForceFullScanBypassesUsnDeltaAndRebuildsIndex()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        File.WriteAllBytes(Path.Combine(rootPath, "a.jpg"), [1, 2, 3]);

        var fakeUsn = new FakeUsnJournal();
        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var metadata = new CountingMetadataService();
        var scanner = new LibraryScanner(database, metadata, fakeUsn);

        await scanner.ScanRootAsync(root);

        // Add a file without emitting any fake USN record — only a full scan can see it.
        File.WriteAllBytes(Path.Combine(rootPath, "missed_by_fake_usn.jpg"), [4, 5, 6]);
        var incremental = await scanner.ScanRootAsync(root, forceFullScan: false);
        Assert.False(incremental.IndexChanged);
        Assert.Single(database.QueryMedia());

        var forced = await scanner.ScanRootAsync(root, forceFullScan: true);
        Assert.Equal(1, forced.AddedOrUpdated);
        Assert.Equal(2, database.QueryMedia().Count);
    }

    private sealed class CountingMetadataService : IMetadataService
    {
        private int _readCount;
        public int ReadCount => Volatile.Read(ref _readCount);
        public IReadOnlyList<string> TagsToReturn { get; set; } = [];
        public void Reset() => Interlocked.Exchange(ref _readCount, 0);

        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
        {
            Interlocked.Increment(ref _readCount);
            return new MediaMetadata(TagsToReturn, null, 100, 100, 0);
        }

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified) { }
        public void WriteRating(string filePath, int rating, bool preserveDateModified) { }
    }

    private sealed class FakeUsnJournal : INtfsUsnJournal
    {
        public ulong JournalId { get; set; } = 0x12345678;
        public long FirstUsn { get; set; } = 0;
        public long NextUsn { get; set; } = 100;
        public bool FailReads { get; set; }

        public bool TryQueryVolume(string folderPath, out UsnJournalInfo journalInfo, out string? unavailableReason)
        {
            unavailableReason = null;
            journalInfo = new UsnJournalInfo(@"\\.\FakeNtfs:", JournalId, FirstUsn, NextUsn);
            return true;
        }

        public bool TryGetFileReferenceNumber(string path, bool isDirectory, out ulong fileReferenceNumber)
        {
            fileReferenceNumber = (ulong)(StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(path)) & 0x7FFFFFFF) + 1UL;
            return true;
        }

        public UsnReadResult ReadChanges(string volumeDevicePath, ulong journalId, long startUsn, CancellationToken cancellationToken)
        {
            if (FailReads) return UsnReadResult.Fail("simulated read error");
            return new UsnReadResult(true, NextUsn, [], null);
        }
    }
}
