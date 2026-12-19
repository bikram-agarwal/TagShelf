using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;

namespace TagShelf.App;

public partial class App : Application
{
    private MainWindow? _libraryWindow;
    private readonly List<MainWindow> _temporaryWindows = [];
    private DispatcherQueue? _uiDispatcher;

    /// <summary>True once at least one window exists: from then on a failure is logged and survived instead of ending the app.</summary>
    internal bool HasMainWindow => _libraryWindow is not null || _temporaryWindows.Count > 0;

    internal Window? MainWindow => _libraryWindow ?? _temporaryWindows.FirstOrDefault();

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();
        TemporaryWindowSession.CleanupStaleSessionDatabases();

        // Register Windows Jump List tasks (Start Search + taskbar right-click) on packaged MSIX builds.
        _ = JumpListManager.RegisterAsync();

        // Determine cold launch command (e.g. --open-folder, --edit, --jump-*).
        LaunchCommand coldCommand = Program.InitialLaunchCommand;
        if (coldCommand.IsEmpty && !string.IsNullOrWhiteSpace(args.Arguments))
        {
            coldCommand = LaunchCommandParser.Parse(SplitCommandLineArgs(args.Arguments));
            if (coldCommand is { Kind: LaunchCommandKind.EditFiles, FilePaths: { Count: > 0 } argFiles })
            {
                SingleInstanceGuard.SeedInitialEditFiles(argFiles);
            }
        }

        // Cold-launch --edit commands are seeded into SingleInstanceGuard's coalesce buffer so sibling Explorer
        // processes (classic multi-select) merge cleanly into a single EditFiles command before opening a window.
        if (coldCommand.Kind != LaunchCommandKind.EditFiles)
        {
            HandleLaunchCommand(coldCommand);
        }

        // A later launch of TagShelf on this library routes to the right window (main library or a new temporary window).
        SingleInstanceGuard.ListenForActivation(command => _uiDispatcher?.TryEnqueue(() => HandleLaunchCommand(command)));

        // Opt in to Windows' "Automatically save my restartable apps and restart them when I sign back in" feature.
        // Skip crash/hang auto-restarts so TagShelf's crash recovery banner stays intact and never crash-loops.
        RegisterForWindowsRestart();
    }

    private void HandleLaunchCommand(LaunchCommand command)
    {
        switch (command.Kind)
        {
            case LaunchCommandKind.OpenFolder when !string.IsNullOrWhiteSpace(command.FolderPath):
                HandleOpenFolderCommand(command.FolderPath);
                break;

            case LaunchCommandKind.EditFiles when command.FilePaths is { Count: > 0 }:
                if (TemporaryWindowSession.AreAllFilesInMainLibrary(command.FilePaths))
                {
                    var libraryWindow = EnsureLibraryWindow();
                    BringToFront(libraryWindow);
                    libraryWindow.ExecuteLaunchCommand(command);
                }
                else
                {
                    OpenTemporaryWindow(TemporaryWindowSession.ForFiles(command.FilePaths));
                }
                break;

            default:
            {
                var window = EnsureLibraryWindow();
                BringToFront(window);
                if (!command.IsEmpty)
                {
                    window.ExecuteLaunchCommand(command);
                }
                break;
            }
        }
    }

    private void HandleOpenFolderCommand(string rawFolderPath)
    {
        string normalized;
        try
        {
            normalized = PathNormalizer.TrimFolder(Path.GetFullPath(rawFolderPath));
        }
        catch
        {
            var fallback = EnsureLibraryWindow();
            BringToFront(fallback);
            return;
        }

        // If the folder is already part of the user's library, focus it in the main library window.
        if (TemporaryWindowSession.IsFolderInMainLibrary(normalized))
        {
            var libraryWindow = EnsureLibraryWindow();
            BringToFront(libraryWindow);
            libraryWindow.ExecuteLaunchCommand(new LaunchCommand(LaunchCommandKind.OpenFolder, FolderPath: normalized));
            return;
        }

        // If a temporary window is already open for this exact folder, just bring it forward.
        var existingTemp = _temporaryWindows.FirstOrDefault(win =>
            win.TemporarySession is { IsFolderMode: true, FolderPath: { Length: > 0 } openPath } &&
            openPath.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (existingTemp is not null)
        {
            BringToFront(existingTemp);
            return;
        }

        // Otherwise open a dedicated temporary window for this folder.
        OpenTemporaryWindow(TemporaryWindowSession.ForFolder(normalized));
    }

    private MainWindow EnsureLibraryWindow()
    {
        if (_libraryWindow is not null)
        {
            return _libraryWindow;
        }

        DiagnosticLog.Info("App", "Creating main library MainWindow.");
        var window = new MainWindow();
        _libraryWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_libraryWindow, window))
            {
                _libraryWindow = null;
            }
        };
        window.Activate();
        return window;
    }

    private MainWindow OpenTemporaryWindow(TemporaryWindowSession session)
    {
        DiagnosticLog.Info("App", session.IsFolderMode
            ? $"Creating temporary folder window for '{session.FolderPath}'."
            : $"Creating temporary quick-edit window for {session.FilePaths?.Count ?? 0} file(s).");

        var window = new MainWindow(session);
        _temporaryWindows.Add(window);
        window.Closed += (_, _) => _temporaryWindows.Remove(window);
        window.Activate();
        BringToFront(window);
        return window;
    }

    internal void PromoteTemporaryFolderToMainLibrary(string folderPath, Window? tempWindow)
    {
        var libraryWindow = EnsureLibraryWindow();
        BringToFront(libraryWindow);
        libraryWindow.AddAndSelectFolderInLibrary(folderPath);
        tempWindow?.Close();
    }

    internal void OpenMainLibraryWindowAndClose(Window? tempWindow)
    {
        var libraryWindow = EnsureLibraryWindow();
        BringToFront(libraryWindow);
        tempWindow?.Close();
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

    private static List<string> SplitCommandLineArgs(string commandLine)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;

        for (int index = 0; index < commandLine.Length; index++)
        {
            char ch = commandLine[index];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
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
        // Once a window is up, almost every unhandled exception comes out of an async-void click handler or a
        // dispatcher callback (a failed shell launch, a locked file, a database hiccup). Ending the process for those
        // throws away the user's session and any edit still being written, so log it and carry on. That is not a crash:
        // it must not leave the "last session crashed" marker that makes the next launch show the recovery banner.
        if (HasMainWindow)
        {
            DiagnosticLog.Error("WinUI.UnhandledException", args.Message, args.Exception);
            args.Handled = true;
            return;
        }

        // A failure while the window is still being created stays fatal: continuing would leave an invisible process.
        DiagnosticLog.RecordCrash("WinUI.UnhandledException", args.Exception, args.Message);
    }
}
