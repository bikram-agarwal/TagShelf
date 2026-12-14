using TagShelf.Core.Metadata;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class PhotoFinderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _targetDir;
    private readonly string _searchRoot;

    public PhotoFinderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TagShelf_PhotoFinderTests_" + Guid.NewGuid().ToString("N")[..8]);
        _targetDir = Path.Combine(_tempDir, "Target");
        _searchRoot = Path.Combine(_tempDir, "Root");
        Directory.CreateDirectory(_targetDir);
        Directory.CreateDirectory(_searchRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private sealed class StubMetadataService : IMetadataService
    {
        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly) =>
            new([], null, 64, 48, 0, 4);

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified) { }
        public void WriteRating(string filePath, int rating, bool preserveDateModified) { }
    }

    [Fact]
    public async Task FindMatchesAsync_FindsRenamedAndReencodedCopy_RejectsDifferentPhoto()
    {
        var targetPath = Path.Combine(_targetDir, "beach_sunset.jpg");
        var renamedCopyPath = Path.Combine(_searchRoot, "2025", "Vacation", "IMG_9999.png");
        var differentPhotoPath = Path.Combine(_searchRoot, "beach_sunset.jpg");

        Directory.CreateDirectory(Path.GetDirectoryName(renamedCopyPath)!);

        await CreatePatternImageAsync(targetPath, BitmapEncoder.JpegEncoderId, horizontalGradient: true);
        await CreatePatternImageAsync(renamedCopyPath, BitmapEncoder.PngEncoderId, horizontalGradient: true);
        await CreatePatternImageAsync(differentPhotoPath, BitmapEncoder.JpegEncoderId, horizontalGradient: false);

        var service = new PhotoFinderService(new StubMetadataService());
        var summary = await service.FindMatchesAsync(targetPath, _searchRoot);

        var match = Assert.Single(summary.Matches);
        Assert.Equal(Path.GetFullPath(renamedCopyPath), Path.GetFullPath(match.FilePath));
        Assert.True(match.SimilarityPercent >= 93.7);
        Assert.Equal(4, match.Rating);
    }

    [Fact]
    public async Task FindBatchMatchesAsync_UsesSqliteCacheOnRepeatSearch_AndDeduplicatesOverlappingFolders()
    {
        var dbPath = Path.Combine(_tempDir, "cache.db");
        using var db = new LibraryDatabase(dbPath);

        var target1 = Path.Combine(_targetDir, "t1.jpg");
        var target2 = Path.Combine(_targetDir, "t2.jpg");
        var subFolder = Path.Combine(_searchRoot, "Sub");
        Directory.CreateDirectory(subFolder);

        var copy1 = Path.Combine(_searchRoot, "copy1.png");
        var copy2 = Path.Combine(subFolder, "copy2.jpg");

        await CreatePatternImageAsync(target1, BitmapEncoder.JpegEncoderId, horizontalGradient: true);
        await CreatePatternImageAsync(copy1, BitmapEncoder.PngEncoderId, horizontalGradient: true);
        await CreatePatternImageAsync(target2, BitmapEncoder.JpegEncoderId, horizontalGradient: false);
        await CreatePatternImageAsync(copy2, BitmapEncoder.JpegEncoderId, horizontalGradient: false);

        var service = new PhotoFinderService(new StubMetadataService(), db);

        // First search: populates cache, deduplicates _searchRoot and subFolder
        var first = await service.FindBatchMatchesAsync([target1, target2], [_searchRoot, subFolder]);
        Assert.Equal(2, first.ScannedPhotoCount);
        Assert.Equal(0, first.CacheHitCount);
        Assert.Single(first.MatchesByTargetPath[Path.GetFullPath(target1)]);
        Assert.Single(first.MatchesByTargetPath[Path.GetFullPath(target2)]);

        // Second search: hits SQLite cache for all candidate files
        var second = await service.FindBatchMatchesAsync([target1, target2], [_searchRoot]);
        Assert.Equal(2, second.ScannedPhotoCount);
        Assert.Equal(2, second.CacheHitCount);
    }

    private static async Task CreatePatternImageAsync(string path, Guid encoderId, bool horizontalGradient)
    {
        const uint width = 64;
        const uint height = 48;
        byte[] pixels = new byte[width * height * 4];

        for (uint y = 0; y < height; y++)
        {
            for (uint x = 0; x < width; x++)
            {
                byte intensity = horizontalGradient
                    ? (byte)(x * 255 / (width - 1))
                    : (byte)(255 - (x * 255 / (width - 1)));

                uint idx = (y * width + x) * 4;
                pixels[idx] = intensity;
                pixels[idx + 1] = (byte)(intensity / 2);
                pixels[idx + 2] = (byte)(255 - intensity / 3);
                pixels[idx + 3] = 255;
            }
        }

        await using var stream = File.Create(path);
        using var ras = stream.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(encoderId, ras);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            width,
            height,
            96,
            96,
            pixels);
        await encoder.FlushAsync();
    }
}
