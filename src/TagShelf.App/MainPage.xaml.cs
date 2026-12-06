using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Shell;
using TagShelf.App.ViewModels;
using TagShelf.Core.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace TagShelf.App;

public sealed partial class MainPage : Page
{
    private Window? _hostWindow;
    private IntPtr _cursorModuleHandle;
    private InputCursor? _grabCursor;
    private InputCursor? _grabbingCursor;
    private MediaItemViewModel? _contextMenuTarget;
    private bool _suppressRatingEvent;
    private bool _lightboxFitToWindow = true;
    private bool _isPanning;
    private bool _isPointerOverLightboxImage;
    private Point _panStartPoint;
    private double _panStartHorizontalOffset;
    private double _panStartVerticalOffset;
    private DateTime _lastLightboxWheelNavUtc = DateTime.MinValue;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _toastTimer;
    private Storyboard? _activeMorphStoryboard;
    private Storyboard? _activeSlideStoryboard;

    // Resizable sidebar panel height & side column width state
    private Border? _resizingPanel;
    private bool _resizeDragCommitted;
    private double _resizeStartY;
    private double _resizeStartHeight;
    private int _resizingColumn; // 1 = Left sidebar, 2 = Right inspector
    private double _columnResizeStartX;
    private double _columnResizeStartWidth;
    private bool _tagsSectionExpanded = true;
    private bool _foldersSectionExpanded = true;
    private bool _ratingsSectionExpanded = true;

    public MainViewModel ViewModel { get; }
    public UIElement TitleBarElement => AppTitleBar;

