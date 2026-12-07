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

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        DiagnosticLog.Info("App", "OnLaunched: creating MainWindow.");
        _mainWindow = new MainWindow();
        _mainWindow.Activate();

        // A later launch of TagShelf on this library asks this window to come forward instead of opening a second one.
        var window = _mainWindow;
        SingleInstanceGuard.ListenForActivation(() => window.DispatcherQueue.TryEnqueue(() => BringToFront(window)));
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
