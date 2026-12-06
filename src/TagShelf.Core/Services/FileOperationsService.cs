using System.Runtime.InteropServices;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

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
        var existingPaths = filePaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existingPaths.Count == 0) return 0;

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
            fFlags = FofAllowUndo | FofNoConfirmation | FofSilent
        };

        int result = SHFileOperation(ref operation);
        if (result != 0 || operation.fAnyOperationsAborted)
        {
            throw new IOException($"Failed to move file(s) to Recycle Bin (Shell error code {result}).");
        }

        _database.DeleteMediaByPaths(existingPaths);
        return existingPaths.Count;
    }

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;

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
