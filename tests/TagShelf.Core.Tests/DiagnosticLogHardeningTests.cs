using TagShelf.Core.Diagnostics;
using Xunit;

namespace TagShelf.Core.Tests;

[Collection("DiagnosticLog")]
public sealed class DiagnosticLogHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public DiagnosticLogHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TagShelfDiagHardening_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        DiagnosticLog.Shutdown();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void Scrub_DoesNotKeepThePartOfAnotherAccountsNameThatFollowsTheProfileFolder()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');

        // "C:\Users\Bob" must not turn "C:\Users\BobBackup" into "%USERPROFILE%Backup": that leaks the other name.
        string otherAccount = DiagnosticLog.Scrub(profile + "Backup\\file.txt");
        Assert.DoesNotContain("Backup", otherAccount);

        // ...while the real profile folder is still recognised wherever it ends: before a separator, at the end of the
        // text, and before the punctuation a sentence puts after a path.
        Assert.Equal("%USERPROFILE%\\Pictures", DiagnosticLog.Scrub(profile + "\\Pictures"));
        Assert.Equal("path=%USERPROFILE%", DiagnosticLog.Scrub("path=" + profile));
        Assert.Equal("failed at %USERPROFILE%: access denied", DiagnosticLog.Scrub("failed at " + profile + ": access denied"));
        Assert.Equal("in %USERPROFILE% and more", DiagnosticLog.Scrub("in " + profile + " and more"));
    }

    [Fact]
    public void ClearLogs_AlsoRemovesTheReportFilesMadeForBugReports_ButNothingElse()
    {
        DiagnosticLog.Initialize(_tempDir);
        DiagnosticLog.Info("Test", "entry");
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(3)));

        string export1 = Path.Combine(DiagnosticLog.DiagnosticsDirectory, "tagshelf-diagnostics-20260101-000000.txt");
        string export2 = Path.Combine(DiagnosticLog.DiagnosticsDirectory, "tagshelf-diagnostics-20260102-000000.txt");
        string unrelated = Path.Combine(DiagnosticLog.DiagnosticsDirectory, "notes.txt");
        File.WriteAllText(export1, "a whole copy of the log");
        File.WriteAllText(export2, "another one");
        File.WriteAllText(unrelated, "not ours to delete");

        DiagnosticLog.ClearLogs();
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(3)));

        Assert.False(File.Exists(export1));
        Assert.False(File.Exists(export2));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void DeleteExportedReports_LeavesTheLiveLogAlone()
    {
        DiagnosticLog.Initialize(_tempDir);
        DiagnosticLog.Info("Test", "keep-me");
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(3)));

        string export = Path.Combine(DiagnosticLog.DiagnosticsDirectory, "tagshelf-diagnostics-20260101-000000.txt");
        File.WriteAllText(export, "old report");

        DiagnosticLog.DeleteExportedReports();

        Assert.False(File.Exists(export));
        Assert.Contains("keep-me", File.ReadAllText(DiagnosticLog.ActiveLogPath));
    }

    [Fact]
    public void AnErrorThatTheAppSurvives_LeavesNoCrashMarker()
    {
        // App.OnUnhandledException logs an exception it keeps running through as an error. Only RecordCrash may leave the
        // marker that makes the next launch say "closed unexpectedly".
        DiagnosticLog.Initialize(_tempDir);

        DiagnosticLog.Error("WinUI.UnhandledException", "handled", new InvalidOperationException("boom"));
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(3)));
        Assert.False(DiagnosticLog.HasPendingCrashMarker());

        DiagnosticLog.RecordCrash("Test", new InvalidOperationException("fatal"));
        Assert.True(DiagnosticLog.HasPendingCrashMarker());
    }

    [Fact]
    public void TheWriterKeepsWorkingAfterAFlushTimedOut()
    {
        DiagnosticLog.Initialize(_tempDir);
        for (int index = 0; index < 2000; index++) DiagnosticLog.Info("Busy", new string('x', 300));

        // Too short to be met: the caller gives up (and disposes its wait handle) while the writer is still busy.
        DiagnosticLog.Flush(TimeSpan.FromMilliseconds(1));
        for (int index = 0; index < 20; index++) DiagnosticLog.Info("After", $"after-timeout-entry-{index}");

        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(10)), "the writer stopped processing the queue");
        Assert.Contains("after-timeout-entry-19", File.ReadAllText(DiagnosticLog.ActiveLogPath));
    }
}
