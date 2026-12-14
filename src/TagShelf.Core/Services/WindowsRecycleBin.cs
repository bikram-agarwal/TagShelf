using System.Runtime.InteropServices;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

internal readonly record struct RecycleRequest(string Path, FileVersion Version);
internal readonly record struct ShellRecycleOutcome(string Path, bool Removed, string? RecyclePath, string? Error);

internal static class WindowsRecycleBin
{
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid FileOperationInterface = new("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8");
    private static readonly Guid ShellItemInterface = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private const uint Silent = 0x0004;
    private const uint NoConfirmation = 0x0010;
    private const uint AllowUndo = 0x0040;
    private const uint WantPermanentDeleteWarning = 0x4000;
    private const uint RecycleOnDelete = 0x00080000;
    private const uint FileSystemPath = 0x80058000;
    private const uint DesktopAbsoluteParsingName = 0x80028000;
    private const uint TransferRecycleIfPossible = 0x0080;
    private const int Abort = unchecked((int)0x80004004);

    internal static IReadOnlyList<ShellRecycleOutcome> Recycle(IReadOnlyList<RecycleRequest> requests)
    {
        if (requests.Count == 0) return [];
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return RecycleOnSta(requests);

        // File operations and their callbacks belong to the same Shell apartment.
        var completion = new TaskCompletionSource<IReadOnlyList<ShellRecycleOutcome>>();
        var thread = new Thread(() =>
        {
            try { completion.SetResult(RecycleOnSta(requests)); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.GetAwaiter().GetResult();
    }

    private static unsafe List<ShellRecycleOutcome> RecycleOnSta(IReadOnlyList<RecycleRequest> requests)
    {
        int initialized = CoInitializeEx(0, 2);
        Marshal.ThrowExceptionForHR(initialized);
        nint operation = 0;
        var sinks = new List<DeleteProgressSink>(requests.Count);
        try
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(in FileOperationClass, 0, 1, in FileOperationInterface, out operation));
            nint* vtable = *(nint**)operation; // IFileOperation
            var setFlags = (delegate* unmanaged[Stdcall]<nint, uint, int>)vtable[5];
            var deleteItem = (delegate* unmanaged[Stdcall]<nint, nint, nint, int>)vtable[18];
            var perform = (delegate* unmanaged[Stdcall]<nint, int>)vtable[21];
            Marshal.ThrowExceptionForHR(setFlags(operation, Silent | NoConfirmation | AllowUndo | WantPermanentDeleteWarning | RecycleOnDelete));

            bool queued = false;
            foreach (var request in requests)
            {
                var sink = new DeleteProgressSink(request);
                sinks.Add(sink);
                int result = SHCreateItemFromParsingName(request.Path, 0, in ShellItemInterface, out var item);
                if (result < 0)
                {
                    sink.SetError(result);
                    continue;
                }

                nint callback = 0;
                try
                {
                    callback = Marshal.GetComInterfaceForObject(sink, typeof(IFileOperationProgressSink));
                    result = deleteItem(operation, item, callback);
                    if (result < 0) sink.SetError(result);
                    else queued = true;
                }
                finally
                {
                    if (callback != 0) Marshal.Release(callback);
                    Marshal.Release(item);
                }
            }

            int performed = queued ? perform(operation) : 0;
            return sinks.Select(sink => sink.GetOutcome(performed)).ToList();
        }
        finally
        {
            if (operation != 0) Marshal.Release(operation);
            CoUninitialize();
        }
    }

    private static unsafe string? GetRecycledPath(nint item)
    {
        if (item == 0) return null;
        nint* vtable = *(nint**)item; // IShellItem
        var getDisplayName = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)vtable[5];
        foreach (uint kind in new[] { FileSystemPath, DesktopAbsoluteParsingName })
        {
            int result = getDisplayName(item, kind, out var name);
            try
            {
                if (result >= 0 && name != 0 && Marshal.PtrToStringUni(name) is string path &&
                    Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
            }
            finally
            {
                if (name != 0) Marshal.FreeCoTaskMem(name);
            }
        }
        return null;
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class DeleteProgressSink(RecycleRequest request) : IFileOperationProgressSink
    {
        private ShellRecycleOutcome? _outcome;

        internal void SetError(int hresult)
        {
            _outcome = new(request.Path, false, null, Marshal.GetExceptionForHR(hresult)?.Message);
        }

        internal ShellRecycleOutcome GetOutcome(int performed)
            => _outcome ?? new(request.Path, false, null,
                performed < 0 ? Marshal.GetExceptionForHR(performed)?.Message : "Windows did not confirm the deletion.");

        public int PreDeleteItem(uint flags, nint item)
        {
            if ((flags & TransferRecycleIfPossible) == 0)
            {
                _outcome = new(request.Path, false, null, "Windows cannot recycle this file. It was left in place.");
                return Abort;
            }
            if (FileVersion.TryCapture(request.Path) == request.Version) return 0;

            _outcome = new(request.Path, false, null, "The file changed before it could be recycled.");
            return Abort;
        }

        public int PostDeleteItem(uint flags, nint item, int result, nint recycledItem)
        {
            if (_outcome is not null) return 0;
            if (result < 0)
            {
                SetError(result);
                return 0;
            }

            var current = FileVersion.TryCapture(request.Path);
            if (current.HasValue && current.Value.RefersToSameFile(request.Version))
            {
                _outcome = new(request.Path, false, null, "Windows did not complete the Recycle Bin operation.");
                return 0;
            }

            // The Shell may report a completed deletion without yielding a recoverable item.
            string? recycledPath = GetRecycledPath(recycledItem);
            _outcome = new(request.Path, true, recycledPath,
                recycledPath is null ? "Windows did not return a restorable Recycle Bin item." : null);
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, nint item, nint name) => 0;
        public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => 0;
        public int PreMoveItem(uint flags, nint item, nint folder, nint name) => 0;
        public int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created) => 0;
        public int PreCopyItem(uint flags, nint item, nint folder, nint name) => 0;
        public int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created) => 0;
        public int PreNewItem(uint flags, nint folder, nint name) => 0;
        public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint apartment);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId, out nint instance);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid interfaceId, out nint item);
}

[Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[ComVisible(true)]
public interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
    [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
    [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created);
    [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created);
    [PreserveSig] int PreDeleteItem(uint flags, nint item);
    [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint created);
    [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
    [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created);
    [PreserveSig] int UpdateProgress(uint total, uint soFar);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}
