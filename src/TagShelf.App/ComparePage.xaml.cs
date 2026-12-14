using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.App.ViewModels;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace TagShelf.App;

public sealed partial class ComparePage : Page
{
    private Window? _hostWindow;
    private readonly ViewportThumbnailTracker<CompareRowBase, (ImageSource? Left, ImageSource? Right)> _resultThumbnails;

    public CompareViewModel ViewModel { get; }
    public UIElement TitleBarElement => TitleBarRow;

    public ComparePage(
        IMetadataService metadataService,
        LibraryDatabase? database,
        Action<IReadOnlyList<string>> syncLibraryFiles,
        Func<IReadOnlyList<CompareFolderPair>> getHistory,
        Action<string, string> addHistory,
        Action<CompareFolderPair> removeHistory,
        Action clearHistory)
    {
        InitializeComponent();
        ViewModel = new CompareViewModel(metadataService, database, DispatcherQueue, syncLibraryFiles, getHistory, addHistory, removeHistory, clearHistory);
        _resultThumbnails = new(ViewModel.LoadThumbnailsAsync, CompareViewModel.SetThumbnails,
            row => CompareViewModel.SetThumbnails(row, default), IsRowInActiveTab);
        ViewModel.PropertyChanged += OnViewModelChanged;
        ViewModel.ResultThumbnailsInvalidated += ReloadVisibleThumbnails;
    }

    public void AttachWindow(Window window)
    {
        _hostWindow = window;
    }

    private void SelectDifferencesTab_Click(object sender, RoutedEventArgs e) => ViewModel.ActiveTab = CompareResultTab.Differences;
    private void SelectAmbiguousTab_Click(object sender, RoutedEventArgs e) => ViewModel.ActiveTab = CompareResultTab.Ambiguous;
    private void SelectMissingTab_Click(object sender, RoutedEventArgs e) => ViewModel.ActiveTab = CompareResultTab.MissingInSource;
    private void SelectFoundElsewhereTab_Click(object sender, RoutedEventArgs e) => ViewModel.ActiveTab = CompareResultTab.FoundElsewhere;
    private void SelectSameTab_Click(object sender, RoutedEventArgs e) => ViewModel.ActiveTab = CompareResultTab.Same;

