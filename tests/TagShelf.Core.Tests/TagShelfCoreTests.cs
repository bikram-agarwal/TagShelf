using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class TagShelfCoreTests : IDisposable
{
    private readonly string _tempDir;

    public TagShelfCoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TagShelf_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task EndToEnd_Scan_AddTag_Rename_Undo_Redo_PersistsInActualFileAndPreservesTimestamp()
    {
        var dbPath = Path.Combine(_tempDir, "library.db");
        var root1 = Path.Combine(_tempDir, "RootLocal");
        var root2 = Path.Combine(_tempDir, "RootOneDrive");
        Directory.CreateDirectory(root1);
        Directory.CreateDirectory(root2);

        var photo1 = Path.Combine(root1, "beach.jpg");
        var photo2 = Path.Combine(root2, "mountain.png");
        await CreateTestImageAsync(photo1, BitmapEncoder.JpegEncoderId);
        await CreateTestImageAsync(photo2, BitmapEncoder.PngEncoderId);

        var originalTimestamp = new DateTime(2024, 8, 12, 14, 20, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(photo1, originalTimestamp);
        File.SetLastWriteTimeUtc(photo2, originalTimestamp);

        var metadataService = new WindowsPropertyMetadataService();
        metadataService.WriteTags(photo1, ["tag1", "Summer"], preserveDateModified: true);

        using var db = new LibraryDatabase(dbPath);
        db.AddRootFolder(root1);
        db.AddRootFolder(root2);

        var scanner = new LibraryScanner(db, metadataService);
        await scanner.ScanAllRootsAsync();

        var (total, untagged) = db.GetLibraryCounts();
        Assert.Equal(2, total);
        Assert.Equal(1, untagged);

        var tags = db.GetAllTagSummaries();
        Assert.Contains(tags, summary => summary.Name == "tag1" && summary.FileCount == 1);
        Assert.Contains(tags, summary => summary.Name == "Summer" && summary.FileCount == 1);

        var editService = new TagEditService(db, metadataService, () => true);

        // Rename tag1 -> tag2 globally
        var renameResult = await editService.RenameTagGloballyAsync("tag1", "tag2");
        Assert.Equal(1, renameResult.SucceededCount);
        Assert.Empty(renameResult.Failures);

        // Verify actual file on disk has tag2, not tag1, and timestamp was preserved
        var diskAfterRename = metadataService.ReadMetadata(photo1, isCloudOnly: false);
        Assert.Contains("tag2", diskAfterRename.Tags);
        Assert.DoesNotContain("tag1", diskAfterRename.Tags);
        Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(photo1));

        // Undo should restore tag1 in the actual file on disk
        Assert.True(editService.CanUndo);
        var undoResult = await editService.UndoAsync();
        Assert.Equal(1, undoResult.SucceededCount);
        var diskAfterUndo = metadataService.ReadMetadata(photo1, isCloudOnly: false);
        Assert.Contains("tag1", diskAfterUndo.Tags);
        Assert.DoesNotContain("tag2", diskAfterUndo.Tags);

        // Redo should re-apply tag2 in the actual file on disk
        Assert.True(editService.CanRedo);
        var redoResult = await editService.RedoAsync();
        Assert.Equal(1, redoResult.SucceededCount);
        var diskAfterRedo = metadataService.ReadMetadata(photo1, isCloudOnly: false);
        Assert.Contains("tag2", diskAfterRedo.Tags);
        Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(photo1));

        // Rating write + Undo + Explorer-compatible System.Rating persistence
        var queried = db.QueryMedia(requiredTags: ["tag2"]);
        var ratingResult = await editService.SetRatingAsync(queried, 5);
        Assert.Equal(1, ratingResult.SucceededCount);
        Assert.Equal(5, metadataService.ReadMetadata(photo1, isCloudOnly: false).Rating);
        Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(photo1));

        await editService.UndoAsync();
        Assert.Equal(0, metadataService.ReadMetadata(photo1, isCloudOnly: false).Rating);

        // File rename updates disk & SQLite cleanly
        var fileOps = new FileOperationsService(db);
        var renamedPath = fileOps.RenameFile(photo1, "sunset_beach.jpg");
        Assert.True(File.Exists(renamedPath));
        Assert.False(File.Exists(photo1));
        Assert.Single(db.QueryMedia(folderFilter: root1, includeSubfolders: false));

        // Adding a parent root absorbs existing child roots without duplicating or losing files
        var parentRoot = db.AddRootFolder(_tempDir);
        var allRoots = db.GetRootFolders();
        Assert.Single(allRoots);
        Assert.Equal(parentRoot.Id, allRoots[0].Id);
        Assert.Equal(2, allRoots[0].FileCount);
    }

    [Fact]
    public async Task NativeXmpMetadataService_RoundTripsTagsAndRating_OnPngAndWebp()
    {
        var nativeXmp = new NativeXmpMetadataService();

        // 1. Real PNG via BitmapEncoder
        var pngPath = Path.Combine(_tempDir, "sample.png");
        await CreateTestImageAsync(pngPath, BitmapEncoder.PngEncoderId);
        var originalPngMtime = new DateTime(2024, 5, 10, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(pngPath, originalPngMtime);

        nativeXmp.WriteTags(pngPath, new[] { "Sunset", "Landscape" }, preserveDateModified: true);
        nativeXmp.WriteRating(pngPath, 4, preserveDateModified: true);

        Assert.Equal(originalPngMtime, File.GetLastWriteTimeUtc(pngPath));
        Assert.True(nativeXmp.TryReadXmpMetadata(pngPath, out var pngTags, out var pngRating));
        Assert.Equal(new[] { "Sunset", "Landscape" }, pngTags);
        Assert.Equal(4, pngRating);

        // Overwrite tags & clear rating
        nativeXmp.WriteTags(pngPath, new[] { "Night" }, preserveDateModified: true);
        nativeXmp.WriteRating(pngPath, 0, preserveDateModified: true);
        Assert.True(nativeXmp.TryReadXmpMetadata(pngPath, out var pngTags2, out var pngRating2));
        Assert.Equal(new[] { "Night" }, pngTags2);
        Assert.Equal(0, pngRating2);

        // 2. Minimal valid VP8L 1x1 WebP file
        var webpPath = Path.Combine(_tempDir, "sample.webp");
        byte[] minimalWebp =
        [
            0x52, 0x49, 0x46, 0x46, // RIFF
            0x1A, 0x00, 0x00, 0x00, // size = 26
            0x57, 0x45, 0x42, 0x50, // WEBP
            0x56, 0x50, 0x38, 0x4C, // VP8L
            0x0D, 0x00, 0x00, 0x00, // chunk size = 13
            0x2F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x07, 0x10, 0x11, 0x11, 0x88, 0x88, 0xFE, 0x00
        ];
        File.WriteAllBytes(webpPath, minimalWebp);

        nativeXmp.WriteTags(webpPath, new[] { "WebPTest", "Family" }, preserveDateModified: true);
        nativeXmp.WriteRating(webpPath, 5, preserveDateModified: true);

        Assert.True(nativeXmp.TryReadXmpMetadata(webpPath, out var webpTags, out var webpRating));
        Assert.Equal(new[] { "WebPTest", "Family" }, webpTags);
        Assert.Equal(5, webpRating);
    }

    [Fact]
    public void Settings_RoundTripsLastNavigationSortGroupAndSidebarState()
    {
        var dbPath = Path.Combine(_tempDir, "settings_roundtrip.db");
        using var db = new LibraryDatabase(dbPath);

        var saved = new TagShelf.Core.Models.AppSettings
        {
            RememberLastSession = false,
            AppTheme = 2,
            BackdropMode = 2,
            LayoutStyle = 3,
            ThumbnailScaling = 0,
            CardPrimaryLabel = 4,
            CardSecondaryLabel = 8,
            HoverLabel = 9,
            LastViewMode = 2,
            LastSelectedTags = "Vacation\u001FSunset",
            LastSelectedFolderPath = @"C:\Photos\2025",
            LastSelectedRating = 4,
            KindFilterIndex = 2,
            SortOrderIndex = 5,
            SortDescending = true,
            GroupByMode = 6,
            TagSortOrderIndex = 1,
            TagsSectionExpanded = false,
            FoldersSectionExpanded = false,
            RatingsSectionExpanded = false
        };

        db.SaveSettings(saved);
        var loaded = db.LoadSettings();

        Assert.False(loaded.RememberLastSession);
        Assert.Equal(2, loaded.AppTheme);
        Assert.Equal(2, loaded.BackdropMode);
        Assert.Equal(3, loaded.LayoutStyle);
        Assert.Equal(0, loaded.ThumbnailScaling);
        Assert.Equal(4, loaded.CardPrimaryLabel);
        Assert.Equal(8, loaded.CardSecondaryLabel);
        Assert.Equal(9, loaded.HoverLabel);
        Assert.Equal(2, loaded.LastViewMode);
        Assert.Equal("Vacation\u001FSunset", loaded.LastSelectedTags);
        Assert.Equal(@"C:\Photos\2025", loaded.LastSelectedFolderPath);
        Assert.Equal(4, loaded.LastSelectedRating);
        Assert.Equal(2, loaded.KindFilterIndex);
        Assert.Equal(5, loaded.SortOrderIndex);
        Assert.True(loaded.SortDescending);
        Assert.Equal(6, loaded.GroupByMode);
        Assert.Equal(1, loaded.TagSortOrderIndex);
        Assert.False(loaded.TagsSectionExpanded);
        Assert.False(loaded.FoldersSectionExpanded);
        Assert.False(loaded.RatingsSectionExpanded);
    }

    [Fact]
    public async Task Scan_WhenRootIsRemovedMidScan_StopsQuietlyInsteadOfThrowing()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "removed_midscan.db"));
        var rootDir = Path.Combine(_tempDir, "MidScanRoot");
        Directory.CreateDirectory(rootDir);
        for (int index = 0; index < 250; index++)   // more than one 200-row batch
        {
            File.WriteAllBytes(Path.Combine(rootDir, $"p{index:D3}.jpg"), [1]);
        }

        var root = db.AddRootFolder(rootDir);
        bool removed = false;
        var metadata = new StubMetadataService
        {
            OnRead = _ =>
            {
                if (removed) return;
                removed = true;
                db.RemoveRootFolder(root.Id);   // the user clicks "Remove" while the scan is running
            }
        };

        await new LibraryScanner(db, metadata).ScanRootAsync(root);   // used to throw a foreign-key SqliteException

        Assert.Equal(0, db.GetLibraryCounts().TotalCount);
        Assert.Empty(db.GetRootFolders());
    }

    [Fact]
    public async Task Scan_LeavesOutFilesThatAreLocked_AndIndexesThemOnTheNextScan()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "locked.db"));
        var rootDir = Path.Combine(_tempDir, "LockedRoot");
        Directory.CreateDirectory(rootDir);
        File.WriteAllBytes(Path.Combine(rootDir, "ok.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(rootDir, "busy.jpg"), [1]);
        db.AddRootFolder(rootDir);

        bool busy = true;
        var metadata = new StubMetadataService
        {
            OnRead = path =>
            {
                if (busy && Path.GetFileName(path) == "busy.jpg")
                {
                    throw new FileInUseException(path, unchecked((int)0x80070020));
                }
            }
        };
        var scanner = new LibraryScanner(db, metadata);

        await scanner.ScanAllRootsAsync();
        Assert.Equal(["ok.jpg"], db.QueryMedia().Select(item => item.FileName).ToArray());   // not stored as a blank 0x0 entry

        busy = false;
        await scanner.ScanAllRootsAsync();
        Assert.Equal(["busy.jpg", "ok.jpg"], db.QueryMedia().Select(item => item.FileName).ToArray());
    }

    [Fact]
    public async Task SyncFolder_FollowsAFolderThatWasRenamed_AndIgnoresAMissingRoot()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "sync_folder.db"));
        var rootDir = Path.Combine(_tempDir, "SyncRoot");
        var tripDir = Path.Combine(rootDir, "trip");
        Directory.CreateDirectory(tripDir);
        File.WriteAllBytes(Path.Combine(tripDir, "a.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(rootDir, "keep.jpg"), [1]);

        var root = db.AddRootFolder(rootDir);
        var scanner = new LibraryScanner(db, new StubMetadataService());
        await scanner.ScanAllRootsAsync();
        Assert.Equal(2, db.GetLibraryCounts().TotalCount);

        // Renaming a folder in Explorer raises one event for the folder and none for the files inside it.
        var movedDir = Path.Combine(rootDir, "moved");
        Directory.Move(tripDir, movedDir);
        scanner.SyncFolder(root.Id, tripDir);    // old name: its rows must go
        scanner.SyncFolder(root.Id, movedDir);   // new name: its files must appear

        var paths = db.QueryMedia().Select(item => item.FilePath).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(
            [Path.Combine(rootDir, "keep.jpg"), Path.Combine(movedDir, "a.jpg")],
            paths,
            StringComparer.OrdinalIgnoreCase);

        // A root whose folder is missing (an unplugged drive) must never be emptied by a folder event.
        var goneDir = rootDir + "_gone";
        Directory.Move(rootDir, goneDir);
        scanner.SyncFolder(root.Id, movedDir);
        Assert.Equal(2, db.GetLibraryCounts().TotalCount);
    }

    [Fact]
    public void DeleteMediaUnderFolder_RemovesOnlyThatFolderAndItsSubfolders()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "subtree.db"));
        var rootDir = Path.Combine(_tempDir, "SubtreeRoot");
        Directory.CreateDirectory(rootDir);
        var root = db.AddRootFolder(rootDir);

        db.UpsertMediaBatch(
        [
            NewItem(root.Id, Path.Combine(rootDir, "Photos", "a.jpg")),
            NewItem(root.Id, Path.Combine(rootDir, "photos", "sub", "c.jpg")),
            NewItem(root.Id, Path.Combine(rootDir, "Photos2", "b.jpg")),     // shares the prefix, is a different folder
            NewItem(root.Id, Path.Combine(rootDir, "top.jpg"))
        ]);

        int deleted = db.DeleteMediaUnderFolder(Path.Combine(rootDir, "PHOTOS"));

        Assert.Equal(2, deleted);
        Assert.Equal(
            ["b.jpg", "top.jpg"],
            db.QueryMedia().Select(item => item.FileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [Fact]
    public void Tags_ThatDifferOnlyByNonAsciiCase_AreOneTagToTheApp()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "unicode_tags.db"));
        var rootDir = Path.Combine(_tempDir, "UnicodeRoot");
        Directory.CreateDirectory(rootDir);
        var root = db.AddRootFolder(rootDir);

        db.UpsertMediaBatch(
        [
            NewItem(root.Id, Path.Combine(rootDir, "one.jpg"), "Élodie"),
            NewItem(root.Id, Path.Combine(rootDir, "two.jpg"), "élodie"),
            NewItem(root.Id, Path.Combine(rootDir, "three.jpg"), "élodie")
        ]);

        // Premise: SQLite's NOCASE does not fold É/é, so the two spellings really are stored as separate tags.
        var stored = db.QueryMedia().ToDictionary(item => item.FileName, item => item.Tags.Single());
        Assert.Equal("Élodie", stored["one.jpg"]);
        Assert.Equal("élodie", stored["two.jpg"]);

        // The sidebar list used to contain both and then threw when it was turned into a case-insensitive dictionary.
        var summary = Assert.Single(db.GetAllTagSummaries());
        Assert.Equal("élodie", summary.Name);   // the more-used spelling
        Assert.Equal(3, summary.FileCount);

        // Filtering by either spelling finds every file.
        Assert.Equal(3, db.QueryMedia(requiredTags: ["Élodie"]).Count);
        Assert.Equal(3, db.QueryMedia(requiredTags: ["élodie"]).Count);
    }

    [Fact]
    public void ExcludedTags_KeepOnlyFilesWithoutAnySpellingOfThem()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "excluded_tags.db"));
        var rootDir = Path.Combine(_tempDir, "ExcludedRoot");
        Directory.CreateDirectory(rootDir);
        var root = db.AddRootFolder(rootDir);

        db.UpsertMediaBatch(
        [
            NewItem(root.Id, Path.Combine(rootDir, "beach-only.jpg"), "beach"),
            NewItem(root.Id, Path.Combine(rootDir, "beach-and-night.jpg"), "beach", "night"),
            NewItem(root.Id, Path.Combine(rootDir, "night-only.jpg"), "night"),
            NewItem(root.Id, Path.Combine(rootDir, "beach-and-capital.jpg"), "beach", "Night")
        ]);

        var withoutNight = db.QueryMedia(requiredTags: ["beach"], excludedTags: ["NIGHT"])
            .Select(item => item.FileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(["beach-only.jpg"], withoutNight);

        Assert.Single(db.QueryMedia(excludedTags: ["night"]));
        Assert.Equal(4, db.QueryMedia(excludedTags: ["no-such-tag"]).Count);
    }

    [Fact]
    public async Task Undo_WhenNothingCouldBeReverted_KeepsTheActionAvailable()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "undo_keep.db"));
        var rootDir = Path.Combine(_tempDir, "UndoRoot");
        Directory.CreateDirectory(rootDir);
        File.WriteAllBytes(Path.Combine(rootDir, "a.jpg"), [1]);
        db.AddRootFolder(rootDir);

        var metadata = new StubMetadataService();
        await new LibraryScanner(db, metadata).ScanAllRootsAsync();
        var editService = new TagEditService(db, metadata, () => true);

        var added = await editService.AddTagAsync(db.QueryMedia(), "beach");
        Assert.Equal(1, added.SucceededCount);

        metadata.FailWrites = true;
        var failedUndo = await editService.UndoAsync();
        Assert.Equal(0, failedUndo.SucceededCount);
        Assert.True(editService.CanUndo);     // used to be lost: popped and never put back
        Assert.False(editService.CanRedo);

        metadata.FailWrites = false;
        var retried = await editService.UndoAsync();
        Assert.Equal(1, retried.SucceededCount);
        Assert.True(editService.CanRedo);
    }

    [Fact]
    public void MediaOrdering_PutsItemsInTheSameOrderAsTheDatabaseQuery()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "ordering.db"));
        var rootDir = Path.Combine(_tempDir, "OrderingRoot");
        Directory.CreateDirectory(rootDir);
        var root = db.AddRootFolder(rootDir);

        var baseTime = new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        MediaItem Make(string name, long size, int modifiedDays, int createdDays, int width, int height, double seconds, string? subfolder = null) => new()
        {
            RootFolderId = root.Id,
            FilePath = Path.Combine(rootDir, subfolder ?? string.Empty, name),
            FileName = name,
            Extension = Path.GetExtension(name),
            Kind = MediaKind.Photo,
            FileSizeBytes = size,
            LastWriteTimeUtc = baseTime.AddDays(modifiedDays),
            CreationTimeUtc = createdDays < 0 ? default : baseTime.AddDays(createdDays),   // < 0: file has no creation time
            Width = width,
            Height = height,
            DurationSeconds = seconds
        };

        // Ties on every field, mixed case, and non-ASCII names in different folders.
        db.UpsertMediaBatch(
        [
            Make("b.jpg", 500, 3, 1, 100, 100, 0),
            Make("A.jpg", 500, 3, -1, 200, 50, 0),
            Make("a2.jpg", 100, 1, 2, 100, 100, 5),
            Make("B2.jpg", 100, 9, -1, 10, 10, 5),
            Make("_x.jpg", 900, 1, 1, 640, 480, 12.5),
            Make("Z.jpg", 900, 9, 4, 640, 480, 12.5),
            Make("é.jpg", 300, 5, 5, 1, 1, 1),
            Make("É.jpg", 300, 5, 5, 1, 1, 1, "nested"),
            Make("c.jpg", 1, 0, 0, 0, 0, 0)
        ]);

        var random = new Random(7);
        foreach (MediaSortField field in Enum.GetValues<MediaSortField>())
        {
            foreach (bool descending in new[] { false, true })
            {
                var fromDatabase = db.QueryMedia(sortField: field, sortDescending: descending).Select(item => item.FileName).ToArray();

                var scrambled = db.QueryMedia().OrderBy(_ => random.Next()).ToList();
                var inMemory = scrambled.OrderBy(item => item, MediaOrdering.CreateComparer(field, descending)).Select(item => item.FileName).ToArray();

                Assert.True(fromDatabase.SequenceEqual(inMemory),
                    $"{field} {(descending ? "descending" : "ascending")}: database gave [{string.Join(", ", fromDatabase)}] but MediaOrdering gave [{string.Join(", ", inMemory)}]");
            }
        }
    }

    [Fact]
    public void SortByName_UsesNaturalNumericalOrder()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "natural_sort.db"));
        var rootDir = Path.Combine(_tempDir, "NaturalSortRoot");
        Directory.CreateDirectory(rootDir);
        var root = db.AddRootFolder(rootDir);

        db.UpsertMediaBatch(
        [
            NewItem(root.Id, Path.Combine(rootDir, "Name (60).jpg")),
            NewItem(root.Id, Path.Combine(rootDir, "Name (59).jpg")),
            NewItem(root.Id, Path.Combine(rootDir, "Name (6).jpg")),
            NewItem(root.Id, Path.Combine(rootDir, "Name (100).jpg")),
            NewItem(root.Id, Path.Combine(rootDir, "Name (2).jpg"))
        ]);

        string[] expectedAsc = ["Name (2).jpg", "Name (6).jpg", "Name (59).jpg", "Name (60).jpg", "Name (100).jpg"];
        string[] expectedDesc = expectedAsc.Reverse().ToArray();

        var dbAsc = db.QueryMedia(sortField: MediaSortField.Name, sortDescending: false).Select(item => item.FileName).ToArray();
        var dbDesc = db.QueryMedia(sortField: MediaSortField.Name, sortDescending: true).Select(item => item.FileName).ToArray();
        var memAsc = db.QueryMedia().OrderBy(item => item, MediaOrdering.CreateComparer(MediaSortField.Name, false)).Select(item => item.FileName).ToArray();
        var memDesc = db.QueryMedia().OrderBy(item => item, MediaOrdering.CreateComparer(MediaSortField.Name, true)).Select(item => item.FileName).ToArray();

        Assert.Equal(expectedAsc, dbAsc);
        Assert.Equal(expectedDesc, dbDesc);
        Assert.Equal(expectedAsc, memAsc);
        Assert.Equal(expectedDesc, memDesc);
    }

    [Fact]
    public void FileOperations_TryParseRecycleInfoFile_ParsesV2Header()
    {
        string infoPath = Path.Combine(_tempDir, "$ITEST01.jpg");
        string expectedOriginal = @"D:\Photos\Holiday\Name (6).jpg";
        DateTime expectedTime = new(2026, 6, 15, 10, 30, 0, DateTimeKind.Utc);
        byte[] pathBytes = System.Text.Encoding.Unicode.GetBytes(expectedOriginal + "\0");

        using (var stream = File.Create(infoPath))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(2L);                                 // version 2 (Windows 10/11)
            writer.Write(12345L);                             // original file size
            writer.Write(expectedTime.ToFileTimeUtc());       // deletion timestamp
            writer.Write(expectedOriginal.Length + 1);        // char count including null terminator
            writer.Write(pathBytes);
        }

        bool parsed = FileOperationsService.TryParseRecycleInfoFile(infoPath, out string originalPath, out DateTime deletedUtc);

        Assert.True(parsed);
        Assert.Equal(expectedOriginal, originalPath);
        Assert.Equal(expectedTime, deletedUtc);
    }

    [Fact]
    public void FileOperations_RecyclesAndRestoresOrLeavesTheFileInPlace()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "recycle_undo.db"));
        var rootDir = Path.Combine(_tempDir, "RecycleRoot");
        Directory.CreateDirectory(rootDir);
        var root = db.AddRootFolder(rootDir);

        string filePath = Path.Combine(rootDir, "restore_me.jpg");
        byte[] payload = [0xFF, 0xD8, 0xFF, 0xE0, 0x11, 0x22, 0x33];
        File.WriteAllBytes(filePath, payload);

        var item = NewItem(root.Id, filePath, "vacation");
        item.Rating = 4;
        db.UpsertMediaBatch([item]);

        var ops = new FileOperationsService(db);
        var deleted = ops.DeleteToRecycleBinWithRecords([item]);

        if (deleted.RemovedCount == 0)
        {
            // Unattended Windows workers may have no usable Recycle Bin for the fixture's volume.
            Assert.Empty(deleted.Undoable);
            Assert.Single(deleted.Failures);
            Assert.Equal(payload, File.ReadAllBytes(filePath));
            Assert.Single(db.QueryMedia());
            return;
        }

        Assert.Empty(deleted.Failures);
        Assert.Single(deleted.Undoable);
        Assert.False(File.Exists(filePath));
        Assert.Empty(db.QueryMedia());

        var restored = ops.RestoreFromRecycleBin(deleted.Undoable);

        Assert.Empty(restored.Failures);
        Assert.Single(restored.Restored);
        Assert.True(File.Exists(filePath));
        Assert.Equal(payload, File.ReadAllBytes(filePath));
        var restoredItem = Assert.Single(db.QueryMedia());
        Assert.Equal(4, restoredItem.Rating);
        Assert.Contains("vacation", restoredItem.Tags);
    }

    [Fact]
    public void ReorderInPlace_ReachesTheTargetOrder_ByMovingOnlyTheDisplacedItems()
    {
        // Whatever the starting order, the list ends up sorted and nothing is lost or duplicated.
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            int count = random.Next(0, 70);
            var values = Enumerable.Range(0, count).OrderBy(_ => random.Next()).ToList();

            ListOrdering.ReorderInPlace(values, value => value);

            Assert.Equal(Enumerable.Range(0, count), values);
        }

        // One item whose rank changed costs one remove and one insert, however far it travels.
        var items = new System.Collections.ObjectModel.ObservableCollection<int>(Enumerable.Range(0, 1000));
        int events = 0;
        items.CollectionChanged += (_, _) => events++;

        ListOrdering.ReorderInPlace(items, value => value == 10 ? 5000 : value);   // 10 now belongs at the very end
        Assert.Equal(2, events);
        Assert.Equal(10, items[^1]);
        Assert.Equal(11, items[10]);

        ListOrdering.ReorderInPlace(items, value => value == 10 ? 5000 : value);   // already in order: no events at all
        Assert.Equal(2, events);

        // A block that all moved together is also a handful of events, not one per item.
        var block = new System.Collections.ObjectModel.ObservableCollection<int>(Enumerable.Range(0, 1000));
        events = 0;
        block.CollectionChanged += (_, _) => events++;
        ListOrdering.ReorderInPlace(block, value => value < 3 ? value + 2000 : value);   // 0,1,2 now belong at the end
        Assert.Equal(6, events);
        Assert.Equal([0, 1, 2], block.Skip(997).ToArray());

        // Equal ranks must neither hang nor drop items.
        var ties = new List<int> { 3, 1, 3, 2, 1, 3 };
        ListOrdering.ReorderInPlace(ties, value => value);
        Assert.Equal([1, 1, 2, 3, 3, 3], ties);
    }

    [Fact]
    public async Task Edit_ReportsTheSizeAndModifiedTimeTheFileHasAfterTheWrite()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "stamp.db"));
        var rootDir = Path.Combine(_tempDir, "StampRoot");
        Directory.CreateDirectory(rootDir);
        var filePath = Path.Combine(rootDir, "a.jpg");
        File.WriteAllBytes(filePath, new byte[10]);
        db.AddRootFolder(rootDir);

        // Writing metadata grows the file (and, with "preserve date modified" off, touches it) — mimic that.
        var metadata = new StubMetadataService
        {
            OnWrite = path =>
            {
                File.WriteAllBytes(path, new byte[250]);
                File.SetLastWriteTimeUtc(path, new DateTime(2031, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            }
        };
        await new LibraryScanner(db, metadata).ScanAllRootsAsync();
        var editService = new TagEditService(db, metadata, () => false);

        var rated = await editService.SetRatingAsync(db.QueryMedia(), 4);
        Assert.Equal(1, rated.SucceededCount);

        var stamp = Assert.Contains(filePath.ToUpperInvariant(), rated.UpdatedFiles!);   // keyed case-insensitively, like paths
        Assert.Equal(250, stamp.SizeBytes);
        Assert.Equal(new DateTime(2031, 1, 2, 3, 4, 5, DateTimeKind.Utc), stamp.LastWriteTimeUtc);

        // ...and it is exactly what the index now holds, so a re-query would agree with the in-memory item.
        var stored = Assert.Single(db.QueryMedia());
        Assert.Equal(stamp.SizeBytes, stored.FileSizeBytes);
        Assert.Equal(stamp.LastWriteTimeUtc, stored.LastWriteTimeUtc);

        // Tag edits and undo report it too; a failed write reports nothing for that file.
        var tagged = await editService.AddTagAsync(db.QueryMedia(), "beach");
        Assert.Contains(filePath, tagged.UpdatedFiles!);

        metadata.FailWrites = true;
        var failed = await editService.UndoAsync();
        Assert.Equal(0, failed.SucceededCount);
        Assert.Empty(failed.UpdatedFiles!);
    }

    [Fact]
    public async Task Edit_OfAnOnlineOnlyFile_ReportsItAsLocalAfterTheWrite_AndTheIndexAgrees()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "cloud.db"));
        var rootDir = Path.Combine(_tempDir, "CloudRoot");
        Directory.CreateDirectory(rootDir);
        var filePath = Path.Combine(rootDir, "a.jpg");
        File.WriteAllBytes(filePath, new byte[10]);
        db.AddRootFolder(rootDir);

        var metadata = new StubMetadataService();
        await new LibraryScanner(db, metadata).ScanAllRootsAsync();

        // The index says the file is an online-only placeholder (as a scan of a OneDrive "free up space" file would).
        var indexed = Assert.Single(db.QueryMedia());
        indexed.IsCloudOnly = true;
        db.UpsertMediaBatch([indexed]);
        Assert.True(Assert.Single(db.QueryMedia()).IsCloudOnly);

        // Writing to the file hydrates it. The result must say so, and so must the index — not just assume it.
        var editService = new TagEditService(db, metadata, () => true);
        var rated = await editService.SetRatingAsync(db.QueryMedia(), 5);
        Assert.False(Assert.Contains(filePath, rated.UpdatedFiles!).IsCloudOnly);
        Assert.False(Assert.Single(db.QueryMedia()).IsCloudOnly);

        // The flag is stored as given, in both directions.
        db.UpdateFileRating(filePath, 2, 10, DateTime.UtcNow, isCloudOnly: true);
        Assert.True(Assert.Single(db.QueryMedia()).IsCloudOnly);
        db.UpdateFileTags(filePath, ["beach"], 10, DateTime.UtcNow, isCloudOnly: false);
        Assert.False(Assert.Single(db.QueryMedia()).IsCloudOnly);
    }

    private static MediaItem NewItem(long rootId, string filePath, params string[] tags) => new()
    {
        RootFolderId = rootId,
        FilePath = filePath,
        FileName = Path.GetFileName(filePath),
        Extension = Path.GetExtension(filePath).ToLowerInvariant(),
        Kind = MediaKind.Photo,
        FileSizeBytes = 1,
        CreationTimeUtc = DateTime.UtcNow,
        LastWriteTimeUtc = DateTime.UtcNow,
        Tags = tags.ToList()
    };

    /// <summary>Metadata service that touches no files, so tests can script reads and failing writes.</summary>
    private sealed class StubMetadataService : IMetadataService
    {
        public Action<string>? OnRead { get; set; }
        public bool FailWrites { get; set; }
        public Action<string>? OnWrite { get; set; }

        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
        {
            OnRead?.Invoke(filePath);
            return new MediaMetadata([], null, 16, 16, 0);
        }

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
        {
            if (FailWrites) throw new IOException("write failed");
            OnWrite?.Invoke(filePath);
        }

        public void WriteRating(string filePath, int rating, bool preserveDateModified)
        {
            if (FailWrites) throw new IOException("write failed");
            OnWrite?.Invoke(filePath);
        }
    }

    private static async Task CreateTestImageAsync(string path, Guid encoderId)
    {
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting);
        using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(encoderId, stream);
        byte[] pixels = new byte[16 * 16 * 4];
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, 16, 16, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    [Fact]
    public void NativeXmp_RepairsMultiRootJpegXmpAndPreservesTags()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"TagShelf_MultiXmp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string jpgPath = Path.Combine(tempDir, "multi_xmp.jpg");
            string packet1 =
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" +
                "<dc:subject><rdf:Bag><rdf:li>alpha</rdf:li></rdf:Bag></dc:subject>" +
                "</rdf:Description></rdf:RDF></x:xmpmeta>";
            string packet2 =
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" +
                "<dc:subject><rdf:Bag><rdf:li>beta</rdf:li></rdf:Bag></dc:subject>" +
                "</rdf:Description></rdf:RDF></x:xmpmeta>";

            byte[] xmpHeader = System.Text.Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
            byte[] xmpBody = System.Text.Encoding.UTF8.GetBytes(packet1 + packet2);
            int app1Len = 2 + xmpHeader.Length + xmpBody.Length;

            using (var stream = File.Create(jpgPath))
            {
                stream.Write([0xFF, 0xD8, 0xFF, 0xE1, (byte)(app1Len >> 8), (byte)(app1Len & 0xFF)]);
                stream.Write(xmpHeader);
                stream.Write(xmpBody);
                stream.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0xFF, 0xD9]);
            }

            var (issueBefore, _) = MediaFileHealthService.Inspect(jpgPath, isCloudOnly: false);
            Assert.Equal(MediaFileIssue.MalformedJpegXmp, issueBefore);

            var service = new NativeXmpMetadataService();
            Assert.True(service.TryReadXmpMetadata(jpgPath, out var readTags, out _));
            Assert.Contains("alpha", readTags);
            Assert.Contains("beta", readTags);

            service.WriteTags(jpgPath, ["alpha", "beta", "gamma"], preserveDateModified: false);

            var (issueAfter, _) = MediaFileHealthService.Inspect(jpgPath, isCloudOnly: false);
            Assert.Equal(MediaFileIssue.None, issueAfter);

            Assert.True(service.TryReadXmpMetadata(jpgPath, out var updatedTags, out _));
            Assert.Contains("gamma", updatedTags);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MediaFileHealthService_DetectsFragmentedMp4AndWrongExtension()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"TagShelf_Health_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Fragmented MP4: ftyp + moov(mvex)
            string fmp4Path = Path.Combine(tempDir, "frag.mp4");
            using (var stream = File.Create(fmp4Path))
            {
                // ftyp (16 bytes)
                stream.Write([0x00, 0x00, 0x00, 0x10, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                              (byte)'i', (byte)'s', (byte)'o', (byte)'5', 0, 0, 0, 0]);
                // moov (16 bytes) containing mvex (8 bytes)
                stream.Write([0x00, 0x00, 0x00, 0x10, (byte)'m', (byte)'o', (byte)'o', (byte)'v',
                              0x00, 0x00, 0x00, 0x08, (byte)'m', (byte)'v', (byte)'e', (byte)'x']);
            }

            var (fmp4Issue, _) = MediaFileHealthService.Inspect(fmp4Path, isCloudOnly: false);
            Assert.Equal(MediaFileIssue.FragmentedMp4, fmp4Issue);
            Assert.Equal(MediaFileIssue.None, MediaFileHealthService.Inspect(fmp4Path, isCloudOnly: true).Issue);

            // WebM saved as .mp4
            string webmAsMp4Path = Path.Combine(tempDir, "wrong.mp4");
            File.WriteAllBytes(webmAsMp4Path, [0x1A, 0x45, 0xDF, 0xA3, 0x87, 0x42, 0x82, 0x84, (byte)'w', (byte)'e', (byte)'b', (byte)'m']);
            var (wrongExtIssue, _) = MediaFileHealthService.Inspect(webmAsMp4Path, isCloudOnly: false);
            Assert.Equal(MediaFileIssue.WrongExtension, wrongExtIssue);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
