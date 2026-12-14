using System.Diagnostics;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class FileSafetyTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("TagShelf-Safety-");
    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void CompareMarksManyDestinationsMatchingOneSourceAsAmbiguous()
    {
        string source = MakeFolder("source");
        string destination = MakeFolder("destination");
        MakeFile(source, "photo.jpg", 1);
        MakeFile(MakeFolder("destination/first"), "photo.jpg", 2);
        MakeFile(MakeFolder("destination/second"), "photo.jpg", 3);

        var result = new FolderCompareService(new TestMetadata()).CompareSync(source, destination);

        Assert.Empty(result.Differences);
        Assert.Equal(2, result.AmbiguousMatches.Count);
        Assert.All(result.AmbiguousMatches, match => Assert.Single(match.SourceMatches));
    }

    [Fact]
    public void CompareRejectsDuplicateTargetsBeforeChangingAnyFile()
    {
        var first = MakeFile(_folder.FullName, "first.jpg", 1);
        var second = MakeFile(_folder.FullName, "second.jpg", 2);
        var target = MakeFile(_folder.FullName, "target.jpg", 3);
        var targetVersion = FileVersion.Capture(target);
        var transfers = new CompareFileTransfer[]
        {
            new(first, FileVersion.Capture(first), target, targetVersion),
            new(second, FileVersion.Capture(second), target, targetVersion)
        };

        Assert.Throws<IOException>(() => CompareFileTransfer.ValidateBatch(transfers));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(target));
    }

    [Fact]
    public void CompareRejectsAReplacementWithTheSameTimestampAndLength()
    {
        var source = MakeFile(_folder.FullName, "source.jpg", 1);
        var target = MakeFile(_folder.FullName, "target.jpg", 2);
        var transfer = new CompareFileTransfer(source, FileVersion.Capture(source), target, FileVersion.Capture(target));
        ReplaceWithSameStamp(target, 3);

        Assert.Throws<IOException>(transfer.Copy);
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(target));
    }

    [Fact]
    public void CompareStagesAndCommitsAnApprovedOverwrite()
    {
        var source = MakeFile(_folder.FullName, "source.jpg", 1);
        var target = MakeFile(_folder.FullName, "target.jpg", 2);
        var transfer = new CompareFileTransfer(source, FileVersion.Capture(source), target, FileVersion.Capture(target));

        transfer.Copy();

        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Fact]
    public void CompareMissingFileActionsRefuseAnUnexpectedTarget()
    {
        var source = MakeFile(_folder.FullName, "source.jpg", 1);
        var target = MakeFile(_folder.FullName, "target.jpg", 2);
        var transfer = new CompareFileTransfer(source, FileVersion.Capture(source), target, DestinationVersion: null);

        Assert.Throws<IOException>(transfer.Copy);
        Assert.Throws<IOException>(transfer.MoveNew);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(target));
    }

    [Fact]
    public void DeleteWithoutAConfirmedRecycleItemDoesNotOfferUndo()
    {
        using var database = NewDatabase();
        string path = MakeFile(_folder.FullName, "photo.jpg", 1);
        var item = AddToIndex(database, path);
        var operations = new FileOperationsService(database, requests =>
        {
            var request = Assert.Single(requests);
            File.Delete(request.Path);
            return [new ShellRecycleOutcome(request.Path, true, null, null)];
        });

        var result = operations.DeleteToRecycleBinWithRecords([item]);

        Assert.Equal(1, result.RemovedCount);
        Assert.Empty(result.Undoable);
        Assert.Single(result.Failures);
        Assert.Empty(database.QueryMedia());
    }

    [Fact]
    public void RedoOnlyRecyclesSuccessfullyRestoredFilesThatStillMatch()
    {
        using var database = NewDatabase();
        var first = AddToIndex(database, MakeFile(_folder.FullName, "first.jpg", 1));
        var second = AddToIndex(database, MakeFile(_folder.FullName, "second.jpg", 2));
        var third = AddToIndex(database, MakeFile(_folder.FullName, "third.jpg", 3));
        var recycleBin = MakeFolder("recycled");
        var requested = new List<string>();
        var operations = new FileOperationsService(database, requests =>
        {
            var outcomes = new List<ShellRecycleOutcome>();
            foreach (var request in requests)
            {
                requested.Add(request.Path);
                string recycledPath = Path.Combine(recycleBin, Guid.NewGuid().ToString("N"));
                File.Move(request.Path, recycledPath);
                outcomes.Add(new ShellRecycleOutcome(request.Path, true, recycledPath, null));
            }

            return outcomes;
        });
        var deleted = operations.DeleteToRecycleBinWithRecords([first, second, third]);
        Assert.Empty(deleted.Failures);
        File.WriteAllBytes(second.FilePath, [8]);

        var undo = operations.RestoreFromRecycleBin(deleted.Undoable);
        Assert.Equal(2, undo.Restored.Count);
        Assert.Equal(second.FilePath, Assert.Single(undo.Pending).Snapshot.FilePath);
        ReplaceWithSameStamp(third.FilePath, 9);
        requested.Clear();
        var redo = operations.RedoRecycle(undo.Restored);

        Assert.Equal(first.FilePath, Assert.Single(requested));
        Assert.Single(redo.Undoable);
        Assert.Single(redo.Failures);
        Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(second.FilePath));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(third.FilePath));
    }

    [Fact]
    public async Task FailedMetadataUndoRemainsRetryableAndRedoOnlyContainsReversedChanges()
    {
        using var database = NewDatabase();
        var first = AddToIndex(database, MakeFile(_folder.FullName, "first.jpg", 0));
        var second = AddToIndex(database, MakeFile(_folder.FullName, "second.jpg", 0));
        var metadata = new TestMetadata();
        var editor = new TagEditService(database, metadata, () => true);
        Assert.Equal(2, (await editor.SetRatingAsync([first, second], 4)).SucceededCount);
        metadata.UnwritablePath = second.FilePath;

        var undo = await editor.UndoAsync();

        Assert.Equal(1, undo.SucceededCount);
        Assert.True(undo.HasPendingHistory);
        Assert.True(editor.CanUndo);
        metadata.UnwritablePath = null;
        Assert.Equal(1, (await editor.RedoAsync()).SucceededCount);
        Assert.Equal(first.FilePath, metadata.LastWrittenPath);
        Assert.Equal(1, (await editor.UndoAsync()).SucceededCount);
        Assert.Equal(1, (await editor.UndoAsync()).SucceededCount);
        Assert.Equal(second.FilePath, metadata.LastWrittenPath);
        Assert.All(database.QueryMedia(), item => Assert.Equal(0, item.Rating));
    }

    [Fact]
    public async Task PartialMetadataRedoKeepsFailedReplaysRetryable()
    {
        using var database = NewDatabase();
        var first = AddToIndex(database, MakeFile(_folder.FullName, "first.jpg", 0));
        var second = AddToIndex(database, MakeFile(_folder.FullName, "second.jpg", 0));
        var metadata = new TestMetadata();
        var editor = new TagEditService(database, metadata, () => true);
        await editor.SetRatingAsync([first, second], 4);
        await editor.UndoAsync();
        metadata.UnwritablePath = second.FilePath;

        var redo = await editor.RedoAsync();

        Assert.Equal(1, redo.SucceededCount);
        Assert.True(redo.HasPendingHistory);
        metadata.UnwritablePath = null;
        Assert.Equal(1, (await editor.RedoAsync()).SucceededCount);
        Assert.Equal(second.FilePath, metadata.LastWrittenPath);
        Assert.All(database.QueryMedia(), item => Assert.Equal(4, item.Rating));
    }

    [Fact]
    public async Task CancelledMetadataBatchReportsAndRecordsCommittedItem()
    {
        using var database = NewDatabase();
        var first = AddToIndex(database, MakeFile(_folder.FullName, "first.jpg", 0));
        var second = AddToIndex(database, MakeFile(_folder.FullName, "second.jpg", 0));
        using var cancellation = new CancellationTokenSource();
        var metadata = new TestMetadata { AfterWrite = cancellation.Cancel };
        var editor = new TagEditService(database, metadata, () => true);

        var edit = await editor.SetRatingAsync([first, second], 4, cancellation.Token);

        Assert.True(edit.WasCancelled);
        Assert.Equal(1, edit.SucceededCount);
        Assert.Equal(first.FilePath, Assert.Single(database.QueryMedia(ratingFilter: 4)).FilePath);
        Assert.Equal(1, (await editor.UndoAsync()).SucceededCount);
        Assert.Empty(database.QueryMedia(ratingFilter: 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScanReadCannotCommitOverANewerMetadataEdit(bool singleFile)
    {
        using var database = NewDatabase();
        string path = MakeFile(_folder.FullName, "photo.jpg", 0);
        var root = database.AddRootFolder(_folder.FullName);
        var metadata = new TestMetadata();
        var scanner = new LibraryScanner(database, metadata);
        await scanner.ScanRootAsync(root);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-2));

        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        metadata.AfterRead = () =>
        {
            metadata.AfterRead = null;
            reading.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        Task scan = singleFile ? Task.Run(() => scanner.ScanSingleFile(root.Id, path)) : scanner.ScanRootAsync(root);
        try
        {
            Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));
            var editor = new TagEditService(database, metadata, () => true);
            Assert.Equal(1, (await editor.SetRatingAsync(database.QueryMedia(), 4)).SucceededCount);
        }
        finally
        {
            release.Set();
            await scan;
        }

        Assert.Equal(4, Assert.Single(database.QueryMedia()).Rating);
        await scanner.ScanRootAsync(root);
        Assert.Equal(4, Assert.Single(database.QueryMedia()).Rating);
    }

    [FfmpegFact]
    public async Task FragmentedMp4RepairPreservesTwoAudioTracksAndIsAtomicOnStageFailure()
    {
        var path = Path.Combine(_folder.FullName, "video.mp4");
        var ffmpeg = MediaFileHealthService.FindFfmpegPath()!;
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        await RunToolAsync(ffmpeg,
            ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=blue:s=64x48:d=1",
             "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-f", "lavfi", "-i", "sine=frequency=880:duration=1",
             "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "mpeg4", "-c:a", "aac",
             "-movflags", "empty_moov+frag_keyframe", path]);
        Assert.Equal(MediaFileIssue.FragmentedMp4, MediaFileHealthService.Inspect(path, false).Issue);
        var xmp = new NativeXmpMetadataService();
        xmp.WriteTags(path, ["family"], preserveDateModified: true);
        xmp.WriteRating(path, 5, preserveDateModified: true);
        var original = File.ReadAllBytes(path);
        DateTime stamp = File.GetLastWriteTimeUtc(path);

        await Assert.ThrowsAsync<IOException>(() => MediaFileHealthService.RemuxFragmentedMp4Async(path, true,
            prepareReplacement: _ => throw new IOException("Simulated metadata restoration failure")));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(_folder.GetFiles());

        await MediaFileHealthService.RemuxFragmentedMp4Async(path, true, prepareReplacement: staging =>
        {
            Assert.True(xmp.TryReadXmpMetadata(path, out var tags, out int rating));
            xmp.WriteTags(staging, tags, preserveDateModified: false);
            xmp.WriteRating(staging, rating, preserveDateModified: false);
        });
        Assert.True(xmp.TryReadXmpMetadata(path, out var finalTags, out int finalRating));
        Assert.Equal(["family"], finalTags);
        Assert.Equal(5, finalRating);
        var streams = await RunToolAsync(ffprobe, ["-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", path]);
        Assert.Equal(2, streams.Split('\n').Count(entry => entry.Trim() == "audio"));
        Assert.Equal(MediaFileIssue.None, MediaFileHealthService.Inspect(path, false).Issue);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    public sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute()
        {
            var path = MediaFileHealthService.FindFfmpegPath();
            if (path is null || !File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "ffprobe.exe")))
                Skip = "Requires FFmpeg and FFprobe on PATH.";
        }
    }

    private static async Task<string> RunToolAsync(string executable, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private LibraryDatabase NewDatabase() => new(Path.Combine(_folder.FullName, "library.db"));

    private string MakeFolder(string name) => Directory.CreateDirectory(Path.Combine(_folder.FullName, name)).FullName;

    private static string MakeFile(string folder, string name, byte value)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [value]);
        return path;
    }

    private static void ReplaceWithSameStamp(string path, byte value)
    {
        DateTime timestamp = File.GetLastWriteTimeUtc(path);
        string replacement = path + ".replacement";
        File.WriteAllBytes(replacement, [value]);
        File.SetLastWriteTimeUtc(replacement, timestamp);
        File.Move(replacement, path, overwrite: true);
    }

    private MediaItem AddToIndex(LibraryDatabase database, string path)
    {
        var root = database.AddRootFolder(_folder.FullName);
        var item = new MediaItem
        {
            RootFolderId = root.Id,
            FilePath = path,
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path),
            Kind = MediaKind.Photo
        };
        database.UpsertMediaBatch([item]);
        return item;
    }

    private sealed class TestMetadata : IMetadataService
    {
        public string? UnwritablePath { get; set; }
        public string? LastWrittenPath { get; private set; }
        public Action? AfterWrite { get; set; }
        public Action? AfterRead { get; set; }

        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
        {
            int rating = File.ReadAllBytes(filePath)[0];
            AfterRead?.Invoke();
            return new([], null, 1, 1, 0, rating);
        }

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
            => throw new NotSupportedException();

        public void WriteRating(string filePath, int rating, bool preserveDateModified)
        {
            if (filePath == UnwritablePath) throw new IOException("Simulated sharing violation.");
            DateTime stamp = File.GetLastWriteTimeUtc(filePath);
            File.WriteAllBytes(filePath, [(byte)rating]);
            if (preserveDateModified) File.SetLastWriteTimeUtc(filePath, stamp);
            LastWrittenPath = filePath;
            AfterWrite?.Invoke();
        }
    }
}