    private void CompareItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is FrameworkElement element && sender.ItemsSourceView?.GetAt(args.Index) is CompareRowBase row)
            _resultThumbnails.Track(element, row);
    }

    private void CompareItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is FrameworkElement element) _resultThumbnails.Untrack(element);
    }

    private void NotFoundListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is not FrameworkElement element) return;
        if (args.InRecycleQueue) _resultThumbnails.Untrack(element);
        else if (args.Item is CompareRowBase row) _resultThumbnails.Track(element, row);
    }

    private bool IsRowInActiveTab(CompareRowBase row)
    {
        if (ViewModel.IsComparing) return false;
        return row switch
        {
            CompareDifferenceRowViewModel diff => diff.IsAmbiguousSourceMatch ? ViewModel.IsAmbiguousTab : ViewModel.IsDifferencesTab,
            CompareNotFoundRowViewModel => ViewModel.IsMissingTab,
            CompareFoundElsewhereRowViewModel => ViewModel.IsFoundElsewhereTab,
            CompareSameRowViewModel => ViewModel.IsSameTab,
            _ => false
        };
    }

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CompareViewModel.ActiveTab) or nameof(CompareViewModel.IsComparing))
            _resultThumbnails.Refresh();
    }

    private void ReloadVisibleThumbnails()
    {
        _resultThumbnails.Reload();
    }

    internal void Cleanup()
    {
        ViewModel.PropertyChanged -= OnViewModelChanged;
        ViewModel.ResultThumbnailsInvalidated -= ReloadVisibleThumbnails;
        _resultThumbnails.Dispose();
        ViewModel.Cleanup();
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && NotFoundListView.SelectedItems.Count > 0)
        {
            NotFoundListView.SelectedItems.Clear();
            e.Handled = true;
        }
    }

    private void NotFoundListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel.SelectedNotFoundCount = NotFoundListView.SelectedItems.Count;
    }

    private void NotFoundRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement root && root.FindName("HoverActionsPanel") is UIElement panel)
        {
            panel.Opacity = 1;
        }
    }

    private void NotFoundRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement root && root.FindName("HoverActionsPanel") is UIElement panel)
        {
            panel.Opacity = 0;
        }
    }

    private async void BulkCopyNotFoundToSource_Click(object sender, RoutedEventArgs e)
    {
        var selected = NotFoundListView.SelectedItems.OfType<CompareNotFoundRowViewModel>().ToList();
        if (selected.Count == 0) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.CopyNotFoundRowsToSourceAsync(selected);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private async void BulkMoveNotFoundToSource_Click(object sender, RoutedEventArgs e)
    {
        var selected = NotFoundListView.SelectedItems.OfType<CompareNotFoundRowViewModel>().ToList();
        if (selected.Count == 0) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.MoveNotFoundRowsToSourceAsync(selected);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private async void BulkDeleteNotFound_Click(object sender, RoutedEventArgs e)
    {
        var selected = NotFoundListView.SelectedItems.OfType<CompareNotFoundRowViewModel>().ToList();
        if (selected.Count == 0) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.DeleteNotFoundRowsAsync(selected);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private async void AddNotFoundSearchFolder_Click(object sender, RoutedEventArgs e)
    {
        var paths = await MultiFolderPickerHelper.PickFoldersAsync(XamlRoot);
        foreach (var path in paths)
        {
            ViewModel.AddNotFoundSearchFolder(path);
        }
    }

    private void RemoveNotFoundSearchFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            ViewModel.RemoveNotFoundSearchFolder(path);
        }
    }

    private void ClearNotFoundSearchFolders_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearNotFoundSearchFolders();
    }

    private async void FindAllNotFound_Click(object sender, RoutedEventArgs e)
    {
        var folders = ViewModel.NotFoundSearchFolders.ToList();
        if (folders.Count == 0)
        {
            var picked = await MultiFolderPickerHelper.PickFoldersAsync(XamlRoot);
            if (picked.Count == 0) return;
            foreach (var p in picked) ViewModel.AddNotFoundSearchFolder(p);
            folders = ViewModel.NotFoundSearchFolders.ToList();
        }

        var selectedRows = NotFoundListView.SelectedItems.OfType<CompareNotFoundRowViewModel>().ToList();
        await ViewModel.FindAllNotFoundAsync(folders, selectedRows.Count > 0 ? selectedRows : null);
    }

    private async void OverrideNotFoundRowFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CompareNotFoundRowViewModel row }) return;
        var path = await PickFolderAsync();
        if (!string.IsNullOrEmpty(path))
        {
            row.OverrideSearchFolder = path;
        }
    }

    private async void FindNotFoundPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CompareNotFoundRowViewModel row }) return;

        IReadOnlyList<string> searchFolders;
        if (!string.IsNullOrWhiteSpace(row.OverrideSearchFolder) && Directory.Exists(row.OverrideSearchFolder))
        {
            searchFolders = new[] { row.OverrideSearchFolder };
        }
        else if (ViewModel.NotFoundSearchFolders.Count > 0)
        {
            searchFolders = ViewModel.NotFoundSearchFolders.ToList();
        }
        else
        {
            var picked = await MultiFolderPickerHelper.PickFoldersAsync(XamlRoot);
            if (picked.Count == 0) return;
            foreach (var p in picked) ViewModel.AddNotFoundSearchFolder(p);
            searchFolders = picked;
        }

        string searchLabel = searchFolders.Count == 1 ? searchFolders[0] : $"{searchFolders.Count} folders";
        using var cts = new CancellationTokenSource();

        var statusText = new TextBlock
        {
            Text = Strings.Format(Strings.CompareFindSearchingFormat, searchLabel),
            TextWrapping = TextWrapping.Wrap
        };
        var progressRing = new ProgressRing { IsActive = true, Width = 28, Height = 28 };
        var progressPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { progressRing, statusText }
        };

        var resultsList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = (DataTemplate)Resources["ComparePhotoMatchTemplate"],
            MaxHeight = 360,
            Visibility = Visibility.Collapsed
        };

        var contentPanel = new StackPanel { Spacing = 12, Width = 520 };
        contentPanel.Children.Add(progressPanel);
        contentPanel.Children.Add(resultsList);

        var dialog = new ContentDialog
        {
            Title = Strings.Format(Strings.CompareFindDialogTitleFormat, row.FileName),
            Content = contentPanel,
            PrimaryButtonText = Strings.CompareFindSelectMatch,
            CloseButtonText = Strings.CommonCancel,
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot
        };

        resultsList.SelectionChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = resultsList.SelectedItem is PhotoFinderMatchRowViewModel;
        };

        using var matchesThumbnails = new ViewportThumbnailTracker<PhotoFinderMatchRowViewModel, ImageSource?>(
            (item, token) => ViewModel.LoadThumbnailForPathAsync(item.Model.FilePath, isCloudOnly: false, isVideo: false, token),
            (item, image) => item.Thumbnail = image, item => item.Thumbnail = null);
        resultsList.ContainerContentChanging += (_, args) =>
        {
            if (args.ItemContainer is not FrameworkElement element) return;
            if (args.InRecycleQueue) matchesThumbnails.Untrack(element);
            else if (args.Item is PhotoFinderMatchRowViewModel item) matchesThumbnails.Track(element, item);
        };

        void PopulateMatches(IReadOnlyList<PhotoMatchResult> matches)
        {
            progressRing.IsActive = false;
            progressRing.Visibility = Visibility.Collapsed;
            if (matches.Count == 0)
            {
                statusText.Text = Strings.Format(Strings.CompareFindNoMatchesFormat, searchLabel);
                return;
            }

            statusText.Text = $"{matches.Count:N0} match(es) found in {searchLabel}:";
            resultsList.ItemsSource = matches
                .Select(match => new PhotoFinderMatchRowViewModel(row.Model.Destination.FilePath, match, showTargetLabel: false))
                .ToList();
            resultsList.Visibility = Visibility.Visible;
            resultsList.SelectedIndex = 0;
        }

        async Task FindMatchesAsync()
        {
            try
            {
                var progress = new Progress<PhotoFindProgress>(update =>
                {
                    if (!cts.IsCancellationRequested && progressRing.IsActive)
                        statusText.Text = $"{update.ProcessedFiles:N0} / {update.TotalFiles:N0}: {update.CurrentFileName}";
                });
                var summary = await ViewModel.FindMatchesForNotFoundRowAsync(row, searchFolders, progress, cts.Token);
                if (cts.IsCancellationRequested) return;

                string fullTarget = Path.GetFullPath(row.Model.Destination.FilePath);
                PopulateMatches(summary.MatchesByTargetPath.TryGetValue(fullTarget, out var found) ? found : []);
            }
            catch (OperationCanceledException)
            {
                // Dialog closed.
            }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                progressRing.IsActive = false;
                progressRing.Visibility = Visibility.Collapsed;
                statusText.Text = ex.Message;
            }
        }

        if (row.CachedMatches is { Count: > 0 } precomputed) PopulateMatches(precomputed);
        else _ = FindMatchesAsync();

        var dialogResult = await dialog.ShowAsync();
        cts.Cancel();
        if (dialogResult == ContentDialogResult.Primary && resultsList.SelectedItem is PhotoFinderMatchRowViewModel chosen)
        {
            ViewModel.MoveNotFoundToFoundElsewhere(row, chosen.Model);
        }
    }

    private async void RenameNotFoundFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CompareNotFoundRowViewModel row }) return;

        var nameBox = new TextBox
        {
            Text = row.FileName,
            SelectionStart = 0,
            SelectionLength = Path.GetFileNameWithoutExtension(row.FileName).Length
        };

        var dialog = new ContentDialog
        {
            Title = Strings.CompareRenameDialogTitle,
            Content = nameBox,
            PrimaryButtonText = Strings.CommonRename,
            CloseButtonText = Strings.CommonCancel,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.RenameNotFoundRowAsync(row, nameBox.Text);
            _resultThumbnails.Reload(row);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private async void DeleteNotFoundFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CompareNotFoundRowViewModel row }) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.DeleteNotFoundRowAsync(row);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private async void CopyNotFoundToSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CompareNotFoundRowViewModel row }) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.CopyNotFoundRowToSourceAsync(row);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private async void MoveNotFoundToSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CompareNotFoundRowViewModel row }) return;

        try
        {
            ViewModel.ErrorMessage = null;
            await ViewModel.MoveNotFoundRowToSourceAsync(row);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private void OpenFileDefaultApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string filePath } || string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = Strings.Format(Strings.StatusOpenFileErrorFormat, Path.GetFileName(filePath), ex.Message);
        }
    }

    private void ShowFileProperties_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string filePath } || string.IsNullOrWhiteSpace(filePath)) return;
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            lpVerb = "properties",
            lpFile = filePath,
            nShow = 5,
            fMask = 0x0000000C,
            hwnd = _hostWindow is not null ? WindowNative.GetWindowHandle(_hostWindow) : IntPtr.Zero
        };
        ShellExecuteExW(ref info);
    }

    private async void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var paths = await MultiFolderPickerHelper.PickFoldersAsync(XamlRoot);
        foreach (var path in paths)
        {
            ViewModel.AddSourceFolder(path);
        }
    }

    private void RemoveSourceFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            ViewModel.RemoveSourceFolder(path);
        }
    }

    private void ClearSource_Click(object sender, RoutedEventArgs e) => ViewModel.ClearSourceFolders();

    private async void BrowseDestination_Click(object sender, RoutedEventArgs e)
    {
        var paths = await MultiFolderPickerHelper.PickFoldersAsync(XamlRoot);
        foreach (var path in paths)
        {
            ViewModel.AddDestinationFolder(path);
        }
    }

    private void RemoveDestinationFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            ViewModel.RemoveDestinationFolder(path);
        }
    }

    private void ClearDestination_Click(object sender, RoutedEventArgs e) => ViewModel.ClearDestinationFolders();

    private void SwapFolders_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SwapFolders();
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8)));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.IsDefaultShadowEnabledProperty, true));

        var flyout = new Flyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = false,
            FlyoutPresenterStyle = presenterStyle
        };

        var rootPanel = new StackPanel { Spacing = 4, MinWidth = 280, MaxWidth = 440 };

        void RebuildHistoryContent()
        {
            rootPanel.Children.Clear();
            var pairs = ViewModel.GetHistoryPairs();

            if (pairs.Count == 0)
            {
                rootPanel.Children.Add(new TextBlock
                {
                    Text = Strings.CompareHistoryEmpty,
                    Opacity = 0.65,
                    Margin = new Thickness(8, 6, 8, 6)
                });
                return;
            }

            foreach (var pair in pairs)
            {
                var srcParts = pair.SourceFolder.Split('|', StringSplitOptions.RemoveEmptyEntries);
                var dstParts = pair.DestinationFolder.Split('|', StringSplitOptions.RemoveEmptyEntries);
                string FormatPoolLabel(string[] parts)
                {
                    if (parts.Length == 0) return string.Empty;
                    var first = Path.GetFileName(parts[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrEmpty(first)) first = parts[0];
                    return parts.Length > 1 ? $"{first} (+{parts.Length - 1})" : first;
                }

                var rowGrid = new Grid { ColumnSpacing = 4 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var selectBtn = new Button
                {
                    Style = Application.Current.Resources["SubtleButtonStyle"] as Style,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(8, 6, 8, 6),
                    Content = new TextBlock
                    {
                        Text = $"{FormatPoolLabel(srcParts)}  →  {FormatPoolLabel(dstParts)}",
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                ToolTipService.SetToolTip(selectBtn, $"Source:\n{string.Join("\n", srcParts)}\n\nDestination:\n{string.Join("\n", dstParts)}");
                selectBtn.Click += (_, _) =>
                {
                    ViewModel.SelectHistoryPair(pair);
                    flyout.Hide();
                };

                var removeBtn = new Button
                {
                    Style = Application.Current.Resources["SubtleButtonStyle"] as Style,
                    Padding = new Thickness(6, 6, 6, 6),
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }
                };
                ToolTipService.SetToolTip(removeBtn, Strings.CommonRemove);
                removeBtn.Click += (_, _) =>
                {
                    ViewModel.RemoveHistoryPair(pair);
                    RebuildHistoryContent();
                };

                Grid.SetColumn(selectBtn, 0);
                Grid.SetColumn(removeBtn, 1);
                rowGrid.Children.Add(selectBtn);
                rowGrid.Children.Add(removeBtn);
                rootPanel.Children.Add(rowGrid);
            }

            rootPanel.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(0, 4, 0, 4),
                Opacity = 0.2,
                Background = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush
            });

            var clearBtn = new Button
            {
                Style = Application.Current.Resources["SubtleButtonStyle"] as Style,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE74D", FontSize = 13 },
                        new TextBlock { Text = Strings.CompareHistoryClear }
                    }
                }
            };
            clearBtn.Click += (_, _) =>
            {
                ViewModel.ClearHistory();
                flyout.Hide();
            };
            rootPanel.Children.Add(clearBtn);
        }

        RebuildHistoryContent();
        flyout.Content = rootPanel;
        flyout.ShowAt(HistoryButton);
    }

    private async void RunCompare_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RunCompareAsync();
    }

    private async void CopyRowSourceToDest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CompareDifferenceRowViewModel row } &&
            await ConfirmRowOverwriteAsync(row.Model, sourceToDestination: true))
        {
            await ViewModel.CopyRowAsync(row, sourceToDestination: true);
        }
    }

    private async void CopyRowDestToSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CompareDifferenceRowViewModel row } &&
            await ConfirmRowOverwriteAsync(row.Model, sourceToDestination: false))
        {
            await ViewModel.CopyRowAsync(row, sourceToDestination: false);
        }
    }

    private async void CopyFoundElsewhereSourceToDest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CompareFoundElsewhereRowViewModel row } &&
            await ConfirmRowOverwriteAsync(row.Diff.Model, sourceToDestination: true))
        {
            await ViewModel.CopyFoundElsewhereRowAsync(row, sourceToDestination: true);
        }
    }

    private async void CopyFoundElsewhereDestToSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CompareFoundElsewhereRowViewModel row } &&
            await ConfirmRowOverwriteAsync(row.Diff.Model, sourceToDestination: false))
        {
            await ViewModel.CopyFoundElsewhereRowAsync(row, sourceToDestination: false);
        }
    }

    private async void CopyAllSourceToDest_Click(object sender, RoutedEventArgs e)
    {
        await ConfirmAndCopyAllAsync(sourceToDestination: true);
    }

    private async void CopyAllDestToSource_Click(object sender, RoutedEventArgs e)
    {
        await ConfirmAndCopyAllAsync(sourceToDestination: false);
    }

    private async Task<bool> ConfirmRowOverwriteAsync(CompareDifferenceItem pair, bool sourceToDestination)
    {
        var source = sourceToDestination ? pair.Source : pair.Destination;
        var target = sourceToDestination ? pair.Destination : pair.Source;
        var dialog = new ContentDialog
        {
            Title = Strings.CompareConfirmBulkTitle,
            Content = Strings.Format(Strings.CompareConfirmRowOverwriteFormat, source.FilePath, target.FilePath),
            PrimaryButtonText = Strings.CompareOverwriteButton,
            CloseButtonText = Strings.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ConfirmAndCopyAllAsync(bool sourceToDestination)
    {
        if (!ViewModel.CanBulkCopy) return;

        var snapshot = ViewModel.Differences.ToList();
        string message = sourceToDestination
            ? Strings.Format(Strings.CompareConfirmBulkSourceToDestFormat, snapshot.Count)
            : Strings.Format(Strings.CompareConfirmBulkDestToSourceFormat, snapshot.Count);
        string plan = string.Join("\n\n", snapshot.Select(row =>
        {
            var source = sourceToDestination ? row.Model.Source : row.Model.Destination;
            var target = sourceToDestination ? row.Model.Destination : row.Model.Source;
            return Strings.Format(Strings.CompareCopyPlanFormat, source.FilePath, target.FilePath);
        }));

        var dialog = new ContentDialog
        {
            Title = Strings.CompareConfirmBulkTitle,
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = new TextBlock { Text = message + "\n\n" + plan, TextWrapping = TextWrapping.Wrap }
            },
            PrimaryButtonText = Strings.CompareOverwriteButton,
            CloseButtonText = Strings.CommonCancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await ViewModel.CopyAllAsync(snapshot, sourceToDestination);
        }
    }

    private async Task<string?> PickFolderAsync()
    {
        if (_hostWindow is null) return null;

        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        picker.FileTypeFilter.Add("*");

        IntPtr hwnd = WindowNative.GetWindowHandle(_hostWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);
}
