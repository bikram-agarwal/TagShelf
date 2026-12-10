using System.Runtime.InteropServices;
using System.Text;

namespace TagShelf.App.Shell;

public enum ShellConflictMode
{
    Prompt,
    Replace,
    KeepBoth
}

public readonly record struct ShellFileOpResult(bool Succeeded, bool Aborted, int ProcessedCount, string? ErrorMessage = null);

/// <summary>
/// Native Windows Explorer-compatible file operations:
/// - Clipboard CF_HDROP + Preferred DropEffect (interoperates bidirectionally with Windows Explorer).
/// - IFileOperation on a dedicated STA thread for native progress, overwrite/skip/rename conflict dialogs, and Explorer undo.
/// </summary>
public static class ShellFileOperationHelper
{
    private const uint CfHdrop = 15;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private const uint DropEffectCopy = 1;
    private const uint DropEffectMove = 2;

    private const uint CoInitApartmentThreaded = 0x2;
    private const uint ClsCtxInprocServer = 0x1;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofRenameOnCollision = 0x0008;
    private const uint FofxAddUndoRecord = 0x20000000;

    private static readonly Guid ClsidFileOperation = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid IidIFileOperation = new("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8");
    private static readonly Guid IidIShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly uint CfPreferredDropEffect = RegisterClipboardFormatW("Preferred DropEffect");

