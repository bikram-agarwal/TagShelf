using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TagShelf.App.Shell;

/// <summary>
/// Native Windows Shell helpers for multi-file operations:
/// - SHOpenFolderAndSelectItems: opens one Explorer window per folder with all selected files highlighted at once.
/// - SHCreateShellItemArrayFromIDLists + BindToHandler(BHID_DataObject) + SHMultiFileProperties:
///   opens Windows' native multi-file Properties dialog (same-folder and cross-folder).
/// </summary>
public static class ShellMultiFileHelper
{
    private static readonly Guid BhidDataObject = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private static readonly Guid IidIDataObject = new("0000010E-0000-0000-C000-000000000046");

    public static void OpenFoldersAndSelectItems(IReadOnlyList<string> filePaths)
    {
        var byFolder = filePaths
            .Where(File.Exists)
            .GroupBy(path => Path.GetDirectoryName(path) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(group => !string.IsNullOrEmpty(group.Key));

        foreach (var group in byFolder)
        {
            var folderPath = group.Key;
            var itemsInFolder = group.ToList();
            if (!TryOpenSingleFolderAndSelect(folderPath, itemsInFolder))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{itemsInFolder[0]}\"") { UseShellExecute = true });
            }
        }
    }

    private static bool TryOpenSingleFolderAndSelect(string folderPath, IReadOnlyList<string> filePaths)
    {
        IntPtr folderPidl = IntPtr.Zero;
        var childPidls = new List<IntPtr>(filePaths.Count);
        try
        {
            int hrFolder = SHParseDisplayName(folderPath, IntPtr.Zero, out folderPidl, 0, out _);
            if (hrFolder != 0 || folderPidl == IntPtr.Zero) return false;

            foreach (var filePath in filePaths)
            {
                if (SHParseDisplayName(filePath, IntPtr.Zero, out IntPtr fullPidl, 0, out _) == 0 && fullPidl != IntPtr.Zero)
                {
                    IntPtr childId = ILFindLastID(fullPidl);
                    IntPtr clonedChild = ILClone(childId);
                    CoTaskMemFree(fullPidl);
                    if (clonedChild != IntPtr.Zero)
                    {
                        childPidls.Add(clonedChild);
                    }
                }
            }

            if (childPidls.Count == 0) return false;

            int hr = SHOpenFolderAndSelectItems(folderPidl, (uint)childPidls.Count, childPidls.ToArray(), 0);
            return hr == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (var pidl in childPidls)
            {
                if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
            }
            if (folderPidl != IntPtr.Zero) CoTaskMemFree(folderPidl);
        }
    }

    public static bool TryShowMultiFileProperties(IReadOnlyList<string> filePaths)
    {
        var existing = filePaths.Where(File.Exists).ToList();
        if (existing.Count == 0) return false;

        var pidls = new List<IntPtr>(existing.Count);
        IShellItemArray? itemArray = null;
        IntPtr dataObjectPtr = IntPtr.Zero;
        try
        {
            foreach (var filePath in existing)
            {
                if (SHParseDisplayName(filePath, IntPtr.Zero, out IntPtr pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
                {
                    pidls.Add(pidl);
                }
            }

            if (pidls.Count == 0) return false;

            int hrArray = SHCreateShellItemArrayFromIDLists((uint)pidls.Count, pidls.ToArray(), out itemArray);
            if (hrArray != 0 || itemArray is null) return false;

            Guid bhid = BhidDataObject;
            Guid iid = IidIDataObject;
            int hrBind = itemArray.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out dataObjectPtr);
            if (hrBind != 0 || dataObjectPtr == IntPtr.Zero) return false;

            int hrProps = SHMultiFileProperties(dataObjectPtr, 0);
            return hrProps == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dataObjectPtr != IntPtr.Zero) Marshal.Release(dataObjectPtr);
            if (itemArray is not null) Marshal.ReleaseComObject(itemArray);
            foreach (var pidl in pidls)
            {
                if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
            }
        }
    }

    [ComImport]
    [Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig]
        int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILClone(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder,
        uint cidl,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl,
        uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(
        uint cidl,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[] rgpidl,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemArray ppsiItemArray);

    [DllImport("shell32.dll")]
    private static extern int SHMultiFileProperties(IntPtr pdtobj, uint dwFlags);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);
}
