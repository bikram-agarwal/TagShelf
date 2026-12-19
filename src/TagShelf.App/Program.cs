using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
#if FRAMEWORK_DEPENDENT
using Microsoft.Windows.ApplicationModel.DynamicDependency;
#endif

namespace TagShelf.App;

public static class Program
{
    private const string WindowsAppRuntimeDownloadUrl = "https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads";
    private const uint WindowsAppSdk27MajorMinor = 0x00020007;

    internal static LaunchCommand InitialLaunchCommand { get; private set; } = LaunchCommand.None;

    [STAThread]
    private static void Main(string[] args)
    {
        LaunchCommand launchCommand = LaunchCommandParser.Parse(args);

        if (!EnsureCompatibleDataDirectoryOrExit())
        {
            return;
        }

        // A second launch on the same library only brings the running window forward (and forwards any Explorer or Jump List command).
        // This needs no WinUI and no log, so it runs before either is set up: a repeat launch is instant and leaves no "starting…" entry behind.
        if (!SingleInstanceGuard.TryBecomePrimary(launchCommand))
        {
            return;
        }

        InitialLaunchCommand = launchCommand;

        InitializeDiagnosticsAndCrashHooks(args);

        bool endedInFatalError = false;
        try
        {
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
                    DiagnosticLog.Error("Startup", $"Windows App SDK bootstrap failed (HRESULT 0x{hresult:X8}).");
                    ShowMissingRuntimeDialog(hresult);
                    return;
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Startup", "Windows App SDK bootstrap threw an exception.", ex);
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
        catch (Exception ex)
        {
            endedInFatalError = true;
            DiagnosticLog.RecordCrash("Program.Main", ex);
            ShowFatalStartupCrashDialog(ex);
        }
        finally
        {
            // The log is what a bug report is triaged from: it must not say "cleanly" after a fatal error.
            if (!endedInFatalError) DiagnosticLog.Info("Startup", "Application exiting cleanly.");
            DiagnosticLog.Shutdown();
        }
    }

    private static bool EnsureCompatibleDataDirectoryOrExit()
    {
        while (true)
        {
            string dataDir = AppPaths.GetDataDirectory();
            string dbPath = Path.Combine(dataDir, "library.db");
            int dbVersion = LibraryDatabase.ReadSchemaVersion(dbPath);
            if (dbVersion <= LibraryDatabase.CurrentSchemaVersion)
            {
                return true;
            }

            const int chooseFolderButtonId = 3001;
            const int useDefaultButtonId = 3002;
            const int closeButtonId = 3003;

            var buttonList = new List<TaskDialogButton>
            {
                new() { nButtonID = chooseFolderButtonId, pszButtonText = Strings.StartupSchemaChooseFolderButton }
            };
            if (AppPaths.IsUsingCustomDataDirectory)
            {
                buttonList.Add(new() { nButtonID = useDefaultButtonId, pszButtonText = Strings.StartupSchemaUseDefaultButton });
            }
            buttonList.Add(new() { nButtonID = closeButtonId, pszButtonText = Strings.CommonClose });

            int clickedButton = closeButtonId;
            IntPtr buttonsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<TaskDialogButton>() * buttonList.Count);
            try
            {
                int buttonSize = Marshal.SizeOf<TaskDialogButton>();
                for (int i = 0; i < buttonList.Count; i++)
                {
                    Marshal.StructureToPtr(buttonList[i], IntPtr.Add(buttonsPtr, i * buttonSize), fDeleteOld: false);
                }

                var config = new TaskDialogConfig
                {
                    cbSize = (uint)Marshal.SizeOf<TaskDialogConfig>(),
                    hwndParent = IntPtr.Zero,
                    dwFlags = 0x0008, // TDF_ALLOW_DIALOG_CANCELLATION
                    pszWindowTitle = Strings.StartupSchemaIncompatibleTitle,
                    pszMainInstruction = Strings.StartupSchemaIncompatibleMainInstruction,
                    pszContent = Strings.Format(Strings.StartupSchemaIncompatibleContentFormat, dataDir),
                    cButtons = (uint)buttonList.Count,
                    pButtons = buttonsPtr,
                    nDefaultButton = chooseFolderButtonId
                };

                int hr = TaskDialogIndirect(ref config, out int resultButton, out _, out _);
                if (hr == 0)
                {
                    clickedButton = resultButton;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                int buttonSize = Marshal.SizeOf<TaskDialogButton>();
                for (int i = 0; i < buttonList.Count; i++)
                {
                    Marshal.DestroyStructure<TaskDialogButton>(IntPtr.Add(buttonsPtr, i * buttonSize));
                }
                Marshal.FreeHGlobal(buttonsPtr);
            }

            if (clickedButton == useDefaultButtonId)
            {
                AppPaths.SetCustomDataDirectory(null);
                continue;
            }

            if (clickedButton == chooseFolderButtonId)
            {
                string? picked = PickStartupFolderPath();
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    AppPaths.SetCustomDataDirectory(picked);
                }
                continue;
            }

            return false;
        }
    }