    public static bool IsSameVolume(string sourcePath, string destinationFolder)
    {
        try
        {
            string? sourceRoot = Path.GetPathRoot(Path.GetFullPath(sourcePath));
            string? destRoot = Path.GetPathRoot(Path.GetFullPath(destinationFolder));
            return !string.IsNullOrEmpty(sourceRoot) &&
                   string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool HasClipboardFiles() => IsClipboardFormatAvailable(CfHdrop);

    public static bool TrySetFileClipboard(nint ownerHwnd, IReadOnlyList<string> filePaths, bool isCut)
    {
        var existingPaths = filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (existingPaths.Count == 0) return false;

        // Build DROPFILES header (20 bytes) + double-null-terminated UTF-16 file path list.
        var pathBuilder = new StringBuilder();
        foreach (string path in existingPaths)
        {
            pathBuilder.Append(path).Append('\0');
        }
        pathBuilder.Append('\0');

        byte[] pathBytes = Encoding.Unicode.GetBytes(pathBuilder.ToString());
        int dropFilesHeaderSize = Marshal.SizeOf<DropFilesHeader>();
        int totalBytes = dropFilesHeaderSize + pathBytes.Length;

        nint hDrop = GlobalAlloc(GmemMoveable | GmemZeroInit, (nuint)totalBytes);
        if (hDrop == 0) return false;

        nint hEffect = 0;
        bool clipboardOpened = false;
        try
        {
            nint lockedDrop = GlobalLock(hDrop);
            if (lockedDrop == 0) return false;
            try
            {
                var header = new DropFilesHeader
                {
                    FilesOffset = (uint)dropFilesHeaderSize,
                    WideChars = 1
                };
                Marshal.StructureToPtr(header, lockedDrop, fDeleteOld: false);
                Marshal.Copy(pathBytes, 0, lockedDrop + dropFilesHeaderSize, pathBytes.Length);
            }
            finally
            {
                GlobalUnlock(hDrop);
            }

            hEffect = GlobalAlloc(GmemMoveable | GmemZeroInit, sizeof(uint));
            if (hEffect != 0)
            {
                nint lockedEffect = GlobalLock(hEffect);
                if (lockedEffect != 0)
                {
                    try
                    {
                        Marshal.WriteInt32(lockedEffect, unchecked((int)(isCut ? DropEffectMove : DropEffectCopy)));
                    }
                    finally
                    {
                        GlobalUnlock(hEffect);
                    }
                }
            }

            if (!OpenClipboard(ownerHwnd)) return false;
            clipboardOpened = true;
            EmptyClipboard();

            if (SetClipboardData(CfHdrop, hDrop) == 0) return false;
            hDrop = 0; // Ownership transferred to Windows clipboard

            if (hEffect != 0 && CfPreferredDropEffect != 0 && SetClipboardData(CfPreferredDropEffect, hEffect) != 0)
            {
                hEffect = 0; // Ownership transferred to Windows clipboard
            }

            return true;
        }
        finally
        {
            if (clipboardOpened) CloseClipboard();
            if (hDrop != 0) GlobalFree(hDrop);
            if (hEffect != 0) GlobalFree(hEffect);
        }
    }

    public static bool TryGetFileClipboard(nint ownerHwnd, out List<string> filePaths, out bool isMove)
    {
        filePaths = [];
        isMove = false;
        if (!IsClipboardFormatAvailable(CfHdrop)) return false;

        if (!OpenClipboard(ownerHwnd)) return false;
        try
        {
            nint hDrop = GetClipboardData(CfHdrop);
            if (hDrop == 0) return false;

            uint count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            for (uint index = 0; index < count; index++)
            {
                uint length = DragQueryFileW(hDrop, index, null, 0);
                if (length == 0) continue;
                var buffer = new char[length + 1];
                uint copied = DragQueryFileW(hDrop, index, buffer, (uint)buffer.Length);
                if (copied > 0)
                {
                    string path = new(buffer, 0, (int)copied);
                    if (File.Exists(path))
                    {
                        filePaths.Add(path);
                    }
                }
            }

            if (CfPreferredDropEffect != 0 && IsClipboardFormatAvailable(CfPreferredDropEffect))
            {
                nint hEffect = GetClipboardData(CfPreferredDropEffect);
                if (hEffect != 0)
                {
                    nint lockedEffect = GlobalLock(hEffect);
                    if (lockedEffect != 0)
                    {
                        try
                        {
                            uint effect = unchecked((uint)Marshal.ReadInt32(lockedEffect));
                            isMove = (effect & DropEffectMove) != 0 && (effect & DropEffectCopy) == 0;
                        }
                        finally
                        {
                            GlobalUnlock(hEffect);
                        }
                    }
                }
            }

            return filePaths.Count > 0;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static void ClearClipboardIfOwned(nint ownerHwnd)
    {
        if (OpenClipboard(ownerHwnd))
        {
            try
            {
                EmptyClipboard();
            }
            finally
            {
                CloseClipboard();
            }
        }
    }

    public static Task<ShellFileOpResult> CopyOrMoveFilesAsync(
        nint ownerHwnd,
        IReadOnlyList<string> sourcePaths,
        string destinationFolder,
        bool isMove,
        ShellConflictMode conflictMode = ShellConflictMode.Prompt)
    {
        var completion = new TaskCompletionSource<ShellFileOpResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                var result = ExecuteFileOperationOnSta(ownerHwnd, sourcePaths, destinationFolder, isMove, conflictMode);
                completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                completion.TrySetResult(new ShellFileOpResult(false, false, 0, ex.Message));
            }
        })
        {
            IsBackground = true,
            Name = "TagShelf.ShellFileOp"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return completion.Task;
    }

    private static ShellFileOpResult ExecuteFileOperationOnSta(
        nint ownerHwnd,
        IReadOnlyList<string> sourcePaths,
        string destinationFolder,
        bool isMove,
        ShellConflictMode conflictMode)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder) || !Directory.Exists(destinationFolder))
        {
            return new ShellFileOpResult(false, false, 0, "Destination folder does not exist.");
        }

        string normalizedDest = Path.GetFullPath(destinationFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var validSources = new List<string>(sourcePaths.Count);
        bool allSameFolder = true;

        foreach (string rawPath in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath)) continue;
            string fullPath = Path.GetFullPath(rawPath);
            string? sourceDir = Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            bool sameFolder = string.Equals(sourceDir, normalizedDest, StringComparison.OrdinalIgnoreCase);

            if (isMove && sameFolder)
            {
                // Moving a file into its own folder is a no-op in Windows Explorer.
                continue;
            }

