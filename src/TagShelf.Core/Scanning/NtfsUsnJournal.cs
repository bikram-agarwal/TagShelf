using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TagShelf.Core.Scanning;

/// <summary>Snapshot of an NTFS volume's USN change journal header.</summary>
internal readonly record struct UsnJournalInfo(
    string VolumeDevicePath,
    ulong JournalId,
    long FirstUsn,
    long NextUsn);

/// <summary>One parsed USN_RECORD_V2 entry returned by <c>FSCTL_READ_UNPRIVILEGED_USN_JOURNAL</c>.</summary>
internal readonly record struct UsnChangeRecord(
    ulong FileReferenceNumber,
    ulong ParentFileReferenceNumber,
    long Usn,
    uint Reason,
    uint FileAttributes);

/// <summary>Outcome of reading a delta from an NTFS USN journal.</summary>
internal readonly record struct UsnReadResult(
    bool Succeeded,
    long NextUsn,
    IReadOnlyList<UsnChangeRecord> Records,
    string? FallbackReason)
{
    public static UsnReadResult Fail(string reason) => new(false, 0, [], reason);
}

/// <summary>Abstraction over NTFS USN journal queries so <see cref="LibraryScanner"/> can be unit-tested deterministically.</summary>
internal interface INtfsUsnJournal
{
    bool TryQueryVolume(string folderPath, out UsnJournalInfo journalInfo, out string? unavailableReason);
    bool TryGetFileReferenceNumber(string path, bool isDirectory, out ulong fileReferenceNumber);
    UsnReadResult ReadChanges(string volumeDevicePath, ulong journalId, long startUsn, CancellationToken cancellationToken);
}

/// <summary>
/// Reads NTFS USN Change Journal deltas using Windows 10/11's unprivileged IOCTL
/// (<c>FSCTL_READ_UNPRIVILEGED_USN_JOURNAL</c>), requiring no Administrator privileges or background service.
/// </summary>
internal sealed class NtfsUsnJournal : INtfsUsnJournal
{
    public static NtfsUsnJournal Instance { get; } = new();

    // Standard Win32 FSCTL codes
    private const uint FsctlQueryUsnJournal = 0x000900f4;
    private const uint FsctlReadUnprivilegedUsnJournal = 0x000903ab;

    // CreateFile constants
    private const uint FileTraverse = 0x0020;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    // USN reason flags we care about
    public const uint UsnReasonDataOverwrite = 0x00000001;
    public const uint UsnReasonDataExtend = 0x00000002;
    public const uint UsnReasonDataTruncation = 0x00000004;
    public const uint UsnReasonNamedDataOverwrite = 0x00000010;
    public const uint UsnReasonNamedDataExtend = 0x00000020;
    public const uint UsnReasonNamedDataTruncation = 0x00000040;
    public const uint UsnReasonFileCreate = 0x00000100;
    public const uint UsnReasonFileDelete = 0x00000200;
    public const uint UsnReasonEaChange = 0x00000400;
    public const uint UsnReasonRenameOldName = 0x00001000;
    public const uint UsnReasonRenameNewName = 0x00002000;
    public const uint UsnReasonBasicInfoChange = 0x00008000;
    public const uint UsnReasonReparsePointChange = 0x00100000;

    public const uint UsnReasonContentOrMetadataChanged =
        UsnReasonDataOverwrite |
        UsnReasonDataExtend |
        UsnReasonDataTruncation |
        UsnReasonNamedDataOverwrite |
        UsnReasonNamedDataExtend |
        UsnReasonNamedDataTruncation |
        UsnReasonEaChange |
        UsnReasonBasicInfoChange |
        UsnReasonReparsePointChange;

    public const uint FileAttributeDirectory = 0x00000010;

    // Safety cap: if the journal accumulated huge unrelated churn since the last run, a normal scan is cheaper.
    private const int MaxRecordsPerRead = 500_000;
    private const int ReadBufferBytes = 64 * 1024;

    private const int ErrorInvalidParameter = 87;
    private const int ErrorJournalDeleteInProgress = 1178;
    private const int ErrorJournalNotActive = 1179;
    private const int ErrorJournalEntryDeleted = 1181;

    public bool TryQueryVolume(string folderPath, out UsnJournalInfo journalInfo, out string? unavailableReason)
    {
        journalInfo = default;
        unavailableReason = null;

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            unavailableReason = "empty path";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(folderPath);
        }
        catch (Exception ex)
        {
            unavailableReason = $"invalid path ({ex.Message})";
            return false;
        }

