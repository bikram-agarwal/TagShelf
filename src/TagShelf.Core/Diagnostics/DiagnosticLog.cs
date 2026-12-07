using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace TagShelf.Core.Diagnostics;

/// <summary>
/// Thread-safe, bounded rolling diagnostic logger for TagShelf.
/// Uses a two-file rotation scheme (2 x 2.5 MB = 5 MB max total) under &lt;DataDir&gt;\diagnostics\
/// and always scrubs user profile paths and Windows usernames before writing.
/// </summary>
public static partial class DiagnosticLog
{
    public const long MaxTotalLogBytes = 5L * 1024 * 1024;
    public const long MaxSingleFileBytes = MaxTotalLogBytes / 2;

    private const string DiagnosticsFolderName = "diagnostics";
    private const string ActiveLogFileName = "tagshelf-diagnostics.log";
    private const string PreviousLogFileName = "tagshelf-diagnostics.prev.log";
    private const string CrashMarkerFileName = "last-crash.flag";
    private const string LegacyCrashLogFileName = "crash.log";

    private static readonly object LifecycleLock = new();
    private static readonly object FileIoLock = new();
    private static readonly string UserProfilePath =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    private static readonly string UserProfileForwardSlash = UserProfilePath.Replace('\\', '/');

    // The profile folder only counts when it ends there: with a plain text replace, another account whose name merely
    // starts with this one ("C:\Users\Bob" and "C:\Users\BobBackup") would keep the rest of its name in the log.
    private static readonly Regex? UserProfileRegex = BuildProfileRegex(UserProfilePath);
    private static readonly Regex? UserProfileForwardSlashRegex =
        string.Equals(UserProfileForwardSlash, UserProfilePath, StringComparison.OrdinalIgnoreCase)
            ? null
            : BuildProfileRegex(UserProfileForwardSlash);

    /// <summary>Name pattern of the report files saved into the diagnostics folder for dragging into a bug report.</summary>
    public const string ExportedReportSearchPattern = "tagshelf-diagnostics-*.txt";

    private static BlockingCollection<LogWorkItem>? _queue;
    private static Thread? _writerThread;
    private static volatile bool _initialized;
    private static volatile bool _verboseEnabled;
    private static long _maxSingleFileBytes = MaxSingleFileBytes;

    public static bool IsInitialized => _initialized;

    public static bool VerboseEnabled
    {
        get => _verboseEnabled;
        set => _verboseEnabled = value;
    }

    public static string DataDirectory { get; private set; } = string.Empty;
    public static string DiagnosticsDirectory { get; private set; } = string.Empty;
    public static string ActiveLogPath { get; private set; } = string.Empty;
    public static string PreviousLogPath { get; private set; } = string.Empty;
    public static string CrashMarkerPath { get; private set; } = string.Empty;
    public static string LegacyCrashLogPath { get; private set; } = string.Empty;

    private readonly record struct LogWorkItem(string? Entry, ManualResetEventSlim? FlushSignal, bool ClearLogs);

