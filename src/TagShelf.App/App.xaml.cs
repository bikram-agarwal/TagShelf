using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;

namespace TagShelf.App;

public partial class App : Application
{
    private Window? _mainWindow;

    /// <summary>True once the main window exists: from then on a failure is logged and survived instead of ending the app.</summary>
    internal bool HasMainWindow => _mainWindow is not null;

    internal Window? MainWindow => _mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        DiagnosticLog.Info("App", "OnLaunched: creating MainWindow.");
        var mainWindow = new MainWindow();
        _mainWindow = mainWindow;
        mainWindow.Activate();

        // Register Windows Jump List tasks (Start Search + taskbar right-click) on packaged MSIX builds.
        _ = JumpListManager.RegisterAsync();

        // Execute any Jump List action passed on cold launch (e.g. --jump-compare, --jump-finder, --jump-settings).
        string? coldAction = Program.InitialJumpAction;
        if (string.IsNullOrEmpty(coldAction) && !string.IsNullOrWhiteSpace(args.Arguments))
        {
            coldAction = JumpListManager.ParseAction(args.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        if (!string.IsNullOrEmpty(coldAction))
        {
            mainWindow.ExecuteJumpAction(coldAction);
        }

        // A later launch of TagShelf on this library asks this window to come forward instead of opening a second one.
        SingleInstanceGuard.ListenForActivation(jumpAction => mainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            BringToFront(mainWindow);
            if (!string.IsNullOrEmpty(jumpAction))
            {
                mainWindow.ExecuteJumpAction(jumpAction);
            }
        }));

        // Opt in to Windows' "Automatically save my restartable apps and restart them when I sign back in" feature.
        // Skip crash/hang auto-restarts so TagShelf's crash recovery banner stays intact and never crash-loops.
        RegisterForWindowsRestart();
    }

    private static void RegisterForWindowsRestart()
    {
        const uint restartNoCrash = 0x1;
        const uint restartNoHang = 0x2;
        try
        {
            int hresult = RegisterApplicationRestart("--restarted", restartNoCrash | restartNoHang);
            if (hresult == 0)
            {
                DiagnosticLog.Verbose("App", "Registered with Windows Application Restart.");
            }
            else
            {
                DiagnosticLog.Warn("App", $"RegisterApplicationRestart returned HRESULT 0x{hresult:X8}.");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("App", "Failed to register with Windows Application Restart.", ex);
        }
    }

    private static void BringToFront(Window window)
    {
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        window.Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string pwzCommandline, uint dwFlags);

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        // Once the window is up, almost every unhandled exception comes out of an async-void click handler or a
        // dispatcher callback (a failed shell launch, a locked file, a database hiccup). Ending the process for those
        // throws away the user's session and any edit still being written, so log it and carry on. That is not a crash:
        // it must not leave the "last session crashed" marker that makes the next launch show the recovery banner.
        if (_mainWindow is not null)
        {
            DiagnosticLog.Error("WinUI.UnhandledException", args.Message, args.Exception);
            args.Handled = true;
            return;
        }

        // A failure while the window is still being created stays fatal: continuing would leave an invisible process.
        DiagnosticLog.RecordCrash("WinUI.UnhandledException", args.Exception, args.Message);
    }
}