        // UNC / network shares do not expose a local NTFS USN journal.
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            unavailableReason = "network path";
            return false;
        }

        if (!TryResolveNtfsVolumeDevicePath(fullPath, out string volumeDevicePath, out string? resolveReason))
        {
            unavailableReason = resolveReason;
            return false;
        }

        using var volumeHandle = CreateFileW(
            volumeDevicePath,
            FileTraverse | FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (volumeHandle.IsInvalid)
        {
            int errorCode = Marshal.GetLastWin32Error();
            unavailableReason = $"could not open volume handle (Win32 error {errorCode})";
            return false;
        }

        int headerSize = Marshal.SizeOf<UsnJournalDataV0>();
        IntPtr headerBuffer = Marshal.AllocHGlobal(headerSize);
        try
        {
            if (!DeviceIoControl(
                volumeHandle,
                FsctlQueryUsnJournal,
                IntPtr.Zero,
                0,
                headerBuffer,
                (uint)headerSize,
                out _,
                IntPtr.Zero))
            {
                int errorCode = Marshal.GetLastWin32Error();
                unavailableReason = errorCode == ErrorJournalNotActive
                    ? "USN journal is not active on this volume"
                    : $"FSCTL_QUERY_USN_JOURNAL failed (Win32 error {errorCode})";
                return false;
            }

            var data = Marshal.PtrToStructure<UsnJournalDataV0>(headerBuffer);
            journalInfo = new UsnJournalInfo(volumeDevicePath, data.UsnJournalId, data.FirstUsn, data.NextUsn);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(headerBuffer);
        }
    }

    public bool TryGetFileReferenceNumber(string path, bool isDirectory, out ulong fileReferenceNumber)
    {
        fileReferenceNumber = 0;
        if (string.IsNullOrWhiteSpace(path)) return false;

        // Open attributes only so cloud placeholders are never hydrated.
        uint flags = isDirectory
            ? FileFlagBackupSemantics
            : FileFlagOpenReparsePoint;

        using var handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);

        if (handle.IsInvalid) return false;
        if (!GetFileInformationByHandle(handle, out var info)) return false;

        fileReferenceNumber = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return fileReferenceNumber != 0;
    }

    public UsnReadResult ReadChanges(string volumeDevicePath, ulong journalId, long startUsn, CancellationToken cancellationToken)
    {
        using var volumeHandle = CreateFileW(
            volumeDevicePath,
            FileTraverse | FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (volumeHandle.IsInvalid)
        {
            int errorCode = Marshal.GetLastWin32Error();
            return UsnReadResult.Fail($"could not open volume handle (Win32 error {errorCode})");
        }

        var records = new List<UsnChangeRecord>();
        long cursorUsn = startUsn;

        int requestSize = Marshal.SizeOf<ReadUsnJournalDataV1>();
        IntPtr requestBuffer = Marshal.AllocHGlobal(requestSize);
        IntPtr outputBuffer = Marshal.AllocHGlobal(ReadBufferBytes);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var request = new ReadUsnJournalDataV1
                {
                    StartUsn = cursorUsn,
                    ReasonMask = 0xFFFFFFFF,
                    ReturnOnlyOnClose = 0,
                    Timeout = 0,
                    BytesToWaitFor = 0,
                    UsnJournalId = journalId,
                    MinMajorVersion = 2,
                    MaxMajorVersion = 2
                };
                Marshal.StructureToPtr(request, requestBuffer, false);

                if (!DeviceIoControl(
                    volumeHandle,
                    FsctlReadUnprivilegedUsnJournal,
                    requestBuffer,
                    (uint)requestSize,
                    outputBuffer,
                    ReadBufferBytes,
                    out uint bytesReturned,
                    IntPtr.Zero))
                {
                    int errorCode = Marshal.GetLastWin32Error();
                    string reason = errorCode switch
                    {
                        ErrorJournalEntryDeleted => "USN journal wrapped past saved checkpoint",
                        ErrorJournalNotActive or ErrorJournalDeleteInProgress => "USN journal is inactive or resetting",
                        ErrorInvalidParameter => "USN journal parameters or ID no longer match",
                        _ => $"FSCTL_READ_UNPRIVILEGED_USN_JOURNAL failed (Win32 error {errorCode})"
                    };
                    return UsnReadResult.Fail(reason);
                }

                if (bytesReturned < sizeof(long))
                {
                    return UsnReadResult.Fail("USN journal returned truncated header");
                }

                long nextUsn = Marshal.ReadInt64(outputBuffer, 0);
                if (bytesReturned <= sizeof(long))
                {
                    // No more records after cursorUsn.
                    return new UsnReadResult(true, nextUsn, records, null);
                }

                int offset = sizeof(long);
                while (offset + 60 <= bytesReturned)
                {
                    uint recordLength = (uint)Marshal.ReadInt32(outputBuffer, offset);
                    if (recordLength < 60 || offset + recordLength > bytesReturned)
                    {
                        break;
                    }

                    ushort majorVersion = (ushort)Marshal.ReadInt16(outputBuffer, offset + 4);
                    if (majorVersion == 2)
                    {
                        ulong fileRef = (ulong)Marshal.ReadInt64(outputBuffer, offset + 8);
                        ulong parentRef = (ulong)Marshal.ReadInt64(outputBuffer, offset + 16);
                        long recordUsn = Marshal.ReadInt64(outputBuffer, offset + 24);
                        uint reason = (uint)Marshal.ReadInt32(outputBuffer, offset + 40);
                        uint attributes = (uint)Marshal.ReadInt32(outputBuffer, offset + 52);

                        records.Add(new UsnChangeRecord(fileRef, parentRef, recordUsn, reason, attributes));
                        if (records.Count > MaxRecordsPerRead)
                        {
                            return UsnReadResult.Fail($"USN delta exceeded {MaxRecordsPerRead:N0} records");
                        }
                    }

                    offset += (int)recordLength;
                }

                if (nextUsn <= cursorUsn)
                {
                    return new UsnReadResult(true, nextUsn, records, null);
                }

                cursorUsn = nextUsn;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(requestBuffer);
            Marshal.FreeHGlobal(outputBuffer);
        }
    }

    private static bool TryResolveNtfsVolumeDevicePath(string fullPath, out string volumeDevicePath, out string? reason)
    {
        volumeDevicePath = string.Empty;
        reason = null;

        var mountPointBuilder = new StringBuilder(1024);
        if (!GetVolumePathNameW(fullPath, mountPointBuilder, (uint)mountPointBuilder.Capacity))
        {
            int errorCode = Marshal.GetLastWin32Error();
            reason = $"GetVolumePathNameW failed (Win32 error {errorCode})";
            return false;
        }

        string mountPoint = mountPointBuilder.ToString();
        var fileSystemBuilder = new StringBuilder(64);
        if (!GetVolumeInformationW(
            mountPoint,
            null,
            0,
            out _,
            out _,
            out _,
            fileSystemBuilder,
            (uint)fileSystemBuilder.Capacity))
        {
            int errorCode = Marshal.GetLastWin32Error();
            reason = $"GetVolumeInformationW failed (Win32 error {errorCode})";
            return false;
        }

        string fileSystemName = fileSystemBuilder.ToString();
        if (!string.Equals(fileSystemName, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"filesystem is {fileSystemName}, not NTFS";
            return false;
        }

        var volumeGuidBuilder = new StringBuilder(128);
        if (GetVolumeNameForVolumeMountPointW(mountPoint, volumeGuidBuilder, (uint)volumeGuidBuilder.Capacity))
        {
            // Trim trailing backslash so CreateFile opens the volume device, not its root directory.
            volumeDevicePath = volumeGuidBuilder.ToString().TrimEnd('\\');
            return true;
        }

        // Fallback for simple drive letters if GUID lookup fails.
        if (mountPoint.Length >= 2 && mountPoint[1] == ':')
        {
            volumeDevicePath = @"\\.\" + mountPoint[..2];
            return true;
        }

        reason = "could not resolve volume device path";
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UsnJournalDataV0
    {
        public ulong UsnJournalId;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadUsnJournalDataV1
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalId;
        public ushort MinMajorVersion;
        public ushort MaxMajorVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle deviceHandle,
        uint ioControlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation fileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string fileName,
        StringBuilder volumePathName,
        uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string volumeMountPoint,
        StringBuilder volumeName,
        uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string rootPathName,
        StringBuilder? volumeNameBuffer,
        uint volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder fileSystemNameBuffer,
        uint fileSystemNameSize);
}
