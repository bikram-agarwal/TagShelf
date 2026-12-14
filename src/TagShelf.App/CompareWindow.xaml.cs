using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Shell;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;

namespace TagShelf.App;

public sealed partial class CompareWindow : Window
{
    private readonly ComparePage _rootPage;
    private readonly TopFrameRowCover _topFrameRowCover;
    private int _appliedBackdropKind = -1;

    public CompareWindow(
        IMetadataService metadataService,
        LibraryDatabase? database,
        Action<IReadOnlyList<string>> syncLibraryFiles,
        Func<IReadOnlyList<CompareFolderPair>> getHistory,
        Action<string, string> addHistory,
        Action<CompareFolderPair> removeHistory,
        Action clearHistory,
        int appTheme,
        int backdropMode)
    {
        InitializeComponent();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        _rootPage = new ComparePage(metadataService, database, syncLibraryFiles, getHistory, addHistory, removeHistory, clearHistory);
        Content = _rootPage;

        ApplyAppearance(appTheme, backdropMode);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(_rootPage.TitleBarElement);

        WindowSizingHelper.SizeAndCenter(this, widthDip: 1240, heightDip: 820, minWidthDip: 820, minHeightDip: 520);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }

        _topFrameRowCover = new TopFrameRowCover(this);
        _rootPage.AttachWindow(this);

        Closed += (_, _) =>
        {
            _topFrameRowCover.Dispose();
            _rootPage.ViewModel.Cleanup();
        };
    }

    public void ApplyAppearance(int appTheme, int backdropMode)
    {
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

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredTheme = appTheme switch
            {
                1 => TitleBarTheme.Light,
                2 => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode
            };
        }
    }
}