    public static void Initialize(string dataDirectory, bool verboseEnabled = false, long maxSingleFileBytes = MaxSingleFileBytes)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("Data directory must be provided.", nameof(dataDirectory));
        }

        lock (LifecycleLock)
        {
            ShutdownWriterLocked();

            DataDirectory = dataDirectory;
            DiagnosticsDirectory = Path.Combine(dataDirectory, DiagnosticsFolderName);
            ActiveLogPath = Path.Combine(DiagnosticsDirectory, ActiveLogFileName);
            PreviousLogPath = Path.Combine(DiagnosticsDirectory, PreviousLogFileName);
            CrashMarkerPath = Path.Combine(DiagnosticsDirectory, CrashMarkerFileName);
            LegacyCrashLogPath = Path.Combine(dataDirectory, LegacyCrashLogFileName);
            _maxSingleFileBytes = Math.Max(4 * 1024, maxSingleFileBytes);
            _verboseEnabled = verboseEnabled;

            Directory.CreateDirectory(DiagnosticsDirectory);

            var queue = new BlockingCollection<LogWorkItem>(boundedCapacity: 4096);
            _queue = queue;
            _writerThread = new Thread(() => RunWriterLoop(queue))
            {
                Name = "TagShelf.DiagnosticLogWriter",
                IsBackground = true
            };
            _writerThread.Start();
            _initialized = true;
        }
    }

    public static void Info(string category, string message) => Enqueue("INFO", category, message, exception: null);

    public static void Warn(string category, string message, Exception? exception = null) => Enqueue("WARN", category, message, exception);

    public static void Error(string category, string message, Exception? exception = null) => Enqueue("ERROR", category, message, exception);

    public static void Verbose(string category, string message)
    {
        if (!_verboseEnabled) return;
        Enqueue("VERBOSE", category, message, exception: null);
    }

    /// <summary>
    /// Writes a crash entry synchronously and creates the startup crash marker so the next launch
    /// can prompt the user to export diagnostic logs. Never throws.
    /// </summary>
    public static void RecordCrash(string source, Exception? exception, string? message = null)
    {
        try
        {
            if (!_initialized) return;

            var summaryBuilder = new StringBuilder();
            summaryBuilder.Append("Unhandled crash from ").Append(source);
            if (!string.IsNullOrWhiteSpace(message))
            {
                summaryBuilder.Append(": ").Append(message);
            }
            else if (exception is not null)
            {
                summaryBuilder.Append(": ").Append(exception.GetType().Name).Append(" - ").Append(exception.Message);
            }

            string formattedEntry = FormatEntry("CRASH", source, summaryBuilder.ToString(), exception);

            // Best-effort flush of any queued breadcrumbs before writing the crash itself.
            Flush(TimeSpan.FromMilliseconds(500));

            lock (FileIoLock)
            {
                WriteEntryToDiskLocked(formattedEntry);
                Directory.CreateDirectory(DiagnosticsDirectory);
                string markerContent = $"{DateTimeOffset.UtcNow:O}|{Scrub(summaryBuilder.ToString())}";
                File.WriteAllText(CrashMarkerPath, markerContent, Encoding.UTF8);
            }
        }
        catch
        {
            // Crash logging must never throw.
        }
    }

    public static bool HasPendingCrashMarker()
    {
        try
        {
            return _initialized && File.Exists(CrashMarkerPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads and deletes the crash marker written by a previous crashed session, returning a scrubbed
    /// summary line if one was present.
    /// </summary>
    public static string? ConsumeCrashMarker()
    {
        try
        {
            if (!_initialized) return null;

            lock (FileIoLock)
            {
                if (!File.Exists(CrashMarkerPath)) return null;
                string content = File.ReadAllText(CrashMarkerPath, Encoding.UTF8).Trim();
                File.Delete(CrashMarkerPath);
                return string.IsNullOrWhiteSpace(content) ? "Previous session terminated unexpectedly." : Scrub(content);
            }
        }
        catch
        {
            return null;
        }
    }

    public static bool Flush(TimeSpan timeout)
    {
        var queue = _queue;
        if (!_initialized || queue is null) return true;

        using var signal = new ManualResetEventSlim(false);
        try
        {
            if (!queue.TryAdd(new LogWorkItem(Entry: null, FlushSignal: signal, ClearLogs: false), (int)Math.Min(timeout.TotalMilliseconds, 1000)))
            {
                return false;
            }
            return signal.Wait(timeout);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public static long GetCurrentLogSizeBytes()
    {
        if (!_initialized) return 0;

        lock (FileIoLock)
        {
            return LengthOrZero(PreviousLogPath) + LengthOrZero(ActiveLogPath);
        }
    }

    private static long LengthOrZero(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch
        {
            return 0;   // gone or locked between looking and asking: it just isn't counted
        }
    }

    public static void ClearLogs()
    {
        if (!_initialized) return;

        var queue = _queue;
        if (queue is not null)
        {
            using var signal = new ManualResetEventSlim(false);
            try
            {
                if (queue.TryAdd(new LogWorkItem(Entry: null, FlushSignal: signal, ClearLogs: true), 1000))
                {
                    signal.Wait(TimeSpan.FromSeconds(2));
                    Info("Diagnostics", "Diagnostic logs cleared by user.");
                    return;
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        lock (FileIoLock)
        {
            ClearLogFilesLocked();
        }
        Info("Diagnostics", "Diagnostic logs cleared by user.");
    }

    public static string BuildDiagnosticReport(
        IReadOnlyDictionary<string, string> environmentInfo,
        IReadOnlyDictionary<string, string> appStateSnapshot)
    {
        Flush(TimeSpan.FromSeconds(2));

        var report = new StringBuilder(16 * 1024);
        report.AppendLine("========================================================================");
        report.AppendLine("TagShelf Diagnostic Report");
        report.AppendLine("========================================================================");
        report.AppendLine($"Generated (UTC): {DateTimeOffset.UtcNow:O}");
        report.AppendLine($"Verbose Logging: {(VerboseEnabled ? "Enabled" : "Disabled")}");
        report.AppendLine();

        report.AppendLine("--- Environment ---");
        foreach (var entry in environmentInfo)
        {
            report.Append(entry.Key).Append(": ").AppendLine(Scrub(entry.Value));
        }
        report.AppendLine();

        report.AppendLine("--- App & Library State ---");
        foreach (var entry in appStateSnapshot)
        {
            report.Append(entry.Key).Append(": ").AppendLine(Scrub(entry.Value));
        }
        report.AppendLine();

        report.AppendLine("--- Diagnostic Log ---");
        string logBody = ReadCombinedLogText();
        if (string.IsNullOrWhiteSpace(logBody))
        {
            report.AppendLine("(No log entries recorded)");
        }
        else
        {
            report.Append(logBody);
            if (!logBody.EndsWith('\n'))
            {
                report.AppendLine();
            }
        }

        string legacyCrash = ReadLegacyCrashLogText();
        if (!string.IsNullOrWhiteSpace(legacyCrash))
        {
            report.AppendLine();
            report.AppendLine("--- Legacy crash.log ---");
            report.Append(legacyCrash);
            if (!legacyCrash.EndsWith('\n'))
            {
                report.AppendLine();
            }
        }

        return Scrub(report.ToString());
    }

    /// <summary>
    /// Returns only the file extension (e.g. ".jpg" or "&lt;no-ext&gt;") so routine logs never
    /// expose personal media filenames.
    /// </summary>
    public static string DescribeFileExtension(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return "<empty>";
        string extension = Path.GetExtension(filePath);
        return string.IsNullOrWhiteSpace(extension) ? "<no-ext>" : extension.ToLowerInvariant();
    }

    /// <summary>
    /// Always scrubs the current user's profile directory and Windows \Users\&lt;name&gt; segments
    /// so usernames and personal profile paths are never written to logs or reports.
    /// </summary>
    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        string result = text;
        if (UserProfileRegex is not null)
        {
            result = UserProfileRegex.Replace(result, "%USERPROFILE%");
        }
        if (UserProfileForwardSlashRegex is not null)
        {
            result = UserProfileForwardSlashRegex.Replace(result, "%USERPROFILE%");
        }

        result = WindowsUsersBackslashRegex().Replace(result, "$1<user>");
        result = WindowsUsersForwardSlashRegex().Replace(result, "$1<user>");
        return result;
    }

    private static Regex? BuildProfileRegex(string profilePath) =>
        string.IsNullOrEmpty(profilePath)
            ? null
            : new Regex(Regex.Escape(profilePath) + @"(?=$|[\\/:*?""<>|\s])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Deletes the report files made for a bug report (<see cref="ExportedReportSearchPattern"/>). Each one holds the whole
    /// log, so they are removed when the logs are cleared and the previous one is replaced when a new one is made.
    /// </summary>
    public static void DeleteExportedReports()
    {
        if (!_initialized) return;

        lock (FileIoLock)
        {
            DeleteExportedReportsLocked();
        }
    }

    private static void DeleteExportedReportsLocked()
    {
        try
        {
            if (string.IsNullOrEmpty(DiagnosticsDirectory) || !Directory.Exists(DiagnosticsDirectory)) return;
            foreach (string path in Directory.EnumerateFiles(DiagnosticsDirectory, ExportedReportSearchPattern))
            {
                DeleteIfExists(path);
            }
        }
        catch
        {
            // Best effort, like the rest of the log clean-up.
        }
    }

    public static void Shutdown()
    {
        lock (LifecycleLock)
        {
            ShutdownWriterLocked();
            _initialized = false;
        }
    }

    private static void ShutdownWriterLocked()
    {
        var queue = _queue;
        var thread = _writerThread;
        _queue = null;
        _writerThread = null;

        if (queue is not null)
        {
            try
            {
                queue.CompleteAdding();
            }
            catch
            {
            }
        }

        if (thread is not null && thread.IsAlive)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        queue?.Dispose();
    }

    private static void Enqueue(string level, string category, string message, Exception? exception)
    {
        var queue = _queue;
        if (!_initialized || queue is null) return;

        string entry = FormatEntry(level, category, message, exception);
        try
        {
            // Non-blocking drop if queue is saturated (4096 pending entries) so UI never stalls.
            queue.TryAdd(new LogWorkItem(Entry: entry, FlushSignal: null, ClearLogs: false));
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string FormatEntry(string level, string category, string message, Exception? exception)
    {
        var builder = new StringBuilder(256);
        builder.Append('[')
            .Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"))
            .Append("] [")
            .Append(level)
            .Append("] [")
            .Append(category)
            .Append("] ")
            .AppendLine(Scrub(message));

        if (exception is not null)
        {
            builder.AppendLine(Scrub(exception.ToString()));
        }

        return builder.ToString();
    }

    private static void RunWriterLoop(BlockingCollection<LogWorkItem> queue)
    {
        try
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                try
                {
                    if (item.ClearLogs)
                    {
                        lock (FileIoLock)
                        {
                            ClearLogFilesLocked();
                        }
                    }
                    else if (!string.IsNullOrEmpty(item.Entry))
                    {
                        lock (FileIoLock)
                        {
                            WriteEntryToDiskLocked(item.Entry);
                        }
                    }
                }
                catch
                {
                    // Logging must never crash the writer thread.
                }
                finally
                {
                    item.FlushSignal?.Set();
                }
            }
        }
        catch
        {
            // Queue completed or disposed.
        }
    }

    private static void WriteEntryToDiskLocked(string entry)
    {
        Directory.CreateDirectory(DiagnosticsDirectory);

        byte[] entryBytes = Encoding.UTF8.GetBytes(entry);
        long currentLength = File.Exists(ActiveLogPath) ? new FileInfo(ActiveLogPath).Length : 0;

        if (currentLength > 0 && currentLength + entryBytes.Length > _maxSingleFileBytes)
        {
            RotateActiveLogLocked();
        }

        using var stream = new FileStream(ActiveLogPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(entryBytes, 0, entryBytes.Length);
        stream.Flush();
    }

    private static void RotateActiveLogLocked()
    {
        try
        {
            if (File.Exists(PreviousLogPath))
            {
                File.Delete(PreviousLogPath);
            }
            if (File.Exists(ActiveLogPath))
            {
                File.Move(ActiveLogPath, PreviousLogPath);
            }
        }
        catch
        {
            // If rotation fails (e.g. external lock), truncate active file best-effort.
            try
            {
                File.WriteAllText(ActiveLogPath, string.Empty, Encoding.UTF8);
            }
            catch
            {
            }
        }
    }

    private static void ClearLogFilesLocked()
    {
        DeleteIfExists(ActiveLogPath);
        DeleteIfExists(PreviousLogPath);
        DeleteIfExists(LegacyCrashLogPath);
        DeleteExportedReportsLocked();
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string ReadCombinedLogText()
    {
        lock (FileIoLock)
        {
            var combined = new StringBuilder();
            if (File.Exists(PreviousLogPath))
            {
                combined.Append(ReadFileShared(PreviousLogPath));
            }
            if (File.Exists(ActiveLogPath))
            {
                combined.Append(ReadFileShared(ActiveLogPath));
            }
            return combined.ToString();
        }
    }

    private static string ReadLegacyCrashLogText()
    {
        lock (FileIoLock)
        {
            if (string.IsNullOrEmpty(LegacyCrashLogPath) || !File.Exists(LegacyCrashLogPath))
            {
                return string.Empty;
            }
            return ReadFileShared(LegacyCrashLogPath);
        }
    }

    private static string ReadFileShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return string.Empty;
        }
    }

    [GeneratedRegex(@"(?i)([A-Z]:\\Users\\)([^\\/:*?""<>|\r\n]+)")]
    private static partial Regex WindowsUsersBackslashRegex();

    [GeneratedRegex(@"(?i)([A-Z]:/Users/)([^\\/:*?""<>|\r\n]+)")]
    private static partial Regex WindowsUsersForwardSlashRegex();
}
