using TagShelf.Core.Metadata;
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
}