    private static string? PickStartupFolderPath()
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, GetDesktopWindow());
            var folder = picker.PickSingleFolderAsync().AsTask().GetAwaiter().GetResult();
            return folder?.Path;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    private static void InitializeDiagnosticsAndCrashHooks(string[] args)
    {
        try
        {
            string dataDir = AppPaths.GetDataDirectory();
            DiagnosticLog.Initialize(dataDir);

            AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            {
                var exception = eventArgs.ExceptionObject as Exception;
                string detail = exception is null ? $"Non-exception object: {eventArgs.ExceptionObject}" : string.Empty;
                DiagnosticLog.RecordCrash(
                    eventArgs.IsTerminating ? "AppDomain.UnhandledException (Terminating)" : "AppDomain.UnhandledException",
                    exception,
                    string.IsNullOrEmpty(detail) ? null : detail);
            };

            TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
            {
                DiagnosticLog.Error("TaskScheduler.UnobservedTaskException", "Unobserved task exception.", eventArgs.Exception);
                eventArgs.SetObserved();
            };

            var version = typeof(Program).Assembly.GetName().Version;
            string versionText = version is not null ? $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}" : "unknown";
            string buildFlavor =
#if FRAMEWORK_DEPENDENT
                "Framework-Dependent";
#else
                "Self-Contained";
#endif
            string installMode = AppPaths.IsPortableMode() ? "Portable" : "Installed";
            bool resumedFromRestart = args.Any(arg => string.Equals(arg, "--restarted", StringComparison.OrdinalIgnoreCase));
            DiagnosticLog.Info(
                "Startup",
                $"TagShelf v{versionText} starting ({buildFlavor}, {installMode}, {RuntimeInformation.ProcessArchitecture}, OS {Environment.OSVersion.Version}, .NET {Environment.Version}{(resumedFromRestart ? ", resumed after OS restart" : string.Empty)}).");
        }
        catch
        {
            // Never prevent startup if diagnostics initialization fails.
        }
    }

    private static void StartWinUiApp()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callbackParams =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(new GuardedSynchronizationContext(context));
            new App();
        });
    }

    private static void ShowFatalStartupCrashDialog(Exception ex)
    {
        const int openLogsButtonId = 2001;
        const int closeButtonId = 2002;

        string logsDir = DiagnosticLog.DiagnosticsDirectory;
        string summary = DiagnosticLog.Scrub($"{ex.GetType().Name}: {ex.Message}");

        try
        {
            var buttons = new[]
            {
                new TaskDialogButton
                {
                    nButtonID = openLogsButtonId,
                    pszButtonText = Strings.StartupOpenLogsFolder
                },
                new TaskDialogButton
                {
                    nButtonID = closeButtonId,
                    pszButtonText = Strings.CommonClose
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
                    pszWindowTitle = Strings.StartupErrorTitle,
                    pszMainInstruction = Strings.StartupErrorMainInstruction,
                    pszContent = Strings.Format(Strings.StartupErrorContentFormat, summary),
                    cButtons = (uint)buttons.Length,
                    pButtons = buttonsPtr,
                    nDefaultButton = openLogsButtonId
                };

                int hr = TaskDialogIndirect(ref config, out int clickedButton, out _, out _);
                if (hr == 0 && clickedButton == openLogsButtonId && !string.IsNullOrEmpty(logsDir))
                {
                    Directory.CreateDirectory(logsDir);
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{logsDir}\"") { UseShellExecute = true });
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
            const uint mbIconError = 0x00000010;
            MessageBoxW(
                IntPtr.Zero,
                Strings.Format(Strings.StartupErrorFallbackFormat, summary, logsDir),
                Strings.StartupErrorTitle,
                mbIconError);
        }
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
                    pszButtonText = Strings.MissingRuntimeDownloadButton
                },
                new TaskDialogButton
                {
                    nButtonID = closeButtonId,
                    pszButtonText = Strings.CommonClose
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
                    pszWindowTitle = Strings.MissingRuntimeTitle,
                    pszMainInstruction = Strings.MissingRuntimeMainInstruction,
                    // Minimal build = framework-dependent (requires .NET 11 + Windows App Runtime 2.7 installed on the machine)
                    pszContent = Strings.Format(Strings.MissingRuntimeContentFormat, hresult),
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
                Strings.MissingRuntimeFallbackMessage,
                Strings.MissingRuntimeTitle,
                mbYesNo | mbIconWarning);
            if (result == idYes)
            {
                Process.Start(new ProcessStartInfo(WindowsAppRuntimeDownloadUrl) { UseShellExecute = true });
            }
        }
    }
#endif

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
}
