using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TagShelf.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        var rootPage = new MainPage();
        Content = rootPage;

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(rootPage.TitleBarElement);

        rootPage.AttachWindow(this);
        Closed += (_, _) => rootPage.Cleanup();
    }
}