    public MainPage()
    {
        InitializeComponent();
        ViewModel = new MainViewModel(DispatcherQueue);

        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromSeconds(3.0);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => StatusToastPill.Opacity = 0.0;
        ViewModel.PropertyChanged += (_, propArgs) =>
        {
            if (propArgs.PropertyName == nameof(MainViewModel.StatusMessage))
            {
                ShowStatusToast(ViewModel.StatusMessage);
            }
        };

        LoadCustomPanCursors();
        ApplySavedSidebarLayout();
        ApplyLightboxControlsPosition(ViewModel.Settings.LightboxControlsPosition);

        RootGrid.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(RootGrid_PreviewKeyDown), handledEventsToo: true);
        CenterPaneGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(CenterPaneGrid_PointerWheelChanged), handledEventsToo: true);
        LightboxZoomViewer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LightboxZoomViewer_PointerPressed), handledEventsToo: true);
        LightboxZoomViewer.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(LightboxZoomViewer_PointerReleased), handledEventsToo: true);
        LightboxZoomViewer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(LightboxZoomViewer_PointerWheelChanged), handledEventsToo: true);
        Loaded += async (_, _) =>
        {
            AutoHideScrollBarHelper.AttachRecursive(RootGrid, DispatcherQueue);
            await ViewModel.InitializeAsync();
        };
    }

    private void LoadCustomPanCursors()
    {
        try
        {
            var cursorModulePath = Path.Combine(AppContext.BaseDirectory, "Assets", "TagShelf.Cursors.dll");
            if (File.Exists(cursorModulePath))
            {
                // Load the resource DLL into the process so InputDesktopResourceCursor finds it via GetModuleHandleW
                _cursorModuleHandle = LoadLibraryW(cursorModulePath);
                if (_cursorModuleHandle != IntPtr.Zero)
                {
                    _grabCursor = InputDesktopResourceCursor.CreateFromModule("TagShelf.Cursors.dll", 1001);
                    _grabbingCursor = InputDesktopResourceCursor.CreateFromModule("TagShelf.Cursors.dll", 1002);
                }
            }
        }
        catch
        {
            // Fallback to system cursor if resource module fails to load
        }
    }

    private void ApplySavedSidebarLayout()
    {
        LeftSidebarColumn.Width = new GridLength(Math.Clamp(ViewModel.Settings.LeftSidebarWidth, 210, 420));
        RightInspectorColumn.Width = new GridLength(Math.Clamp(ViewModel.Settings.RightInspectorWidth, 260, 520));
        ApplyTagsPanelSizing();
        ApplyFoldersPanelSizing();
    }

    private void ApplyTagsPanelSizing()
    {
        bool autoFit = ViewModel.Settings.TagsPanelAutoFit;
        TagsFitLabel.Text = autoFit ? "Fit" : "Fixed";

        if (!_tagsSectionExpanded)
        {
            TagsPanelBorder.Height = double.NaN;
            TagsResizeHandle.Visibility = Visibility.Collapsed;
            return;
        }

        TagsPanelBorder.Height = autoFit ? double.NaN : ViewModel.Settings.TagsPanelHeight;
        ScrollViewer.SetVerticalScrollMode(TagsListView, autoFit ? ScrollMode.Disabled : ScrollMode.Auto);
        TagsResizeHandle.Visibility = Visibility.Visible;
    }

    private void ApplyFoldersPanelSizing()
    {
        bool autoFit = ViewModel.Settings.FoldersPanelAutoFit;
        FoldersFitLabel.Text = autoFit ? "Fit" : "Fixed";

        if (!_foldersSectionExpanded)
        {
            FoldersPanelBorder.Height = double.NaN;
            FoldersResizeHandle.Visibility = Visibility.Collapsed;
            return;
        }

        FoldersPanelBorder.Height = autoFit ? double.NaN : ViewModel.Settings.FoldersPanelHeight;
        ScrollViewer.SetVerticalScrollMode(FolderTreeView, autoFit ? ScrollMode.Disabled : ScrollMode.Auto);
        FoldersResizeHandle.Visibility = Visibility.Visible;
    }

    private void ApplyLightboxControlsPosition(int positionIndex)
    {
        switch (positionIndex)
        {
            case 0: // Top Center
                LightboxControlsHud.HorizontalAlignment = HorizontalAlignment.Center;
                LightboxControlsHud.VerticalAlignment = VerticalAlignment.Top;
                LightboxControlsHud.Margin = new Thickness(0, 12, 0, 0);
                break;
            case 1: // Top Right
                LightboxControlsHud.HorizontalAlignment = HorizontalAlignment.Right;
                LightboxControlsHud.VerticalAlignment = VerticalAlignment.Top;
                LightboxControlsHud.Margin = new Thickness(0, 12, 16, 0);
                break;
            case 2: // Bottom Left
                LightboxControlsHud.HorizontalAlignment = HorizontalAlignment.Left;
                LightboxControlsHud.VerticalAlignment = VerticalAlignment.Bottom;
                LightboxControlsHud.Margin = new Thickness(16, 0, 0, 20);
                break;
            case 4: // Bottom Right
                LightboxControlsHud.HorizontalAlignment = HorizontalAlignment.Right;
                LightboxControlsHud.VerticalAlignment = VerticalAlignment.Bottom;
                LightboxControlsHud.Margin = new Thickness(0, 0, 16, 20);
                break;
            default: // 3 = Bottom Center
                LightboxControlsHud.HorizontalAlignment = HorizontalAlignment.Center;
                LightboxControlsHud.VerticalAlignment = VerticalAlignment.Bottom;
                LightboxControlsHud.Margin = new Thickness(0, 0, 0, 20);
                break;
        }
    }

    private async Task<ContentDialogResult> ShowDialogWithScrimAsync(ContentDialog dialog)
    {
        DialogBackdropScrim.Visibility = Visibility.Visible;
        DialogBackdropScrim.Opacity = 1.0;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            DialogBackdropScrim.Opacity = 0.0;
            DialogBackdropScrim.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowStatusToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || message == "Ready") return;
        StatusToastText.Text = message;
        StatusToastPill.Opacity = 1.0;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void AttachWindow(Window window) => _hostWindow = window;

    public void Cleanup()
    {
        _grabCursor?.Dispose();
        _grabbingCursor?.Dispose();
        if (_cursorModuleHandle != IntPtr.Zero)
        {
            FreeLibrary(_cursorModuleHandle);
            _cursorModuleHandle = IntPtr.Zero;
        }
        InspectorVideoPlayer.Source = null;
        LightboxVideoPlayer.Source = null;
        ViewModel.Dispose();
    }

    private void AllMediaButton_Click(object sender, RoutedEventArgs args)
    {
        FolderTreeView.SelectedItem = null;
        ViewModel.SelectAllMedia();
    }

    private void UntaggedButton_Click(object sender, RoutedEventArgs args)
    {
        FolderTreeView.SelectedItem = null;
        ViewModel.SelectUntagged();
    }

    private void ToggleTagSort_Click(object sender, RoutedEventArgs args) => ViewModel.ToggleTagSortOrder();
    private void ToggleSortDirection_Click(object sender, RoutedEventArgs args) => ViewModel.ToggleSortDirection();

    private void TagsFitButton_Click(object sender, RoutedEventArgs args)
    {
        ViewModel.Settings.TagsPanelAutoFit = !ViewModel.Settings.TagsPanelAutoFit;
        ViewModel.PersistCurrentSettings();
        ApplyTagsPanelSizing();
    }

    private void FoldersFitButton_Click(object sender, RoutedEventArgs args)
    {
        ViewModel.Settings.FoldersPanelAutoFit = !ViewModel.Settings.FoldersPanelAutoFit;
        ViewModel.PersistCurrentSettings();
        ApplyFoldersPanelSizing();
    }

    private void ToggleTagsSection_Click(object sender, RoutedEventArgs args)
    {
        _tagsSectionExpanded = !_tagsSectionExpanded;
        TagsFilterBox.Visibility = _tagsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        TagsListView.Visibility = _tagsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        TagsSectionChevron.Glyph = _tagsSectionExpanded ? "\uE70D" : "\uE76C";
        ApplyTagsPanelSizing();
    }

    private void ToggleFoldersSection_Click(object sender, RoutedEventArgs args)
    {
        _foldersSectionExpanded = !_foldersSectionExpanded;
        FolderTreeView.Visibility = _foldersSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        FoldersSectionChevron.Glyph = _foldersSectionExpanded ? "\uE70D" : "\uE76C";
        ApplyFoldersPanelSizing();
    }

    private void ToggleRatingsSection_Click(object sender, RoutedEventArgs args)
    {
        _ratingsSectionExpanded = !_ratingsSectionExpanded;
        RatingsListView.Visibility = _ratingsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        RatingsSectionChevron.Glyph = _ratingsSectionExpanded ? "\uE70D" : "\uE76C";
    }

    private void TagsResizeHandle_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        TagsResizeHandlePill.Opacity = 1.0;
        if (!_isPanning) ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    }

    private void TagsResizeHandle_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingPanel != TagsPanelBorder) TagsResizeHandlePill.Opacity = 0.0;
        if (_resizingPanel is null && _resizingColumn == 0 && !_isPanning) ProtectedCursor = null;
    }

    private void FoldersResizeHandle_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        FoldersResizeHandlePill.Opacity = 1.0;
        if (!_isPanning) ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    }

    private void FoldersResizeHandle_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingPanel != FoldersPanelBorder) FoldersResizeHandlePill.Opacity = 0.0;
        if (_resizingPanel is null && _resizingColumn == 0 && !_isPanning) ProtectedCursor = null;
    }

    private void TagsResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!_tagsSectionExpanded) return;
        BeginPanelResize(TagsPanelBorder, TagsResizeHandle, args);
    }

    private void FoldersResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!_foldersSectionExpanded) return;
        BeginPanelResize(FoldersPanelBorder, FoldersResizeHandle, args);
    }

    private void BeginPanelResize(Border panel, UIElement handle, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(LeftSidebarStack).Properties.IsLeftButtonPressed) return;

        // Do NOT flip Fit -> Fixed on click alone; wait until an actual drag occurs (>= 4px)
        _resizingPanel = panel;
        _resizeDragCommitted = false;
        _resizeStartY = args.GetCurrentPoint(LeftSidebarStack).Position.Y;
        _resizeStartHeight = panel.ActualHeight;
        handle.CapturePointer(args.Pointer);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    }

    private void SidebarResizeHandle_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingPanel is null) return;
        double deltaY = args.GetCurrentPoint(LeftSidebarStack).Position.Y - _resizeStartY;

        if (!_resizeDragCommitted)
        {
            if (Math.Abs(deltaY) < 4) return;
            _resizeDragCommitted = true;

            if (_resizingPanel == TagsPanelBorder && ViewModel.Settings.TagsPanelAutoFit)
            {
                ViewModel.Settings.TagsPanelHeight = Math.Clamp(_resizeStartHeight, 96, 1600);
                ViewModel.Settings.TagsPanelAutoFit = false;
                ApplyTagsPanelSizing();
            }
            else if (_resizingPanel == FoldersPanelBorder && ViewModel.Settings.FoldersPanelAutoFit)
            {
                ViewModel.Settings.FoldersPanelHeight = Math.Clamp(_resizeStartHeight, 96, 1600);
                ViewModel.Settings.FoldersPanelAutoFit = false;
                ApplyFoldersPanelSizing();
            }
        }

        double nextHeight = Math.Clamp(_resizeStartHeight + deltaY, 96, 1200);
        _resizingPanel.Height = nextHeight;
    }

    private void SidebarResizeHandle_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingPanel is null) return;
        if (_resizeDragCommitted) PersistResizedPanelHeight(_resizingPanel);
        TagsResizeHandlePill.Opacity = 0.0;
        FoldersResizeHandlePill.Opacity = 0.0;
        _resizingPanel = null;
        _resizeDragCommitted = false;
        if (sender is UIElement element) element.ReleasePointerCapture(args.Pointer);
        ProtectedCursor = null;
    }

    private void SidebarResizeHandle_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingPanel is not null && _resizeDragCommitted)
        {
            PersistResizedPanelHeight(_resizingPanel);
        }
        TagsResizeHandlePill.Opacity = 0.0;
        FoldersResizeHandlePill.Opacity = 0.0;
        _resizingPanel = null;
        _resizeDragCommitted = false;
        ProtectedCursor = null;
    }

    private void LeftColumnSplitter_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        LeftColumnSplitterPill.Opacity = 1.0;
        if (!_isPanning && _resizingPanel is null) ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    private void LeftColumnSplitter_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingColumn != 1) LeftColumnSplitterPill.Opacity = 0.0;
        if (_resizingColumn == 0 && !_isPanning && _resizingPanel is null) ProtectedCursor = null;
    }

    private void RightColumnSplitter_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        RightColumnSplitterPill.Opacity = 1.0;
        if (!_isPanning && _resizingPanel is null) ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    private void RightColumnSplitter_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingColumn != 2) RightColumnSplitterPill.Opacity = 0.0;
        if (_resizingColumn == 0 && !_isPanning && _resizingPanel is null) ProtectedCursor = null;
    }

    private void LeftColumnSplitter_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(MainBodyGrid).Properties.IsLeftButtonPressed) return;
        _resizingColumn = 1;
        _columnResizeStartX = args.GetCurrentPoint(MainBodyGrid).Position.X;
        _columnResizeStartWidth = LeftSidebarColumn.ActualWidth;
        LeftColumnSplitter.CapturePointer(args.Pointer);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    private void RightColumnSplitter_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(MainBodyGrid).Properties.IsLeftButtonPressed) return;
        _resizingColumn = 2;
        _columnResizeStartX = args.GetCurrentPoint(MainBodyGrid).Position.X;
        _columnResizeStartWidth = RightInspectorColumn.ActualWidth;
        RightColumnSplitter.CapturePointer(args.Pointer);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    private void ColumnSplitter_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingColumn == 0) return;
        double deltaX = args.GetCurrentPoint(MainBodyGrid).Position.X - _columnResizeStartX;

        if (_resizingColumn == 1)
        {
            double nextW = Math.Clamp(_columnResizeStartWidth + deltaX, 210, 420);
            LeftSidebarColumn.Width = new GridLength(nextW);
        }
        else if (_resizingColumn == 2)
        {
            double nextW = Math.Clamp(_columnResizeStartWidth - deltaX, 260, 520);
            RightInspectorColumn.Width = new GridLength(nextW);
        }
    }

    private void ColumnSplitter_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingColumn == 0) return;
        PersistColumnWidths();
        LeftColumnSplitterPill.Opacity = 0.0;
        RightColumnSplitterPill.Opacity = 0.0;
        _resizingColumn = 0;
        if (sender is UIElement element) element.ReleasePointerCapture(args.Pointer);
        ProtectedCursor = null;
    }

    private void ColumnSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_resizingColumn != 0)
        {
            PersistColumnWidths();
            _resizingColumn = 0;
        }
        LeftColumnSplitterPill.Opacity = 0.0;
        RightColumnSplitterPill.Opacity = 0.0;
        ProtectedCursor = null;
    }

    private void PersistColumnWidths()
    {
        ViewModel.Settings.LeftSidebarWidth = Math.Clamp(LeftSidebarColumn.ActualWidth, 210, 420);
        ViewModel.Settings.RightInspectorWidth = Math.Clamp(RightInspectorColumn.ActualWidth, 260, 520);
        ViewModel.PersistCurrentSettings();
    }

    private void PersistResizedPanelHeight(Border panel)
    {
        if (double.IsNaN(panel.Height)) return;
        if (panel == TagsPanelBorder)
        {
            ViewModel.Settings.TagsPanelHeight = panel.Height;
        }
        else if (panel == FoldersPanelBorder)
        {
            ViewModel.Settings.FoldersPanelHeight = panel.Height;
        }
        ViewModel.PersistCurrentSettings();
    }
    private async void RescanButton_Click(object sender, RoutedEventArgs args) => await ViewModel.RescanAllAsync();
    private async void UndoButton_Click(object sender, RoutedEventArgs args) => await ViewModel.UndoAsync();
    private async void RedoButton_Click(object sender, RoutedEventArgs args) => await ViewModel.RedoAsync();

    private async void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen)
        {
            switch (args.Key)
            {
                case VirtualKey.Left:
                    args.Handled = true;
                    NavigateLightbox(-1);
                    return;
                case VirtualKey.Right:
                    args.Handled = true;
                    NavigateLightbox(1);
                    return;
                case VirtualKey.Escape:
                    args.Handled = true;
                    CloseLightboxViewer();
                    return;
            }
        }

        // Handle Ctrl+Z / Ctrl+Y without attaching KeyboardAccelerators to RootGrid (which triggers phantom tooltips)
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        bool inTextInput = focused is TextBox or AutoSuggestBox;
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrlDown && !inTextInput)
        {
            if (args.Key == VirtualKey.Z)
            {
                args.Handled = true;
                await ViewModel.UndoAsync();
                return;
            }
            else if (args.Key == VirtualKey.Y)
            {
                args.Handled = true;
                await ViewModel.RedoAsync();
                return;
            }
        }

        // Center-panel keyboard navigation (Left/Right/Up/Down + Enter to open)
        bool inOtherControl = focused is TextBox or AutoSuggestBox or ComboBox or ComboBoxItem or TreeViewItem or ListViewItem;
        if (!ctrlDown && !inOtherControl && ViewModel.PrimarySelectedItem is { } selectedItem)
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                OpenMediaAccordingToSetting(selectedItem);
                return;
            }

            if (ViewModel.IsGrouped &&
                args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                NavigateGroupedSelection(args.Key);
            }
        }
    }

    private void NavigateGroupedSelection(VirtualKey key)
    {
        var current = ViewModel.PrimarySelectedItem;
        if (current is null) return;

        var expandedGroups = ViewModel.GroupedMediaItems.Where(g => g.IsExpanded && g.Items.Count > 0).ToList();
        if (expandedGroups.Count == 0) return;

        int groupIdx = -1;
        int itemIdx = -1;
        for (int g = 0; g < expandedGroups.Count; g++)
        {
            int found = expandedGroups[g].Items.IndexOf(current);
            if (found >= 0)
            {
                groupIdx = g;
                itemIdx = found;
                break;
            }
        }

        if (groupIdx < 0) return;

        int allGroupIdx = ViewModel.GroupedMediaItems.IndexOf(expandedGroups[groupIdx]);
        var currentRepeater = FindInnerRepeaterForGroup(allGroupIdx);
        int cols = GetExactColumnCount(currentRepeater);
        var groupItems = expandedGroups[groupIdx].Items;

        int targetExpandedGroupIdx = groupIdx;
        int targetItemIdx = -1;

        switch (key)
        {
            case VirtualKey.Left:
                if (itemIdx > 0)
                {
                    targetItemIdx = itemIdx - 1;
                }
                else if (groupIdx > 0)
                {
                    targetExpandedGroupIdx = groupIdx - 1;
                    targetItemIdx = expandedGroups[targetExpandedGroupIdx].Items.Count - 1;
                }
                break;

            case VirtualKey.Right:
                if (itemIdx < groupItems.Count - 1)
                {
                    targetItemIdx = itemIdx + 1;
                }
                else if (groupIdx < expandedGroups.Count - 1)
                {
                    targetExpandedGroupIdx = groupIdx + 1;
                    targetItemIdx = 0;
                }
                break;

            case VirtualKey.Up:
                if (itemIdx - cols >= 0)
                {
                    targetItemIdx = itemIdx - cols;
                }
                else if (groupIdx > 0)
                {
                    targetExpandedGroupIdx = groupIdx - 1;
                    var prevItems = expandedGroups[targetExpandedGroupIdx].Items;
                    int colInRow = itemIdx % cols;
                    int lastRowStart = ((prevItems.Count - 1) / cols) * cols;
                    targetItemIdx = Math.Min(prevItems.Count - 1, lastRowStart + colInRow);
                }
                break;

            case VirtualKey.Down:
                if (itemIdx + cols < groupItems.Count)
                {
                    targetItemIdx = itemIdx + cols;
                }
                else if (groupIdx < expandedGroups.Count - 1)
                {
                    targetExpandedGroupIdx = groupIdx + 1;
                    var nextItems = expandedGroups[targetExpandedGroupIdx].Items;
                    int colInRow = itemIdx % cols;
                    targetItemIdx = Math.Min(nextItems.Count - 1, colInRow);
                }
                break;
        }

        if (targetItemIdx >= 0)
        {
            var targetGroup = expandedGroups[targetExpandedGroupIdx];
            var target = targetGroup.Items[targetItemIdx];
            ApplyGroupedSelection(new List<MediaItemViewModel> { target });

            int targetAllGroupIdx = ViewModel.GroupedMediaItems.IndexOf(targetGroup);
            BringGroupedItemIntoView(targetAllGroupIdx, targetItemIdx);
        }
    }

    private ItemsRepeater? FindInnerRepeaterForGroup(int allGroupIndex)
    {
        if (allGroupIndex < 0) return null;
        var container = GroupedSectionsRepeater.TryGetElement(allGroupIndex);
        return container is null ? null : FindFirstDescendant<ItemsRepeater>(container);
    }

    private int GetExactColumnCount(ItemsRepeater? repeater)
    {
        // Measure actual rendered row count from realized items when available (100% exact at every zoom level)
        if (repeater is not null && repeater.ItemsSource is IList<MediaItemViewModel> list && list.Count > 1)
        {
            if (repeater.TryGetElement(0) is UIElement firstElem)
            {
                var firstPos = firstElem.TransformToVisual(repeater).TransformPoint(new Point(0, 0));
                int measuredCols = 1;
                for (int idx = 1; idx < Math.Min(list.Count, 30); idx++)
                {
                    if (repeater.TryGetElement(idx) is not UIElement elem) break;
                    var pos = elem.TransformToVisual(repeater).TransformPoint(new Point(0, 0));
                    if (Math.Abs(pos.Y - firstPos.Y) < 4)
                    {
                        measuredCols++;
                    }
                    else
                    {
                        return measuredCols;
                    }
                }
            }

            if (repeater.ActualWidth > 0)
            {
                return Math.Max(1, (int)Math.Floor((repeater.ActualWidth + 2.0) / (ViewModel.TileSizing.CellWidth + 2.0)));
            }
        }

        double fallbackWidth = Math.Max(200, GroupedMediaScrollViewer.ActualWidth - 20);
        return Math.Max(1, (int)Math.Floor((fallbackWidth + 2.0) / (ViewModel.TileSizing.CellWidth + 2.0)));
    }

    private void BringGroupedItemIntoView(int allGroupIndex, int itemIndex)
    {
        var innerRepeater = FindInnerRepeaterForGroup(allGroupIndex);
        if (innerRepeater is null) return;

        var element = innerRepeater.GetOrCreateElement(itemIndex);
        element?.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = true
        });
    }

    private static T? FindFirstDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            var nested = FindFirstDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    // Sidebar navigation (Ctrl+Click on Tags multi-selects with AND filter)
    private void TagsListView_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is TagSummaryViewModel tag)
        {
            FolderTreeView.SelectedItem = null;
            bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            if (ctrlDown)
            {
                ViewModel.ToggleTagFilter(tag.Name);
            }
            else
            {
                ViewModel.SelectSingleTag(tag.Name);
            }
        }
    }

    private void FolderTreeView_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is FolderTreeNode node)
        {
            ViewModel.SelectFolder(node.FullPath);
        }
    }

    private void RatingsListView_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is RatingSummaryViewModel rating)
        {
            FolderTreeView.SelectedItem = null;
            ViewModel.SelectRating(rating.Rating);
        }
    }

    private void GroupHeader_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: MediaGroup group })
        {
            group.ToggleExpanded();
        }
    }

    private void AddTagToFilterMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: string tagName })
        {
            ViewModel.ToggleTagFilter(tagName);
        }
    }

    private void RemoveActiveFilterChip_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string tagName })
        {
            ViewModel.RemoveActiveTagFilter(tagName);
        }
    }

    private async void RenameTagMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: string oldTag }) return;

        var inputBox = new TextBox { Text = oldTag, Header = $"Rename '{oldTag}' across all files:" };
        var dialog = new ContentDialog
        {
            Title = "Rename Tag Globally",
            Content = inputBox,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(inputBox.Text))
        {
            await ViewModel.RenameTagGloballyAsync(oldTag, inputBox.Text);
        }
    }

    private async void DeleteTagMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: string tagName }) return;

        var dialog = new ContentDialog
        {
            Title = "Delete Tag Globally",
            Content = $"Remove tag '{tagName}' from every file in your library? (You can press Ctrl+Z to undo.)",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteTagGloballyAsync(tagName);
        }
    }

    // Grid virtualization & selection
    private void MediaGridView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is MediaItemViewModel itemVm)
        {
            itemVm.EnsureThumbnailLoaded(DispatcherQueue);
        }
    }

    private void GroupItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (sender.ItemsSource is IList<MediaItemViewModel> list && args.Index >= 0 && args.Index < list.Count)
        {
            list[args.Index].EnsureThumbnailLoaded(DispatcherQueue);
        }
        else if (args.Element is FrameworkElement { Tag: MediaItemViewModel taggedVm })
        {
            taggedVm.EnsureThumbnailLoaded(DispatcherQueue);
        }
    }

    private void MediaGridView_Loaded(object sender, RoutedEventArgs args) => SyncFlatGridItemSize();

    private void SyncFlatGridItemSize()
    {
        if (MediaGridView.ItemsPanelRoot is ItemsWrapGrid wrapGrid)
        {
            wrapGrid.ItemWidth = ViewModel.TileSizing.CellWidth;
            wrapGrid.ItemHeight = ViewModel.TileSizing.CellHeight;
        }
    }

    private void CenterPaneGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen) return;
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown) return;

        int delta = args.GetCurrentPoint(CenterPaneGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;

        args.Handled = true;
        ViewModel.AdjustThumbnailSize(delta > 0 ? 20 : -20);
        SyncFlatGridItemSize();
    }

    private void LightboxZoomViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (!ViewModel.IsLightboxOpen) return;
        int delta = args.GetCurrentPoint(LightboxZoomViewer).Properties.MouseWheelDelta;
        if (delta == 0) return;

        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        args.Handled = true;

        if (ctrlDown)
        {
            float factor = delta > 0 ? 1.15f : (1.0f / 1.15f);
            float nextZoom = Math.Clamp(LightboxZoomViewer.ZoomFactor * factor, 0.25f, 8.0f);
            LightboxZoomViewer.ChangeView(null, null, nextZoom);
            UpdateLightboxModeIndicator();
        }
        else
        {
            var now = DateTime.UtcNow;
            if ((now - _lastLightboxWheelNavUtc).TotalMilliseconds < 120) return;
            _lastLightboxWheelNavUtc = now;

            NavigateLightbox(delta > 0 ? -1 : 1);
        }
    }

    private void MediaTile_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (!ViewModel.IsGrouped) return;
        if (sender is not FrameworkElement { Tag: MediaItemViewModel clicked }) return;

        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var nextSelection = ctrlDown
            ? ViewModel.SelectedMediaItems.ToList()
            : new List<MediaItemViewModel>();

        if (ctrlDown && nextSelection.Contains(clicked))
        {
            nextSelection.Remove(clicked);
        }
        else if (!nextSelection.Contains(clicked))
        {
            nextSelection.Add(clicked);
        }

        ApplyGroupedSelection(nextSelection);
    }

    private void ApplyGroupedSelection(List<MediaItemViewModel> nextSelection)
    {
        var nextSet = nextSelection.ToHashSet();
        foreach (var item in ViewModel.SelectedMediaItems)
        {
            if (!nextSet.Contains(item)) item.IsSelected = false;
        }
        foreach (var item in nextSelection)
        {
            item.IsSelected = true;
        }

        _suppressRatingEvent = true;
        try
        {
            ViewModel.UpdateSelection(nextSelection);
            UpdateInspectorPreview();
        }
        finally
        {
            _suppressRatingEvent = false;
        }
    }

    private void MediaGridView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        SyncSelectionFromGrid(MediaGridView);
    }

    private void SyncGridSelectionToItem(MediaItemViewModel item)
    {
        if (!ViewModel.IsGrouped)
        {
            if (!ReferenceEquals(MediaGridView.SelectedItem, item))
            {
                MediaGridView.SelectedItem = item;
                MediaGridView.ScrollIntoView(item);
            }
        }
        else
        {
            ApplyGroupedSelection(new List<MediaItemViewModel> { item });
            for (int g = 0; g < ViewModel.GroupedMediaItems.Count; g++)
            {
                int idx = ViewModel.GroupedMediaItems[g].Items.IndexOf(item);
                if (idx >= 0)
                {
                    BringGroupedItemIntoView(g, idx);
                    break;
                }
            }
        }
    }

    private void SyncSelectionFromGrid(GridView activeGrid)
    {
        _suppressRatingEvent = true;
        try
        {
            var selected = activeGrid.SelectedItems.OfType<MediaItemViewModel>().ToList();
            ViewModel.UpdateSelection(selected);
            UpdateInspectorPreview();
        }
        finally
        {
            _suppressRatingEvent = false;
        }
    }

    // Double-click -> In-app lightbox or default app
    private void MediaTile_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: MediaItemViewModel item })
        {
            OpenMediaAccordingToSetting(item);
        }
    }

    private void InspectorPreview_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (ViewModel.PrimarySelectedItem is { } item)
        {
            OpenMediaAccordingToSetting(item);
        }
    }

    private void OpenInAppFromInspector_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.PrimarySelectedItem is { } item)
        {
            OpenLightboxViewer(item);
        }
    }

    private void OpenMediaAccordingToSetting(MediaItemViewModel item)
    {
        if (ViewModel.Settings.OpenInAppViewerOnDoubleClick)
        {
            OpenLightboxViewer(item);
        }
        else
        {
            LaunchDefaultApp(item.FilePath);
        }
    }

    // Lightbox viewer with smooth CubicEase fly/morph animation (thumbnail <-> fullscreen)
    private UIElement? FindTileImageElement(MediaItemViewModel item)
    {
        if (!ViewModel.IsGrouped)
        {
            if (MediaGridView.ContainerFromItem(item) is DependencyObject container)
            {
                return FindFirstDescendant<Image>(container);
            }
            return null;
        }

        for (int g = 0; g < ViewModel.GroupedMediaItems.Count; g++)
        {
            int idx = ViewModel.GroupedMediaItems[g].Items.IndexOf(item);
            if (idx >= 0)
            {
                var repeater = FindInnerRepeaterForGroup(g);
                if (repeater?.TryGetElement(idx) is DependencyObject tileContainer)
                {
                    return FindFirstDescendant<Image>(tileContainer);
                }
                break;
            }
        }
        return null;
    }

    private Rect ComputeLightboxFitRect(MediaItemViewModel item)
    {
        double hostWidth = Math.Max(320, RootGrid.ActualWidth - 16);
        double hostHeight = Math.Max(240, RootGrid.ActualHeight - 16);

        double imageWidth = item.Model.Width > 0 ? item.Model.Width : hostWidth;
        double imageHeight = item.Model.Height > 0 ? item.Model.Height : hostHeight;

        double fitScale = Math.Min(hostWidth / imageWidth, hostHeight / imageHeight);
        if (!ViewModel.Settings.LightboxFitSmallImages)
        {
            fitScale = Math.Min(1.0, fitScale);
        }

        double finalWidth = imageWidth * fitScale;
        double finalHeight = imageHeight * fitScale;
        double left = (RootGrid.ActualWidth - finalWidth) / 2.0;
        double top = (RootGrid.ActualHeight - finalHeight) / 2.0;
        return new Rect(left, top, finalWidth, finalHeight);
    }

    private Rect ComputeLightboxTargetRect(MediaItemViewModel item)
    {
        if (_lightboxFitToWindow)
        {
            return ComputeLightboxFitRect(item);
        }

        // 100% original pixel size inside the ScrollViewer
        double imageWidth = item.Model.Width > 0 ? item.Model.Width : Math.Max(320, RootGrid.ActualWidth - 16);
        double imageHeight = item.Model.Height > 0 ? item.Model.Height : Math.Max(240, RootGrid.ActualHeight - 16);
        double left = imageWidth <= RootGrid.ActualWidth ? (RootGrid.ActualWidth - imageWidth) / 2.0 : 0;
        double top = imageHeight <= RootGrid.ActualHeight ? (RootGrid.ActualHeight - imageHeight) / 2.0 : 0;
        return new Rect(left, top, imageWidth, imageHeight);
    }

    private void RunMorphAnimation(ImageSource source, Rect fromRect, Rect toRect, int durationMs, Action onCompleted, bool hideOnComplete = true)
    {
        _activeMorphStoryboard?.Stop();

        LightboxMorphImage.Source = source;
        LightboxMorphImage.Width = fromRect.Width;
        LightboxMorphImage.Height = fromRect.Height;
        Canvas.SetLeft(LightboxMorphImage, fromRect.Left);
        Canvas.SetTop(LightboxMorphImage, fromRect.Top);
        LightboxMorphLayer.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var sb = new Storyboard();

        void AddAnim(string property, double from, double to)
        {
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = duration,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(anim, LightboxMorphImage);
            Storyboard.SetTargetProperty(anim, property);
            sb.Children.Add(anim);
        }

        AddAnim("(Canvas.Left)", fromRect.Left, toRect.Left);
        AddAnim("(Canvas.Top)", fromRect.Top, toRect.Top);
        AddAnim("Width", fromRect.Width, toRect.Width);
        AddAnim("Height", fromRect.Height, toRect.Height);

        sb.Completed += (_, _) =>
        {
            if (ReferenceEquals(_activeMorphStoryboard, sb))
            {
                if (hideOnComplete)
                {
                    LightboxMorphLayer.Visibility = Visibility.Collapsed;
                    LightboxMorphImage.Source = null;
                }
                _activeMorphStoryboard = null;
                onCompleted();
            }
        };

        _activeMorphStoryboard = sb;
        sb.Begin();
    }

    private void OpenLightboxViewer(MediaItemViewModel item)
    {
        StopLightboxSlideAnimation();
        InspectorVideoPlayer.Source = null;
        _lightboxFitToWindow = ViewModel.Settings.LightboxFitToWindow;
        _hostWindow?.SetTitleBar(null);

        UIElement? sourceElem = !item.IsVideo ? FindTileImageElement(item) : null;
        Rect? sourceRect = null;
        if (sourceElem is FrameworkElement fe && fe.ActualWidth > 10 && fe.ActualHeight > 10)
        {
            sourceRect = fe.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
        }

        ViewModel.OpenLightbox(item);
        LoadLightboxContent();

        LightboxOverlay.Visibility = Visibility.Visible;

        if (!item.IsVideo && sourceRect.HasValue && item.Thumbnail is not null)
        {
            var targetRect = ComputeLightboxTargetRect(item);
            LightboxImage.Opacity = 0;
            LightboxOverlay.Opacity = 1.0;

            bool morphDone = false;
            bool imageReady = LightboxImage.Source is not BitmapImage;

            void TryFinishHandoff()
            {
                if (!morphDone || !imageReady) return;
                LightboxImage.Opacity = 1.0;
                LightboxMorphLayer.Visibility = Visibility.Collapsed;
                LightboxMorphImage.Source = null;
            }

            if (LightboxImage.Source is BitmapImage bmp)
            {
                if (bmp.PixelWidth > 0)
                {
                    imageReady = true;
                }
                else
                {
                    void OnOpened(object s, RoutedEventArgs e)
                    {
                        bmp.ImageOpened -= OnOpened;
                        bmp.ImageFailed -= OnFailed;
                        imageReady = true;
                        TryFinishHandoff();
                    }
                    void OnFailed(object s, ExceptionRoutedEventArgs e)
                    {
                        bmp.ImageOpened -= OnOpened;
                        bmp.ImageFailed -= OnFailed;
                        imageReady = true;
                        TryFinishHandoff();
                    }
                    bmp.ImageOpened += OnOpened;
                    bmp.ImageFailed += OnFailed;
                }
            }

            RunMorphAnimation(item.Thumbnail, sourceRect.Value, targetRect, durationMs: 320, () =>
            {
                morphDone = true;
                TryFinishHandoff();
            }, hideOnComplete: false);
        }
        else
        {
            LightboxImage.Opacity = 1.0;
            LightboxOverlay.Opacity = 1.0;
        }

        DispatcherQueue.TryEnqueue(() => LightboxCloseButton.Focus(FocusState.Programmatic));
    }

    private void LoadLightboxContent()
    {
        LightboxVideoPlayer.Source = null;
        LightboxVideoPlayer.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
        LightboxZoomViewer.Visibility = Visibility.Collapsed;

        var item = ViewModel.LightboxItem;
        if (item is null) return;

        // Keep center-panel selection synced with the currently viewed lightbox item
        SyncGridSelectionToItem(item);

        if (item.IsVideo)
        {
            if (File.Exists(item.FilePath))
            {
                LightboxVideoPlayer.Source = MediaSource.CreateFromUri(new Uri(item.FilePath));
                LightboxVideoPlayer.Visibility = Visibility.Visible;
            }
        }
        else
        {
            if (File.Exists(item.FilePath))
            {
                LightboxImage.Source = new BitmapImage(new Uri(item.FilePath));
            }
            else
            {
                LightboxImage.Source = item.Thumbnail;
            }
            LightboxZoomViewer.Visibility = Visibility.Visible;
            ApplyLightboxViewMode(resetScroll: true);
        }
    }

    private void ApplyLightboxViewMode(bool resetScroll)
    {
        if (_lightboxFitToWindow)
        {
            if (ViewModel.LightboxItem is { } item && item.Model.Width > 0 && item.Model.Height > 0)
            {
                var fitRect = ComputeLightboxFitRect(item);
                LightboxImage.Width = fitRect.Width;
                LightboxImage.Height = fitRect.Height;
                LightboxImage.MaxWidth = double.PositiveInfinity;
                LightboxImage.MaxHeight = double.PositiveInfinity;
            }
            else
            {
                double hostW = LightboxZoomViewer.ActualWidth > 32 ? LightboxZoomViewer.ActualWidth : RootGrid.ActualWidth;
                double hostH = LightboxZoomViewer.ActualHeight > 32 ? LightboxZoomViewer.ActualHeight : RootGrid.ActualHeight;
                LightboxImage.Width = double.NaN;
                LightboxImage.Height = double.NaN;
                LightboxImage.MaxWidth = Math.Max(320, hostW - 16);
                LightboxImage.MaxHeight = Math.Max(240, hostH - 16);
            }
            LightboxImage.Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
            if (resetScroll)
            {
                LightboxZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
            }
        }
        else
        {
            // Original 100% (1:1 pixel size)
            LightboxImage.Width = double.NaN;
            LightboxImage.Height = double.NaN;
            LightboxImage.MaxWidth = double.PositiveInfinity;
            LightboxImage.MaxHeight = double.PositiveInfinity;
            LightboxImage.Stretch = Microsoft.UI.Xaml.Media.Stretch.None;
            if (resetScroll)
            {
                LightboxZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
            }
        }

        UpdateLightboxModeIndicator();
    }

    private void UpdateLightboxModeIndicator()
    {
        float zoom = LightboxZoomViewer.ZoomFactor;
        bool isDefaultZoom = Math.Abs(zoom - 1.0f) < 0.02f;

        LightboxFitButton.IsChecked = _lightboxFitToWindow && isDefaultZoom;
        LightboxOriginalButton.IsChecked = !_lightboxFitToWindow && isDefaultZoom;

        if (_lightboxFitToWindow)
        {
            LightboxZoomBadgeText.Text = isDefaultZoom ? "Fit" : $"Fit · {Math.Round(zoom * 100)}%";
        }
        else
        {
            LightboxZoomBadgeText.Text = $"{Math.Round(zoom * 100)}%";
        }

        UpdateLightboxPanCursor();
    }

    private void LightboxZoomViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen)
        {
            UpdateLightboxModeIndicator();
        }
    }

    private void LightboxZoomViewer_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen && _lightboxFitToWindow)
        {
            ApplyLightboxViewMode(resetScroll: false);
        }
    }

    private void LightboxFit_Click(object sender, RoutedEventArgs args)
    {
        _lightboxFitToWindow = true;
        if (!ViewModel.Settings.LightboxFitToWindow)
        {
            ViewModel.Settings.LightboxFitToWindow = true;
            ViewModel.SaveSettings(ViewModel.Settings);
        }
        ApplyLightboxViewMode(resetScroll: true);
        LightboxCloseButton.Focus(FocusState.Programmatic);
    }

    private void LightboxOriginal_Click(object sender, RoutedEventArgs args)
    {
        _lightboxFitToWindow = false;
        if (ViewModel.Settings.LightboxFitToWindow)
        {
            ViewModel.Settings.LightboxFitToWindow = false;
            ViewModel.SaveSettings(ViewModel.Settings);
        }
        ApplyLightboxViewMode(resetScroll: true);
        LightboxCloseButton.Focus(FocusState.Programmatic);
    }

    private void LightboxZoomIn_Click(object sender, RoutedEventArgs args)
    {
        float nextZoom = Math.Min(8.0f, LightboxZoomViewer.ZoomFactor * 1.25f);
        LightboxZoomViewer.ChangeView(null, null, nextZoom);
        UpdateLightboxModeIndicator();
        LightboxCloseButton.Focus(FocusState.Programmatic);
    }

    private void LightboxZoomOut_Click(object sender, RoutedEventArgs args)
    {
        float nextZoom = Math.Max(0.25f, LightboxZoomViewer.ZoomFactor / 1.25f);
        LightboxZoomViewer.ChangeView(null, null, nextZoom);
        UpdateLightboxModeIndicator();
        LightboxCloseButton.Focus(FocusState.Programmatic);
    }

    private void LightboxZoomViewer_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        _isPointerOverLightboxImage = true;
        UpdateLightboxPanCursor();
    }

    private void LightboxZoomViewer_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        _isPointerOverLightboxImage = false;
        if (!_isPanning)
        {
            ProtectedCursor = null;
        }
    }

    private bool CanPanLightboxImage() =>
        ViewModel.IsLightboxOpen &&
        LightboxZoomViewer.Visibility == Visibility.Visible &&
        (LightboxZoomViewer.ScrollableWidth > 1 || LightboxZoomViewer.ScrollableHeight > 1);

    private void UpdateLightboxPanCursor()
    {
        if (_isPanning)
        {
            ProtectedCursor = _grabbingCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        }
        else if (_isPointerOverLightboxImage && CanPanLightboxImage())
        {
            ProtectedCursor = _grabCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        }
        else if (_resizingPanel is null)
        {
            ProtectedCursor = null;
        }
    }

    private void LightboxZoomViewer_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var props = args.GetCurrentPoint(LightboxZoomViewer).Properties;
        if (!props.IsLeftButtonPressed) return;

        if (CanPanLightboxImage())
        {
            _isPanning = true;
            _panStartPoint = args.GetCurrentPoint(LightboxZoomViewer).Position;
            _panStartHorizontalOffset = LightboxZoomViewer.HorizontalOffset;
            _panStartVerticalOffset = LightboxZoomViewer.VerticalOffset;
            LightboxZoomViewer.CapturePointer(args.Pointer);
            ProtectedCursor = _grabbingCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        }

        // Defer focus restore until after ScrollViewer finishes its internal pointer handling
        DispatcherQueue.TryEnqueue(() => LightboxCloseButton.Focus(FocusState.Programmatic));
    }

    private void LightboxZoomViewer_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_isPanning)
        {
            UpdateLightboxPanCursor();
            return;
        }

        var current = args.GetCurrentPoint(LightboxZoomViewer).Position;
        double deltaX = current.X - _panStartPoint.X;
        double deltaY = current.Y - _panStartPoint.Y;
        LightboxZoomViewer.ChangeView(
            Math.Max(0, _panStartHorizontalOffset - deltaX),
            Math.Max(0, _panStartVerticalOffset - deltaY),
            null,
            disableAnimation: true);
    }

    private void LightboxZoomViewer_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_isPanning)
        {
            _isPanning = false;
            LightboxZoomViewer.ReleasePointerCapture(args.Pointer);
            UpdateLightboxPanCursor();
        }
        DispatcherQueue.TryEnqueue(() => LightboxCloseButton.Focus(FocusState.Programmatic));
    }

    private void LightboxZoomViewer_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        _isPanning = false;
        UpdateLightboxPanCursor();
    }

    private void CloseLightboxViewer()
    {
        StopLightboxSlideAnimation();
        var closingItem = ViewModel.LightboxItem;
        Rect? fromRect = null;
        ImageSource? morphSource = null;

        if (closingItem is not null && !closingItem.IsVideo && LightboxImage.ActualWidth > 10 && LightboxImage.ActualHeight > 10)
        {
            fromRect = LightboxImage.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, LightboxImage.ActualWidth, LightboxImage.ActualHeight));
            morphSource = LightboxImage.Source ?? closingItem.Thumbnail;
        }

        _isPanning = false;
        _isPointerOverLightboxImage = false;
        ProtectedCursor = null;

        LightboxVideoPlayer.Source = null;
        LightboxOverlay.Opacity = 0.0;
        LightboxOverlay.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
        LightboxImage.Opacity = 1.0;
        ViewModel.CloseLightbox();
        _hostWindow?.SetTitleBar(AppTitleBar);

        // Return focus programmatically to the center pane instead of letting WinUI dump keyboard focus onto sidebar buttons
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.IsGrouped)
            {
                GroupedMediaScrollViewer.Focus(FocusState.Programmatic);
            }
            else
            {
                MediaGridView.Focus(FocusState.Programmatic);
            }
        });

        if (closingItem is not null && fromRect.HasValue && morphSource is not null)
        {
            if (FindTileImageElement(closingItem) is FrameworkElement targetFe && targetFe.ActualWidth > 10 && targetFe.ActualHeight > 10)
            {
                var toRect = targetFe.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, targetFe.ActualWidth, targetFe.ActualHeight));
                RunMorphAnimation(morphSource, fromRect.Value, toRect, durationMs: 280, () => { });
            }
        }
    }

    private void LightboxClose_Click(object sender, RoutedEventArgs args) => CloseLightboxViewer();

    private void LightboxPrev_Click(object sender, RoutedEventArgs args) => NavigateLightbox(-1);

    private void LightboxNext_Click(object sender, RoutedEventArgs args) => NavigateLightbox(1);

    private void StopLightboxSlideAnimation()
    {
        if (_activeSlideStoryboard is not null)
        {
            _activeSlideStoryboard.Stop();
            _activeSlideStoryboard = null;
        }
        LightboxSlideOutgoingLayer.Visibility = Visibility.Collapsed;
        LightboxSlideOutgoingImage.Source = null;
        LightboxSlideOutgoingImage.Opacity = 1.0;
        LightboxSlideOutgoingTransform.X = 0;
        LightboxZoomSlideTransform.X = 0;
        LightboxZoomViewer.Opacity = 1.0;
        LightboxVideoSlideTransform.X = 0;
        LightboxVideoPlayer.Opacity = 1.0;
    }

    private void NavigateLightbox(int delta)
    {
        var previousItem = ViewModel.LightboxItem;
        if (previousItem is null) return;

        // Capture outgoing photo rect & source before switching
        ImageSource? outgoingSource = null;
        Rect? outgoingRect = null;
        if (!previousItem.IsVideo && LightboxImage.ActualWidth > 10 && LightboxImage.ActualHeight > 10)
        {
            outgoingSource = LightboxImage.Source ?? previousItem.Thumbnail;
            outgoingRect = LightboxImage.TransformToVisual(LightboxOverlay)
                .TransformBounds(new Rect(0, 0, LightboxImage.ActualWidth, LightboxImage.ActualHeight));
        }

        ViewModel.StepLightbox(delta);
        if (ReferenceEquals(ViewModel.LightboxItem, previousItem)) return;

        StopLightboxSlideAnimation();
        LoadLightboxContent();

        double slideDistance = Math.Clamp(RootGrid.ActualWidth * 0.24, 160, 420);
        double incomingStartX = delta > 0 ? slideDistance : -slideDistance;
        double outgoingEndX = delta > 0 ? -slideDistance : slideDistance;

        var slideDuration = TimeSpan.FromMilliseconds(240);
        var slideEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slideStoryboard = new Storyboard();

        if (outgoingSource is not null && outgoingRect.HasValue)
        {
            LightboxSlideOutgoingImage.Source = outgoingSource;
            LightboxSlideOutgoingImage.Width = outgoingRect.Value.Width;
            LightboxSlideOutgoingImage.Height = outgoingRect.Value.Height;
            Canvas.SetLeft(LightboxSlideOutgoingImage, outgoingRect.Value.Left);
            Canvas.SetTop(LightboxSlideOutgoingImage, outgoingRect.Value.Top);
            LightboxSlideOutgoingTransform.X = 0;
            LightboxSlideOutgoingImage.Opacity = 1.0;
            LightboxSlideOutgoingLayer.Visibility = Visibility.Visible;

            var outgoingTranslateAnim = new DoubleAnimation
            {
                From = 0,
                To = outgoingEndX,
                Duration = slideDuration,
                EasingFunction = slideEase
            };
            Storyboard.SetTarget(outgoingTranslateAnim, LightboxSlideOutgoingTransform);
            Storyboard.SetTargetProperty(outgoingTranslateAnim, "X");
            slideStoryboard.Children.Add(outgoingTranslateAnim);

            var outgoingFadeAnim = new DoubleAnimation
            {
                From = 1.0,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(200),
                EasingFunction = slideEase
            };
            Storyboard.SetTarget(outgoingFadeAnim, LightboxSlideOutgoingImage);
            Storyboard.SetTargetProperty(outgoingFadeAnim, "Opacity");
            slideStoryboard.Children.Add(outgoingFadeAnim);
        }

        bool isVideo = ViewModel.LightboxItem?.IsVideo == true;
        FrameworkElement incomingElement = isVideo ? LightboxVideoPlayer : LightboxZoomViewer;
        TranslateTransform incomingTransform = isVideo ? LightboxVideoSlideTransform : LightboxZoomSlideTransform;

        incomingTransform.X = incomingStartX;
        incomingElement.Opacity = 0.2;

        var incomingTranslateAnim = new DoubleAnimation
        {
            From = incomingStartX,
            To = 0,
            Duration = slideDuration,
            EasingFunction = slideEase
        };
        Storyboard.SetTarget(incomingTranslateAnim, incomingTransform);
        Storyboard.SetTargetProperty(incomingTranslateAnim, "X");
        slideStoryboard.Children.Add(incomingTranslateAnim);

        var incomingFadeAnim = new DoubleAnimation
        {
            From = 0.2,
            To = 1.0,
            Duration = slideDuration,
            EasingFunction = slideEase
        };
        Storyboard.SetTarget(incomingFadeAnim, incomingElement);
        Storyboard.SetTargetProperty(incomingFadeAnim, "Opacity");
        slideStoryboard.Children.Add(incomingFadeAnim);

        slideStoryboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_activeSlideStoryboard, slideStoryboard))
            {
                StopLightboxSlideAnimation();
            }
        };

        _activeSlideStoryboard = slideStoryboard;
        slideStoryboard.Begin();
    }

    private void LightboxOpenDefault_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.LightboxItem is { } item)
        {
            LaunchDefaultApp(item.FilePath);
        }
    }

    // File right-click context menu
    private void MediaTile_RightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: MediaItemViewModel item })
        {
            _contextMenuTarget = item;
        }
    }

    private void FileContextMenu_Opening(object sender, object args)
    {
        if (_contextMenuTarget is null) return;
        if (!ViewModel.IsGrouped)
        {
            if (!MediaGridView.SelectedItems.Contains(_contextMenuTarget))
            {
                MediaGridView.SelectedItems.Clear();
                MediaGridView.SelectedItems.Add(_contextMenuTarget);
            }
        }
        else if (!ViewModel.SelectedMediaItems.Contains(_contextMenuTarget))
        {
            ApplyGroupedSelection(new List<MediaItemViewModel> { _contextMenuTarget });
        }

        if (sender is MenuFlyout flyout)
        {
            var openWithSubmenu = flyout.Items
                .OfType<MenuFlyoutSubItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, "OpenWithSubmenu", StringComparison.Ordinal));

            if (openWithSubmenu is not null)
            {
                PopulateOpenWithSubmenu(openWithSubmenu, _contextMenuTarget.FilePath);
            }
        }
    }

    private static void PopulateOpenWithSubmenu(MenuFlyoutSubItem submenu, string filePath)
    {
        submenu.Items.Clear();
        var handlers = OpenWithHelper.GetHandlersForExtension(Path.GetExtension(filePath));

        bool addedSeparatorAfterDefault = false;
        foreach (var entry in handlers)
        {
            var menuItem = new MenuFlyoutItem
            {
                Text = entry.DisplayName
            };
            menuItem.Click += (_, _) => OpenWithHelper.LaunchWithHandler(filePath, entry);
            submenu.Items.Add(menuItem);

            if (entry.IsDefault && handlers.Count > 1 && !addedSeparatorAfterDefault)
            {
                submenu.Items.Add(new MenuFlyoutSeparator());
                addedSeparatorAfterDefault = true;
            }
        }

        submenu.Items.Add(new MenuFlyoutSeparator());
        var chooseAnother = new MenuFlyoutItem { Text = "Choose another app…" };
        chooseAnother.Click += (_, _) => OpenWithHelper.ShowChooseAnotherAppDialog(filePath);
        submenu.Items.Add(chooseAnother);
    }

    private IReadOnlyList<MediaItemViewModel> GetContextTargets()
    {
        if (ViewModel.SelectedMediaItems.Count > 0) return ViewModel.SelectedMediaItems.ToList();
        return _contextMenuTarget is not null ? new[] { _contextMenuTarget } : Array.Empty<MediaItemViewModel>();
    }

    private void ContextOpenInApp_Click(object sender, RoutedEventArgs args)
    {
        var target = _contextMenuTarget ?? ViewModel.PrimarySelectedItem;
        if (target is not null) OpenLightboxViewer(target);
    }

    private void ContextOpenDefault_Click(object sender, RoutedEventArgs args)
    {
        var target = _contextMenuTarget ?? ViewModel.PrimarySelectedItem;
        if (target is not null) LaunchDefaultApp(target.FilePath);
    }

    private void ContextOpenLocation_Click(object sender, RoutedEventArgs args)
    {
        var target = _contextMenuTarget ?? ViewModel.PrimarySelectedItem;
        if (target is not null) OpenInExplorer(target.FilePath);
    }

    private void ContextCopyPath_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;

        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, targets.Select(t => t.FilePath)));
        Clipboard.SetContent(package);
        ViewModel.StatusMessage = targets.Count == 1 ? "Copied file path" : $"Copied {targets.Count} file paths";
    }

    private async void ContextEditTags_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;
        await ShowTagsPickerDialogAsync(targets);
    }

    private async void InspectorPickTags_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.SelectedMediaItems.Count == 0) return;
        await ShowTagsPickerDialogAsync(ViewModel.SelectedMediaItems.ToList());
    }

    private async Task ShowTagsPickerDialogAsync(IReadOnlyList<MediaItemViewModel> targets)
    {
        int totalTargets = targets.Count;
        var initialState = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        var currentState = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);

        var allTagSet = new HashSet<string>(ViewModel.AllTagNames, StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            foreach (var tag in target.Model.Tags)
            {
                allTagSet.Add(tag);
            }
        }

        foreach (var tag in allTagSet)
        {
            int matchCount = targets.Count(t => t.Model.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));
            bool? state = matchCount == 0 ? false : (matchCount == totalTargets ? true : null);
            initialState[tag] = state;
            currentState[tag] = state;
        }

        var filterOrNewBox = new TextBox { PlaceholderText = "Filter tags or type a new tag…" };
        var addNewButton = new Button { Content = "+ Add" };
        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(filterOrNewBox, 0);
        Grid.SetColumn(addNewButton, 1);
        topRow.Children.Add(filterOrNewBox);
        topRow.Children.Add(addNewButton);

        var checkBoxPanel = new StackPanel { Spacing = 4 };
        var scrollViewer = new ScrollViewer { Content = checkBoxPanel, MaxHeight = 320, MinHeight = 140 };

        void RebuildCheckBoxes()
        {
            checkBoxPanel.Children.Clear();
            var filter = filterOrNewBox.Text.Trim();
            var orderedTags = currentState.Keys
                .Where(name => filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(name => currentState[name] == true)
                .ThenByDescending(name => currentState[name] == null)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase);

            foreach (var tagName in orderedTags)
            {
                bool hadPartial = initialState.TryGetValue(tagName, out var init) && init is null;
                var checkBox = new CheckBox
                {
                    Content = tagName,
                    IsThreeState = hadPartial,
                    IsChecked = currentState[tagName]
                };
                checkBox.Checked += (_, _) => currentState[tagName] = true;
                checkBox.Unchecked += (_, _) => currentState[tagName] = false;
                checkBox.Indeterminate += (_, _) => currentState[tagName] = null;
                checkBoxPanel.Children.Add(checkBox);
            }
        }

        void AddNewTagFromBox()
        {
            var newTag = filterOrNewBox.Text.Trim();
            if (newTag.Length == 0) return;
            if (!initialState.ContainsKey(newTag))
            {
                initialState[newTag] = false;
            }
            currentState[newTag] = true;
            filterOrNewBox.Text = string.Empty;
            RebuildCheckBoxes();
        }

        filterOrNewBox.TextChanged += (_, _) => RebuildCheckBoxes();
        filterOrNewBox.KeyDown += (_, keyArgs) =>
        {
            if (keyArgs.Key == VirtualKey.Enter)
            {
                keyArgs.Handled = true;
                AddNewTagFromBox();
            }
        };
        addNewButton.Click += (_, _) => AddNewTagFromBox();

        RebuildCheckBoxes();

        var rootPanel = new StackPanel { Spacing = 10, MinWidth = 360 };
        rootPanel.Children.Add(topRow);
        rootPanel.Children.Add(scrollViewer);

        var dialog = new ContentDialog
        {
            Title = totalTargets == 1 ? $"Tags — {targets[0].FileName}" : $"Tags — {totalTargets} files",
            Content = rootPanel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            var toAdd = new List<string>();
            var toRemove = new List<string>();

            foreach (var pair in currentState)
            {
                var before = initialState.TryGetValue(pair.Key, out var prev) ? prev : false;
                var after = pair.Value;
                if (after == before) continue;

                if (after == true) toAdd.Add(pair.Key);
                else if (after == false) toRemove.Add(pair.Key);
            }

            if (toAdd.Count > 0 || toRemove.Count > 0)
            {
                await ViewModel.ApplyTagDiffToItemsAsync(targets, toAdd, toRemove);
            }
        }
    }

    private async void ContextSetRating_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: string ratingStr } && int.TryParse(ratingStr, out int stars))
        {
            var targets = GetContextTargets();
            await ViewModel.SetRatingOnItemsAsync(targets, stars);
        }
    }

    private async void ContextRename_Click(object sender, RoutedEventArgs args)
    {
        var target = _contextMenuTarget ?? ViewModel.PrimarySelectedItem;
        if (target is null) return;

        var inputBox = new TextBox
        {
            Text = target.FileName,
            Header = "New filename:"
        };
        var dialog = new ContentDialog
        {
            Title = "Rename File",
            Content = inputBox,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(inputBox.Text))
        {
            ViewModel.RenameFile(target, inputBox.Text);
        }
    }

    private async void ContextDelete_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;

        var message = targets.Count == 1
            ? $"Move '{targets[0].FileName}' to the Windows Recycle Bin?"
            : $"Move {targets.Count} selected files to the Windows Recycle Bin?";

        var dialog = new ContentDialog
        {
            Title = "Move to Recycle Bin",
            Content = message,
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            ViewModel.DeleteFilesToRecycleBin(targets);
        }
    }

    private void InspectorPreviewBox_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateInspectorVideoHeight();
    }

    private void UpdateInspectorVideoHeight()
    {
        var item = ViewModel.PrimarySelectedItem;
        if (item is null || !item.IsVideo) return;

        double availableWidth = InspectorPreviewBox.ActualWidth;
        if (availableWidth <= 0) availableWidth = Math.Max(220, RightInspectorColumn.ActualWidth - 28);

        if (item.Model.Width > 0 && item.Model.Height > 0)
        {
            double aspectHeight = availableWidth * ((double)item.Model.Height / item.Model.Width);
            InspectorVideoPlayer.Height = Math.Clamp(aspectHeight, 180, 880);
        }
        else
        {
            InspectorVideoPlayer.Height = 240;
        }
    }

    // Inspector preview, rating, and tags
    private void UpdateInspectorPreview()
    {
        InspectorVideoPlayer.Source = null;
        InspectorVideoPlayer.Visibility = Visibility.Collapsed;
        InspectorPreviewImage.Source = null;
        InspectorPreviewImage.Visibility = Visibility.Collapsed;

        var item = ViewModel.PrimarySelectedItem;
        if (!ViewModel.IsSingleSelection || item is null) return;

        if (item.IsVideo)
        {
            if (!item.IsCloudOnly && File.Exists(item.FilePath))
            {
                UpdateInspectorVideoHeight();
                InspectorVideoPlayer.Source = MediaSource.CreateFromUri(new Uri(item.FilePath));
                InspectorVideoPlayer.Visibility = Visibility.Visible;
            }
            else if (item.Thumbnail is not null)
            {
                InspectorPreviewImage.Source = item.Thumbnail;
                InspectorPreviewImage.Visibility = Visibility.Visible;
            }
        }
        else
        {
            if (!item.IsCloudOnly && File.Exists(item.FilePath))
            {
                InspectorPreviewImage.Source = new BitmapImage(new Uri(item.FilePath));
            }
            else
            {
                InspectorPreviewImage.Source = item.Thumbnail;
            }
            InspectorPreviewImage.Visibility = Visibility.Visible;
        }
    }

    private async void InspectorRatingControl_ValueChanged(RatingControl sender, object args)
    {
        if (_suppressRatingEvent || ViewModel.SelectedMediaItems.Count == 0) return;
        int stars = sender.Value < 0 ? 0 : (int)Math.Round(sender.Value);
        await ViewModel.SetRatingOnItemsAsync(ViewModel.SelectedMediaItems.ToList(), stars);
    }

    private async void ClearRatingButton_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.SelectedMediaItems.Count == 0) return;
        await ViewModel.SetRatingOnItemsAsync(ViewModel.SelectedMediaItems.ToList(), 0);
    }

    private void ContextProperties_Click(object sender, RoutedEventArgs args)
    {
        var target = _contextMenuTarget ?? ViewModel.PrimarySelectedItem;
        if (target is not null) ShowFilePropertiesDialog(target.FilePath);
    }

    private void ShowProperties_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.PrimarySelectedItem?.FilePath is { } path) ShowFilePropertiesDialog(path);
    }

    private void CopyFilename_Click(object sender, RoutedEventArgs args)
    {
        var name = ViewModel.PrimarySelectedItem?.FileName;
        if (string.IsNullOrEmpty(name)) return;
        var package = new DataPackage();
        package.SetText(name);
        Clipboard.SetContent(package);
        ShowStatusToast("Copied filename");
    }

    private void CopyFilePath_Click(object sender, RoutedEventArgs args)
    {
        var path = ViewModel.PrimarySelectedItem?.FilePath;
        if (string.IsNullOrEmpty(path)) return;
        var package = new DataPackage();
        package.SetText(path);
        Clipboard.SetContent(package);
        ShowStatusToast("Copied file path");
    }

    private void ShowFilePropertiesDialog(string filePath)
    {
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            lpVerb = "properties",
            lpFile = filePath,
            nShow = 5, // SW_SHOW
            fMask = 0x0000000C, // SEE_MASK_INVOKEIDLIST
            hwnd = _hostWindow is not null ? WindowNative.GetWindowHandle(_hostWindow) : IntPtr.Zero
        };
        ShellExecuteExW(ref info);
    }

    private async void RemoveInspectorTag_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string tagName })
        {
            await ViewModel.RemoveTagFromSelectionAsync(tagName);
        }
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.PrimarySelectedItem?.FilePath is { } path) OpenInExplorer(path);
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.PrimarySelectedItem?.FilePath is { } path) LaunchDefaultApp(path);
    }

    private static void OpenInExplorer(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    private static void LaunchDefaultApp(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private async void AddFolderQuick_Click(object sender, RoutedEventArgs args)
    {
        var folderPath = await PickFolderAsync();
        if (!string.IsNullOrEmpty(folderPath))
        {
            await ViewModel.AddRootFolderAsync(folderPath);
        }
    }

    private async void FoldersButton_Click(object sender, RoutedEventArgs args)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        var addButton = new Button { Content = "Add Folder…" };

        void RebuildFolderList()
        {
            panel.Children.Clear();
            panel.Children.Add(addButton);
            foreach (var root in ViewModel.RootFolders)
            {
                var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var textStack = new StackPanel();
                textStack.Children.Add(new TextBlock { Text = root.DisplayName, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
                textStack.Children.Add(new TextBlock
                {
                    Text = $"{root.FolderPath} ({root.FileCount:N0} items)",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var removeBtn = new Button { Content = "Remove", Tag = root };
                removeBtn.Click += (_, _) =>
                {
                    ViewModel.RemoveRootFolder(root);
                    RebuildFolderList();
                };

                Grid.SetColumn(textStack, 0);
                Grid.SetColumn(removeBtn, 1);
                row.Children.Add(textStack);
                row.Children.Add(removeBtn);
                panel.Children.Add(row);
            }
        }

        addButton.Click += async (_, _) =>
        {
            var picked = await PickFolderAsync();
            if (!string.IsNullOrEmpty(picked))
            {
                var root = ViewModel.RegisterRootFolder(picked);
                RebuildFolderList();
                await ViewModel.ScanRootFolderAsync(root);
                RebuildFolderList();
            }
        };

        RebuildFolderList();

        var dialog = new ContentDialog
        {
            Title = "Library Folders",
            Content = new ScrollViewer { Content = panel, MaxHeight = 360 },
            CloseButtonText = "Done",
            XamlRoot = XamlRoot
        };

        await ShowDialogWithScrimAsync(dialog);
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs args)
    {
        var doubleClickToggle = new ToggleSwitch
        {
            Header = "Open in-app viewer on double-click",
            OnContent = "In-app lightbox viewer",
            OffContent = "Default Windows app",
            IsOn = ViewModel.Settings.OpenInAppViewerOnDoubleClick
        };
        var subfoldersToggle = new ToggleSwitch
        {
            Header = "Include subfolders when browsing folders",
            OnContent = "Include subfolders",
            OffContent = "Direct files only (like Explorer)",
            IsOn = ViewModel.Settings.IncludeSubfoldersInFolderView
        };
        var hudPositionCombo = new ComboBox
        {
            Header = "Viewer controls position",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = ViewModel.Settings.LightboxControlsPosition
        };
        hudPositionCombo.Items.Add("Top Center");
        hudPositionCombo.Items.Add("Top Right");
        hudPositionCombo.Items.Add("Bottom Left");
        hudPositionCombo.Items.Add("Bottom Center");
        hudPositionCombo.Items.Add("Bottom Right");

        var fitBehaviorCombo = new ComboBox
        {
            Header = "Viewer Fit mode behavior",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = ViewModel.Settings.LightboxFitSmallImages ? 0 : 1
        };
        fitBehaviorCombo.Items.Add("Fit all images to window (upscale small images)");
        fitBehaviorCombo.Items.Add("Fit only large images to window (keep small images at 100%)");

        var preserveToggle = new ToggleSwitch
        {
            Header = "Preserve original Date Modified",
            IsOn = ViewModel.Settings.PreserveDateModified
        };
        var watchToggle = new ToggleSwitch
        {
            Header = "Watch folders for external file changes",
            IsOn = ViewModel.Settings.WatchFoldersForChanges
        };
        var exifToolBox = new TextBox
        {
            Header = "Optional ExifTool path (fallback for .webp / .heic / .mov)",
            PlaceholderText = "Auto-detect exiftool.exe in app folder or PATH",
            Text = ViewModel.Settings.CustomExifToolPath ?? string.Empty
        };

        var stack = new StackPanel { Spacing = 10, MinWidth = 480 };
        stack.Children.Add(doubleClickToggle);
        stack.Children.Add(hudPositionCombo);
        stack.Children.Add(fitBehaviorCombo);
        stack.Children.Add(subfoldersToggle);
        stack.Children.Add(preserveToggle);
        stack.Children.Add(watchToggle);
        stack.Children.Add(exifToolBox);

        var dialog = new ContentDialog
        {
            Title = "Settings",
            Content = new ScrollViewer
            {
                Content = stack,
                MaxHeight = Math.Max(680, RootGrid.ActualHeight - 160),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = 620.0;
        dialog.Resources["ContentDialogMaxHeight"] = 860.0;

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            int newHudPos = Math.Clamp(hudPositionCombo.SelectedIndex, 0, 4);
            ViewModel.SaveSettings(new AppSettings
            {
                OpenInAppViewerOnDoubleClick = doubleClickToggle.IsOn,
                IncludeSubfoldersInFolderView = subfoldersToggle.IsOn,
                PreserveDateModified = preserveToggle.IsOn,
                WatchFoldersForChanges = watchToggle.IsOn,
                GroupByPath = ViewModel.GroupByMode == 4,
                GroupByMode = ViewModel.GroupByMode,
                ThumbnailSize = ViewModel.TileSizing.Width,
                SortOrderIndex = ViewModel.SortOrderIndex,
                SortDescending = ViewModel.SortDescending,
                TagSortOrderIndex = ViewModel.TagSortOrderIndex,
                TagsPanelHeight = ViewModel.Settings.TagsPanelHeight,
                TagsPanelAutoFit = ViewModel.Settings.TagsPanelAutoFit,
                FoldersPanelHeight = ViewModel.Settings.FoldersPanelHeight,
                FoldersPanelAutoFit = ViewModel.Settings.FoldersPanelAutoFit,
                LeftSidebarWidth = ViewModel.Settings.LeftSidebarWidth,
                RightInspectorWidth = ViewModel.Settings.RightInspectorWidth,
                LightboxControlsPosition = newHudPos,
                LightboxFitToWindow = ViewModel.Settings.LightboxFitToWindow,
                LightboxFitSmallImages = fitBehaviorCombo.SelectedIndex == 0,
                CustomExifToolPath = string.IsNullOrWhiteSpace(exifToolBox.Text) ? null : exifToolBox.Text.Trim()
            });
            ApplyLightboxControlsPosition(newHudPos);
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
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hLibModule);
}
