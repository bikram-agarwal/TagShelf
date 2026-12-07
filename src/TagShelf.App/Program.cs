using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TagShelf.App.Shell;
#if FRAMEWORK_DEPENDENT
using Microsoft.Windows.ApplicationModel.DynamicDependency;
#endif

namespace TagShelf.App;

public static class Program
{
    private const string WindowsAppRuntimeDownloadUrl = "https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads";
    private const uint WindowsAppSdk27MajorMinor = 0x00020007;

    [STAThread]
    private static void Main(string[] args)
    {
        // A second launch on the same library only brings the running window forward. This needs no WinUI, so it runs
        // before the runtime is even loaded and a repeat launch is instant.
        if (!SingleInstanceGuard.TryBecomePrimary())
        {
            return;
        }

#if FRAMEWORK_DEPENDENT
        bool bootstrapInitialized = false;
        try
        {
            bootstrapInitialized = Bootstrap.TryInitialize(
                WindowsAppSdk27MajorMinor,
                string.Empty,
                new PackageVersion(),
                Bootstrap.InitializeOptions.None,
                out int hresult);

            if (!bootstrapInitialized)
            {
                ShowMissingRuntimeDialog(hresult);
                return;
            }
        }
        catch (Exception ex)
        {
            ShowMissingRuntimeDialog(ex.HResult);
            return;
        }

        try
        {
            StartWinUiApp();
        }
        finally
        {
            if (bootstrapInitialized)
            {
                Bootstrap.Shutdown();
            }
        }
#else
        StartWinUiApp();
#endif
    }

    private static void StartWinUiApp()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callbackParams =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }

#if FRAMEWORK_DEPENDENT
    private static void ShowMissingRuntimeDialog(int hresult)
    {
        const int downloadButtonId = 1001;
        const int closeButtonId = 1002;

        try
        {
            var buttons = new[]
            {
                new TaskDialogButton
                {
                    nButtonID = downloadButtonId,
                    pszButtonText = "Download Windows App Runtime (Microsoft)"
                },
                new TaskDialogButton
                {
                    nButtonID = closeButtonId,
                    pszButtonText = "Close"
                }
            };

            IntPtr buttonsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<TaskDialogButton>() * buttons.Length);
            try
            {
                int buttonSize = Marshal.SizeOf<TaskDialogButton>();
                for (int index = 0; index < buttons.Length; index++)
                {
                    Marshal.StructureToPtr(buttons[index], IntPtr.Add(buttonsPtr, index * buttonSize), fDeleteOld: false);
                }

                var config = new TaskDialogConfig
                {
                    cbSize = (uint)Marshal.SizeOf<TaskDialogConfig>(),
                    hwndParent = IntPtr.Zero,
                    dwFlags = 0x0008, // TDF_ALLOW_DIALOG_CANCELLATION
                    pszWindowTitle = "TagShelf — Missing Runtime",
                    pszMainInstruction = "Windows App Runtime 2.7 is required",
                    // Minimal build = framework-dependent (requires .NET 11 + Windows App Runtime 2.7 installed on the machine)
                    pszContent =
                        "This minimal build of TagShelf requires the Microsoft Windows App Runtime 2.7 to run.\n\n" +
                        "Click below to open Microsoft's official download page, install the x64 Windows App Runtime, then launch TagShelf again.\n\n" +
                        $"(Error code: 0x{hresult:X8})",
                    cButtons = (uint)buttons.Length,
                    pButtons = buttonsPtr,
                    nDefaultButton = downloadButtonId
                };

                int hr = TaskDialogIndirect(ref config, out int clickedButton, out _, out _);
                if (hr == 0 && clickedButton == downloadButtonId)
                {
                    Process.Start(new ProcessStartInfo(WindowsAppRuntimeDownloadUrl) { UseShellExecute = true });
                }
            }
            finally
            {
                int buttonSize = Marshal.SizeOf<TaskDialogButton>();
                for (int index = 0; index < buttons.Length; index++)
                {
                    Marshal.DestroyStructure<TaskDialogButton>(IntPtr.Add(buttonsPtr, index * buttonSize));
                }
                Marshal.FreeHGlobal(buttonsPtr);
            }
        }
        catch
        {
            // Fallback if TaskDialogIndirect is unavailable
            const uint mbYesNo = 0x00000004;
            const uint mbIconWarning = 0x00000030;
            const int idYes = 6;
            int result = MessageBoxW(
                IntPtr.Zero,
                "TagShelf requires the Microsoft Windows App Runtime 2.7 to run.\n\nOpen Microsoft's official download page now?",
                "TagShelf — Missing Runtime",
                mbYesNo | mbIconWarning);
            if (result == idYes)
            {
                Process.Start(new ProcessStartInfo(WindowsAppRuntimeDownloadUrl) { UseShellExecute = true });
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct TaskDialogButton
    {
        public int nButtonID;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszButtonText;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct TaskDialogConfig
    {
        public uint cbSize;
        public IntPtr hwndParent;
        public IntPtr hInstance;
        public uint dwFlags;
        public uint dwCommonButtons;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszWindowTitle;
        public IntPtr hMainIcon;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszMainInstruction;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszContent;
        public uint cButtons;
        public IntPtr pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public IntPtr pRadioButtons;
        public int nDefaultRadioButton;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszVerificationText;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszExpandedInformation;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszExpandedControlText;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszCollapsedControlText;
        public IntPtr hFooterIcon;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pszFooter;
        public IntPtr pfCallback;
        public IntPtr lpCallbackData;
        public uint cxWidth;
    }

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
    private static extern int TaskDialogIndirect(
        ref TaskDialogConfig pTaskConfig,
        out int pnButton,
        out int pnRadioButton,
        [MarshalAs(UnmanagedType.Bool)] out bool pfVerificationFlagChecked);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
#endif
}
