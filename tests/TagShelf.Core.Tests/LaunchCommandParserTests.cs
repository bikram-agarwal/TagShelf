using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class LaunchCommandParserTests
{
    [Fact]
    public void Parse_OpenFolderFlag_ReturnsOpenFolderAndCleansTrailingSlash()
    {
        var command = LaunchCommandParser.Parse(["--open-folder", @"C:\Photos\Trips\"]);

        Assert.Equal(LaunchCommandKind.OpenFolder, command.Kind);
        Assert.Equal(@"C:\Photos\Trips", command.FolderPath);
    }

    [Fact]
    public void Parse_OpenFolderDriveRoot_PreservesDriveBackslash()
    {
        var command = LaunchCommandParser.Parse(["--open-folder", @"D:\"]);

        Assert.Equal(LaunchCommandKind.OpenFolder, command.Kind);
        Assert.Equal(@"D:\", command.FolderPath);
    }

    [Fact]
    public void Parse_EditFlagWithMultipleFiles_DeduplicatesCaseInsensitively()
    {
        var command = LaunchCommandParser.Parse([
            "--edit",
            @"C:\Media\IMG_001.jpg",
            @"C:\Media\clip.mp4",
            @"c:\media\img_001.jpg"
        ]);

        Assert.Equal(LaunchCommandKind.EditFiles, command.Kind);
        Assert.NotNull(command.FilePaths);
        Assert.Equal(2, command.FilePaths!.Count);
        Assert.Equal(@"C:\Media\IMG_001.jpg", command.FilePaths[0]);
        Assert.Equal(@"C:\Media\clip.mp4", command.FilePaths[1]);
    }

    [Fact]
    public void Parse_BareDirectoryPath_ReturnsOpenFolder()
    {
        var command = LaunchCommandParser.Parse(
            [@"C:\Photos\2026"],
            directoryExists: path => path.Equals(@"C:\Photos\2026", StringComparison.OrdinalIgnoreCase),
            fileExists: _ => false);

        Assert.Equal(LaunchCommandKind.OpenFolder, command.Kind);
        Assert.Equal(@"C:\Photos\2026", command.FolderPath);
    }

    [Fact]
    public void Parse_BareMediaFilePaths_ReturnsEditFiles()
    {
        var command = LaunchCommandParser.Parse(
            [@"C:\Photos\a.jpg", @"C:\Photos\b.heic"],
            directoryExists: _ => false,
            fileExists: _ => true);

        Assert.Equal(LaunchCommandKind.EditFiles, command.Kind);
        Assert.Equal(2, command.FilePaths!.Count);
    }

    [Fact]
    public void Parse_JumpListFlags_StillWorkAndRestartedIsIgnored()
    {
        Assert.Equal(LaunchCommandKind.None, LaunchCommandParser.Parse(["--restarted"]).Kind);

        var compare = LaunchCommandParser.Parse(["--jump-compare"]);
        Assert.Equal(LaunchCommandKind.JumpAction, compare.Kind);
        Assert.Equal(LaunchCommandParser.ActionCompare, compare.JumpAction);
    }

    [Fact]
    public void SerializeAndDeserialize_RoundTripsEditFilesCommand()
    {
        var original = new LaunchCommand(
            LaunchCommandKind.EditFiles,
            FilePaths: [@"C:\Photos\a.jpg", @"C:\Videos\clip.mp4"]);

        string json = LaunchCommandParser.Serialize(original);
        var restored = LaunchCommandParser.Deserialize(json);

        Assert.Equal(LaunchCommandKind.EditFiles, restored.Kind);
        Assert.NotNull(restored.FilePaths);
        Assert.Equal(original.FilePaths, restored.FilePaths);
    }

    [Fact]
    public async Task AdHocScanAndReadFiles_DoNotModifyLibraryDatabase()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"TagShelf_AdHocTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "library.db");
        string mediaDir = Path.Combine(tempDir, "sample");
        Directory.CreateDirectory(mediaDir);

        try
        {
            string photoPath = Path.Combine(mediaDir, "photo.jpg");
            string textPath = Path.Combine(mediaDir, "notes.txt");
            await File.WriteAllBytesAsync(photoPath, [0xFF, 0xD8, 0xFF, 0xD9]);
            await File.WriteAllTextAsync(textPath, "ignored");

            using var database = new LibraryDatabase(dbPath);
            var scanner = new LibraryScanner(database, new StubMetadataService());

            var folderItems = await scanner.ScanDirectoryAdHocAsync(mediaDir, includeSubfolders: false);
            Assert.Single(folderItems);
            Assert.Equal(photoPath, folderItems[0].FilePath);

            var fileItems = await scanner.ReadFilesAdHocAsync([photoPath, textPath]);
            Assert.Single(fileItems);
            Assert.Equal(photoPath, fileItems[0].FilePath);

            // Database must remain completely untouched
            Assert.Empty(database.GetRootFolders());
            Assert.Equal((0, 0), database.GetLibraryCounts());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class StubMetadataService : IMetadataService
    {
        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly = false) =>
            new(["vacation"], null, 4, 1920, 1080);

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified) { }
        public void WriteRating(string filePath, int rating, bool preserveDateModified) { }
        public void WriteTagsAndRating(string filePath, IReadOnlyList<string> tags, int rating, bool preserveDateModified) { }
    }
}
