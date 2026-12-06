using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace TagShelf.App.Shell;

public sealed record OpenWithAppEntry(string DisplayName, bool IsDefault);

/// <summary>
/// Queries Windows' native file-association handlers (SHAssocEnumHandlers / AssocQueryStringW)
/// to populate the "Open with" submenu with the default app first and all other registered apps below.
/// </summary>
public static class OpenWithHelper
{
    private const uint AssocFilterRecommended = 0x00000001;
    private const uint AssocStrFriendlyAppName = 4;

    private static readonly Guid IidShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly Guid BhidDataObject = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private static readonly Guid IidDataObject = new("0000010E-0000-0000-C000-000000000046");

    public static List<OpenWithAppEntry> GetHandlersForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return [];

        string? defaultName = GetFriendlyDefaultAppName(extension);
        var entries = new List<OpenWithAppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(defaultName))
        {
            entries.Add(new OpenWithAppEntry(defaultName, IsDefault: true));
            seen.Add(defaultName);
        }

        if (SHAssocEnumHandlers(extension, AssocFilterRecommended, out var enumerator) >= 0 && enumerator is not null)
        {
            try
            {
                var buffer = new IAssocHandler[1];
                while (enumerator.Next(1, buffer, out uint fetched) == 0 && fetched == 1)
                {
                    var handler = buffer[0];
                    try
                    {
                        if (handler.GetUIName(out var uiName) == 0 &&
                            !string.IsNullOrWhiteSpace(uiName) &&
                            !uiName.Equals("TagShelf", StringComparison.OrdinalIgnoreCase) &&
                            seen.Add(uiName))
                        {
                            entries.Add(new OpenWithAppEntry(uiName, IsDefault: false));
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(handler);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }

        if (entries.Count == 0)
        {
            entries.Add(new OpenWithAppEntry("Default app", IsDefault: true));
        }

        return entries;
    }

    public static void LaunchWithHandler(string filePath, OpenWithAppEntry entry)
    {
        if (entry.IsDefault)
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            return;
        }

        var extension = Path.GetExtension(filePath);
        if (SHAssocEnumHandlers(extension, AssocFilterRecommended, out var enumerator) < 0 || enumerator is null)
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            return;
        }

        try
        {
            var buffer = new IAssocHandler[1];
            while (enumerator.Next(1, buffer, out uint fetched) == 0 && fetched == 1)
            {
                var handler = buffer[0];
                try
                {
                    if (handler.GetUIName(out var uiName) == 0 &&
                        string.Equals(uiName, entry.DisplayName, StringComparison.OrdinalIgnoreCase))
                    {
                        InvokeHandlerOnFile(handler, filePath);
                        return;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(handler);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }

        Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
    }

    public static void ShowChooseAnotherAppDialog(string filePath)
    {
        Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {filePath}")
        {
            UseShellExecute = false
        });
    }

    private static void InvokeHandlerOnFile(IAssocHandler handler, string filePath)
    {
        if (SHCreateItemFromParsingName(filePath, IntPtr.Zero, IidShellItem, out var shellItem) < 0 || shellItem is null)
        {
            return;
        }

        try
        {
            if (shellItem.BindToHandler(IntPtr.Zero, BhidDataObject, IidDataObject, out var dataObject) >= 0 && dataObject is not null)
            {
                try
                {
                    handler.Invoke(dataObject);
                }
                finally
                {
                    Marshal.ReleaseComObject(dataObject);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shellItem);
        }
    }

    private static string? GetFriendlyDefaultAppName(string extension)
    {
        uint length = 0;
        AssocQueryString(0, AssocStrFriendlyAppName, extension, "open", null, ref length);
        if (length == 0) return null;

        var sb = new StringBuilder((int)length);
        int hr = AssocQueryString(0, AssocStrFriendlyAppName, extension, "open", sb, ref length);
        return hr >= 0 && sb.Length > 0 ? sb.ToString() : null;
    }

    [ComImport]
    [Guid("F04061AC-1659-4A3F-A954-775AA57FC083")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAssocHandler
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string ppsz);
        [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string ppsz);
        [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string ppszPath, out int pIndex);
        [PreserveSig] int IsRecommended();
        [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string pszDescription);
        [PreserveSig] int Invoke(IDataObject pdo);
        [PreserveSig] int CreateInvoker(IDataObject pdo, out IntPtr ppInvoker);
    }

    [ComImport]
    [Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumAssocHandlers
    {
        [PreserveSig]
        int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IAssocHandler[] rgelt, out uint pceltFetched);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IDataObject? ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHAssocEnumHandlers(string pszExtra, uint afFilter, out IEnumAssocHandlers? ppEnumHandler);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, in Guid riid, out IShellItem? ppv);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")]
    private static extern int AssocQueryString(
        uint flags,
        uint str,
        string pszAssoc,
        string? pszExtra,
        StringBuilder? pszOut,
        ref uint pcchOut);
}
