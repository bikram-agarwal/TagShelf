using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using TagShelf.App.Shell;

namespace TagShelf.App;

public partial class App : Application
{
    private Window? _mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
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
        try
        {
            var logDir = AppPaths.GetDataDirectory();
            File.AppendAllText(
                Path.Combine(logDir, "crash.log"),
                $"[{DateTime.Now:O}] {args.Message}{Environment.NewLine}{args.Exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort crash logging
        }

        // Once the window is up, almost every unhandled exception comes out of an async-void click handler or a
        // dispatcher callback (a failed shell launch, a locked file, a database hiccup). Ending the process for those
        // throws away the user's session and any edit still being written, so log it (above) and carry on.
        // A failure while the window is still being created stays fatal: continuing would leave an invisible process.
        if (_mainWindow is not null)
        {
            args.Handled = true;
        }
    }
}
