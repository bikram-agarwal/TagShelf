using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

/// <summary>Tests for the second round of audit fixes: paths, the index, batched edits, the scanner, ExifTool and the HEIF / MP4 writers.</summary>
public sealed class AuditFixTests : IDisposable
{
    private readonly string _tempDir;

    public AuditFixTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TagShelf_Audit_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    // ───────────────────────────── drive roots ─────────────────────────────

    [Theory]
    [InlineData("D:", "D:\\")]
    [InlineData("D:\\", "D:\\")]
    [InlineData("d:\\\\", "d:\\")]
    [InlineData("D:\\Photos\\", "D:\\Photos")]
    [InlineData("D:\\Photos", "D:\\Photos")]
    [InlineData("\\\\server\\share\\", "\\\\server\\share")]
    public void TrimFolder_KeepsADriveRootAsARootAndTrimsEverythingElse(string input, string expected)
    {
        Assert.Equal(expected, PathNormalizer.TrimFolder(input));
    }

    [Fact]
    public void IsSameOrInside_UnderstandsDriveRootsAndDoesNotConfusePrefixSiblings()
    {
        Assert.True(PathNormalizer.IsSameOrInside("D:\\", "D:\\Photos\\a"));
        Assert.True(PathNormalizer.IsSameOrInside("D:", "D:\\Photos"));
        Assert.True(PathNormalizer.IsSameOrInside("D:\\Photos", "D:\\photos\\"));
        Assert.False(PathNormalizer.IsSameOrInside("D:\\Photos", "D:\\Photos2"));
        Assert.False(PathNormalizer.IsSameOrInside("D:\\Photos", "D:\\"));
    }

