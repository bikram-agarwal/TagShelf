using TagShelf.Core.Diagnostics;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;
using Xunit;

namespace TagShelf.Core.Tests;

[Collection("DiagnosticLog")]
public sealed class DiagnosticLogTests : IDisposable
{
    private readonly string _tempDir;

    public DiagnosticLogTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TagShelfDiagTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        DiagnosticLog.Shutdown();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void Scrub_ReplacesUserProfileAndWindowsUserPaths()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string input = $"Error reading {userProfile}\\Pictures\\secret.jpg and D:\\Users\\Alice\\Videos\\clip.mp4 and E:/Users/Bob/test.png";

        string scrubbed = DiagnosticLog.Scrub(input);

        Assert.DoesNotContain(userProfile, scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%\\Pictures\\secret.jpg", scrubbed);
        Assert.Contains("D:\\Users\\<user>\\Videos\\clip.mp4", scrubbed);
        Assert.Contains("E:/Users/<user>/test.png", scrubbed);
    }

    [Fact]
    public void DescribeFileExtension_NeverExposesFileName()
    {
        Assert.Equal(".heic", DiagnosticLog.DescribeFileExtension(@"C:\Users\Alice\Private\family_vacation.HEIC"));
        Assert.Equal("<no-ext>", DiagnosticLog.DescribeFileExtension(@"C:\Users\Alice\Private\README"));
        Assert.Equal("<empty>", DiagnosticLog.DescribeFileExtension(string.Empty));
    }

    [Fact]
    public void VerboseToggle_ControlsVerboseEntries()
    {
        DiagnosticLog.Initialize(_tempDir, verboseEnabled: false);

        DiagnosticLog.Info("Test", "always-visible-entry");
        DiagnosticLog.Verbose("Test", "suppressed-verbose-entry");
        DiagnosticLog.VerboseEnabled = true;
        DiagnosticLog.Verbose("Test", "enabled-verbose-entry");

        string report = DiagnosticLog.BuildDiagnosticReport(
            new Dictionary<string, string> { ["App Version"] = "v0.1.0" },
            new Dictionary<string, string> { ["Root Folders"] = "1" });

        Assert.Contains("always-visible-entry", report);
        Assert.DoesNotContain("suppressed-verbose-entry", report);
        Assert.Contains("enabled-verbose-entry", report);
        Assert.Contains("Verbose Logging: Enabled", report);
    }

    [Fact]
    public void Rotation_CapsFileSizeAndStitchesPreviousAndActiveInOrder()
    {
        // Use a small 4 KB per-file cap (8 KB total) to exercise two-file rotation quickly.
        DiagnosticLog.Initialize(_tempDir, verboseEnabled: false, maxSingleFileBytes: 4 * 1024);

        string payload = new('X', 400);
        for (int index = 0; index < 25; index++)
        {
            DiagnosticLog.Info("Rotation", $"entry-{index:D2}-{payload}");
        }

        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));
        Assert.True(File.Exists(DiagnosticLog.PreviousLogPath));
        Assert.True(File.Exists(DiagnosticLog.ActiveLogPath));
        Assert.True(DiagnosticLog.GetCurrentLogSizeBytes() <= 8 * 1024 + 1024);

        string report = DiagnosticLog.BuildDiagnosticReport(
            new Dictionary<string, string>(),
            new Dictionary<string, string>());

        int entry20Pos = report.IndexOf("entry-20-", StringComparison.Ordinal);
        int entry24Pos = report.IndexOf("entry-24-", StringComparison.Ordinal);
        Assert.True(entry20Pos >= 0);
        Assert.True(entry24Pos > entry20Pos);
    }

    [Fact]
    public void RecordCrash_WritesMarkerAndConsumeDeletesIt()
    {
        DiagnosticLog.Initialize(_tempDir, verboseEnabled: false);
        Assert.False(DiagnosticLog.HasPendingCrashMarker());

        var exception = new InvalidOperationException(@"Failed at C:\Users\Someone\secret\path");
        DiagnosticLog.RecordCrash("UnitTest", exception);

        Assert.True(DiagnosticLog.HasPendingCrashMarker());
        string? marker = DiagnosticLog.ConsumeCrashMarker();
        Assert.NotNull(marker);
        Assert.Contains("InvalidOperationException", marker);
        Assert.DoesNotContain("Someone", marker);
        Assert.False(DiagnosticLog.HasPendingCrashMarker());
        Assert.Null(DiagnosticLog.ConsumeCrashMarker());

        string report = DiagnosticLog.BuildDiagnosticReport(
            new Dictionary<string, string>(),
            new Dictionary<string, string>());
        Assert.Contains("[CRASH] [UnitTest]", report);
        Assert.DoesNotContain("Someone", report);
    }

    [Fact]
    public void ClearLogs_RemovesLogFiles()
    {
        DiagnosticLog.Initialize(_tempDir, verboseEnabled: false);
        DiagnosticLog.Info("Test", "before-clear-entry");
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(3)));

        DiagnosticLog.ClearLogs();
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(3)));

        string report = DiagnosticLog.BuildDiagnosticReport(
            new Dictionary<string, string>(),
            new Dictionary<string, string>());

        Assert.DoesNotContain("before-clear-entry", report);
        Assert.Contains("Diagnostic logs cleared by user.", report);
    }

    [Fact]
    public void LibraryDatabase_PersistsVerboseLoggingAndReturnsDiagnosticStats()
    {
        string dbPath = Path.Combine(_tempDir, "library.db");
        using var db = new LibraryDatabase(dbPath);

        var loadedDefault = db.LoadSettings();
        Assert.False(loadedDefault.VerboseLogging);

        loadedDefault.VerboseLogging = true;
        db.SaveSettings(loadedDefault);

        var reloaded = db.LoadSettings();
        Assert.True(reloaded.VerboseLogging);

        var stats = db.GetDiagnosticStats();
        Assert.Equal(0, stats.RootFolderCount);
        Assert.Equal(0, stats.MediaFileCount);
        Assert.True(stats.DatabaseSizeBytes > 0);
    }
}
