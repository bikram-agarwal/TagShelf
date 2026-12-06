using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Shell;

namespace TagShelf.App;

public sealed partial class MainWindow : Window
{
    private readonly MainPage _rootPage;
    private readonly TopFrameRowCover _topFrameRowCover;

    public MainWindow()
    {
        InitializeComponent();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        _rootPage = new MainPage();
        Content = _rootPage;

        ApplyAppearance(_rootPage.ViewModel.Settings.AppTheme, _rootPage.ViewModel.Settings.BackdropMode);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(_rootPage.TitleBarElement);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        // Cover the 1px frame row above the XAML host (the stray hairline along the window's top edge).
        _topFrameRowCover = new TopFrameRowCover(this);

        _rootPage.AttachWindow(this);
        Closed += (_, _) =>
        {
            _topFrameRowCover.Dispose();
            _rootPage.Cleanup();
        };
    }

    public void ApplyAppearance(int appTheme, int backdropMode)
    {
        SystemBackdrop = backdropMode switch
        {
            1 => new MicaBackdrop { Kind = MicaKind.BaseAlt },
            2 => new DesktopAcrylicBackdrop(),
            _ => new MicaBackdrop { Kind = MicaKind.Base }
        };

        _rootPage.RequestedTheme = appTheme switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredTheme = appTheme switch
            {
                1 => TitleBarTheme.Light,
                2 => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode
            };
        }

        Converters.ThemeBrushHelper.CurrentTheme = _rootPage.ActualTheme;
    }
}
