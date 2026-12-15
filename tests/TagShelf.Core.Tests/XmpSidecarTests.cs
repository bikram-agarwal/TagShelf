using System.Security.Cryptography;
using System.Text;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class XmpSidecarTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("TagShelf-XmpSidecar-");
    private string DatabasePath => Path.Combine(_folder.FullName, "library.db");
    private LibraryDatabase NewDatabase() => new(DatabasePath);

    public void Dispose()
    {
        // Clear read-only attributes before cleanup so temp directory deletion succeeds.
        foreach (string filePath in Directory.EnumerateFiles(_folder.FullName, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(filePath, FileAttributes.Normal); } catch { /* ignore */ }
        }
        _folder.Delete(recursive: true);
    }

    [Fact]
    public void SidecarFirstFieldLevelPrecedenceAndExplicitClearWorkCorrectly()
    {
        string pngPath = CreateMinimalPng(Path.Combine(_folder.FullName, "photo.png"));
        var nativeXmp = new NativeXmpMetadataService();
        nativeXmp.WriteTags(pngPath, ["Vacation", "Italy"], preserveDateModified: false);
        nativeXmp.WriteRating(pngPath, 3, preserveDateModified: false);

        var mode = MetadataWriteMode.Sidecar;
        var composite = new CompositeMetadataService(
            new WindowsPropertyMetadataService(),
            new ExifToolMetadataService(() => null),
            nativeXmp,
            () => mode);

        // Baseline: embedded metadata only.
        var initial = composite.ReadMetadata(pngPath, isCloudOnly: false);
        Assert.Equal(["Vacation", "Italy"], initial.Tags);
        Assert.Equal(3, initial.Rating);

        // Write ONLY rating to sidecar -> rating overrides to 5, tags stay inherited from embedded.
        composite.WriteRating(pngPath, 5, preserveDateModified: true);
        var ratingOverridden = composite.ReadMetadata(pngPath, isCloudOnly: false);
        Assert.Equal(["Vacation", "Italy"], ratingOverridden.Tags);
        Assert.Equal(5, ratingOverridden.Rating);

        // Explicitly clear tags in sidecar -> must return empty, NOT resurrect embedded tags.
        composite.WriteTags(pngPath, [], preserveDateModified: true);
        var tagsCleared = composite.ReadMetadata(pngPath, isCloudOnly: false);
        Assert.Empty(tagsCleared.Tags);
        Assert.Equal(5, tagsCleared.Rating);

        // Explicitly clear rating in sidecar -> must return 0, NOT resurrect embedded rating 3.
        composite.WriteRating(pngPath, 0, preserveDateModified: true);
        var ratingCleared = composite.ReadMetadata(pngPath, isCloudOnly: false);
        Assert.Empty(ratingCleared.Tags);
        Assert.Equal(0, ratingCleared.Rating);
    }

    [Fact]
    public void SidecarWriteModeIsNonDestructiveAndWorksOnReadOnlyMedia()
    {
        string pngPath = CreateMinimalPng(Path.Combine(_folder.FullName, "readonly.png"));
        byte[] hashBefore = SHA256.HashData(File.ReadAllBytes(pngPath));
        DateTime writeTimeBefore = File.GetLastWriteTimeUtc(pngPath);
        File.SetAttributes(pngPath, FileAttributes.ReadOnly);

        var composite = new CompositeMetadataService(
            new WindowsPropertyMetadataService(),
            new ExifToolMetadataService(() => null),
            new NativeXmpMetadataService(),
            () => MetadataWriteMode.Sidecar);

        composite.WriteTags(pngPath, ["Archive", "Safe"], preserveDateModified: false);
        composite.WriteRating(pngPath, 4, preserveDateModified: false);

        // Original media file bytes and timestamp are completely untouched.
        Assert.Equal(hashBefore, SHA256.HashData(File.ReadAllBytes(pngPath)));
        Assert.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(pngPath));
        Assert.True(File.Exists(pngPath + ".xmp"));

        var readBack = composite.ReadMetadata(pngPath, isCloudOnly: false);
        Assert.Equal(["Archive", "Safe"], readBack.Tags);
        Assert.Equal(4, readBack.Rating);
    }

    [Fact]
    public void SidecarWriterPreservesForeignXmpNamespacesAndFields()
    {
        string mediaPath = Path.Combine(_folder.FullName, "raw_photo.jpg");
        File.WriteAllBytes(mediaPath, [1, 2, 3]);
        string existingSidecarPath = Path.ChangeExtension(mediaPath, ".xmp"); // Lightroom-style photo.xmp

        const string existingXml = """
            <?xpacket begin="﻿" id="W5M0MpCehiHzreSzNTczkc9d"?>
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                    xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/"
                    xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                    crs:Exposure2012="+0.75"
                    xmp:Label="Red">
                  <crs:ToneCurve>
                    <rdf:Seq>
                      <rdf:li>0, 0</rdf:li>
                      <rdf:li>255, 255</rdf:li>
                    </rdf:Seq>
                  </crs:ToneCurve>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            <?xpacket end="w"?>
            """;
        File.WriteAllText(existingSidecarPath, existingXml, Encoding.UTF8);

        // Writing should update the existing photo.xmp (not create a duplicate photo.jpg.xmp).
        string writtenPath = XmpSidecarService.WriteTags(mediaPath, ["Portrait"]);
        Assert.Equal(existingSidecarPath, writtenPath);
        Assert.False(File.Exists(mediaPath + ".xmp"));

        XmpSidecarService.WriteRating(mediaPath, 5);
        string updatedText = File.ReadAllText(existingSidecarPath, Encoding.UTF8);
        Assert.Contains("Exposure2012=\"+0.75\"", updatedText);
        Assert.Contains("Label=\"Red\"", updatedText);
        Assert.Contains("ToneCurve", updatedText);

        Assert.True(XmpSidecarService.TryReadSidecar(mediaPath, out var parsed));
        Assert.True(parsed.HasTags);
        Assert.Equal(["Portrait"], parsed.Tags);
        Assert.True(parsed.HasRating);
        Assert.Equal(5, parsed.Rating);
    }

    [Fact]
    public void ExtensionInclusiveSidecarTakesDeterministicPrecedenceOverStemSidecar()
    {
        string mediaPath = Path.Combine(_folder.FullName, "IMG_001.jpg");
        File.WriteAllBytes(mediaPath, [1, 2, 3]);

        // Create stem-only sidecar first.
        File.WriteAllText(Path.ChangeExtension(mediaPath, ".xmp"), """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="2" />
              </rdf:RDF>
            </x:xmpmeta>
            """);

        Assert.True(XmpSidecarService.TryReadSidecar(mediaPath, out var stemOnly));
        Assert.Equal(2, stemOnly.Rating);

        // Now add extension-inclusive sidecar — it must win deterministically.
        File.WriteAllText(mediaPath + ".xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="5" />
              </rdf:RDF>
            </x:xmpmeta>
            """);

        Assert.True(XmpSidecarService.TryReadSidecar(mediaPath, out var bothExist));
        Assert.Equal(5, bothExist.Rating);
    }

    [Fact]
    public async Task ScannerAndUsnDetectExternalSidecarCreateModifyAndDelete()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string pngPath = CreateMinimalPng(Path.Combine(rootPath, "sunset.png"));

        var composite = new CompositeMetadataService(
            new WindowsPropertyMetadataService(),
            new ExifToolMetadataService(() => null),
            new NativeXmpMetadataService(),
            () => MetadataWriteMode.Embedded);

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        var scanner = new LibraryScanner(database, composite);

        await scanner.ScanRootAsync(root);
        Assert.Empty(Assert.Single(database.QueryMedia()).Tags);

        // 1) External creation of sidecar while app is closed -> USN + sidecar stamp detects it.
        XmpSidecarService.WriteTags(pngPath, ["Sunset"]);
        var afterCreate = await scanner.ScanRootAsync(root);
        Assert.Equal(1, afterCreate.AddedOrUpdated);
        Assert.Equal(["Sunset"], Assert.Single(database.QueryMedia()).Tags);

        // 2) External edit of sidecar -> re-indexed even though sunset.png was untouched.
        XmpSidecarService.WriteTags(pngPath, ["Sunset", "Beach"]);
        var afterEdit = await scanner.ScanRootAsync(root);
        Assert.Equal(1, afterEdit.AddedOrUpdated);
        Assert.Equal(["Beach", "Sunset"], Assert.Single(database.QueryMedia()).Tags);

        // 3) External deletion of sidecar -> falls back to embedded (empty).
        File.Delete(pngPath + ".xmp");
        var afterDelete = await scanner.ScanRootAsync(root);
        Assert.Equal(1, afterDelete.AddedOrUpdated);
        Assert.Empty(Assert.Single(database.QueryMedia()).Tags);
    }

    [Fact]
    public async Task WatcherDetectsExternalSidecarModificationForPairedMedia()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string photoPath = CreateMinimalPng(Path.Combine(rootPath, "watched.png"));

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);

        using var watcher = new LibraryWatcher();
        var detected = new TaskCompletionSource<LibraryChanges>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ChangesDetected += batch =>
        {
            if (batch.Files.ContainsKey(photoPath))
            {
                detected.TrySetResult(batch);
            }
        };
        watcher.UpdateRoots([root], enabled: true);

        XmpSidecarService.WriteTags(photoPath, ["LiveWatch"]);

        var batch = await detected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Contains(photoPath, batch.Files.Keys);
    }

    [Fact]
    public void FileOperationsRenameAndRecyclePairedSidecarsSafely()
    {
        string rootPath = Directory.CreateDirectory(Path.Combine(_folder.FullName, "Library")).FullName;
        string photoPath = Path.Combine(rootPath, "trip.jpg");
        File.WriteAllBytes(photoPath, [1, 2, 3, 4]);
        string exactSidecar = XmpSidecarService.WriteTags(photoPath, ["Trip"]);

        // Also test a shared-stem pair (pair.jpg + pair.mp4 + pair.xmp) so pair.xmp is NOT stolen when pair.jpg is renamed.
        string pairJpg = Path.Combine(rootPath, "pair.jpg");
        string pairMp4 = Path.Combine(rootPath, "pair.mp4");
        File.WriteAllBytes(pairJpg, [1, 2]);
        File.WriteAllBytes(pairMp4, [3, 4]);
        string sharedStemSidecar = Path.Combine(rootPath, "pair.xmp");
        File.WriteAllText(sharedStemSidecar, "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"/></x:xmpmeta>");

        using var database = NewDatabase();
        var root = database.AddRootFolder(rootPath);
        database.UpsertMediaBatch([
            new MediaItem { RootFolderId = root.Id, FilePath = photoPath, FileName = "trip.jpg", Extension = ".jpg" },
            new MediaItem { RootFolderId = root.Id, FilePath = pairJpg, FileName = "pair.jpg", Extension = ".jpg" },
            new MediaItem { RootFolderId = root.Id, FilePath = pairMp4, FileName = "pair.mp4", Extension = ".mp4" }
        ]);

        var recycledPaths = new List<string>();
        var fileOps = new FileOperationsService(database, requests =>
        {
            var outcomes = new List<ShellRecycleOutcome>();
            foreach (var request in requests)
            {
                recycledPaths.Add(request.Path);
                string trashPath = Path.Combine(_folder.FullName, "trash_" + Guid.NewGuid().ToString("N"));
                File.Move(request.Path, trashPath);
                outcomes.Add(new ShellRecycleOutcome(request.Path, Removed: true, RecyclePath: trashPath, Error: null));
            }
            return outcomes;
        });

        // 1) Rename trip.jpg -> trip_renamed.jpg moves trip.jpg.xmp -> trip_renamed.jpg.xmp.
        string renamedPhoto = fileOps.RenameFile(photoPath, "trip_renamed.jpg");
        Assert.False(File.Exists(exactSidecar));
        Assert.True(File.Exists(renamedPhoto + ".xmp"));

        // 2) Rename pair.jpg -> pair_renamed.jpg leaves shared pair.xmp alone because pair.mp4 still uses that stem.
        fileOps.RenameFile(pairJpg, "pair_renamed.jpg");
        Assert.True(File.Exists(sharedStemSidecar));

        // 3) Recycle trip_renamed.jpg also recycles trip_renamed.jpg.xmp.
        var deleteResult = fileOps.DeleteToRecycleBinWithRecords([
            new MediaItem { RootFolderId = root.Id, FilePath = renamedPhoto, FileName = "trip_renamed.jpg", Extension = ".jpg" }
        ]);
        Assert.Equal(1, deleteResult.RemovedCount);
        Assert.Contains(renamedPhoto + ".xmp", recycledPaths, StringComparer.OrdinalIgnoreCase);
        Assert.False(File.Exists(renamedPhoto + ".xmp"));
    }

    [Fact]
    public void MetadataWriteModeSettingPersistsInDatabase()
    {
        using var database = NewDatabase();
        var settings = database.LoadSettings();
        Assert.Equal(MetadataWriteMode.Embedded, settings.MetadataWriteMode);

        settings.MetadataWriteMode = MetadataWriteMode.Sidecar;
        database.SaveSettings(settings);
        Assert.Equal(MetadataWriteMode.Sidecar, database.LoadSettings().MetadataWriteMode);

        settings.MetadataWriteMode = MetadataWriteMode.Both;
        database.SaveSettings(settings);
        Assert.Equal(MetadataWriteMode.Both, database.LoadSettings().MetadataWriteMode);
    }

    private static string CreateMinimalPng(string filePath)
    {
        // Valid 1x1 transparent PNG
        byte[] minimalPng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
            0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
            0x42, 0x60, 0x82
        ];
        File.WriteAllBytes(filePath, minimalPng);
        return filePath;
    }
}
