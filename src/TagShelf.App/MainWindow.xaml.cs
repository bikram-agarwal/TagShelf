using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Resources;
using TagShelf.App.Shell;

namespace TagShelf.App;

public sealed partial class MainWindow : Window
{
    private readonly MainPage _rootPage;
    private readonly TopFrameRowCover _topFrameRowCover;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _idleTrimTimer;
    private int _appliedBackdropKind = -1;
    private bool _isFlushingBeforeClose;
    private bool _allowCloseAfterFlush;

    internal TemporaryWindowSession? TemporarySession { get; }

    private static readonly TimeSpan DeactivatedIdleTrimDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimizedIdleTrimDelay = TimeSpan.FromSeconds(5);

    public MainWindow(TemporaryWindowSession? temporarySession = null)
    {
        TemporarySession = temporarySession;
        InitializeComponent();

        string baseAppName = AppPaths.IsLocalDevMsix ? Strings.AppNameLocal : Strings.AppName;
        if (temporarySession is { IsFolderMode: true, FolderPath: { Length: > 0 } folderPath })
        {
            string folderName = Path.GetFileName(folderPath);
            if (string.IsNullOrWhiteSpace(folderName)) folderName = folderPath;
            Title = $"{folderName} — {baseAppName}";
        }
        else if (temporarySession is { IsFilesMode: true })
        {
            Title = $"Quick Edit — {baseAppName}";
        }
        else
        {
            Title = baseAppName;
        }

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        _rootPage = new MainPage(temporarySession);
        Content = _rootPage;

        ApplyAppearance(_rootPage.ViewModel.Settings.AppTheme, _rootPage.ViewModel.Settings.BackdropMode);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(_rootPage.TitleBarElement);

        if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
        {
            overlappedPresenter.PreferredMinimumWidth = 520;
            overlappedPresenter.PreferredMinimumHeight = 460;
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            // Standard = 32px caption buttons, matching the 32px custom title bar row.
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }

        // Cover the 1px frame row above the XAML host (the stray hairline along the window's top edge).
        _topFrameRowCover = new TopFrameRowCover(this);

        _rootPage.AttachWindow(this);

        _idleTrimTimer = DispatcherQueue.CreateTimer();
        _idleTrimTimer.IsRepeating = false;
        _idleTrimTimer.Tick += (_, _) => _rootPage.TrimIdleMemory();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                bool isMinimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
                _idleTrimTimer.Interval = isMinimized ? MinimizedIdleTrimDelay : DeactivatedIdleTrimDelay;
                _idleTrimTimer.Stop();
                _idleTrimTimer.Start();
            }
            else
            {
                _idleTrimTimer.Stop();
            }
        };
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPresenterChange && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            {
                _idleTrimTimer.Interval = MinimizedIdleTrimDelay;
                _idleTrimTimer.Stop();
                _idleTrimTimer.Start();
            }
        };

        AppWindow.Closing += async (_, args) =>
        {
            if (_allowCloseAfterFlush || !_rootPage.HasPendingDeferredEdits) return;
            args.Cancel = true;
            if (_isFlushingBeforeClose) return;
            _isFlushingBeforeClose = true;
            try
            {
                await _rootPage.FlushPendingEditsBeforeCloseAsync();
            }
            finally
            {
                _allowCloseAfterFlush = true;
                Close();
            }
        };
        Closed += (_, _) =>
        {
            _idleTrimTimer.Stop();
            _topFrameRowCover.Dispose();
            _rootPage.Cleanup();
        };
    }

    public void ApplyAppearance(int appTheme, int backdropMode)
    {
        // Replacing the window's backdrop tears the old one down and builds a new one (the window flickers, and it is
        // one of the ways a stray line could appear at the window's top edge), so it is only replaced when the chosen
        // kind actually changed. Every Settings save passes through here, usually with nothing different.
        int backdropKind = backdropMode is 1 or 2 ? backdropMode : 0;
        if (backdropKind != _appliedBackdropKind)
        {
            SystemBackdrop = backdropKind switch
            {
                1 => new MicaBackdrop { Kind = MicaKind.BaseAlt },
                2 => new DesktopAcrylicBackdrop(),
                _ => new MicaBackdrop { Kind = MicaKind.Base }
            };
            _appliedBackdropKind = backdropKind;
        }

        var requestedTheme = appTheme switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        if (_rootPage.RequestedTheme != requestedTheme)
        {
            _rootPage.RequestedTheme = requestedTheme;
        }

        if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
        {
            overlappedPresenter.PreferredMinimumWidth = 520;
            overlappedPresenter.PreferredMinimumHeight = 460;
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBarTheme = appTheme switch
            {
                1 => TitleBarTheme.Light,
                2 => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode
            };
            if (AppWindow.TitleBar.PreferredTheme != titleBarTheme)
            {
                AppWindow.TitleBar.PreferredTheme = titleBarTheme;
            }
        }

        Converters.ThemeBrushHelper.CurrentTheme = _rootPage.ActualTheme;

        try
        {
            var win32AppMode = appTheme switch
            {
                1 => PreferredAppMode.ForceLight,
                2 => PreferredAppMode.ForceDark,
                _ => PreferredAppMode.AllowDark
            };
            SetPreferredAppMode(win32AppMode);
            FlushMenuThemes();
        }
        catch
        {
            // Ignore on Windows builds without uxtheme dark-mode exports
        }
    }

    internal void ExecuteLaunchCommand(TagShelf.Core.Services.LaunchCommand command) => _rootPage.ExecuteLaunchCommand(command);

    internal void AddAndSelectFolderInLibrary(string folderPath) => _rootPage.AddAndSelectFolderInLibrary(folderPath);

    private enum PreferredAppMode
    {
        Default = 0,
        AllowDark = 1,
        ForceDark = 2,
        ForceLight = 3
    }

    [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
    private static extern PreferredAppMode SetPreferredAppMode(PreferredAppMode appMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true)]
    private static extern void FlushMenuThemes();
}
