using Microsoft.UI.Xaml;
using TagShelf.Core.Diagnostics;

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
        DiagnosticLog.Info("App", "OnLaunched: creating MainWindow.");
        _mainWindow = new MainWindow();
        _mainWindow.Activate();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        DiagnosticLog.RecordCrash("WinUI.UnhandledException", args.Exception, args.Message);
    }
}
