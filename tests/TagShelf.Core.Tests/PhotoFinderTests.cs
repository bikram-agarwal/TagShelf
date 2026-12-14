using Microsoft.Data.Sqlite;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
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

    [Fact]
    public async Task WarmSearchEnumeratesInputsOffTheCallingThread()
    {
        string target = Path.Combine(_targetDir, "target.png");
        string matchPath = Path.Combine(_searchRoot, "match.png");
        await CreatePatternImageAsync(target, BitmapEncoder.PngEncoderId, horizontalGradient: true);
        await CreatePatternImageAsync(matchPath, BitmapEncoder.PngEncoderId, horizontalGradient: true);
        using var database = new LibraryDatabase(Path.Combine(_tempDir, "off-thread.db"));
        var finder = new PhotoFinderService(new StubMetadataService(), database);
        await finder.FindBatchMatchesAsync([target], [_searchRoot]);

        int callerThread = 0;
        int searchThread = 0;
        var submitted = new TaskCompletionSource<Task<PhotoBatchFindSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var folders = new ObservedFolderList(_searchRoot, () => searchThread = Environment.CurrentManagedThreadId);
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            try { submitted.SetResult(finder.FindBatchMatchesAsync([target], folders)); }
            catch (Exception ex) { submitted.SetException(ex); }
        }) { IsBackground = true };

        caller.Start();
        var search = await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await search.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEqual(0, searchThread);
        Assert.NotEqual(callerThread, searchThread);
        Assert.Equal(matchPath, Assert.Single(result.MatchesByTargetPath[target]).FilePath);
        Assert.Equal(1, result.CacheHitCount);
    }

    [Fact]
    public void HashCacheLoadsOnlyRequestedPathsAcrossBatches()
    {
        using var database = new LibraryDatabase(Path.Combine(_tempDir, "scoped.db"));
        var first = new CachedPhotoHash(Path.Combine(_targetDir, "target %_.jpg"), 12, 34, 16, 25, 77);
        var last = new CachedPhotoHash(Path.Combine(_searchRoot, "match.png"), 20, 35, 19, 30, 83);
        var unrelated = new CachedPhotoHash(Path.Combine(_targetDir, "target ab.jpg"), 5, 16, 32, 48, 95);
        database.UpsertPhotoHashes([first, unrelated, last]);

        var scope = new[] { first.FilePath.ToUpperInvariant() }
            .Concat(Enumerable.Range(0, 700).Select(index => Path.Combine(_searchRoot, $"unknown_{index}.jpg")))
            .Append(last.FilePath);
        var found = database.LoadPhotoHashes(scope);

        Assert.Equal(2, found.Count);
        Assert.Equal(first, found[first.FilePath]);
        Assert.Equal(last, found[last.FilePath]);
        Assert.DoesNotContain(unrelated.FilePath, found.Keys);
        Assert.Empty(database.LoadPhotoHashes([]));
    }

    private sealed class ObservedFolderList(string folder, Action onRead) : IReadOnlyList<string>
    {
        public int Count
        {
            get
            {
                onRead();
                return 1;
            }
        }

        public string this[int index] => index == 0 ? folder : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<string> GetEnumerator()
        {
            onRead();
            yield return folder;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData(180, 240, 6)]
    [InlineData(180, 180, 8)]
    public async Task FinderMatchesExifQuarterTurnToThePhysicallyRotatedImage(int width, int height, byte orientation)
    {
        string target = Path.Combine(_targetDir, "exif.jpg");
        string copy = Path.Combine(_searchRoot, "upright.png");
        byte[] pixels = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                int tileX = column / 20;
                int tileY = row / 20;
                byte level = (byte)((tileX * 173 + tileY * 239 + tileX * tileY * 113) % 234 + 16);
                int offset = (row * width + column) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = level;
                pixels[offset + 3] = 255;
            }
        }

        await EncodeAsync(target, BitmapEncoder.JpegEncoderId, (uint)width, (uint)height, pixels);
        byte[] encoded = await File.ReadAllBytesAsync(target);
        // APP1 contains a little-endian TIFF IFD with one SHORT entry, the EXIF orientation.
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            0x49, 0x49, 0x2A, 0, 8, 0, 0, 0,
            1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0
        ];
        await File.WriteAllBytesAsync(target, [.. encoded.AsSpan(0, 2), .. exif, .. encoded.AsSpan(2)]);

        await using (var stream = File.OpenRead(target))
        using (var randomAccess = stream.AsRandomAccessStream())
        {
            var decoder = await BitmapDecoder.CreateAsync(randomAccess);
            Assert.Equal((uint)height, decoder.OrientedPixelWidth);
            Assert.Equal((uint)width, decoder.OrientedPixelHeight);
            var oriented = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            await EncodeAsync(copy, BitmapEncoder.PngEncoderId, decoder.OrientedPixelWidth,
                decoder.OrientedPixelHeight, oriented.DetachPixelData());
        }

        using var database = new LibraryDatabase(Path.Combine(_tempDir, "hashes.db"));
        // Seed an old fingerprint with the current file stamp. It must be recomputed rather than reused.
        var file = new FileInfo(copy);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.DatabasePath }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO PhotoHashes(FilePath, FileSizeBytes, LastWriteTimeUtcTicks, Width, Height, ImageHash)
                VALUES($file, $size, $modified, $width, $height, 0);
                """;
            command.Parameters.AddWithValue("$file", copy);
            command.Parameters.AddWithValue("$size", file.Length);
            command.Parameters.AddWithValue("$modified", file.LastWriteTimeUtc.Ticks);
            command.Parameters.AddWithValue("$width", height);
            command.Parameters.AddWithValue("$height", width);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.Empty(database.LoadPhotoHashes());
        var finder = new PhotoFinderService(new StubMetadataService(), database);
        var first = await finder.FindMatchesAsync(target, _searchRoot);
        var match = Assert.Single(first.Matches);
        Assert.Equal(copy, match.FilePath);
        Assert.InRange(match.HammingDistance, 0, PhotoFinderService.StrictMaxHammingDistance);
        Assert.Equal(0, first.CacheHitCount);
        var second = await finder.FindMatchesAsync(target, _searchRoot);
        Assert.Equal(match.HammingDistance, Assert.Single(second.Matches).HammingDistance);
        Assert.Equal(1, second.CacheHitCount);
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

        await EncodeAsync(path, encoderId, width, height, pixels);
    }

    private static async Task EncodeAsync(string path, Guid encoderId, uint width, uint height, byte[] pixels)
    {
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
