using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

public sealed record RecycledFileRecord(
    MediaItem Snapshot,
    string? RecycleInfoPath,
    string? RecycleDataPath);

/// <summary>
/// Safe file operations (Rename on disk + Move to Windows Recycle Bin) that keep SQLite in sync.
/// </summary>
public sealed class FileOperationsService
{
    private readonly LibraryDatabase _database;
    private readonly LibraryWatcher? _watcher;

    public FileOperationsService(LibraryDatabase database, LibraryWatcher? watcher = null)
    {
        _database = database;
        _watcher = watcher;
    }

    public string RenameFile(string currentFilePath, string newFileName)
    {
        var trimmed = newFileName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Filename cannot be empty.", nameof(newFileName));
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Filename contains invalid characters.", nameof(newFileName));
        }

        var directory = Path.GetDirectoryName(currentFilePath)
            ?? throw new InvalidOperationException("Cannot determine parent folder.");
        var currentExtension = Path.GetExtension(currentFilePath);
        if (!Path.HasExtension(trimmed))
        {
            trimmed += currentExtension;
        }

        var destinationPath = Path.Combine(directory, trimmed);
        if (destinationPath.Equals(currentFilePath, StringComparison.Ordinal))
        {
            return currentFilePath;
        }

        if (!destinationPath.Equals(currentFilePath, StringComparison.OrdinalIgnoreCase) && File.Exists(destinationPath))
        {
            throw new IOException($"A file named '{trimmed}' already exists in this folder.");
        }

        _watcher?.SuppressPathBriefly(currentFilePath);
        _watcher?.SuppressPathBriefly(destinationPath);

        File.Move(currentFilePath, destinationPath);
        _database.RenameMediaPath(
            currentFilePath,
            destinationPath,
            Path.GetFileName(destinationPath),
            Path.GetExtension(destinationPath).ToLowerInvariant());