            if (!sameFolder) allSameFolder = false;
            validSources.Add(fullPath);
        }

        if (validSources.Count == 0)
        {
            return new ShellFileOpResult(true, false, 0);
        }

        int hrInit = CoInitializeEx(0, CoInitApartmentThreaded);
        bool shouldUninit = hrInit >= 0;

        nint fileOperation = 0;
        nint destItem = 0;
        var sourceItems = new List<nint>(validSources.Count);

        try
        {
            Guid clsid = ClsidFileOperation;
            Guid iid = IidIFileOperation;
            int hrCreate = CoCreateInstance(in clsid, 0, ClsCtxInprocServer, in iid, out fileOperation);
            if (hrCreate < 0 || fileOperation == 0)
            {
                return new ShellFileOpResult(false, false, 0, $"Failed to create IFileOperation (0x{hrCreate:X8}).");
            }

            Guid shellItemIid = IidIShellItem;
            int hrDest = SHCreateItemFromParsingName(normalizedDest, 0, in shellItemIid, out destItem);
            if (hrDest < 0 || destItem == 0)
            {
                return new ShellFileOpResult(false, false, 0, $"Failed to resolve destination folder (0x{hrDest:X8}).");
            }

            uint flags = FofAllowUndo | FofxAddUndoRecord;
            if (conflictMode == ShellConflictMode.KeepBoth || (!isMove && allSameFolder))
            {
                // Auto-rename on collision ("name - Copy.ext" / "name (2).ext") without showing legacy Win32 dialog.
                flags |= FofRenameOnCollision | FofNoConfirmation;
            }
            else if (conflictMode == ShellConflictMode.Replace)
            {
                flags |= FofNoConfirmation;
            }

            unsafe
            {
                nint* vtable = *(nint**)fileOperation;
                var setOperationFlags = (delegate* unmanaged[Stdcall]<nint, uint, int>)vtable[5];
                var setOwnerWindow = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[9];
                var moveItem = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int>)vtable[14];
                var copyItem = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int>)vtable[16];
                var performOperations = (delegate* unmanaged[Stdcall]<nint, int>)vtable[21];
                var getAnyOperationsAborted = (delegate* unmanaged[Stdcall]<nint, out int, int>)vtable[22];

                setOperationFlags(fileOperation, flags);
                if (ownerHwnd != 0)
                {
                    setOwnerWindow(fileOperation, ownerHwnd);
                }

                int queuedCount = 0;
                foreach (string sourcePath in validSources)
                {
                    int hrSrc = SHCreateItemFromParsingName(sourcePath, 0, in shellItemIid, out nint srcItem);
                    if (hrSrc < 0 || srcItem == 0) continue;
                    sourceItems.Add(srcItem);

                    int hrQueue = isMove
                        ? moveItem(fileOperation, srcItem, destItem, 0, 0)
                        : copyItem(fileOperation, srcItem, destItem, 0, 0);
                    if (hrQueue >= 0) queuedCount++;
                }

                if (queuedCount == 0)
                {
                    return new ShellFileOpResult(false, false, 0, "No valid files could be queued.");
                }

                int hrPerform = performOperations(fileOperation);
                int abortedFlag = 0;
                getAnyOperationsAborted(fileOperation, out abortedFlag);
                bool aborted = abortedFlag != 0;

                return new ShellFileOpResult(hrPerform >= 0, aborted, queuedCount, hrPerform < 0 ? $"Operation failed (0x{hrPerform:X8})." : null);
            }
        }
        finally
        {
            foreach (nint srcItem in sourceItems)
            {
                if (srcItem != 0) Marshal.Release(srcItem);
            }
            if (destItem != 0) Marshal.Release(destItem);
            if (fileOperation != 0) Marshal.Release(fileOperation);
            if (shouldUninit) CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DropFilesHeader
    {
        public uint FilesOffset;
        public int PointX;
        public int PointY;
        public int NonClient;
        public int WideChars;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(nint hDrop, uint iFile, [Out] char[]? lpszFile, uint cch);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, in Guid riid, out nint ppv);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);
}