    [Fact]
    public void AddRootFolder_ForAWholeDrive_StoresTheDriveRootWithItsBackslash_AndAbsorbsFolderRootsBelowIt()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "drive.db"));
        var driveRoot = Path.GetPathRoot(_tempDir)!;                    // e.g. C:\
        var child = Directory.CreateDirectory(Path.Combine(_tempDir, "Child")).FullName;

        db.AddRootFolder(child);
        var drive = db.AddRootFolder(driveRoot);

        var roots = db.GetRootFolders();
        var only = Assert.Single(roots);
        Assert.Equal(drive.Id, only.Id);
        Assert.Equal(driveRoot, only.FolderPath);                         // "C:\", not "C:"
        Assert.Equal(driveRoot, only.DisplayName);
    }

    [Fact]
    public void OpeningADatabaseThatStoresADriveAsBareLetterColon_RepairsItToTheDriveRoot()
    {
        var dbPath = Path.Combine(_tempDir, "old.db");
        using (var first = new LibraryDatabase(dbPath)) { }               // creates the schema

        using (var raw = new SqliteConnection($"Data Source={dbPath}"))
        {
            raw.Open();
            using var insert = raw.CreateCommand();
            insert.CommandText = "INSERT INTO RootFolders(FolderPath) VALUES('D:'), ('E:\\Photos');";
            insert.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var db = new LibraryDatabase(dbPath);
        var paths = db.GetRootFolders().Select(root => root.FolderPath).OrderBy(path => path).ToList();
        Assert.Equal(["D:\\", "E:\\Photos"], paths);
    }

    [Fact]
    public void GetFolderFileCounts_CountsPerFolderInSql_MergesCaseAndKeepsTheDriveRootKey()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "counts.db"));
        var root = db.AddRootFolder(Path.GetPathRoot(_tempDir)!);

        db.UpsertMediaBatch(
        [
            NewItem(root.Id, @"C:\a.jpg"),
            NewItem(root.Id, @"C:\Photos\b.jpg"),
            NewItem(root.Id, @"C:\Photos\c.jpg"),
            NewItem(root.Id, @"C:\photos\d.jpg"),        // same folder, other case — one folder to the app
            NewItem(root.Id, @"C:\Photos\Sub\e.jpg")
        ]);

        var counts = db.GetFolderFileCounts();
        Assert.Equal(1, counts[@"C:\"]);
        Assert.Equal(3, counts[@"C:\Photos"]);
        Assert.Equal(1, counts[@"C:\Photos\Sub"]);
        Assert.Equal(3, counts.Count);
    }

    // ───────────────────────────── queries ─────────────────────────────

    [Fact]
    public void QueryMedia_OnlyPaths_ReturnsJustThoseFiles_AndStillAppliesTheViewFilter()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "only.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "Only")).FullName;
        var root = db.AddRootFolder(rootDir);

        var tagged = Path.Combine(rootDir, "tagged.jpg");
        var plain = Path.Combine(rootDir, "plain.jpg");
        var other = Path.Combine(rootDir, "other.jpg");
        db.UpsertMediaBatch([NewItem(root.Id, tagged, "x"), NewItem(root.Id, plain), NewItem(root.Id, other, "x")]);

        Assert.Equal(2, db.QueryMedia(onlyPaths: [tagged, plain]).Count);
        Assert.Empty(db.QueryMedia(onlyPaths: []));

        var untaggedOfThose = Assert.Single(db.QueryMedia(untaggedOnly: true, onlyPaths: [tagged, plain]));
        Assert.Equal(plain, untaggedOfThose.FilePath);

        // More than one chunk of paths still works.
        var many = Enumerable.Range(0, 1200).Select(index => Path.Combine(rootDir, $"missing{index}.jpg")).Append(other).ToList();
        Assert.Equal(other, Assert.Single(db.QueryMedia(onlyPaths: many)).FilePath);
    }

    // ───────────────────────────── tag spelling ─────────────────────────────

    [Fact]
    public async Task RenamingATagOnlyByCapitalisation_UpdatesTheStoredSpelling_AndUndoRestoresIt()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "spelling.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "Spelling")).FullName;
        var root = db.AddRootFolder(rootDir);

        var paths = new[] { "a.jpg", "b.jpg" }.Select(name => MakeFile(rootDir, name)).ToList();
        db.UpsertMediaBatch(paths.Select(path => NewItem(root.Id, path, "summer")).ToList());

        var edits = new TagEditService(db, new StubMetadataService(), () => true);

        var renamed = await edits.RenameTagGloballyAsync("summer", "Summer");
        Assert.Equal(2, renamed.SucceededCount);
        Assert.Equal("Summer", Assert.Single(db.GetAllTagSummaries()).Name);
        Assert.All(db.QueryMedia(), item => Assert.Equal(["Summer"], item.Tags));

        await edits.UndoAsync();
        Assert.Equal("summer", Assert.Single(db.GetAllTagSummaries()).Name);

        await edits.RedoAsync();
        Assert.Equal("Summer", Assert.Single(db.GetAllTagSummaries()).Name);
    }

    [Fact]
    public async Task PlainEdits_DoNotRespellExistingTags()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "nospell.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "NoSpell")).FullName;
        var root = db.AddRootFolder(rootDir);
        var path = MakeFile(rootDir, "a.jpg");
        db.UpsertMediaBatch([NewItem(root.Id, path, "summer")]);

        var edits = new TagEditService(db, new StubMetadataService(), () => true);
        await edits.AddTagAsync(db.QueryMedia(), "SUMMER");      // already on the file, in other case: nothing to do
        await edits.AddTagAsync(db.QueryMedia(), "beach");

        Assert.Contains(db.GetAllTagSummaries(), summary => summary.Name == "summer");
        Assert.DoesNotContain(db.GetAllTagSummaries(), summary => summary.Name == "SUMMER");
    }

    [Fact]
    public async Task BulkEdit_ReachesTheIndexForEveryFile_InOneBatch_AndSweepsOrphanTags()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "bulk.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "Bulk")).FullName;
        var root = db.AddRootFolder(rootDir);
        var paths = Enumerable.Range(0, 60).Select(index => MakeFile(rootDir, $"f{index:D2}.jpg")).ToList();
        db.UpsertMediaBatch(paths.Select(path => NewItem(root.Id, path, "old")).ToList());

        var edits = new TagEditService(db, new StubMetadataService(), () => true);
        var result = await edits.ApplyTagDiffAsync(db.QueryMedia(), ["new"], ["old"]);

        Assert.Equal(60, result.SucceededCount);
        Assert.Equal(60, result.UpdatedFiles!.Count);
        Assert.All(db.QueryMedia(), item => Assert.Equal(["new"], item.Tags));
        var summary = Assert.Single(db.GetAllTagSummaries());       // "old" was swept once nothing used it
        Assert.Equal(("new", 60), (summary.Name, summary.FileCount));
    }

    // ───────────────────────────── database concurrency ─────────────────────────────

    [Fact]
    public async Task AReader_DoesNotWaitForAWriterThatHasATransactionOpen()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "blocking.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "Blocking")).FullName;
        var root = db.AddRootFolder(rootDir);
        db.UpsertMediaBatch([NewItem(root.Id, Path.Combine(rootDir, "a.jpg"), "x")]);

        // A writer in the middle of a scan batch: its transaction has changed the table and is not committed yet.
        // (Opened shared, the way the app's own connections used to be, so that any cache sharing would show up.)
        var writerConnection = new SqliteConnectionStringBuilder
        {
            DataSource = db.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        using var writer = new SqliteConnection(writerConnection);
        writer.Open();
        using var transaction = writer.BeginTransaction();
        using (var update = writer.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE MediaFiles SET Rating = 3;";
            update.ExecuteNonQuery();
        }

        var read = Task.Run(() => db.QueryMedia());
        var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3))) == read;

        transaction.Commit();            // let a blocked reader go so the test can end either way
        await read;

        Assert.True(finished, "the reader waited for the writer's open transaction instead of reading the last committed data");
        Assert.Equal(0, Assert.Single(await read).Rating);   // it saw the committed state, not the half-done batch
    }

    [Fact]
    public async Task Queries_KeepWorking_WhileAScanBatchIsBeingWritten()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "concurrent.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "Concurrent")).FullName;
        var root = db.AddRootFolder(rootDir);

        bool writing = true;
        var errors = new List<Exception>();
        var writer = Task.Run(() =>
        {
            try
            {
                for (int batch = 0; batch < 25; batch++)
                {
                    var items = Enumerable.Range(0, 200)
                        .Select(index => NewItem(root.Id, Path.Combine(rootDir, $"b{batch}_{index}.jpg"), $"tag{index % 7}"))
                        .ToList();
                    db.UpsertMediaBatch(items);
                }
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add(ex);
            }
            finally
            {
                writing = false;
            }
        });

        int reads = 0;
        while (writing)
        {
            try
            {
                db.QueryMedia();
                db.GetLibraryCounts();
                db.GetFolderFileCounts();
                reads++;
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add(ex);
                break;
            }
        }
        await writer;

        Assert.Empty(errors);
        Assert.True(reads > 0);
        Assert.Equal(25 * 200, db.GetLibraryCounts().TotalCount);
    }

    // ───────────────────────────── scanner ─────────────────────────────

    [Fact]
    public async Task Scan_ReadsSeveralFilesAtOnce_AndIndexesEveryFileExactlyOnce()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "scan.db"));
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "Scan")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(rootDir, "sub")).FullName;
        for (int index = 0; index < 120; index++)
        {
            MakeFile(index % 2 == 0 ? rootDir : sub, $"p{index:D3}.jpg");
        }
        File.WriteAllText(Path.Combine(rootDir, "notes.txt"), "not media");
        db.AddRootFolder(rootDir);

        int current = 0, peak = 0, reads = 0;
        var metadata = new StubMetadataService
        {
            OnRead = _ =>
            {
                int now = Interlocked.Increment(ref current);
                int seen;
                while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
                Interlocked.Increment(ref reads);
                Thread.Sleep(10);
                Interlocked.Decrement(ref current);
            }
        };

        await new LibraryScanner(db, metadata).ScanAllRootsAsync();

        Assert.Equal(120, reads);
        Assert.Equal(120, db.GetLibraryCounts().TotalCount);
        Assert.Equal(120, db.QueryMedia().Select(item => item.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        if (Environment.ProcessorCount >= 4)
        {
            Assert.True(peak > 1, $"expected overlapping reads, saw at most {peak}");
        }

        // Nothing changed: the second scan reads nothing.
        reads = 0;
        await new LibraryScanner(db, metadata).ScanAllRootsAsync();
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task SyncFolder_TreatsAFolderWithATrailingSeparatorAsTheSameFolder()
    {
        using var db = new LibraryDatabase(Path.Combine(_tempDir, "sync.db"));
        var scanner = new LibraryScanner(db, new StubMetadataService());
        var rootDir = Directory.CreateDirectory(Path.Combine(_tempDir, "SyncRoot")).FullName;
        MakeFile(rootDir, "a.jpg");
        var root = db.AddRootFolder(rootDir);
        await scanner.ScanAllRootsAsync();

        scanner.SyncFolder(root.Id, rootDir + "\\");
        Assert.Equal(1, db.GetLibraryCounts().TotalCount);
    }

    // ───────────────────────────── ExifTool ─────────────────────────────

    [Fact]
    public void ExifTool_RunThatNeverEnds_IsKilledAfterTheTimeout_InsteadOfHangingTheEdit()
    {
        var fake = WriteCmd("hang.cmd", "@ping -n 40 127.0.0.1 >nul");
        var service = new ExifToolMetadataService(() => fake, TimeSpan.FromSeconds(1));
        var file = MakeFile(_tempDir, "x.mov");

        var started = DateTime.UtcNow;
        var ex = Assert.Throws<TimeoutException>(() => service.WriteRating(file, 3, preserveDateModified: true));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "the hung run was not stopped promptly");
        Assert.Contains("not changed", ex.Message);
    }

    [Fact]
    public void ExifTool_PassesTheExpectedArguments_AndReportsItsErrors()
    {
        var argsFile = Path.Combine(_tempDir, "args.txt");
        var ok = WriteCmd("ok.cmd", $"@echo %* > \"{argsFile}\"");
        var file = MakeFile(_tempDir, "x.heic");

        new ExifToolMetadataService(() => ok).WriteTags(file, ["a b", "c"], preserveDateModified: true);
        var recorded = File.ReadAllText(argsFile);
        Assert.Contains("-overwrite_original", recorded);
        Assert.Contains("-P", recorded);
        Assert.Contains("-XMP-dc:Subject+=a b", recorded);
        Assert.Contains("-XMP-dc:Subject+=c", recorded);

        var failing = WriteCmd("fail.cmd", "@echo oops 1>&2\r\n@exit /b 3");
        var ex = Assert.Throws<IOException>(() => new ExifToolMetadataService(() => failing).WriteRating(file, 2, false));
        Assert.Contains("exit 3", ex.Message);
        Assert.Contains("oops", ex.Message);
    }

    // ───────────────────────────── HEIF / HEIC / AVIF ─────────────────────────────

    public static IEnumerable<object[]> HeifLayouts()
    {
        foreach (int version in new[] { 0, 1, 2 })
        {
            yield return [version, false];
            yield return [version, true];
        }
    }

    [Theory]
    [MemberData(nameof(HeifLayouts))]
    public void Heif_TagsAndRating_AreStoredAsTheStandardXmpItem_WithoutMovingOrChangingThePicture(int ilocVersion, bool metaAfterMdat)
    {
        var heif = new HeifBuilder { IlocVersion = ilocVersion, MetaAfterMdat = metaAfterMdat };
        var path = Path.Combine(_tempDir, "pic.heic");
        File.WriteAllBytes(path, heif.Build());
        var mtime = new DateTime(2023, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, mtime);

        var xmp = new NativeXmpMetadataService();
        xmp.WriteTags(path, ["Alpha", "Beta"], preserveDateModified: true);

        var probe = HeifProbe.Parse(File.ReadAllBytes(path));
        Assert.Equal(HeifBuilder.ImageBytes, probe.ItemData(1));                       // the picture is where iloc says, byte for byte
        var xmpItem = probe.Items.Single(item => item.Type == "mime");
        Assert.Equal("application/rdf+xml", xmpItem.ContentType);
        Assert.Contains((xmpItem.Id, 1u), probe.DescribesReferences);                    // cdsc: XMP item describes the picture
        Assert.Contains("Alpha", Encoding.UTF8.GetString(probe.ItemData(xmpItem.Id)));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(path));

        Assert.True(xmp.TryReadXmpMetadata(path, out var tags, out _));
        Assert.Equal(["Alpha", "Beta"], tags.OrderBy(tag => tag));

        // Rating on top: both survive, the picture still resolves, and the packet is replaced, not piled up.
        long lengthAfterTags = new FileInfo(path).Length;
        xmp.WriteRating(path, 4, preserveDateModified: true);
        xmp.WriteRating(path, 2, preserveDateModified: true);

        var again = HeifProbe.Parse(File.ReadAllBytes(path));
        Assert.Equal(HeifBuilder.ImageBytes, again.ItemData(1));
        Assert.Single(again.Items, item => item.Type == "mime");
        Assert.Equal(2, again.TopLevel.Count(box => box == "mdat"));                    // the picture's, plus the one packet
        Assert.True(xmp.TryReadXmpMetadata(path, out tags, out int rating));
        Assert.Equal(2, rating);
        Assert.Equal(["Alpha", "Beta"], tags.OrderBy(tag => tag));
        Assert.True(new FileInfo(path).Length - lengthAfterTags < 600, "repeated edits must not keep growing the file");
    }

    [Theory]
    [MemberData(nameof(HeifLayouts))]
    public void Heif_AnXmpItemFromAnotherTool_IsReplaced_AndItsOldBytesAreBlankedOut(int ilocVersion, bool metaAfterMdat)
    {
        var heif = new HeifBuilder { IlocVersion = ilocVersion, MetaAfterMdat = metaAfterMdat, ExistingXmp = XmpWithTag("OldSecretTag") };
        var path = Path.Combine(_tempDir, "other.heic");
        File.WriteAllBytes(path, heif.Build());

        var xmp = new NativeXmpMetadataService();
        Assert.True(xmp.TryReadXmpMetadata(path, out var before, out _));
        Assert.Equal(["OldSecretTag"], before);

        xmp.WriteTags(path, ["Fresh"], preserveDateModified: false);

        var bytes = File.ReadAllBytes(path);
        Assert.DoesNotContain("OldSecretTag", Encoding.UTF8.GetString(bytes));        // a removed tag does not linger in the file
        var probe = HeifProbe.Parse(bytes);
        Assert.Equal(HeifBuilder.ImageBytes, probe.ItemData(1));
        Assert.Single(probe.Items, item => item.Type == "mime");                        // reused, not duplicated
        Assert.Single(probe.DescribesReferences);                                       // and not linked twice
        Assert.True(xmp.TryReadXmpMetadata(path, out var after, out _));
        Assert.Equal(["Fresh"], after);
    }

    [Fact]
    public void Heif_APacketOlderVersionsWroteInAUuidBox_IsStillReadAndIsMovedToTheStandardItem()
    {
        var heif = new HeifBuilder { LegacyUuidXmp = XmpWithTag("LegacyTag") };
        var path = Path.Combine(_tempDir, "legacy.heic");
        File.WriteAllBytes(path, heif.Build());

        var xmp = new NativeXmpMetadataService();
        Assert.True(xmp.TryReadXmpMetadata(path, out var legacy, out _));
        Assert.Equal(["LegacyTag"], legacy);

        xmp.WriteRating(path, 5, preserveDateModified: false);                          // keeps the legacy tags, adds the rating

        var bytes = File.ReadAllBytes(path);
        var probe = HeifProbe.Parse(bytes);
        Assert.DoesNotContain("uuid", probe.TopLevel);                                  // the old box is gone
        Assert.Equal(HeifBuilder.ImageBytes, probe.ItemData(1));
        Assert.True(xmp.TryReadXmpMetadata(path, out var tags, out int rating));
        Assert.Equal(["LegacyTag"], tags);
        Assert.Equal(5, rating);
    }

    [Fact]
    public void Heif_ImageSequencesAndFragments_AreRefusedAndLeftUntouched()
    {
        var heif = new HeifBuilder { ExtraTopLevel = "moov" };
        var path = Path.Combine(_tempDir, "sequence.avif");
        var original = heif.Build();
        File.WriteAllBytes(path, original);

        Assert.Throws<NotSupportedException>(() => new NativeXmpMetadataService().WriteTags(path, ["x"], preserveDateModified: false));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".tagshelf.tmp"));
    }

    [Fact]
    public void Heif_AFileThatIsNotLaidOutAsExpected_IsRefusedInsteadOfGuessedAt()
    {
        var heif = new HeifBuilder();
        var original = heif.Build().Concat(new byte[] { 1, 2, 3 }).ToArray();          // junk after the last box
        var path = Path.Combine(_tempDir, "junk.heic");
        File.WriteAllBytes(path, original);

        Assert.Throws<NotSupportedException>(() => new NativeXmpMetadataService().WriteRating(path, 3, preserveDateModified: false));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    // ───────────────────────────── MP4 / MOV in place ─────────────────────────────

    [Fact]
    public void Mp4_TagsAndRating_AreWrittenAtTheEnd_WithoutRewritingTheFile()
    {
        var path = Path.Combine(_tempDir, "clip.mp4");
        var movie = Mp4(withXmp: null, lastBoxSizeZero: false);
        File.WriteAllBytes(path, movie);
        var mtime = new DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, mtime);

        // A second name for the same file data: an in-place edit shows up through it, a copy-and-replace would not.
        var link = Path.Combine(_tempDir, "clip-link.mp4");
        Assert.True(CreateHardLink(link, path, IntPtr.Zero));

        var xmp = new NativeXmpMetadataService();
        xmp.WriteTags(path, ["Holiday"], preserveDateModified: true);
        xmp.WriteRating(path, 3, preserveDateModified: true);

        var viaLink = File.ReadAllBytes(link);
        Assert.Equal(File.ReadAllBytes(path), viaLink);                                  // same file, edited where it lay
        Assert.Equal(movie, viaLink[..movie.Length]);                                    // everything that was there is untouched
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(path));

        Assert.True(xmp.TryReadXmpMetadata(path, out var tags, out int rating));
        Assert.Equal(["Holiday"], tags);
        Assert.Equal(3, rating);

        // Editing again replaces the packet at the end rather than stacking another.
        xmp.WriteTags(path, [], preserveDateModified: true);
        var finalBytes = File.ReadAllBytes(path);
        Assert.Equal(movie, finalBytes[..movie.Length]);
        Assert.Equal(1, CountOccurrences(finalBytes, HeifXmpUuid));
        Assert.True(xmp.TryReadXmpMetadata(path, out tags, out rating));
        Assert.Empty(tags);
        Assert.Equal(3, rating);
    }

    [Fact]
    public void Mp4_AnOlderPacketInTheMiddle_IsBlankedWithoutMovingAnything_AndTheLastBoxKeepsItsOwnSize()
    {
        var path = Path.Combine(_tempDir, "mid.mov");
        var movie = Mp4(withXmp: XmpWithTag("MiddleTag"), lastBoxSizeZero: true);        // packet before mdat; mdat "runs to the end"
        File.WriteAllBytes(path, movie);

        var xmp = new NativeXmpMetadataService();
        Assert.True(xmp.TryReadXmpMetadata(path, out var before, out _));
        Assert.Equal(["MiddleTag"], before);

        xmp.WriteTags(path, ["Edited"], preserveDateModified: false);

        var bytes = File.ReadAllBytes(path);
        Assert.DoesNotContain("MiddleTag", Encoding.UTF8.GetString(bytes));
        Assert.True(bytes.Length > movie.Length);                                         // it only grew, at the end
        Assert.True(xmp.TryReadXmpMetadata(path, out var after, out _));
        Assert.Equal(["Edited"], after);

        // The mdat that used to run to the end of the file now has an explicit size, so the new box is not swallowed by it.
        var boxes = TopLevelBoxes(bytes);
        Assert.Equal(["ftyp", "moov", "free", "mdat", "uuid"], boxes.Select(box => box.Type));
        Assert.NotEqual(0u, boxes.Single(box => box.Type == "mdat").Size32);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static readonly byte[] HeifXmpUuid =
    [
        0xBE, 0x7A, 0xCF, 0xCB, 0x97, 0xA9, 0x42, 0xE8, 0x9C, 0x71, 0x99, 0x94, 0x91, 0xE3, 0xAF, 0xAC
    ];

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    private string WriteCmd(string name, string body)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, body + "\r\n");
        return path;
    }

    private static string MakeFile(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[32]);
        return path;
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

    private static byte[] XmpWithTag(string tag) => Encoding.UTF8.GetBytes(
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        "<rdf:Description xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:subject><rdf:Bag>" +
        $"<rdf:li>{tag}</rdf:li></rdf:Bag></dc:subject></rdf:Description></rdf:RDF></x:xmpmeta>");

    private static int CountOccurrences(byte[] haystack, byte[] needle)
    {
        int count = 0;
        for (int index = 0; index <= haystack.Length - needle.Length; index++)
        {
            if (haystack.AsSpan(index, needle.Length).SequenceEqual(needle)) count++;
        }
        return count;
    }

    private sealed class StubMetadataService : IMetadataService
    {
        public Action<string>? OnRead { get; set; }

        public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
        {
            OnRead?.Invoke(filePath);
            return new MediaMetadata([], null, 16, 16, 0);
        }

        public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified) { }
        public void WriteRating(string filePath, int rating, bool preserveDateModified) { }
    }

    // ── ISO base media building blocks (written independently of the production code) ──

    private static byte[] U16(int value) { var bytes = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value); return bytes; }
    private static byte[] U32(long value) { var bytes = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value); return bytes; }
    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
    private static byte[] Box(string type, params byte[][] parts) { var body = Cat(parts); return Cat(U32(8 + body.Length), Ascii(type), body); }
    private static byte[] FullBox(string type, int version, params byte[][] parts) => Box(type, Cat([(byte)version, 0, 0, 0], Cat(parts)));

    private static byte[] Mp4(byte[]? withXmp, bool lastBoxSizeZero)
    {
        var ftyp = Box("ftyp", Ascii("isom"), U32(0), Ascii("isom"));
        var moov = Box("moov", Box("mvhd", new byte[100]));
        var payload = Enumerable.Range(0, 5000).Select(index => (byte)(index * 13 + 5)).ToArray();
        var mdat = lastBoxSizeZero ? Cat(U32(0), Ascii("mdat"), payload) : Box("mdat", payload);
        var xmpBox = withXmp is null ? [] : Box("uuid", HeifXmpUuid, withXmp);
        return Cat(ftyp, moov, xmpBox, mdat);
    }

    private static List<(string Type, uint Size32)> TopLevelBoxes(byte[] bytes)
    {
        var boxes = new List<(string, uint)>();
        long pos = 0;
        while (pos + 8 <= bytes.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan((int)pos));
            boxes.Add((Encoding.ASCII.GetString(bytes, (int)pos + 4, 4), size));
            pos += size == 0 ? bytes.Length - pos : size;
        }
        return boxes;
    }

    /// <summary>A minimal but structurally real HEIF file: ftyp, meta (hdlr, pitm, iinf, iloc [, iref]), mdat.</summary>
    private sealed class HeifBuilder
    {
        public static readonly byte[] ImageBytes = Enumerable.Range(0, 200).Select(index => (byte)(index * 7 + 3)).ToArray();

        public int IlocVersion { get; init; } = 1;
        public bool MetaAfterMdat { get; init; }
        public byte[]? ExistingXmp { get; init; }              // an XMP item (item 2) stored inside the main mdat, as another tool would
        public byte[]? LegacyUuidXmp { get; init; }            // a packet in an Adobe uuid box at the end, as older versions of the app wrote
        public string? ExtraTopLevel { get; init; }

        public byte[] Build()
        {
            var ftyp = Box("ftyp", Ascii("heic"), U32(0), Ascii("mif1"), Ascii("heic"));
            var mdatPayload = ExistingXmp is null ? ImageBytes : Cat(ImageBytes, ExistingXmp);
            var mdat = Box("mdat", mdatPayload);
            var extra = ExtraTopLevel is null ? [] : Box(ExtraTopLevel, new byte[16]);
            var legacy = LegacyUuidXmp is null ? [] : Box("uuid", HeifXmpUuid, LegacyUuidXmp);

            // iloc's size does not depend on the offsets, so build the meta once to learn its size, then for real.
            byte[] meta = BuildMeta(0, 0);
            long metaSize = meta.Length;
            long mdatStart = MetaAfterMdat ? ftyp.Length : ftyp.Length + metaSize;
            long payloadStart = mdatStart + 8;
            meta = BuildMeta(payloadStart, payloadStart + ImageBytes.Length);

            return MetaAfterMdat
                ? Cat(ftyp, mdat, meta, extra, legacy)
                : Cat(ftyp, meta, mdat, extra, legacy);
        }

        private byte[] BuildMeta(long imageOffset, long xmpOffset)
        {
            var hdlr = FullBox("hdlr", 0, U32(0), Ascii("pict"), new byte[12], [0]);
            var pitm = FullBox("pitm", 0, U16(1));

            var infes = new List<byte[]> { FullBox("infe", 2, U16(1), U16(0), Ascii("hvc1"), [0]) };
            if (ExistingXmp is not null)
            {
                infes.Add(FullBox("infe", 2, U16(2), U16(0), Ascii("mime"), [0], Ascii("application/rdf+xml"), [0]));
            }
            var iinf = FullBox("iinf", 0, U16(infes.Count), Cat(infes.ToArray()));

            var entries = new List<(int Id, long Offset, long Length)> { (1, imageOffset, ImageBytes.Length) };
            if (ExistingXmp is not null) entries.Add((2, xmpOffset, ExistingXmp.Length));
            var iloc = BuildIloc(entries);

            var children = new List<byte[]> { hdlr, pitm, iinf, iloc };
            if (ExistingXmp is not null) children.Add(FullBox("iref", 0, Box("cdsc", U16(2), U16(1), U16(1))));
            return FullBox("meta", 0, Cat(children.ToArray()));
        }

        private byte[] BuildIloc(List<(int Id, long Offset, long Length)> entries)
        {
            var parts = new List<byte[]> { new byte[] { 0x44 }, new byte[] { 0x00 } };    // 4-byte offsets and lengths, no base offset / index
            parts.Add(IlocVersion < 2 ? U16(entries.Count) : U32(entries.Count));
            foreach (var (id, offset, length) in entries)
            {
                parts.Add(IlocVersion < 2 ? U16(id) : U32(id));
                if (IlocVersion >= 1) parts.Add(U16(0));                                  // construction method: file offset
                parts.Add(U16(0));                                                         // data reference
                parts.Add(U16(1));                                                         // extent count
                parts.Add(U32(offset));
                parts.Add(U32(length));
            }
            return FullBox("iloc", IlocVersion, Cat(parts.ToArray()));
        }
    }

    /// <summary>A small, separate HEIF reader used only to check the production writer's output.</summary>
    private sealed class HeifProbe
    {
        public sealed record Item(uint Id, string Type, string? ContentType);

        private byte[] _file = [];
        private readonly Dictionary<uint, List<(long Offset, long Length)>> _extents = [];

        public List<string> TopLevel { get; } = [];
        public List<Item> Items { get; } = [];
        public List<(uint From, uint To)> DescribesReferences { get; } = [];

        public byte[] ItemData(uint id)
        {
            var data = new List<byte>();
            foreach (var (offset, length) in _extents[id])
            {
                data.AddRange(_file.AsSpan((int)offset, (int)length).ToArray());
            }
            return data.ToArray();
        }

        public static HeifProbe Parse(byte[] file)
        {
            var probe = new HeifProbe { _file = file };
            long pos = 0;
            while (pos < file.Length)
            {
                uint size = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)pos));
                string type = Encoding.ASCII.GetString(file, (int)pos + 4, 4);
                Assert.True(size >= 8 && pos + size <= file.Length, $"top-level box '{type}' at {pos} has a bad size {size}");
                probe.TopLevel.Add(type);
                if (type == "meta") probe.ParseMeta(file.AsSpan((int)pos + 12, (int)size - 12).ToArray());
                pos += size;
            }
            return probe;
        }

        private void ParseMeta(byte[] children)
        {
            int pos = 0;
            while (pos < children.Length)
            {
                int size = (int)BinaryPrimitives.ReadUInt32BigEndian(children.AsSpan(pos));
                string type = Encoding.ASCII.GetString(children, pos + 4, 4);
                Assert.True(size >= 8 && pos + size <= children.Length, $"meta child '{type}' has a bad size {size}");
                var box = children.AsSpan(pos, size).ToArray();
                if (type == "iinf") ParseIinf(box);
                else if (type == "iloc") ParseIloc(box);
                else if (type == "iref") ParseIref(box);
                pos += size;
            }
        }

        private void ParseIinf(byte[] box)
        {
            int count = BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(12));
            int pos = 14;
            for (int index = 0; index < count; index++)
            {
                int size = (int)BinaryPrimitives.ReadUInt32BigEndian(box.AsSpan(pos));
                var infe = box.AsSpan(pos, size).ToArray();
                Assert.Equal("infe", Encoding.ASCII.GetString(infe, 4, 4));
                uint id = BinaryPrimitives.ReadUInt16BigEndian(infe.AsSpan(12));
                string type = Encoding.ASCII.GetString(infe, 16, 4);
                string? contentType = null;
                if (type == "mime")
                {
                    int nameEnd = Array.IndexOf(infe, (byte)0, 20);
                    int typeEnd = Array.IndexOf(infe, (byte)0, nameEnd + 1);
                    contentType = Encoding.ASCII.GetString(infe, nameEnd + 1, typeEnd - nameEnd - 1);
                }
                Items.Add(new Item(id, type, contentType));
                pos += size;
            }
            Assert.Equal(box.Length, pos);   // the declared count and the box size agree
        }

        private void ParseIloc(byte[] box)
        {
            int version = box[8];
            int offsetSize = box[12] >> 4, lengthSize = box[12] & 15, baseSize = box[13] >> 4, indexSize = version >= 1 ? box[13] & 15 : 0;
            int pos = 14;
            long Read(int size)
            {
                long value = size switch
                {
                    0 => 0,
                    4 => BinaryPrimitives.ReadUInt32BigEndian(box.AsSpan(pos)),
                    _ => (long)BinaryPrimitives.ReadUInt64BigEndian(box.AsSpan(pos))
                };
                pos += size;
                return value;
            }

            long count;
            if (version < 2) { count = BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos)); pos += 2; }
            else { count = BinaryPrimitives.ReadUInt32BigEndian(box.AsSpan(pos)); pos += 4; }

            for (long entry = 0; entry < count; entry++)
            {
                uint id;
                if (version < 2) { id = BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos)); pos += 2; }
                else { id = BinaryPrimitives.ReadUInt32BigEndian(box.AsSpan(pos)); pos += 4; }
                if (version >= 1)
                {
                    Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos)) & 0xF);   // file offsets
                    pos += 2;
                }
                pos += 2;                                                                            // data reference
                long baseOffset = Read(baseSize);
                int extentCount = BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos));
                pos += 2;
                var list = new List<(long, long)>();
                for (int extent = 0; extent < extentCount; extent++)
                {
                    if (indexSize > 0) Read(indexSize);
                    long offset = Read(offsetSize);
                    long length = Read(lengthSize);
                    list.Add((baseOffset + offset, length));
                }
                _extents[id] = list;
            }
            Assert.Equal(box.Length, pos);
        }

        private void ParseIref(byte[] box)
        {
            int pos = 12;
            while (pos < box.Length)
            {
                int size = (int)BinaryPrimitives.ReadUInt32BigEndian(box.AsSpan(pos));
                string type = Encoding.ASCII.GetString(box, pos + 4, 4);
                if (type == "cdsc")
                {
                    uint from = BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos + 8));
                    int count = BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos + 10));
                    for (int index = 0; index < count; index++)
                    {
                        DescribesReferences.Add((from, BinaryPrimitives.ReadUInt16BigEndian(box.AsSpan(pos + 12 + 2 * index))));
                    }
                }
                pos += size;
            }
        }
    }
}