        return destinationPath;
    }

    public int DeleteToRecycleBin(IReadOnlyList<string> filePaths)
    {
        var gonePaths = ExecuteRecycleBinDelete(filePaths, out Exception? error);
        if (error is not null) throw error;
        return gonePaths.Count;
    }

    public List<RecycledFileRecord> DeleteToRecycleBinWithRecords(IReadOnlyList<MediaItem> items)
    {
        var byPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            byPath.TryAdd(item.FilePath, item);
        }

        DateTime beforeUtc = DateTime.UtcNow.AddSeconds(-3);
        var gonePaths = ExecuteRecycleBinDelete(byPath.Keys.ToList(), out Exception? partialError);

        var records = new List<RecycledFileRecord>(gonePaths.Count);
        if (gonePaths.Count > 0)
        {
            var located = LocateRecycledPairs(gonePaths, beforeUtc);
            foreach (var path in gonePaths)
            {
                if (!byPath.TryGetValue(path, out var snapshot)) continue;
                located.TryGetValue(path, out var pair);
                records.Add(new RecycledFileRecord(snapshot, pair.InfoPath, pair.DataPath));
            }
        }

        if (partialError is not null && records.Count == 0)
        {
            throw partialError;
        }

        return records;
    }

    public int RestoreFromRecycleBin(IReadOnlyList<RecycledFileRecord> records)
    {
        if (records.Count == 0) return 0;

        var restoredItems = new List<MediaItem>();
        var errors = new List<string>();

        foreach (var record in records)
        {
            string originalPath = record.Snapshot.FilePath;
            try
            {
                if (string.IsNullOrEmpty(record.RecycleDataPath) || !File.Exists(record.RecycleDataPath))
                {
                    errors.Add($"'{record.Snapshot.FileName}' is no longer in the Recycle Bin.");
                    continue;
                }

                if (File.Exists(originalPath))
                {
                    errors.Add($"'{record.Snapshot.FileName}' already exists at its original location.");
                    continue;
                }

                var parentDir = Path.GetDirectoryName(originalPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                _watcher?.SuppressPathBriefly(originalPath);
                File.Move(record.RecycleDataPath, originalPath);

                if (!string.IsNullOrEmpty(record.RecycleInfoPath) && File.Exists(record.RecycleInfoPath))
                {
                    try { File.Delete(record.RecycleInfoPath); } catch { /* best-effort cleanup of $I metadata */ }
                }

                restoredItems.Add(record.Snapshot);
            }
            catch (Exception ex)
            {
                errors.Add($"'{record.Snapshot.FileName}': {ex.Message}");
            }
        }

        if (restoredItems.Count > 0)
        {
            _database.UpsertMediaBatch(restoredItems);
        }

        if (restoredItems.Count == 0 && errors.Count > 0)
        {
            throw new IOException(errors[0]);
        }

        return restoredItems.Count;
    }

    private List<string> ExecuteRecycleBinDelete(IReadOnlyList<string> filePaths, out Exception? error)
    {
        error = null;
        var existingPaths = filePaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existingPaths.Count == 0) return [];

        foreach (var path in existingPaths)
        {
            _watcher?.SuppressPathBriefly(path);
        }

        // SHFileOperationW expects a double-null-terminated list of paths
        string doubleNullList = string.Join('\0', existingPaths) + "\0\0";
        var operation = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = doubleNullList,
            // FOF_NOCONFIRMATION answers every shell prompt with "Yes", including "this file can't be recycled,
            // delete it permanently?" (network shares, removable drives, files bigger than the Recycle Bin's quota).
            // FOF_WANTNUKEWARNING takes that one prompt back out of the auto-answer, so a file that can't go to the
            // Recycle Bin is never destroyed silently.
            fFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofWantNukeWarning
        };

        int result = SHFileOperation(ref operation);

        // Trust the disk, not the return code: the shell may have recycled some files before failing or being
        // cancelled. Drop the index rows of every file that is really gone so no ghost tiles are left behind.
        var gonePaths = existingPaths.Where(path => !File.Exists(path)).ToList();
        if (gonePaths.Count > 0)
        {
            _database.DeleteMediaByPaths(gonePaths);
        }

        int remaining = existingPaths.Count - gonePaths.Count;
        if (remaining > 0)
        {
            string outcome = operation.fAnyOperationsAborted && result is 0 or ShellErrorCancelled
                ? "was cancelled"
                : $"failed (Shell error code {result})";
            error = new IOException(
                $"{remaining} of {existingPaths.Count} file(s) were not moved to the Recycle Bin: the operation {outcome}.");
            if (gonePaths.Count == 0)
            {
                throw error;
            }
        }

        return gonePaths;
    }

    private static Dictionary<string, (string InfoPath, string DataPath)> LocateRecycledPairs(
        IReadOnlyList<string> deletedPaths,
        DateTime minDeletedUtc)
    {
        var matches = new Dictionary<string, (string InfoPath, string DataPath, DateTime DeletedUtc)>(StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(deletedPaths, StringComparer.OrdinalIgnoreCase);

        string? userSid;
        try
        {
            userSid = WindowsIdentity.GetCurrent().User?.Value;
        }
        catch
        {
            return new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        }

        if (string.IsNullOrEmpty(userSid)) return new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

        var roots = deletedPaths
            .Select(Path.GetPathRoot)
            .Where(root => !string.IsNullOrEmpty(root))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            string binDir = Path.Combine(root!, "$Recycle.Bin", userSid);
            if (!Directory.Exists(binDir)) continue;

            IEnumerable<string> infoFiles;
            try
            {
                infoFiles = Directory.EnumerateFiles(binDir, "$I*");
            }
            catch
            {
                continue;
            }

            foreach (var infoPath in infoFiles)
            {
                if (!TryParseRecycleInfoFile(infoPath, out string originalPath, out DateTime deletedUtc)) continue;
                if (deletedUtc < minDeletedUtc || !wanted.Contains(originalPath)) continue;

                string fileName = Path.GetFileName(infoPath);
                if (fileName.Length < 3 || !fileName.StartsWith("$I", StringComparison.OrdinalIgnoreCase)) continue;
                string dataPath = Path.Combine(binDir, "$R" + fileName[2..]);
                if (!File.Exists(dataPath)) continue;

                if (!matches.TryGetValue(originalPath, out var existing) || deletedUtc >= existing.DeletedUtc)
                {
                    matches[originalPath] = (infoPath, dataPath, deletedUtc);
                }
            }
        }

        return matches.ToDictionary(pair => pair.Key, pair => (pair.Value.InfoPath, pair.Value.DataPath), StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryParseRecycleInfoFile(string infoFilePath, out string originalPath, out DateTime deletedUtc)
    {
        originalPath = string.Empty;
        deletedUtc = DateTime.MinValue;

        try
        {
            byte[] bytes = File.ReadAllBytes(infoFilePath);
            if (bytes.Length < 28) return false;

            long version = BitConverter.ToInt64(bytes, 0);
            long fileTime = BitConverter.ToInt64(bytes, 16);
            if (fileTime > 0)
            {
                deletedUtc = DateTime.FromFileTimeUtc(fileTime);
            }

            if (version == 2)
            {
                int charCount = BitConverter.ToInt32(bytes, 24);
                if (charCount <= 0) return false;
                int byteLen = Math.Min(charCount * 2, bytes.Length - 28);
                if (byteLen <= 0) return false;
                originalPath = Encoding.Unicode.GetString(bytes, 28, byteLen).TrimEnd('\0');
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            if (version == 1)
            {
                int maxBytes = bytes.Length - 24;
                string raw = Encoding.Unicode.GetString(bytes, 24, maxBytes);
                int nullIdx = raw.IndexOf('\0');
                originalPath = nullIdx >= 0 ? raw[..nullIdx] : raw;
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofWantNukeWarning = 0x4000;
    private const int ShellErrorCancelled = 0x75; // DE_OPCANCELLED

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);
}
