using Microsoft.Data.Sqlite;
using TagShelf.Core.Metadata;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class FolderCompareTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _sourceDir;
    private readonly string _destDir;

    public FolderCompareTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TagShelf_CompareTests_" + Guid.NewGuid().ToString("N")[..8]);
        _sourceDir = Path.Combine(_tempDir, "Source");
        _destDir = Path.Combine(_tempDir, "Dest");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_destDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private sealed class FakeMetadataService : IMetadataService
    {
        private readonly Dictionary<string, MediaMetadata> _map = new(StringComparer.OrdinalIgnoreCase);

        public string? UnreadablePath { get; set; }
        public bool ReturnFailedRead { get; set; }

        public void Set(string path, int rating, params string[] tags)
        {
            _map[Path.GetFullPath(path)] = new MediaMetadata(tags, null, 100, 100, 0, rating);
        }

        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
        {
            if (filePath == UnreadablePath)
            {
                if (ReturnFailedRead) return new MediaMetadata([], null, 0, 0, 0) { IsReadable = false };
                throw new FileInUseException(filePath, unchecked((int)0x80070020));
            }
            return _map.TryGetValue(Path.GetFullPath(filePath), out var meta)
                ? meta
                : new MediaMetadata([], null, 100, 100, 0, 0);
        }

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified) { }
        public void WriteRating(string filePath, int rating, bool preserveDateModified) { }
    }

    [Fact]
    public async Task CompareAsync_BucketsSameDifferencesAndNotFound_IgnoringTagCaseAndOrder()
    {
        var metadata = new FakeMetadataService();

        var srcSame = Path.Combine(_sourceDir, "same.jpg");
        var dstSame = Path.Combine(_destDir, "nested", "same.jpg");

        var srcDiffTags = Path.Combine(_sourceDir, "diff_tags.jpg");
        var dstDiffTags = Path.Combine(_destDir, "diff_tags.jpg");

        var srcDiffRating = Path.Combine(_sourceDir, "diff_rating.mp4");
        var dstDiffRating = Path.Combine(_destDir, "diff_rating.mp4");

        var dstMissing = Path.Combine(_destDir, "only_in_dest.png");
        var ignoredText = Path.Combine(_destDir, "notes.txt");

        Directory.CreateDirectory(Path.GetDirectoryName(dstSame)!);
        await File.WriteAllTextAsync(srcSame, "a");
        await File.WriteAllTextAsync(dstSame, "a");
        await File.WriteAllTextAsync(srcDiffTags, "b");
        await File.WriteAllTextAsync(dstDiffTags, "b");
        await File.WriteAllTextAsync(srcDiffRating, "c");
        await File.WriteAllTextAsync(dstDiffRating, "c");
        await File.WriteAllTextAsync(dstMissing, "d");
        await File.WriteAllTextAsync(ignoredText, "ignore me");

        metadata.Set(srcSame, 4, "Beach", "Summer", " beach ");
        metadata.Set(dstSame, 4, "summer", "BEACH");

        metadata.Set(srcDiffTags, 3, "Family", "Travel");
        metadata.Set(dstDiffTags, 3, "Travel", "Holiday");

        metadata.Set(srcDiffRating, 5, "Clip");
        metadata.Set(dstDiffRating, 2, "Clip");

        metadata.Set(dstMissing, 1, "Orphan");

        var service = new FolderCompareService(metadata);
        var result = await service.CompareAsync(_sourceDir, _destDir);

        Assert.Single(result.Same);
        Assert.Equal("same.jpg", result.Same[0].Destination.FileName);
        Assert.False(result.Same[0].IsAmbiguousSourceMatch);

        Assert.Equal(2, result.Differences.Count);
        var ratingDiff = Assert.Single(result.Differences, d => d.Destination.FileName == "diff_rating.mp4");
        Assert.True(ratingDiff.RatingDiffers);
        Assert.Empty(ratingDiff.OnlyInSourceTags);
        Assert.Empty(ratingDiff.OnlyInDestinationTags);

        var tagDiff = Assert.Single(result.Differences, d => d.Destination.FileName == "diff_tags.jpg");
        Assert.False(tagDiff.RatingDiffers);
        Assert.Equal(["Family"], tagDiff.OnlyInSourceTags);
        Assert.Equal(["Holiday"], tagDiff.OnlyInDestinationTags);
        Assert.Equal(["Travel"], tagDiff.CommonTags);

        var notFound = Assert.Single(result.NotFound);
        Assert.Equal("only_in_dest.png", notFound.Destination.FileName);
    }

    [Fact]
    public async Task CompareAsync_FlagsAmbiguousSourceMatches_AndPrefersMatchingRelativePath()
    {
        var metadata = new FakeMetadataService();

        var srcA = Path.Combine(_sourceDir, "2024", "dup.jpg");
        var srcB = Path.Combine(_sourceDir, "2025", "dup.jpg");
        var dstB = Path.Combine(_destDir, "2025", "dup.jpg");

        Directory.CreateDirectory(Path.GetDirectoryName(srcA)!);
        Directory.CreateDirectory(Path.GetDirectoryName(srcB)!);
        Directory.CreateDirectory(Path.GetDirectoryName(dstB)!);

        await File.WriteAllTextAsync(srcA, "a");
        await File.WriteAllTextAsync(srcB, "b");
        await File.WriteAllTextAsync(dstB, "b");

        metadata.Set(srcA, 1, "Old");
        metadata.Set(srcB, 5, "New");
        metadata.Set(dstB, 5, "New");

        var service = new FolderCompareService(metadata);
        var result = await service.CompareAsync(_sourceDir, _destDir);

        var amb = Assert.Single(result.AmbiguousMatches);
        Assert.Equal(2, amb.SourceMatches.Count);
        Assert.Equal(srcB, amb.SourceMatches[0].FilePath);
    }

    [Fact]
    public async Task CompareAsync_UsesSqliteCacheOnRepeatCompare()
    {
        var dbPath = Path.Combine(_tempDir, "compare_cache.db");
        using var db = new LibraryDatabase(dbPath);
        var metadata = new FakeMetadataService();

        var src = Path.Combine(_sourceDir, "photo.jpg");
        var dst = Path.Combine(_destDir, "photo.jpg");
        await File.WriteAllTextAsync(src, "src");
        await File.WriteAllTextAsync(dst, "dst");
        metadata.Set(src, 5, "TagA");
        metadata.Set(dst, 3, "TagB");

        var service = new FolderCompareService(metadata, db);
        var first = await service.CompareAsync(_sourceDir, _destDir);
        Assert.Equal(0, first.CacheHitCount);
        Assert.Single(first.Differences);

        var second = await service.CompareAsync(_sourceDir, _destDir);
        Assert.Equal(2, second.CacheHitCount);
        Assert.Single(second.Differences);

        // Simulate overwrite with preserved timestamp/size + cache invalidation
        metadata.Set(dst, 5, "TagA");
        db.DeleteCompareMetadataCache([dst]);

        var third = await service.CompareAsync(_sourceDir, _destDir);
        Assert.Equal(1, third.CacheHitCount);
        Assert.Empty(third.Differences);
        Assert.Single(third.Same);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void UnreadableMatchIsExcludedUntilMetadataCanBeRead(bool sourceIsLocked, bool returnFailedRead)
    {
        using var database = new LibraryDatabase(Path.Combine(_tempDir, "compare.db"));
        string source = Path.Combine(_sourceDir, "photo.jpg");
        string dest = Path.Combine(_destDir, "photo.jpg");
        File.WriteAllText(source, "file");
        File.WriteAllText(dest, "file");
        string lockedPath = sourceIsLocked ? source : dest;
        var metadata = new FakeMetadataService { UnreadablePath = lockedPath, ReturnFailedRead = returnFailedRead };
        metadata.Set(source, 4, "Vacation");
        metadata.Set(dest, 4, "Vacation");
        var service = new FolderCompareService(metadata, database);

        var locked = service.CompareSync(_sourceDir, _destDir);

        Assert.Equal(1, locked.UnreadableFileCount);
        Assert.Empty(locked.Differences);
        Assert.Empty(locked.Same);
        Assert.Empty(locked.NotFound);
        Assert.Empty(locked.AmbiguousMatches);
        Assert.DoesNotContain(lockedPath, database.LoadCompareMetadataCache().Keys);

        metadata.UnreadablePath = null;
        var recovered = service.CompareSync(_sourceDir, _destDir);

        Assert.Equal(1, recovered.CacheHitCount);
        Assert.Equal(0, recovered.UnreadableFileCount);
        Assert.Equal(4, Assert.Single(recovered.Same).Source.Rating);
        Assert.Empty(recovered.Differences);
    }

    [Fact]
    public void ComparisonDoesNotReuseLegacyBlankCacheEntries()
    {
        using var database = new LibraryDatabase(Path.Combine(_tempDir, "compare.db"));
        string source = Path.Combine(_sourceDir, "photo.jpg");
        string dest = Path.Combine(_destDir, "photo.jpg");
        File.WriteAllText(source, "file");
        File.WriteAllText(dest, "file");
        var metadata = new FakeMetadataService();
        metadata.Set(source, 4, "Vacation");
        metadata.Set(dest, 4, "Vacation");
        var service = new FolderCompareService(metadata, database);
        Assert.Single(service.CompareSync(_sourceDir, _destDir).Same);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.DatabasePath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE CompareMetadataCache SET ReadPolicyVersion = 0, Rating = 0, TagsDelimited = '' WHERE FilePath = $path;";
        command.Parameters.AddWithValue("$path", source);
        Assert.Equal(1, command.ExecuteNonQuery());

        var repaired = service.CompareSync(_sourceDir, _destDir);

        Assert.Equal(1, repaired.CacheHitCount);
        Assert.Equal(4, Assert.Single(repaired.Same).Source.Rating);
    }

    [Fact]
    public async Task CompareAsync_PoolsMultipleSourceAndDestinationFolders()
    {
        var src1 = Path.Combine(_sourceDir, "PoolA");
        var src2 = Path.Combine(_sourceDir, "PoolB");
        var dst1 = Path.Combine(_destDir, "Out1");
        var dst2 = Path.Combine(_destDir, "Out2");
        Directory.CreateDirectory(src1);
        Directory.CreateDirectory(src2);
        Directory.CreateDirectory(dst1);
        Directory.CreateDirectory(dst2);

        var metadata = new FakeMetadataService();
        var f1Src = Path.Combine(src1, "a.jpg");
        var f1Dst = Path.Combine(dst2, "a.jpg");
        var f2Src = Path.Combine(src2, "b.jpg");
        var f2Dst = Path.Combine(dst1, "b.jpg");

        await File.WriteAllTextAsync(f1Src, "1");
        await File.WriteAllTextAsync(f1Dst, "1");
        await File.WriteAllTextAsync(f2Src, "2");
        await File.WriteAllTextAsync(f2Dst, "2");

        metadata.Set(f1Src, 5, "Tag1");
        metadata.Set(f1Dst, 5, "Tag1");
        metadata.Set(f2Src, 4, "Tag2");
        metadata.Set(f2Dst, 2, "Tag2");

        var service = new FolderCompareService(metadata);
        var result = await service.CompareAsync([src1, src2], [dst1, dst2]);

        Assert.Single(result.Same);
        Assert.Single(result.Differences);
        Assert.Empty(result.NotFound);
    }
}
