using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TagShelf.Core.Storage;

/// <summary>The Windows file identity and its version at the time a user action was prepared.</summary>
public readonly record struct FileVersion(
    ulong Volume, ulong IdLow, ulong IdHigh, long ChangedAt, long ModifiedAt, long Size)
{
    public static FileVersion Capture(string path)
    {
        using var handle = OpenForAttributes(path);
        return Capture(handle);
    }

    internal static FileVersion? TryCapture(string path)
    {
        try
        {
            return Capture(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool RefersToSameFile(FileVersion other)
        => Volume == other.Volume && IdLow == other.IdLow && IdHigh == other.IdHigh;

    internal static FileVersion Capture(SafeFileHandle handle)
    {
        if (!GetId(handle, 18, out var id, (uint)Marshal.SizeOf<FileId>()) ||
            !GetBasicInfo(handle, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()) ||
            !GetStandardInfo(handle, 1, out var standard, (uint)Marshal.SizeOf<FileStandardInfo>()))
        {
            throw new IOException("Could not verify the file identity.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        return new FileVersion(id.Volume, id.Low, id.High, basic.ChangeTime, basic.LastWriteTime, standard.EndOfFile);
    }

    private static SafeFileHandle OpenForAttributes(string path)
    {
        // Request attributes only so inspecting a cloud placeholder does not read its contents.
        const uint readAttributes = 0x80;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        const uint shareReadWriteDelete = 7;
        var handle = CreateFileW(Path.GetFullPath(path), readAttributes, shareReadWriteDelete, 0, openExisting, openReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new IOException($"Could not inspect '{Path.GetFileName(path)}'.", new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetId(SafeFileHandle handle, int kind, out FileId info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInfo(SafeFileHandle handle, int kind, out FileBasicInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int kind, out FileStandardInfo info, uint size);
}
