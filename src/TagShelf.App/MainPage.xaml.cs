using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.App.ViewModels;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Models;
using TagShelf.Core.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace TagShelf.App;

public sealed partial class MainPage : Page
{
    private const int LargeBatchConfirmThreshold = 50;
    private const double WideLayoutMinWidth = 1280;
    private const double MediumLayoutMinWidth = 900;
    private const double FilterToolbarSingleRowMinWidth = 940;
    private const double MinCenterPaneWidth = 420;

    private enum LayoutTier
    {
        Wide,
        Medium,
        Compact
    }

    private enum MediumPinnedPane
    {
        None,
        Left,
        Right
    }

    private LayoutTier _layoutTier = LayoutTier.Wide;
    private bool _wideLeftVisible = true;
    private bool _wideRightVisible = true;
    private MediumPinnedPane _mediumPinnedPane = MediumPinnedPane.None;
    private bool _leftDrawerOpen;
    private bool _rightDrawerOpen;
    private bool _isFilterToolbarWrapped;
    private Action? _refreshAppearancePanelPills;
    private ProcessDiagnosticsSampler? _diagnosticsSampler;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _diagnosticsTimer;
    private bool _isDraggingDiagnosticsHud;
    private Point _diagnosticsDragStartPointer;
    private Point _diagnosticsDragStartOffset;
    private HashSet<string> _cutFilePaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressNextClipboardChangeClear;

    private Window? _hostWindow;
    private CompareWindow? _compareWindow;
    private PhotoFinderWindow? _photoFinderWindow;
    private IntPtr _cursorModuleHandle;
    private InputCursor? _grabCursor;
    private InputCursor? _grabbingCursor;
    private MediaItemViewModel? _contextMenuTarget;
    private MediaItemViewModel? _selectionAnchorItem;
    private bool _suppressRatingEvent;
    private bool _lightboxFitToWindow = true;
    private bool _isLightboxRatingFlyoutOpen;
    private bool _isLightboxTagsFlyoutOpen;
    private string? _suspendedLightboxVideoPath;
    private TimeSpan _suspendedLightboxVideoPosition;
    private bool _suspendedLightboxVideoWasPlaying;
    private double _suspendedLightboxVideoPlaybackRate = 1.0;

    private sealed class DeferredLightboxVideoEdit
    {
        public required MediaItemViewModel Item { get; init; }
        public required int OriginalRating { get; init; }
        public required List<string> OriginalTags { get; init; }
        public int? PendingRating { get; set; }
        public HashSet<string> PendingTagsToAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PendingTagsToRemove { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasChanges => PendingRating.HasValue || PendingTagsToAdd.Count > 0 || PendingTagsToRemove.Count > 0;
    }

    private DeferredLightboxVideoEdit? _deferredLightboxVideoEdit;
    private DeferredInspectorEdit? _deferredInspectorEdit;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _inspectorEditDebounceTimer;
    private MediaItemViewModel? _lightboxTagsFlyoutTarget;
    private Dictionary<string, bool>? _lightboxTagsInitialState;
    private Dictionary<string, bool>? _lightboxTagsCurrentState;
    private bool _isPanning;
    private bool _isPointerOverLightboxImage;
    private Point _panStartPoint;
    private double _panStartHorizontalOffset;
    private double _panStartVerticalOffset;
    private float _lightboxVideoZoomFactor = 1.0f;
    private double _lightboxVideoPanCenterX = 0.5;
    private double _lightboxVideoPanCenterY = 0.5;
    private double _lightboxVideoDesiredWidth;
    private double _lightboxVideoDesiredHeight;
    private bool _isPanningVideo;
    private bool _isPointerOverLightboxVideo;
    private Point _videoPanStartPoint;
    private double _videoPanStartCenterX;
    private double _videoPanStartCenterY;
    private DateTime _lastLightboxWheelNavUtc = DateTime.MinValue;
    private const long LightboxPrefetchMaxBytes = 50L * 1024 * 1024;
    private readonly Dictionary<(string FilePath, long LastWriteTicks, long SizeBytes), BitmapImage> _lightboxBitmapCache = new();
    private CancellationTokenSource? _lightboxPrefetchCts;
    private CancellationTokenSource? _lightboxSharpenCts;
    private (MediaItemViewModel Item, int DecodeWidth)? _lightboxSharpenTarget;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _toastTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _thumbnailApplyTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _thumbnailSaveTimer;
    private double _pendingThumbnailWidth = double.NaN;
    private Storyboard? _activeMorphStoryboard;
    private Storyboard? _activeSlideStoryboard;
    private readonly Dictionary<FrameworkElement, (Storyboard Storyboard, int Generation)> _groupBodyAnimations = [];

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
    private string? _draggingTagName;
    private List<MediaItemViewModel>? _draggingMediaItems;

    public MainViewModel ViewModel { get; }
    public UIElement TitleBarElement => AppTitleBar;

    public MainPage(TemporaryWindowSession? temporarySession = null)
    {
        InitializeComponent();
        ApplyLocalizedContextMenuText();
        ViewModel = new MainViewModel(DispatcherQueue, temporarySession);
        ViewModel.ConfirmFragmentedMp4WriteAsync = ConfirmFragmentedMp4WriteAsync;

        MediaItemViewModel.FreeDroppedThumbnail = QueueThumbnailFree;

        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromSeconds(3.0);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => StatusToastPill.Opacity = 0.0;

        _thumbnailApplyTimer = DispatcherQueue.CreateTimer();
        _thumbnailApplyTimer.Interval = TimeSpan.FromMilliseconds(24);
        _thumbnailApplyTimer.IsRepeating = false;
        _thumbnailApplyTimer.Tick += (_, _) =>
        {
            if (double.IsNaN(_pendingThumbnailWidth)) return;
            double targetWidth = _pendingThumbnailWidth;
            _pendingThumbnailWidth = double.NaN;
            if (Math.Abs(ViewModel.TileSizing.Width - targetWidth) >= 0.5)
            {
                ViewModel.TileSizing.Width = targetWidth;
                SyncFlatGridItemSize();
            }
        };

        _thumbnailSaveTimer = DispatcherQueue.CreateTimer();
        _thumbnailSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
        _thumbnailSaveTimer.IsRepeating = false;
        _thumbnailSaveTimer.Tick += (_, _) =>
        {
            if (Math.Abs(ViewModel.Settings.ThumbnailSize - ViewModel.TileSizing.Width) >= 0.5)
            {
                ViewModel.Settings.ThumbnailSize = ViewModel.TileSizing.Width;
                ViewModel.PersistCurrentSettings();
            }
        };
        ViewModel.PropertyChanged += (_, propArgs) =>
        {
            if (propArgs.PropertyName == nameof(MainViewModel.StatusMessage))
            {
                ShowStatusToast(ViewModel.StatusMessage);
            }
            else if (propArgs.PropertyName is nameof(MainViewModel.IsFlatUniformGridVisible) or nameof(MainViewModel.IsFlatGeometryGridVisible))
            {
                SyncFlatItemsSources();
            }
            else if (propArgs.PropertyName == nameof(MainViewModel.IsWriting) && !ViewModel.IsWriting)
            {
                TryRestoreSuspendedLightboxVideo();
            }
        };
        SyncFlatItemsSources();
        ViewModel.FilteredTags.CollectionChanged += (_, _) => QueueTagsFitCapCheck();
        ViewModel.FolderTreeRebuilt += UpdateFoldersFitCap;
        // The node's IsExpanded is updated after these events fire (it is bound two-way), so the count is taken a moment later.
        FolderTreeView.Expanding += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateFoldersFitCap();
            PersistCollapsedRootFolders();
        });
        FolderTreeView.Collapsed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateFoldersFitCap();
            PersistCollapsedRootFolders();
        });
        ViewModel.FolderTreeRebuilt += SyncFolderTreeSelection;
        ViewModel.InspectorPreviewInvalidated += OnInspectorPreviewInvalidated;
        ViewModel.FileHandlesReleaseRequested += ReleaseActiveVideoHandles;
        ViewModel.CardGridSelectionRestoreRequested += RestoreCardGridSelection;
        ViewModel.MediaItemsRebuilding += NoteCardGridScrollPosition;
        ViewModel.MediaItemsRebuilt += RestoreCardGridScrollPosition;
        ViewModel.LightboxItemAutoAdvanced += OnLightboxItemAutoAdvanced;
        ViewModel.LightboxCloseRequested += OnLightboxCloseRequested;
        ViewModel.SelectionAutoAdvanced += OnSelectionAutoAdvanced;
        ViewModel.GroupedMediaItems.CollectionChanged += (_, _) =>
        {
            QueueActiveSectionDotUpdate();
        };

        LoadCustomPanCursors();
        string baseAppName = AppPaths.IsLocalDevMsix ? Strings.AppNameLocal : Strings.AppName;
        if (temporarySession is { IsFolderMode: true, FolderPath: { Length: > 0 } tempFolder })
        {
            string folderName = Path.GetFileName(tempFolder);
            if (string.IsNullOrWhiteSpace(folderName)) folderName = tempFolder;
            TitleBarAppNameText.Text = $"{folderName} — {baseAppName}";
        }
        else if (temporarySession is { IsFilesMode: true })
        {
            TitleBarAppNameText.Text = $"Quick Edit — {baseAppName}";
        }
        else if (AppPaths.IsLocalDevMsix)
        {
            TitleBarAppNameText.Text = baseAppName;
        }
        ApplySavedSidebarLayout();
        ApplyLightboxControlsPosition(ViewModel.Settings.LightboxControlsPosition);
        VideoPlaybackSpeedHelper.CurrentPlaybackRate = Math.Clamp(ViewModel.Settings.VideoPlaybackRate, 0.25, 4.0);
        VideoPlaybackSpeedHelper.PlaybackRateChanged += OnVideoPlaybackRateChanged;
        VideoPlaybackSpeedHelper.Attach(LightboxVideoTransportControls, LightboxVideoPlayer);
        VideoPlaybackSpeedHelper.Attach(InspectorVideoTransportControls, InspectorVideoPlayer);

        RootGrid.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(RootGrid_PreviewKeyDown), handledEventsToo: true);

        // Global F1 accelerator on Page so Help opens even when focus is null (e.g. clicking a non-focusable
        // tile/backdrop or empty grid space). Hidden placement avoids WinUI's phantom accelerator tooltips.
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        var helpAccelerator = new KeyboardAccelerator { Key = VirtualKey.F1 };
        helpAccelerator.Invoked += async (_, accArgs) =>
        {
            if (DialogBackdropScrim.Visibility == Visibility.Visible) return;
            accArgs.Handled = true;
            await OpenSettingsDialogAsync(initialTabIndex: 2);
        };
        KeyboardAccelerators.Add(helpAccelerator);

        var diagnosticsAccelerator = new KeyboardAccelerator { Key = VirtualKey.F12 };
        diagnosticsAccelerator.Invoked += (_, accArgs) =>
        {
            accArgs.Handled = true;
            ToggleDiagnosticsHud();
        };
        KeyboardAccelerators.Add(diagnosticsAccelerator);
        CenterPaneGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(CenterPaneGrid_PointerWheelChanged), handledEventsToo: true);
        CenterPaneGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(CenterPaneGrid_MarqueePointerPressed), handledEventsToo: true);
        CenterPaneGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(CenterPaneGrid_MarqueePointerMoved), handledEventsToo: true);
        CenterPaneGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(CenterPaneGrid_MarqueePointerReleased), handledEventsToo: true);
        CenterPaneGrid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(CenterPaneGrid_MarqueePointerCaptureLost), handledEventsToo: true);
        LightboxZoomViewer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LightboxZoomViewer_PointerPressed), handledEventsToo: true);
        LightboxZoomViewer.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(LightboxZoomViewer_PointerReleased), handledEventsToo: true);
        LightboxZoomViewer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(LightboxZoomViewer_PointerWheelChanged), handledEventsToo: true);
        LightboxVideoPlayer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LightboxVideoPlayer_PointerPressed), handledEventsToo: true);
        LightboxVideoPlayer.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(LightboxVideoPlayer_PointerReleased), handledEventsToo: true);
        LightboxVideoPlayer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(LightboxVideoPlayer_PointerWheelChanged), handledEventsToo: true);
        LightboxOverlay.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(LightboxOverlay_PointerReleased), handledEventsToo: true);
        FocusManager.LostFocus += OnGlobalFocusLost;
        Clipboard.ContentChanged += OnSystemClipboardContentChanged;
        ViewModel.PropertyChanged += (_, propArgs) =>
        {
            if ((propArgs.PropertyName is nameof(MainViewModel.PrimarySelectedItem) or nameof(MainViewModel.SelectedCount)) &&
                _deferredInspectorEdit is { HasChanges: true } &&
                !_deferredInspectorEdit.MatchesTargets(ViewModel.SelectedMediaItems))
            {
                _ = FlushDeferredInspectorEditAsync();
            }
        };
        Loaded += async (_, _) =>
        {
            Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
            AutoHideScrollBarHelper.AttachRecursive(RootGrid, DispatcherQueue);

            if (DiagnosticLog.ConsumeCrashMarker() is not null)
            {
                DiagnosticLog.Info("Startup", "Previous session crash marker detected; displaying recovery banner.");
                CrashRecoveryInfoBar.IsOpen = true;
            }

            try
            {
                bool hasPendingFolderJump = _pendingColdLaunchCommand is { Kind: LaunchCommandKind.OpenFolder or LaunchCommandKind.EditFiles } || !string.IsNullOrEmpty(_pendingAddFolderPath);
                await ViewModel.InitializeAsync(skipBackgroundRescan: hasPendingFolderJump);
                _startupInitialized = true;

                if (ViewModel.IsTemporaryFilesView)
                {
                    var items = ViewModel.MediaItems.ToList();
                    if (items.Count == 1)
                    {
                        SelectItemsInActiveGrid(items);
                        OpenLightboxViewer(items[0], items);
                    }
                    else if (items.Count > 1)
                    {
                        SelectItemsInActiveGrid(items);
                    }
                }
                else if (!string.IsNullOrEmpty(_pendingAddFolderPath))
                {
                    string folderToAdd = _pendingAddFolderPath;
                    _pendingAddFolderPath = null;
                    await ViewModel.AddRootFolderAsync(folderToAdd);
                    ViewModel.SelectFolder(folderToAdd, combine: false);
                    SyncFolderTreeSelection();
                }
                else if (_pendingColdLaunchCommand is { IsEmpty: false } coldCommand)
                {
                    _pendingColdLaunchCommand = null;
                    await RunLaunchCommandAsync(coldCommand);
                }
                else
                {
                    ScrollToFirstExpandedGroupOnStartup();
                }

                if (!ViewModel.IsTemporaryView)
                {
                    TriggerStartupUpdateCheckIfDue();
                }
            }
            catch (Exception ex)
            {
                // An async-void lambda: an exception escaping here would end the app on every launch.
                DiagnosticLog.Error("Startup", "Failed to initialize library.", ex);
                ViewModel.StatusMessage = Strings.Format(Strings.StatusLoadLibraryFailedFormat, ex.Message);
            }
        };
        ActualThemeChanged += (_, _) =>
        {
            Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
            ViewModel.RefreshSelectionThemeBindings();
            ApplyAdaptiveSidebarLayout();
        };
    }

    private bool _contextMenuLocalized;

    // The one file context menu lives in Page.Resources, which does not keep it alive: only its items were held (by the x:Name
    // fields), the menu itself was not. After the first garbage collection with no tile on screen to hold it - which a big
    // library causes while it loads - the menu was gone, and the one the framework made again on demand had no items: every
    // right-click then showed an empty box. Holding it here keeps the menu, with its items, for as long as the page lives.
    private MenuFlyout? _fileContextFlyout;

    private void ApplyLocalizedContextMenuText()
    {
        if (_contextMenuLocalized) return;
        if (Resources.TryGetValue("FileContextFlyout", out var sharedFlyout)) _fileContextFlyout = sharedFlyout as MenuFlyout;
        if (ContextViewMenuItem is null) return;

        ContextViewMenuItem.Text = Strings.ContextView;
        ContextOpenWithMenuItem.Text = Strings.ContextOpenWith;
        ContextOpenLocationMenuItem.Text = Strings.ContextOpenFileLocation;
        ContextCopyFilesMenuItem.Text = Strings.ContextCopyFiles;
        ContextCutFilesMenuItem.Text = Strings.ContextCutFiles;
        ContextCopyPathMenuItem.Text = Strings.ContextCopyFilePath;
        ContextEditTagsMenuItem.Text = Strings.ContextTagsEllipsis;
        ContextSetRatingMenuItem.Text = Strings.ContextSetRating;
        ContextRating5MenuItem.Text = Strings.ContextRating5;
        ContextRating4MenuItem.Text = Strings.ContextRating4;
        ContextRating3MenuItem.Text = Strings.ContextRating3;
        ContextRating2MenuItem.Text = Strings.ContextRating2;
        ContextRating1MenuItem.Text = Strings.ContextRating1;
        ContextClearRatingMenuItem.Text = Strings.ContextClearRating;
        ContextRenameMenuItem.Text = Strings.ContextRenameEllipsis;
        ContextDeleteMenuItem.Text = Strings.ContextDeleteRecycleBin;
        ContextPropertiesMenuItem.Text = Strings.ContextProperties;
        _contextMenuLocalized = true;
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
        RightInspectorColumn.Width = new GridLength(Math.Clamp(ViewModel.Settings.RightInspectorWidth, 260, 560));

        _tagsSectionExpanded = ViewModel.Settings.TagsSectionExpanded;
        TagsFilterBox.Visibility = _tagsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        TagsListView.Visibility = _tagsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        TagsSectionChevron.Glyph = _tagsSectionExpanded ? "\uE70D" : "\uE76C";

        _foldersSectionExpanded = ViewModel.Settings.FoldersSectionExpanded;
        FolderTreeView.Visibility = _foldersSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        FoldersSectionChevron.Glyph = _foldersSectionExpanded ? "\uE70D" : "\uE76C";

        _ratingsSectionExpanded = ViewModel.Settings.RatingsSectionExpanded;
        RatingsListView.Visibility = _ratingsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        RatingsSectionChevron.Glyph = _ratingsSectionExpanded ? "\uE70D" : "\uE76C";

        ApplyTagsPanelSizing();
        ApplyFoldersPanelSizing();
        ApplyAdaptiveSidebarLayout();
    }

    private void PersistCollapsedRootFolders()
    {
        string serialized = ViewModel.GetCollapsedRootFoldersSetting();
        if (string.Equals(ViewModel.Settings.LastCollapsedRootFolders, serialized, StringComparison.Ordinal)) return;
        ViewModel.Settings.LastCollapsedRootFolders = serialized;
        ViewModel.PersistCurrentSettings();
    }

    private void FolderTreeItem_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DependencyObject root) return;
        // WinUI 3's TreeViewItem template hardcodes Padding="14,0" on ExpandCollapseChevron,
        // MinHeight=TreeViewItemContentHeight on ContentPresenter, and vertical margins on MultiSelectGrid/ContentPresenterGrid.
        // Zero them out so folder rows match the exact 2px vertical rhythm of TagsListView.
        if (FindNamedDescendant<Grid>(root, "ExpandCollapseChevron") is { } chevron)
        {
            chevron.Padding = new Thickness(4, 0, 6, 0);
        }
        if (FindNamedDescendant<Grid>(root, "ContentPresenterGrid") is { } presenterGrid)
        {
            presenterGrid.Margin = new Thickness(0);
            presenterGrid.Padding = new Thickness(0);
            presenterGrid.MinHeight = 0;
        }
        if (FindNamedDescendant<Grid>(root, "MultiSelectGrid") is { } multiSelectGrid)
        {
            multiSelectGrid.Margin = new Thickness(0);
            multiSelectGrid.BorderThickness = new Thickness(0);
        }
        if (FindNamedDescendant<ContentPresenter>(root, "ContentPresenter") is { } contentPresenter)
        {
            contentPresenter.Margin = new Thickness(0);
            contentPresenter.Padding = new Thickness(0);
            contentPresenter.MinHeight = 0;
        }
    }

    private static T? FindNamedDescendant<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T element && string.Equals(element.Name, name, StringComparison.Ordinal))
            {
                return element;
            }
            if (FindNamedDescendant<T>(child, name) is { } match)
            {
                return match;
            }
        }
        return null;
    }

    private void SyncFolderTreeSelection()
    {
        if (ViewModel.ActiveFolderPaths.Count == 0 && ViewModel.ExcludedFolderPaths.Count == 0)
        {
            return;
        }

        // Expand ancestor folders for every restored active or excluded subfolder so it is visible in the tree.
        foreach (var rawPath in ViewModel.ActiveFolderPaths.Concat(ViewModel.ExcludedFolderPaths))
        {
            var targetPath = TagShelf.Core.Storage.PathNormalizer.TrimFolder(rawPath);
            var pathChain = new List<FolderTreeNode>();
            foreach (var rootNode in ViewModel.FolderTreeRoots)
            {
                pathChain.Clear();
                if (TryFindFolderNodeChain(rootNode, targetPath, pathChain))
                {
                    for (int idx = 0; idx < pathChain.Count - 1; idx++)
                    {
                        pathChain[idx].IsExpanded = true;
                    }
                    break;
                }
            }
        }
    }

    private static bool TryFindFolderNodeChain(FolderTreeNode node, string targetPath, List<FolderTreeNode> chain)
    {
        chain.Add(node);
        if (node.FullPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var child in node.Children)
        {
            if (TryFindFolderNodeChain(child, targetPath, chain))
            {
                return true;
            }
        }

        chain.RemoveAt(chain.Count - 1);
        return false;
    }

    // "Fit" lets a sidebar panel grow to show all of its rows, which means every row is realized at once: a list can't be
    // virtualized when its height is defined by all of its items. That is fine for a few dozen rows and a stall for
    // thousands (each row is a dozen elements with bindings). Past this many rows a Fit panel keeps its Fixed height and
    // scrolls inside, like Fixed does, until the list is shorter again.
    private const int AutoFitRowLimit = 400;
    private bool _tagsFitCapped;
    private bool _foldersFitCapped;

    private bool _tagsFitCapCheckQueued;

    // Runs from FilteredTags.CollectionChanged. The list view hears about the same change only after this handler, so
    // touching it right now (changing its scroll mode makes it re-read its items) would ask it for rows its own count
    // doesn't include yet and throw. The check waits until the change has been delivered to everyone, and one check
    // covers however many items were added or removed in the meantime.
    private void QueueTagsFitCapCheck()
    {
        if (_tagsFitCapCheckQueued) return;
        _tagsFitCapCheckQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _tagsFitCapCheckQueued = false;
            UpdateTagsFitCap();
        });
    }

    private void UpdateTagsFitCap()
    {
        bool tagsCapped = ViewModel.FilteredTags.Count > AutoFitRowLimit;
        if (tagsCapped != _tagsFitCapped)
        {
            _tagsFitCapped = tagsCapped;
            ApplyTagsPanelSizing();
        }
    }

    private void UpdateFoldersFitCap()
    {
        bool foldersCapped = CountVisibleFolderRows() > AutoFitRowLimit;
        if (foldersCapped != _foldersFitCapped)
        {
            _foldersFitCapped = foldersCapped;
            ApplyFoldersPanelSizing();
        }
    }

    private int CountVisibleFolderRows()
    {
        static int Count(FolderTreeNode node) =>
            1 + (node.IsExpanded ? node.Children.Sum(Count) : 0);
        return ViewModel.FolderTreeRoots.Sum(Count);
    }

    private void ApplyTagsPanelSizing()
    {
        bool autoFit = ViewModel.Settings.TagsPanelAutoFit && !_tagsFitCapped;
        TagsFitLabel.Text = ViewModel.Settings.TagsPanelAutoFit ? Strings.CommonFit : Strings.CommonFixed;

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
        bool autoFit = ViewModel.Settings.FoldersPanelAutoFit && !_foldersFitCapped;
        FoldersFitLabel.Text = ViewModel.Settings.FoldersPanelAutoFit ? Strings.CommonFit : Strings.CommonFixed;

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
        HorizontalAlignment horizontalAlignment;
        VerticalAlignment verticalAlignment;
        Thickness compactMargin;
        Thickness expandedMargin;

        switch (positionIndex)
        {
            case 0: // Top Center
                horizontalAlignment = HorizontalAlignment.Center;
                verticalAlignment = VerticalAlignment.Top;
                compactMargin = new Thickness(0, 12, 0, 0);
                expandedMargin = new Thickness(20, 12, 20, 0);
                break;
            case 1: // Top Right
                horizontalAlignment = HorizontalAlignment.Right;
                verticalAlignment = VerticalAlignment.Top;
                compactMargin = new Thickness(0, 12, 16, 0);
                expandedMargin = new Thickness(20, 12, 16, 0);
                break;
            case 2: // Bottom Left
                horizontalAlignment = HorizontalAlignment.Left;
                verticalAlignment = VerticalAlignment.Bottom;
                compactMargin = new Thickness(16, 0, 0, 20);
                expandedMargin = new Thickness(16, 0, 20, 20);
                break;
            case 4: // Bottom Right
                horizontalAlignment = HorizontalAlignment.Right;
                verticalAlignment = VerticalAlignment.Bottom;
                compactMargin = new Thickness(0, 0, 16, 20);
                expandedMargin = new Thickness(20, 0, 16, 20);
                break;
            default: // 3 = Bottom Center
                horizontalAlignment = HorizontalAlignment.Center;
                verticalAlignment = VerticalAlignment.Bottom;
                compactMargin = new Thickness(0, 0, 0, 20);
                expandedMargin = new Thickness(20, 0, 20, 20);
                break;
        }

        LightboxControlsHud.HorizontalAlignment = horizontalAlignment;
        LightboxControlsHud.VerticalAlignment = verticalAlignment;
        LightboxControlsHud.Margin = compactMargin;

        LightboxExpandedBottomHud.HorizontalAlignment = horizontalAlignment;
        LightboxExpandedBottomHud.VerticalAlignment = verticalAlignment;
        LightboxExpandedBottomHud.Margin = expandedMargin;

        UpdateLightboxTopLeftHudPosition();
        UpdateLightboxVideoBottomClearance();
    }

    private double GetAdaptiveDialogMaxHeight() => Math.Max(420, RootGrid.ActualHeight - 64);

    private ContentDialog CreateAppDialog(
        object content,
        string? title = null,
        string? primaryButtonText = null,
        string? closeButtonText = null,
        ContentDialogButton defaultButton = ContentDialogButton.Close,
        double? maxWidth = null,
        double borderThickness = 0,
        Brush? borderBrush = null)
    {
        var dialog = new ContentDialog
        {
            Content = content,
            DefaultButton = defaultButton,
            RequestedTheme = RequestedTheme,
            XamlRoot = XamlRoot
        };

        if (title is not null) dialog.Title = title;
        if (primaryButtonText is not null) dialog.PrimaryButtonText = primaryButtonText;
        if (closeButtonText is not null) dialog.CloseButtonText = closeButtonText;

        var thickness = new Thickness(Math.Max(0, borderThickness));
        dialog.BorderThickness = thickness;
        dialog.Resources["ContentDialogBorderWidth"] = thickness;

        if (borderThickness <= 0)
        {
            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            dialog.BorderBrush = transparent;
            dialog.Resources["ContentDialogBorderBrush"] = transparent;
        }
        else if (borderBrush is not null)
        {
            dialog.BorderBrush = borderBrush;
            dialog.Resources["ContentDialogBorderBrush"] = borderBrush;
        }

        if (maxWidth.HasValue)
        {
            dialog.Resources["ContentDialogMaxWidth"] = maxWidth.Value;
        }
        dialog.Resources["ContentDialogMaxHeight"] = GetAdaptiveDialogMaxHeight();

        return dialog;
    }

    private async Task<ContentDialogResult> ShowDialogWithScrimAsync(ContentDialog dialog, bool dismissOnOutsideClick = false)
    {
        // A ContentDialog opens in its own popup root, so it doesn't inherit the page's RequestedTheme: with the app forced
        // to Light or Dark while Windows is set the other way, every dialog would come up in the system theme.
        dialog.RequestedTheme = RequestedTheme;
        DialogBackdropScrim.Visibility = Visibility.Visible;
        DialogBackdropScrim.Opacity = 1.0;

        FrameworkElement? backgroundElement = null;
        PointerEventHandler? outsideClickHandler = null;
        TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs>? openedHandler = null;
        var attachedTargets = new List<UIElement>();
        int baselinePopupCount = 0;

        if (dismissOnOutsideClick)
        {
            outsideClickHandler = (_, pointerArgs) =>
            {
                if (backgroundElement is null) return;
                // Don't dismiss the dialog if a nested popup (e.g. ComboBox dropdown) opened above the dialog's own popup(s).
                if (XamlRoot is not null && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > baselinePopupCount) return;

                var point = pointerArgs.GetCurrentPoint(backgroundElement).Position;
                if (point.X < 0 || point.Y < 0 ||
                    point.X > backgroundElement.ActualWidth ||
                    point.Y > backgroundElement.ActualHeight)
                {
                    dialog.Hide();
                }
            };
            openedHandler = (_, _) =>
            {
                backgroundElement = FindDescendantByName(dialog, "BackgroundElement") ?? dialog;
                if (XamlRoot is null) return;

                var openPopups = VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot);
                baselinePopupCount = openPopups.Count;
                foreach (var popup in openPopups)
                {
                    if (popup.Child is UIElement popupChild && !attachedTargets.Contains(popupChild))
                    {
                        popupChild.AddHandler(UIElement.PointerPressedEvent, outsideClickHandler, handledEventsToo: true);
                        attachedTargets.Add(popupChild);
                    }
                }
            };
            dialog.Opened += openedHandler;
        }

        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            if (openedHandler is not null) dialog.Opened -= openedHandler;
            if (outsideClickHandler is not null)
            {
                foreach (var target in attachedTargets)
                {
                    target.RemoveHandler(UIElement.PointerPressedEvent, outsideClickHandler);
                }
            }
            DialogBackdropScrim.Opacity = 0.0;
            DialogBackdropScrim.Visibility = Visibility.Collapsed;
        }
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && string.Equals(element.Name, name, StringComparison.Ordinal))
            {
                return element;
            }
            var found = FindDescendantByName(child, name);
            if (found is not null) return found;
        }
        return null;
    }

    private void ShowStatusToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || message == Strings.CommonReady) return;
        StatusToastPill.Margin = new Thickness(0, 0, 0, ViewModel.IsLightboxOpen ? 76 : 18);
        StatusToastText.Text = message;
        StatusToastPill.Opacity = 1.0;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void AttachWindow(Window window) => _hostWindow = window;

    public bool HasPendingDeferredEdits =>
        (_deferredLightboxVideoEdit is { HasChanges: true }) ||
        (_deferredInspectorEdit is { HasChanges: true });

    public async Task FlushPendingEditsBeforeCloseAsync()
    {
        await FlushDeferredLightboxVideoEditAsync();
        await FlushDeferredInspectorEditAsync();
    }

    public void Cleanup()
    {
        _inspectorEditDebounceTimer?.Stop();
        _inspectorEditDebounceTimer = null;
        VideoPlaybackSpeedHelper.PlaybackRateChanged -= OnVideoPlaybackRateChanged;
        FocusManager.LostFocus -= OnGlobalFocusLost;
        Clipboard.ContentChanged -= OnSystemClipboardContentChanged;
        _grabCursor?.Dispose();
        _grabbingCursor?.Dispose();
        if (_cursorModuleHandle != IntPtr.Zero)
        {
            FreeLibrary(_cursorModuleHandle);
            _cursorModuleHandle = IntPtr.Zero;
        }
        ReleaseVideoPlayerSource(InspectorVideoPlayer, disposePlayer: true);
        ReleaseVideoPlayerSource(LightboxVideoPlayer, disposePlayer: true);
        StopDiagnosticsHud();
        StopPeriodicUpdateTimer();
        _updateService.Dispose();
        ViewModel.Dispose();
    }

    private void ToggleDiagnosticsHud()
    {
        if (DiagnosticsHudOverlay.Visibility == Visibility.Visible)
        {
            StopDiagnosticsHud();
        }
        else
        {
            StartDiagnosticsHud();
        }
    }

    private void StartDiagnosticsHud()
    {
        _diagnosticsSampler ??= new ProcessDiagnosticsSampler();
        if (_diagnosticsTimer is null)
        {
            _diagnosticsTimer = DispatcherQueue.CreateTimer();
            _diagnosticsTimer.Interval = TimeSpan.FromSeconds(1);
            _diagnosticsTimer.Tick += (_, _) => RefreshDiagnosticsHud();
        }

        DiagnosticsHudOverlay.Visibility = Visibility.Visible;
        RefreshDiagnosticsHud();
        _diagnosticsTimer.Start();
    }

    private void StopDiagnosticsHud()
    {
        _diagnosticsTimer?.Stop();
        _diagnosticsTimer = null;
        _diagnosticsSampler?.Dispose();
        _diagnosticsSampler = null;
        DiagnosticsHudOverlay.Visibility = Visibility.Collapsed;
    }

    private void RefreshDiagnosticsHud()
    {
        if (_diagnosticsSampler is null || DiagnosticsHudOverlay.Visibility != Visibility.Visible) return;

        var sample = _diagnosticsSampler.Sample();
        var (visibleItems, loadedThumbnails, cachedThumbnails, cachedThumbBytes, activeThumbJobs) = ViewModel.GetDiagnosticCounts();

        DiagCpuValueText.Text = $"{sample.CpuPercent:0.0}%";
        DiagRamPrivateValueText.Text = $"{FormatMegabytes(sample.PrivateBytes)} (WS {FormatMegabytes(sample.WorkingSetBytes)})";
        DiagManagedValueText.Text = $"{FormatMegabytes(sample.ManagedHeapBytes)} (G{sample.Gen0Collections}/{sample.Gen1Collections}/{sample.Gen2Collections})";
        DiagGpuVramValueText.Text = sample.GpuVramUsageBytes is ulong usage
            ? FormatMegabytes((long)usage)
            : "N/A";
        DiagThumbsValueText.Text = activeThumbJobs > 0
            ? $"{loadedThumbnails} live · {cachedThumbnails} ({FormatMegabytes(cachedThumbBytes)}) · {activeThumbJobs} busy"
            : $"{loadedThumbnails} live · {cachedThumbnails} ({FormatMegabytes(cachedThumbBytes)})";
        DiagItemsValueText.Text = $"{visibleItems:N0} visible";
    }

    private static string FormatMegabytes(long bytes) => $"{bytes / (1024.0 * 1024.0):0.0} MB";

    private void DiagnosticsForceGcButton_Click(object sender, RoutedEventArgs args)
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        RefreshDiagnosticsHud();
    }

    private void DiagnosticsCloseButton_Click(object sender, RoutedEventArgs args) => StopDiagnosticsHud();

    private void DiagnosticsHudOverlay_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (!_isDraggingDiagnosticsHud && _resizingColumn == 0 && _resizingPanel is null)
        {
            ProtectedCursor = _grabCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        }
    }

    private void DiagnosticsHudOverlay_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (!_isDraggingDiagnosticsHud && _resizingColumn == 0 && _resizingPanel is null && !_isPanning)
        {
            ProtectedCursor = null;
        }
    }

    private void DiagnosticsHudOverlay_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(MainBodyGrid).Properties.IsLeftButtonPressed) return;
        _isDraggingDiagnosticsHud = true;
        _diagnosticsDragStartPointer = args.GetCurrentPoint(MainBodyGrid).Position;
        _diagnosticsDragStartOffset = new Point(DiagnosticsHudTransform.X, DiagnosticsHudTransform.Y);
        DiagnosticsHudOverlay.CapturePointer(args.Pointer);
        ProtectedCursor = _grabbingCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        args.Handled = true;
    }

    private void DiagnosticsHudOverlay_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_isDraggingDiagnosticsHud) return;
        Point currentPointer = args.GetCurrentPoint(MainBodyGrid).Position;
        double targetX = _diagnosticsDragStartOffset.X + (currentPointer.X - _diagnosticsDragStartPointer.X);
        double targetY = _diagnosticsDragStartOffset.Y + (currentPointer.Y - _diagnosticsDragStartPointer.Y);
        ClampDiagnosticsHudPosition(targetX, targetY);
        args.Handled = true;
    }

    private void DiagnosticsHudOverlay_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_isDraggingDiagnosticsHud) return;
        _isDraggingDiagnosticsHud = false;
        DiagnosticsHudOverlay.ReleasePointerCapture(args.Pointer);
        ProtectedCursor = _grabCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        args.Handled = true;
    }

    private void DiagnosticsHudOverlay_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (!_isDraggingDiagnosticsHud) return;
        _isDraggingDiagnosticsHud = false;
        ProtectedCursor = null;
    }

    private void ClampDiagnosticsHudPosition(double targetX, double targetY)
    {
        double bodyWidth = MainBodyGrid.ActualWidth;
        double bodyHeight = MainBodyGrid.ActualHeight;
        double hudWidth = DiagnosticsHudOverlay.ActualWidth;
        double hudHeight = DiagnosticsHudOverlay.ActualHeight;

        if (bodyWidth <= 0 || bodyHeight <= 0 || hudWidth <= 0 || hudHeight <= 0)
        {
            DiagnosticsHudTransform.X = targetX;
            DiagnosticsHudTransform.Y = targetY;
            return;
        }

        // Anchored top-right with Margin="0,10,14,0"
        double minX = Math.Min(0, -(bodyWidth - hudWidth - 20));
        double maxX = 8;
        double minY = -4;
        double maxY = Math.Max(0, bodyHeight - hudHeight - 16);

        DiagnosticsHudTransform.X = Math.Clamp(targetX, minX, maxX);
        DiagnosticsHudTransform.Y = Math.Clamp(targetY, minY, maxY);
    }

    private void OnVideoPlaybackRateChanged(double rate)
    {
        if (Math.Abs(ViewModel.Settings.VideoPlaybackRate - rate) < 0.001) return;
        ViewModel.Settings.VideoPlaybackRate = rate;
        ViewModel.PersistCurrentSettings();
    }

    private void AllMediaButton_Click(object sender, RoutedEventArgs args)
    {
        FolderTreeView.SelectedItem = null;
        ViewModel.SelectAllMedia();
    }

    private void UntaggedButton_Click(object sender, RoutedEventArgs args)
    {
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown) FolderTreeView.SelectedItem = null;
        ViewModel.SelectUntagged(combine: ctrlDown);
    }

    private void FileIssuesButton_Click(object sender, RoutedEventArgs args)
    {
        FolderTreeView.SelectedItem = null;
        ViewModel.SelectFileIssues();
    }

    private void ToggleTagSort_Click(object sender, RoutedEventArgs args) => ViewModel.ToggleTagSortOrder();
    private void ToggleSortDirection_Click(object sender, RoutedEventArgs args) => ViewModel.ToggleSortDirection();
    private void ToggleAllGroups_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.GroupedMediaItems.Count == 0) return;

        bool willExpand = !ViewModel.AnyGroupExpanded;
        double viewportHeight = GroupedMediaScrollViewer.ViewportHeight;
        if (viewportHeight <= 0) viewportHeight = 800;

        var visibleGroups = new List<(MediaGroup Group, int Index)>();
        var deferredAboveGroups = new List<MediaGroup>();

        for (int groupIndex = 0; groupIndex < ViewModel.GroupedMediaItems.Count; groupIndex++)
        {
            var group = ViewModel.GroupedMediaItems[groupIndex];
            if (group.IsExpanded == willExpand) continue;

            if (GroupedSectionsRepeater.TryGetElement(groupIndex) is FrameworkElement container)
            {
                double top = container.TransformToVisual(GroupedMediaScrollViewer).TransformPoint(new Point(0, 0)).Y;
                double bottom = top + container.ActualHeight;
                if (bottom >= -100 && top <= viewportHeight + 100)
                {
                    visibleGroups.Add((group, groupIndex));
                }
                else if (!willExpand && bottom < -100)
                {
                    deferredAboveGroups.Add(group);
                }
            }
        }

        ViewModel.ToggleAllGroupsExpanded(deferCollapseBody: true);

        if (!willExpand)
        {
            var animatedOrDeferred = new HashSet<MediaGroup>(visibleGroups.Select(entry => entry.Group));
            foreach (var aboveGroup in deferredAboveGroups) animatedOrDeferred.Add(aboveGroup);
            foreach (var group in ViewModel.GroupedMediaItems)
            {
                if (!animatedOrDeferred.Contains(group))
                {
                    group.CommitCollapsedBody();
                }
            }
        }

        int animatedCount = willExpand ? Math.Min(visibleGroups.Count, 6) : visibleGroups.Count;
        if (animatedCount == 0)
        {
            foreach (var aboveGroup in deferredAboveGroups) aboveGroup.CommitCollapsedBody();
            QueueActiveSectionDotUpdate();
            return;
        }

        int remainingAnimations = animatedCount;
        void OnGroupAnimationFinished()
        {
            remainingAnimations--;
            if (remainingAnimations > 0) return;

            foreach (var aboveGroup in deferredAboveGroups)
            {
                aboveGroup.CommitCollapsedBody();
            }
            QueueActiveSectionDotUpdate();
        }

        for (int visibleIndex = 0; visibleIndex < animatedCount; visibleIndex++)
        {
            var (group, groupIndex) = visibleGroups[visibleIndex];
            AnimateGroupExpandCollapse(group, groupIndex, expanding: willExpand, onCompleted: OnGroupAnimationFinished);
        }
    }
    private void CycleLayoutStyle_Click(object sender, RoutedEventArgs args)
    {
        ApplyLayoutChangeKeepingPosition(() =>
        {
            ViewModel.CycleLayoutStyle();
            SyncFlatGridItemSize();
        });
    }

    /// <summary>
    /// Changing the layout style swaps which grid/repeater is showing (or re-binds it), and each of them starts at the top.
    /// The first item in view is noted before the change and put back at the top edge once the new layout has been laid out,
    /// so the user stays where they were and only the style changes.
    /// </summary>
    private void ApplyLayoutChangeKeepingPosition(Action applyChange)
    {
        var anchor = FindFirstVisibleItem();
        applyChange();
        RestoreScrollAnchorAfterLayout(anchor);
    }

    private void RestoreScrollAnchorAfterLayout(MediaItemViewModel? anchor)
    {
        if (anchor is null) return;

        UpdateLayout();
        RestoreScrollAnchor(anchor);
        // Virtualized layouts only know their real extents after a pass or two, so the position is re-asserted twice more.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            UpdateLayout();
            RestoreScrollAnchor(anchor);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => RestoreScrollAnchor(anchor));
        });
    }

    private MediaItemViewModel? FindFirstVisibleItem()
    {
        if (!ViewModel.IsGrouped && !ViewModel.IsGeometryLayout)
        {
            if (MediaGridView.ItemsPanelRoot is ItemsWrapGrid wrapGrid &&
                wrapGrid.FirstVisibleIndex >= 0 && wrapGrid.FirstVisibleIndex < ViewModel.MediaItems.Count)
            {
                return ViewModel.MediaItems[wrapGrid.FirstVisibleIndex];
            }
            return null;
        }

        ScrollViewer viewer = ViewModel.IsGrouped ? GroupedMediaScrollViewer : FlatGeometryScrollViewer;
        MediaItemViewModel? best = null;
        double bestTop = double.MaxValue;
        double bestLeft = double.MaxValue;

        void Walk(DependencyObject node)
        {
            if (node is ItemsRepeater repeater && !ReferenceEquals(repeater, GroupedSectionsRepeater))
            {
                if (repeater.Visibility != Visibility.Visible || repeater.ItemsSourceView is not { } source) return;
                int childCount = VisualTreeHelper.GetChildrenCount(repeater);
                for (int childIndex = 0; childIndex < childCount; childIndex++)
                {
                    if (VisualTreeHelper.GetChild(repeater, childIndex) is not FrameworkElement element) continue;
                    int itemIndex = repeater.GetElementIndex(element);
                    if (itemIndex < 0 || source.GetAt(itemIndex) is not MediaItemViewModel item) continue;

                    var origin = element.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point(0, 0));
                    if (origin.Y + element.ActualHeight <= 1) continue;   // already scrolled out above the viewport
                    if (origin.Y < bestTop - 1 || (Math.Abs(origin.Y - bestTop) <= 1 && origin.X < bestLeft))
                    {
                        best = item;
                        bestTop = origin.Y;
                        bestLeft = origin.X;
                    }
                }
                return;
            }

            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
            {
                Walk(VisualTreeHelper.GetChild(node, index));
            }
        }

        Walk(viewer);
        return best;
    }

    private void RestoreScrollAnchor(MediaItemViewModel item)
    {
        var options = new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.0 };
        if (ViewModel.IsGrouped)
        {
            for (int groupIndex = 0; groupIndex < ViewModel.GroupedMediaItems.Count; groupIndex++)
            {
                int itemIndex = ViewModel.GroupedMediaItems[groupIndex].Items.IndexOf(item);
                if (itemIndex < 0) continue;
                var repeater = FindInnerRepeaterForGroup(groupIndex);
                if (repeater is not null &&
                    repeater.Layout is Shell.MediaGalleryLayout galleryLayout &&
                    galleryLayout.TryGetItemTop(itemIndex, out double itemTop) &&
                    GroupedMediaScrollViewer.Content is UIElement scrollContent)
                {
                    double repeaterTop = repeater.TransformToVisual(scrollContent).TransformPoint(new Point(0, 0)).Y;
                    GroupedMediaScrollViewer.ChangeView(null, Math.Max(0, repeaterTop + itemTop), null, disableAnimation: true);
                    return;
                }
                repeater?.GetOrCreateElement(itemIndex)?.StartBringIntoView(options);
                return;
            }
        }
        else if (ViewModel.IsGeometryLayout)
        {
            int itemIndex = ViewModel.MediaItems.IndexOf(item);
            if (itemIndex >= 0)
            {
                if (FlatGeometryLayout.TryGetItemTop(itemIndex, out double itemTop))
                {
                    FlatGeometryScrollViewer.ChangeView(null, Math.Max(0, itemTop), null, disableAnimation: true);
                }
                else
                {
                    FlatGeometryRepeater.GetOrCreateElement(itemIndex)?.StartBringIntoView(options);
                }
            }
        }
        else if (MediaGridView.ItemsSource is not null)
        {
            MediaGridView.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
        }
    }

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
        ViewModel.Settings.TagsSectionExpanded = _tagsSectionExpanded;
        ViewModel.PersistCurrentSettings();
        ApplyTagsPanelSizing();
    }

    private void ToggleFoldersSection_Click(object sender, RoutedEventArgs args)
    {
        _foldersSectionExpanded = !_foldersSectionExpanded;
        FolderTreeView.Visibility = _foldersSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        FoldersSectionChevron.Glyph = _foldersSectionExpanded ? "\uE70D" : "\uE76C";
        ViewModel.Settings.FoldersSectionExpanded = _foldersSectionExpanded;
        ViewModel.PersistCurrentSettings();
        ApplyFoldersPanelSizing();
    }

    private void ToggleRatingsSection_Click(object sender, RoutedEventArgs args)
    {
        _ratingsSectionExpanded = !_ratingsSectionExpanded;
        RatingsListView.Visibility = _ratingsSectionExpanded ? Visibility.Visible : Visibility.Collapsed;
        RatingsSectionChevron.Glyph = _ratingsSectionExpanded ? "\uE70D" : "\uE76C";
        ViewModel.Settings.RatingsSectionExpanded = _ratingsSectionExpanded;
        ViewModel.PersistCurrentSettings();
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
        double totalWidth = MainBodyGrid.ActualWidth;

        if (_resizingColumn == 1)
        {
            double otherSidebarWidth = RightInspectorColumn.ActualWidth;
            double maxAllowed = totalWidth > 0
                ? Math.Min(420, Math.Max(210, totalWidth - otherSidebarWidth - MinCenterPaneWidth - 12))
                : 420;
            double nextW = Math.Clamp(_columnResizeStartWidth + deltaX, 210, maxAllowed);
            LeftSidebarColumn.Width = new GridLength(nextW);
        }
        else if (_resizingColumn == 2)
        {
            double otherSidebarWidth = LeftSidebarColumn.ActualWidth;
            double maxAllowed = totalWidth > 0
                ? Math.Min(560, Math.Max(260, totalWidth - otherSidebarWidth - MinCenterPaneWidth - 12))
                : 560;
            double nextW = Math.Clamp(_columnResizeStartWidth - deltaX, 260, maxAllowed);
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
        if (LeftSidebarColumn.ActualWidth >= 210)
        {
            ViewModel.Settings.LeftSidebarWidth = Math.Clamp(LeftSidebarColumn.ActualWidth, 210, 420);
        }
        if (RightInspectorColumn.ActualWidth >= 260)
        {
            ViewModel.Settings.RightInspectorWidth = Math.Clamp(RightInspectorColumn.ActualWidth, 260, 560);
        }
        ViewModel.PersistCurrentSettings();
    }

    private void MainBodyGrid_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        double bodyWidth = args.NewSize.Width;
        LayoutTier nextTier = bodyWidth >= WideLayoutMinWidth
            ? LayoutTier.Wide
            : bodyWidth >= MediumLayoutMinWidth
                ? LayoutTier.Medium
                : LayoutTier.Compact;

        if (nextTier != _layoutTier)
        {
            _layoutTier = nextTier;
            _leftDrawerOpen = false;
            _rightDrawerOpen = false;
        }

        TitleBarAppNameText.Visibility = bodyWidth < 580 ? Visibility.Collapsed : Visibility.Visible;
        ApplyAdaptiveSidebarLayout();
        if (DiagnosticsHudOverlay.Visibility == Visibility.Visible)
        {
            ClampDiagnosticsHudPosition(DiagnosticsHudTransform.X, DiagnosticsHudTransform.Y);
        }
    }

    private void FilterToolbarGrid_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool shouldWrap = args.NewSize.Width < FilterToolbarSingleRowMinWidth;
        if (shouldWrap == _isFilterToolbarWrapped) return;
        _isFilterToolbarWrapped = shouldWrap;

        if (shouldWrap)
        {
            Grid.SetColumnSpan(MediaSearchBox, 2);
            Grid.SetRow(FilterControlsPanel, 1);
            Grid.SetColumn(FilterControlsPanel, 0);
            Grid.SetColumnSpan(FilterControlsPanel, 2);
            FilterToolbarGrid.RowSpacing = 8;
        }
        else
        {
            Grid.SetColumnSpan(MediaSearchBox, 1);
            Grid.SetRow(FilterControlsPanel, 0);
            Grid.SetColumn(FilterControlsPanel, 1);
            Grid.SetColumnSpan(FilterControlsPanel, 1);
            FilterToolbarGrid.RowSpacing = 0;
        }

        FilterControlsPanel.InvalidateMeasure();
        FilterToolbarGrid.InvalidateMeasure();
    }

    private void ToggleLeftPaneButton_Click(object sender, RoutedEventArgs args)
    {
        switch (_layoutTier)
        {
            case LayoutTier.Wide:
                if (_wideLeftVisible)
                {
                    _wideLeftVisible = false;
                }
                else
                {
                    _leftDrawerOpen = !_leftDrawerOpen;
                    if (_leftDrawerOpen) _rightDrawerOpen = false;
                }
                break;
            case LayoutTier.Medium:
                if (_mediumPinnedPane == MediumPinnedPane.Left)
                {
                    _mediumPinnedPane = MediumPinnedPane.None;
                }
                else
                {
                    _leftDrawerOpen = !_leftDrawerOpen;
                    if (_leftDrawerOpen) _rightDrawerOpen = false;
                }
                break;
            case LayoutTier.Compact:
                _leftDrawerOpen = !_leftDrawerOpen;
                if (_leftDrawerOpen) _rightDrawerOpen = false;
                break;
        }

        ApplyAdaptiveSidebarLayout();
    }

    private void ToggleRightPaneButton_Click(object sender, RoutedEventArgs args)
    {
        switch (_layoutTier)
        {
            case LayoutTier.Wide:
                if (_wideRightVisible)
                {
                    _wideRightVisible = false;
                }
                else
                {
                    _rightDrawerOpen = !_rightDrawerOpen;
                    if (_rightDrawerOpen) _leftDrawerOpen = false;
                }
                break;
            case LayoutTier.Medium:
                if (_mediumPinnedPane == MediumPinnedPane.Right)
                {
                    _mediumPinnedPane = MediumPinnedPane.None;
                }
                else
                {
                    _rightDrawerOpen = !_rightDrawerOpen;
                    if (_rightDrawerOpen) _leftDrawerOpen = false;
                }
                break;
            case LayoutTier.Compact:
                _rightDrawerOpen = !_rightDrawerOpen;
                if (_rightDrawerOpen) _leftDrawerOpen = false;
                break;
        }

        ApplyAdaptiveSidebarLayout();
    }

    private void PinLeftPaneButton_Click(object sender, RoutedEventArgs args)
    {
        if (_layoutTier == LayoutTier.Wide)
        {
            _wideLeftVisible = !_wideLeftVisible;
            _leftDrawerOpen = false;
            ApplyAdaptiveSidebarLayout();
            return;
        }

        if (_layoutTier != LayoutTier.Medium) return;
        _mediumPinnedPane = _mediumPinnedPane == MediumPinnedPane.Left
            ? MediumPinnedPane.None
            : MediumPinnedPane.Left;
        _leftDrawerOpen = false;
        _rightDrawerOpen = false;
        ApplyAdaptiveSidebarLayout();
    }

    private void PinRightPaneButton_Click(object sender, RoutedEventArgs args)
    {
        if (_layoutTier == LayoutTier.Wide)
        {
            _wideRightVisible = !_wideRightVisible;
            _rightDrawerOpen = false;
            ApplyAdaptiveSidebarLayout();
            return;
        }

        if (_layoutTier != LayoutTier.Medium) return;
        _mediumPinnedPane = _mediumPinnedPane == MediumPinnedPane.Right
            ? MediumPinnedPane.None
            : MediumPinnedPane.Right;
        _leftDrawerOpen = false;
        _rightDrawerOpen = false;
        ApplyAdaptiveSidebarLayout();
    }

    private void CloseLeftPaneButton_Click(object sender, RoutedEventArgs args) => CloseSidebarDrawers();
    private void CloseRightPaneButton_Click(object sender, RoutedEventArgs args) => CloseSidebarDrawers();
    private void SidebarDrawerScrim_Tapped(object sender, TappedRoutedEventArgs args) => CloseSidebarDrawers();

    private void CloseSidebarDrawers()
    {
        if (!_leftDrawerOpen && !_rightDrawerOpen) return;
        _leftDrawerOpen = false;
        _rightDrawerOpen = false;
        ApplyAdaptiveSidebarLayout();
    }

    private Brush ResolveSidebarBrush(bool isOverlayDrawer)
    {
        if (isOverlayDrawer)
        {
            return ActualTheme == ElementTheme.Dark
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xF5, 0x20, 0x20, 0x20))
                : new SolidColorBrush(Windows.UI.Color.FromArgb(0xFA, 0xF9, 0xF9, 0xF9));
        }

        string themeKey = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        if (Resources.ThemeDictionaries.TryGetValue(themeKey, out var dictObj) &&
            dictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue("SidePaneBackgroundBrush", out var sideResource) &&
            sideResource is Brush sideBrush)
        {
            return sideBrush;
        }

        return (Brush)Application.Current.Resources["LayerFillColorDefaultBrush"];
    }

    private void ApplyAdaptiveSidebarLayout()
    {
        double totalWidth = MainBodyGrid.ActualWidth > 0 ? MainBodyGrid.ActualWidth : 1400;
        double savedLeftWidth = Math.Clamp(ViewModel.Settings.LeftSidebarWidth, 210, 420);
        double savedRightWidth = Math.Clamp(ViewModel.Settings.RightInspectorWidth, 260, 560);

        bool leftDocked;
        bool rightDocked;
        bool leftOverlay;
        bool rightOverlay;

        switch (_layoutTier)
        {
            case LayoutTier.Wide:
                leftDocked = _wideLeftVisible;
                rightDocked = _wideRightVisible;
                leftOverlay = !leftDocked && _leftDrawerOpen;
                rightOverlay = !rightDocked && _rightDrawerOpen;
                break;
            case LayoutTier.Medium:
                leftDocked = _mediumPinnedPane == MediumPinnedPane.Left;
                rightDocked = _mediumPinnedPane == MediumPinnedPane.Right;
                leftOverlay = !leftDocked && _leftDrawerOpen;
                rightOverlay = !rightDocked && _rightDrawerOpen;
                break;
            default:
                leftDocked = false;
                rightDocked = false;
                leftOverlay = _leftDrawerOpen;
                rightOverlay = _rightDrawerOpen;
                break;
        }

        // Clamp docked sidebar widths so the center pane always keeps a usable minimum width.
        if (leftDocked && rightDocked)
        {
            double maxCombined = Math.Max(470, totalWidth - MinCenterPaneWidth - 12);
            if (savedLeftWidth + savedRightWidth > maxCombined)
            {
                double scale = maxCombined / (savedLeftWidth + savedRightWidth);
                savedLeftWidth = Math.Max(210, Math.Floor(savedLeftWidth * scale));
                savedRightWidth = Math.Max(260, Math.Floor(maxCombined - savedLeftWidth));
            }
        }
        else if (leftDocked)
        {
            savedLeftWidth = Math.Clamp(savedLeftWidth, 210, Math.Max(210, totalWidth - MinCenterPaneWidth - 6));
        }
        else if (rightDocked)
        {
            savedRightWidth = Math.Clamp(savedRightWidth, 260, Math.Max(260, totalWidth - MinCenterPaneWidth - 6));
        }

        bool canPin = _layoutTier != LayoutTier.Compact;

        // Left pane
        if (leftDocked)
        {
            LeftSidebarColumn.Width = new GridLength(savedLeftWidth);
            LeftSplitterColumn.Width = new GridLength(6);
            LeftColumnSplitter.Visibility = Visibility.Visible;

            Grid.SetColumn(LeftSidebarBorder, 0);
            Grid.SetColumnSpan(LeftSidebarBorder, 1);
            Canvas.SetZIndex(LeftSidebarBorder, 0);
            LeftSidebarBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            LeftSidebarBorder.Width = double.NaN;
            LeftSidebarBorder.Margin = new Thickness(6, 0, 0, 6);
            LeftSidebarBorder.Background = ResolveSidebarBrush(isOverlayDrawer: false);
            LeftSidebarBorder.Translation = Vector3.Zero;
            LeftSidebarBorder.Visibility = Visibility.Visible;

            LeftPaneDrawerHeader.Visibility = Visibility.Visible;
            PinLeftPaneButton.Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
            PinLeftPaneGlyph.Glyph = "\uE77A"; // Unpin
            ToolTipService.SetToolTip(PinLeftPaneButton, Strings.TooltipUnpinPane);
            CloseLeftPaneButton.Visibility = Visibility.Collapsed;
        }
        else if (leftOverlay)
        {
            LeftSidebarColumn.Width = new GridLength(0);
            LeftSplitterColumn.Width = new GridLength(0);
            LeftColumnSplitter.Visibility = Visibility.Collapsed;

            Grid.SetColumn(LeftSidebarBorder, 0);
            Grid.SetColumnSpan(LeftSidebarBorder, 5);
            Canvas.SetZIndex(LeftSidebarBorder, 25);
            LeftSidebarBorder.HorizontalAlignment = HorizontalAlignment.Left;
            LeftSidebarBorder.Width = Math.Min(savedLeftWidth, Math.Max(240, totalWidth - 48));
            LeftSidebarBorder.Margin = new Thickness(6, 0, 0, 6);
            LeftSidebarBorder.Background = ResolveSidebarBrush(isOverlayDrawer: true);
            LeftSidebarBorder.Translation = Vector3.Zero;
            LeftSidebarBorder.Visibility = Visibility.Visible;

            LeftPaneDrawerHeader.Visibility = Visibility.Visible;
            PinLeftPaneButton.Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
            PinLeftPaneGlyph.Glyph = "\uE718"; // Pin
            ToolTipService.SetToolTip(PinLeftPaneButton, Strings.TooltipPinPane);
            CloseLeftPaneButton.Visibility = Visibility.Visible;
        }
        else
        {
            LeftSidebarColumn.Width = new GridLength(0);
            LeftSplitterColumn.Width = new GridLength(0);
            LeftColumnSplitter.Visibility = Visibility.Collapsed;
            LeftSidebarBorder.Visibility = Visibility.Collapsed;
        }

        // Right pane
        if (rightDocked)
        {
            RightInspectorColumn.Width = new GridLength(savedRightWidth);
            RightSplitterColumn.Width = new GridLength(6);
            RightColumnSplitter.Visibility = Visibility.Visible;

            Grid.SetColumn(RightInspectorBorder, 4);
            Grid.SetColumnSpan(RightInspectorBorder, 1);
            Canvas.SetZIndex(RightInspectorBorder, 0);
            RightInspectorBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            RightInspectorBorder.Width = double.NaN;
            RightInspectorBorder.Margin = new Thickness(0, 0, 6, 6);
            RightInspectorBorder.Background = ResolveSidebarBrush(isOverlayDrawer: false);
            RightInspectorBorder.Translation = Vector3.Zero;
            RightInspectorBorder.Visibility = Visibility.Visible;

            RightPaneDrawerHeader.Visibility = Visibility.Visible;
            PinRightPaneButton.Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
            PinRightPaneGlyph.Glyph = "\uE77A"; // Unpin
            ToolTipService.SetToolTip(PinRightPaneButton, Strings.TooltipUnpinPane);
            CloseRightPaneButton.Visibility = Visibility.Collapsed;
        }
        else if (rightOverlay)
        {
            RightInspectorColumn.Width = new GridLength(0);
            RightSplitterColumn.Width = new GridLength(0);
            RightColumnSplitter.Visibility = Visibility.Collapsed;

            Grid.SetColumn(RightInspectorBorder, 0);
            Grid.SetColumnSpan(RightInspectorBorder, 5);
            Canvas.SetZIndex(RightInspectorBorder, 25);
            RightInspectorBorder.HorizontalAlignment = HorizontalAlignment.Right;
            RightInspectorBorder.Width = Math.Min(savedRightWidth, Math.Max(260, totalWidth - 48));
            RightInspectorBorder.Margin = new Thickness(0, 0, 6, 6);
            RightInspectorBorder.Background = ResolveSidebarBrush(isOverlayDrawer: true);
            RightInspectorBorder.Translation = Vector3.Zero;
            RightInspectorBorder.Visibility = Visibility.Visible;

            RightPaneDrawerHeader.Visibility = Visibility.Visible;
            PinRightPaneButton.Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
            PinRightPaneGlyph.Glyph = "\uE718"; // Pin
            ToolTipService.SetToolTip(PinRightPaneButton, Strings.TooltipPinPane);
            CloseRightPaneButton.Visibility = Visibility.Visible;
        }
        else
        {
            RightInspectorColumn.Width = new GridLength(0);
            RightSplitterColumn.Width = new GridLength(0);
            RightColumnSplitter.Visibility = Visibility.Collapsed;
            RightInspectorBorder.Visibility = Visibility.Collapsed;
        }

        CenterPaneBorder.Margin = new Thickness(leftDocked ? 0 : 6, 0, rightDocked ? 0 : 6, 6);
        SidebarDrawerScrim.Visibility = (leftOverlay || rightOverlay) ? Visibility.Visible : Visibility.Collapsed;
        LeftSidebarEdgeTab.Visibility = (!leftDocked && !leftOverlay) ? Visibility.Visible : Visibility.Collapsed;
        RightSidebarEdgeTab.Visibility = (!rightDocked && !rightOverlay) ? Visibility.Visible : Visibility.Collapsed;
        _refreshAppearancePanelPills?.Invoke();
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
    private async void RescanButton_Click(object sender, RoutedEventArgs args) => await ViewModel.RescanAllAsync(forceRefresh: true);
    private async void UndoButton_Click(object sender, RoutedEventArgs args) => await ViewModel.UndoAsync();
    private async void RedoButton_Click(object sender, RoutedEventArgs args) => await ViewModel.RedoAsync();

    private async void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        bool inTextInput = focused is TextBox or AutoSuggestBox;
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        bool modalOpen = DialogBackdropScrim.Visibility == Visibility.Visible;

        if (args.Key == VirtualKey.Escape && _isLightboxTagsFlyoutOpen)
        {
            args.Handled = true;
            LightboxAddTagFlyout.Hide();
            LightboxTagsFlyout.Hide();
            return;
        }

        if (ViewModel.IsLightboxOpen && !modalOpen && !_isLightboxRatingFlyoutOpen && !_isLightboxTagsFlyoutOpen && !ctrlDown && !altDown)
        {
            switch (args.Key)
            {
                case VirtualKey.Space:
                    args.Handled = true;
                    if (args.KeyStatus.RepeatCount <= 1 && ViewModel.LightboxItem is { IsVideo: true } videoItem)
                    {
                        if (LightboxVideoPlayer.Visibility == Visibility.Visible && LightboxVideoPlayer.MediaPlayer is { } player)
                        {
                            if (player.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing)
                            {
                                player.Pause();
                            }
                            else
                            {
                                player.Play();
                            }
                        }
                        else if (LightboxVideoReplayOverlay.Visibility == Visibility.Visible)
                        {
                            StartLightboxVideoPlayback(videoItem);
                        }
                    }
                    return;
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
                case VirtualKey.T:
                    args.Handled = true;
                    OpenLightboxTagsFlyout();
                    return;
                case VirtualKey.I:
                    args.Handled = true;
                    if (args.KeyStatus.RepeatCount <= 1 && ViewModel.LightboxItem is { } propertiesTarget)
                    {
                        ShowFilePropertiesDialog(propertiesTarget.FilePath);
                    }
                    return;
                case VirtualKey.F2:
                    args.Handled = true;
                    if (args.KeyStatus.RepeatCount <= 1 && ViewModel.LightboxItem is { } renameTarget)
                    {
                        if (ViewModel.IsWriting)
                        {
                            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
                            return;
                        }
                        await FlushDeferredLightboxVideoEditAsync();
                        await ShowRenameDialogForItemsAsync(new[] { renameTarget }, renameTarget);
                    }
                    return;
                case VirtualKey.Delete:
                    args.Handled = true;
                    if (ViewModel.LightboxItem is { } lightboxTarget && !ViewModel.IsWriting)
                    {
                        // Discard any deferred metadata edits for the video we're about to recycle.
                        if (_deferredLightboxVideoEdit is not null &&
                            ReferenceEquals(_deferredLightboxVideoEdit.Item, lightboxTarget))
                        {
                            _deferredLightboxVideoEdit = null;
                        }
                        ViewModel.DeleteFilesToRecycleBin(new[] { lightboxTarget });
                        if (ViewModel.IsLightboxOpen)
                        {
                            DispatcherQueue.TryEnqueue(() => FocusActiveLightboxCloseButton());
                        }
                    }
                    else if (ViewModel.IsWriting)
                    {
                        ShowStatusToast(Strings.StatusStillSavingPreviousChange);
                    }
                    return;
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0:
                    args.Handled = true;
                    await ApplyLightboxRatingAsync(0);
                    return;
                case VirtualKey.Number1:
                case VirtualKey.NumberPad1:
                    args.Handled = true;
                    await ApplyLightboxRatingAsync(1);
                    return;
                case VirtualKey.Number2:
                case VirtualKey.NumberPad2:
                    args.Handled = true;
                    await ApplyLightboxRatingAsync(2);
                    return;
                case VirtualKey.Number3:
                case VirtualKey.NumberPad3:
                    args.Handled = true;
                    await ApplyLightboxRatingAsync(3);
                    return;
                case VirtualKey.Number4:
                case VirtualKey.NumberPad4:
                    args.Handled = true;
                    await ApplyLightboxRatingAsync(4);
                    return;
                case VirtualKey.Number5:
                case VirtualKey.NumberPad5:
                    args.Handled = true;
                    await ApplyLightboxRatingAsync(5);
                    return;
            }
        }

        if (args.Key == VirtualKey.Escape && AppearanceFlyoutBackdrop.Visibility == Visibility.Visible)
        {
            args.Handled = true;
            CloseAppearancePanel();
            return;
        }

        if (args.Key == VirtualKey.Escape && (_leftDrawerOpen || _rightDrawerOpen))
        {
            args.Handled = true;
            CloseSidebarDrawers();
            return;
        }

        // Handle Ctrl+A / Ctrl+Z / Ctrl+Y without attaching KeyboardAccelerators to RootGrid (which triggers phantom tooltips)
        if (ctrlDown && !inTextInput && !modalOpen)
        {
            if (args.Key == VirtualKey.A)
            {
                args.Handled = true;
                SelectAllVisibleMedia();
                return;
            }
            else if (args.Key == VirtualKey.Z)
            {
                // Ctrl+Shift+Z is the other common spelling of Redo (Ctrl+Y); plain Ctrl+Z is Undo.
                bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
                args.Handled = true;
                await FlushDeferredLightboxVideoEditAsync();
                await FlushDeferredInspectorEditAsync();
                if (shiftDown) await ViewModel.RedoAsync();
                else await ViewModel.UndoAsync();
                return;
            }
            else if (args.Key == VirtualKey.Y)
            {
                args.Handled = true;
                await FlushDeferredLightboxVideoEditAsync();
                await FlushDeferredInspectorEditAsync();
                await ViewModel.RedoAsync();
                return;
            }
            else if (args.Key == VirtualKey.C && !ViewModel.IsLightboxOpen && ViewModel.SelectedMediaItems.Count > 0)
            {
                args.Handled = true;
                CopyOrCutFilesToClipboard(ViewModel.SelectedMediaItems.ToList(), isCut: false);
                return;
            }
            else if (args.Key == VirtualKey.X && !ViewModel.IsLightboxOpen && ViewModel.SelectedMediaItems.Count > 0)
            {
                args.Handled = true;
                CopyOrCutFilesToClipboard(ViewModel.SelectedMediaItems.ToList(), isCut: true);
                return;
            }
            else if (args.Key == VirtualKey.V && !ViewModel.IsLightboxOpen)
            {
                args.Handled = true;
                if (ViewModel.ViewMode == LibraryViewMode.Folder && !string.IsNullOrWhiteSpace(ViewModel.ActiveFolderPath))
                {
                    await PasteClipboardFilesIntoFolderAsync(ViewModel.ActiveFolderPath);
                }
                else
                {
                    ShowStatusToast(Strings.StatusSelectFolderToPaste);
                }
                return;
            }
        }

        // Main-window quick metadata shortcuts (T for Tags, 0-5 for Rating) on single or multi-selection,
        // active whenever no text input, modal dialog, or flyout is taking input.
        if (!ViewModel.IsLightboxOpen && !modalOpen && !inTextInput && !ctrlDown && !altDown &&
            AppearanceFlyoutBackdrop.Visibility != Visibility.Visible && ViewModel.SelectedMediaItems.Count > 0)
        {
            switch (args.Key)
            {
                case VirtualKey.T:
                    args.Handled = true;
                    if (ViewModel.IsWriting)
                    {
                        ShowStatusToast(Strings.StatusStillSavingPreviousChange);
                        return;
                    }
                    await ShowTagsPickerDialogAsync(ViewModel.SelectedMediaItems.ToList());
                    return;
                case VirtualKey.I:
                    args.Handled = true;
                    if (args.KeyStatus.RepeatCount <= 1)
                    {
                        ShowPropertiesForItems(ViewModel.SelectedMediaItems.ToList());
                    }
                    return;
                case VirtualKey.F2:
                    args.Handled = true;
                    if (args.KeyStatus.RepeatCount <= 1)
                    {
                        if (ViewModel.IsWriting)
                        {
                            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
                            return;
                        }
                        var renameTargets = ViewModel.SelectedMediaItems.ToList();
                        if (renameTargets.Count > 0)
                        {
                            var primaryTarget = ResolveF2RenamePrimaryTarget(renameTargets);
                            await ShowRenameDialogForItemsAsync(renameTargets, primaryTarget);
                        }
                    }
                    return;
                case VirtualKey.Delete:
                    args.Handled = true;
                    if (ViewModel.IsWriting)
                    {
                        ShowStatusToast(Strings.StatusStillSavingPreviousChange);
                        return;
                    }
                    ViewModel.DeleteFilesToRecycleBin(ViewModel.SelectedMediaItems.ToList());
                    return;
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0:
                    args.Handled = true;
                    await ApplySelectionRatingFromShortcutAsync(0);
                    return;
                case VirtualKey.Number1:
                case VirtualKey.NumberPad1:
                    args.Handled = true;
                    await ApplySelectionRatingFromShortcutAsync(1);
                    return;
                case VirtualKey.Number2:
                case VirtualKey.NumberPad2:
                    args.Handled = true;
                    await ApplySelectionRatingFromShortcutAsync(2);
                    return;
                case VirtualKey.Number3:
                case VirtualKey.NumberPad3:
                    args.Handled = true;
                    await ApplySelectionRatingFromShortcutAsync(3);
                    return;
                case VirtualKey.Number4:
                case VirtualKey.NumberPad4:
                    args.Handled = true;
                    await ApplySelectionRatingFromShortcutAsync(4);
                    return;
                case VirtualKey.Number5:
                case VirtualKey.NumberPad5:
                    args.Handled = true;
                    await ApplySelectionRatingFromShortcutAsync(5);
                    return;
            }
        }

        // Center-panel keyboard navigation (Left/Right/Up/Down + Enter to open). Not while the lightbox is up: the grid is
        // hidden behind it, so Enter would open the file again (or launch the default app) instead of activating the
        // focused lightbox button, and the arrow keys would move a selection nobody can see.
        bool inOtherControl = focused is TextBox or AutoSuggestBox or ComboBox or ComboBoxItem or TreeViewItem or ListViewItem;
        if (!ctrlDown && !inOtherControl && !ViewModel.IsLightboxOpen && ViewModel.PrimarySelectedItem is { } selectedItem)
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                if (ViewModel.SelectedMediaItems.Count > 1 && ViewModel.Settings.OpenInAppViewerOnDoubleClick)
                {
                    OpenLightboxViewer(selectedItem, ViewModel.SelectedMediaItems.ToList());
                }
                else
                {
                    OpenMediaAccordingToSetting(selectedItem);
                }
                return;
            }

            if (ViewModel.UsesRepeaterSelection &&
                args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                if (ViewModel.IsGrouped)
                {
                    NavigateGroupedSelection(args.Key);
                }
                else
                {
                    NavigateFlatGeometrySelection(args.Key);
                }
            }
        }
    }

    private void SelectAllVisibleMedia()
    {
        if (!ViewModel.HasRoots) return;

        if (!ViewModel.UsesRepeaterSelection)
        {
            if (ViewModel.MediaItems.Count == 0) return;
            MediaGridView.SelectAll();
            return;
        }

        var ordered = ViewModel.GetActiveDisplayOrder();
        if (ordered.Count == 0) return;

        var seen = new HashSet<MediaItemViewModel>();
        var uniqueItems = new List<MediaItemViewModel>(ordered.Count);
        foreach (var item in ordered)
        {
            if (seen.Add(item))
            {
                uniqueItems.Add(item);
            }
        }

        if (uniqueItems.Count == 0) return;
        _selectionAnchorItem = uniqueItems[0];
        ApplyGroupedSelection(uniqueItems);
    }

    private void ClearMediaSelection()
    {
        _selectionAnchorItem = null;
        if (!ViewModel.UsesRepeaterSelection)
        {
            if (MediaGridView.SelectedItems.Count > 0)
            {
                MediaGridView.SelectedItems.Clear();
            }
            else if (ViewModel.HasSelection)
            {
                ViewModel.UpdateSelection([]);
                UpdateInspectorPreview();
            }
        }
        else
        {
            ApplyGroupedSelection([]);
        }
    }

    private void CenterGridEmptySpace_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (_suppressNextEmptySpaceTap)
        {
            _suppressNextEmptySpaceTap = false;
            return;
        }
        if (!ViewModel.HasSelection) return;
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrlDown || shiftDown) return;

        var stopAt = sender as DependencyObject;
        var current = args.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is GridViewItem or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or Microsoft.UI.Xaml.Controls.Primitives.ScrollBar ||
                current is FrameworkElement { Tag: MediaItemViewModel })
            {
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        ClearMediaSelection();
    }

    private void CenterGridEmptySpace_RightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen) return;

        var stopAt = sender as DependencyObject;
        var current = args.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is GridViewItem
                or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase
                or Microsoft.UI.Xaml.Controls.Primitives.ScrollBar
                or TextBox
                or FrameworkElement { Tag: MediaItemViewModel })
            {
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        if (sender is not UIElement hostElement) return;
        args.Handled = true;

        var flyout = new MenuFlyout();

        var singleActiveFolder = ViewModel.ActiveFolderPath;
        bool canPasteHere = !string.IsNullOrWhiteSpace(singleActiveFolder) && ShellFileOperationHelper.HasClipboardFiles();
        var pasteItem = new MenuFlyoutItem
        {
            Text = Strings.ContextPaste,
            Icon = new FontIcon { Glyph = "\uE77F" },
            IsEnabled = canPasteHere
        };
        pasteItem.Click += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(singleActiveFolder))
            {
                await PasteClipboardFilesIntoFolderAsync(singleActiveFolder);
            }
        };
        flyout.Items.Add(pasteItem);

        var selectAllItem = new MenuFlyoutItem
        {
            Text = Strings.ContextSelectAll,
            Icon = new FontIcon { Glyph = "\uE8B3" },
            IsEnabled = ViewModel.MediaItems.Count > 0
        };
        selectAllItem.Click += (_, _) => SelectAllVisibleMedia();
        flyout.Items.Add(selectAllItem);

        var refreshItem = new MenuFlyoutItem
        {
            Text = Strings.ContextRefresh,
            Icon = new FontIcon { Glyph = "\uE72C" },
            IsEnabled = ViewModel.IsNotScanning
        };
        refreshItem.Click += async (_, _) => await ViewModel.RescanAllAsync();
        flyout.Items.Add(refreshItem);

        if (!string.IsNullOrWhiteSpace(singleActiveFolder))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var openExplorerItem = new MenuFlyoutItem
            {
                Text = Strings.ContextOpenFolderInExplorer,
                Icon = new FontIcon { Glyph = "\uE838" }
            };
            openExplorerItem.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{singleActiveFolder}\"") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Warn("Explorer", $"Failed to open folder in Explorer: {ex.Message}");
                }
            };
            flyout.Items.Add(openExplorerItem);
        }

        flyout.ShowAt(hostElement, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = args.GetPosition(hostElement)
        });
    }

    // Marquee (rubber-band) drag selection across all center media layouts (Card, Tile, Justified, Masonry, Grouped)
    private bool _marqueePending;
    private bool _marqueeActive;
    private bool _suppressNextEmptySpaceTap;
    private uint _marqueePointerId;
    private FrameworkElement? _marqueeViewport;
    private ScrollViewer? _marqueeScrollViewer;
    private Windows.Foundation.Point _marqueeAnchorViewportPoint;
    private double _marqueeAnchorContentX;
    private double _marqueeAnchorContentY;
    private Windows.Foundation.Point _marqueeCurrentViewportPoint;
    private bool _marqueeIsCtrlMode;
    private bool _marqueeIsShiftMode;
    private HashSet<MediaItemViewModel> _marqueeInitialSelection = [];
    private readonly Dictionary<MediaItemViewModel, Windows.Foundation.Rect> _marqueeSeenBounds = [];
    private DispatcherTimer? _marqueeAutoScrollTimer;
    private const double MarqueeDragThreshold = 5.0;
    private const double MarqueeAutoScrollEdgeZone = 40.0;

    private (FrameworkElement? Viewport, ScrollViewer? ScrollViewer) GetActiveCenterMediaViewport()
    {
        if (ViewModel.IsFlatUniformGridVisible)
        {
            return (MediaGridView, CardGridScrollViewer());
        }
        if (ViewModel.IsFlatGeometryGridVisible)
        {
            return (FlatGeometryScrollViewer, FlatGeometryScrollViewer);
        }
        if (ViewModel.IsGroupedGridVisible)
        {
            return (GroupedMediaScrollViewer, GroupedMediaScrollViewer);
        }
        return (null, null);
    }

    private void CenterPaneGrid_MarqueePointerPressed(object sender, PointerRoutedEventArgs args)
    {
        // Any trailing Tapped from a prior marquee release would already have fired before a new PointerPressed.
        _suppressNextEmptySpaceTap = false;

        if (ViewModel.IsLightboxOpen || args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            return;
        }

        var (viewport, scrollViewer) = GetActiveCenterMediaViewport();
        if (viewport is null || viewport.Visibility != Visibility.Visible)
        {
            return;
        }

        var pointerPoint = args.GetCurrentPoint(viewport);
        if (!pointerPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Only start marquee when pressing on empty space inside the active media viewport (never on tiles, buttons, or scrollbars).
        bool insideViewport = false;
        var current = args.OriginalSource as DependencyObject;
        while (current is not null)
        {
            if (ReferenceEquals(current, viewport))
            {
                insideViewport = true;
                break;
            }
            if (current is GridViewItem
                or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase
                or Microsoft.UI.Xaml.Controls.Primitives.ScrollBar
                or TextBox
                or FrameworkElement { Tag: MediaItemViewModel })
            {
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        if (!insideViewport)
        {
            return;
        }

        _marqueePending = true;
        _marqueeActive = false;
        _marqueePointerId = args.Pointer.PointerId;
        _marqueeViewport = viewport;
        _marqueeScrollViewer = scrollViewer;
        _marqueeAnchorViewportPoint = pointerPoint.Position;
        _marqueeAnchorContentX = pointerPoint.Position.X;
        _marqueeAnchorContentY = pointerPoint.Position.Y + (scrollViewer?.VerticalOffset ?? 0);
        _marqueeCurrentViewportPoint = pointerPoint.Position;
        _marqueeIsCtrlMode = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        _marqueeIsShiftMode = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        _marqueeInitialSelection = ViewModel.SelectedMediaItems.ToHashSet();
        _marqueeSeenBounds.Clear();
    }

    private void CenterPaneGrid_MarqueePointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_marqueePending || args.Pointer.PointerId != _marqueePointerId || _marqueeViewport is null)
        {
            return;
        }

        var pointerPoint = args.GetCurrentPoint(_marqueeViewport);
        if (!pointerPoint.Properties.IsLeftButtonPressed)
        {
            EndMarqueeSelection(args.Pointer);
            return;
        }

        var currentPosition = pointerPoint.Position;
        if (!_marqueeActive)
        {
            double deltaX = Math.Abs(currentPosition.X - _marqueeAnchorViewportPoint.X);
            double deltaY = Math.Abs(currentPosition.Y - _marqueeAnchorViewportPoint.Y);
            if (deltaX < MarqueeDragThreshold && deltaY < MarqueeDragThreshold)
            {
                return;
            }

            _marqueeActive = true;
            CenterPaneGrid.CapturePointer(args.Pointer);
            MarqueeSelectionCanvas.Visibility = Visibility.Visible;
            StartMarqueeAutoScrollTimer();
        }

        args.Handled = true;
        _marqueeCurrentViewportPoint = currentPosition;
        UpdateMarqueeVisualAndSelection();
    }

    private void CenterPaneGrid_MarqueePointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_marqueePending || args.Pointer.PointerId != _marqueePointerId)
        {
            return;
        }

        bool wasActive = _marqueeActive;
        EndMarqueeSelection(args.Pointer);
        if (wasActive)
        {
            _suppressNextEmptySpaceTap = true;
            args.Handled = true;
        }
    }

    private void CenterPaneGrid_MarqueePointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_marqueePending && args.Pointer.PointerId == _marqueePointerId)
        {
            EndMarqueeSelection(null);
        }
    }

    private void EndMarqueeSelection(Pointer? pointer)
    {
        if (pointer is not null && _marqueeActive)
        {
            CenterPaneGrid.ReleasePointerCapture(pointer);
        }

        _marqueePending = false;
        _marqueeActive = false;
        _marqueeViewport = null;
        _marqueeScrollViewer = null;
        _marqueeInitialSelection.Clear();
        _marqueeSeenBounds.Clear();
        MarqueeSelectionCanvas.Visibility = Visibility.Collapsed;
        _marqueeAutoScrollTimer?.Stop();
    }

    private void StartMarqueeAutoScrollTimer()
    {
        if (_marqueeAutoScrollTimer is null)
        {
            _marqueeAutoScrollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _marqueeAutoScrollTimer.Tick += MarqueeAutoScrollTimer_Tick;
        }
        _marqueeAutoScrollTimer.Start();
    }

    private void MarqueeAutoScrollTimer_Tick(object? sender, object args)
    {
        if (!_marqueeActive || _marqueeViewport is null || _marqueeScrollViewer is null)
        {
            _marqueeAutoScrollTimer?.Stop();
            return;
        }

        double viewportHeight = _marqueeViewport.ActualHeight;
        double pointerY = _marqueeCurrentViewportPoint.Y;
        double currentOffset = _marqueeScrollViewer.VerticalOffset;
        double scrollableHeight = _marqueeScrollViewer.ScrollableHeight;
        double scrollDelta = 0;

        if (pointerY < MarqueeAutoScrollEdgeZone && currentOffset > 0)
        {
            double intensity = Math.Clamp((MarqueeAutoScrollEdgeZone - pointerY) / MarqueeAutoScrollEdgeZone, 0.15, 2.5);
            scrollDelta = -intensity * 18.0;
        }
        else if (pointerY > viewportHeight - MarqueeAutoScrollEdgeZone && currentOffset < scrollableHeight)
        {
            double intensity = Math.Clamp((pointerY - (viewportHeight - MarqueeAutoScrollEdgeZone)) / MarqueeAutoScrollEdgeZone, 0.15, 2.5);
            scrollDelta = intensity * 18.0;
        }

        if (Math.Abs(scrollDelta) > 0.01)
        {
            double nextOffset = Math.Clamp(currentOffset + scrollDelta, 0, scrollableHeight);
            _marqueeScrollViewer.ChangeView(null, nextOffset, null, disableAnimation: true);
            UpdateMarqueeVisualAndSelection();
        }
    }

    private void UpdateMarqueeVisualAndSelection()
    {
        if (!_marqueeActive || _marqueeViewport is null)
        {
            return;
        }

        double viewportWidth = _marqueeViewport.ActualWidth;
        double viewportHeight = _marqueeViewport.ActualHeight;
        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        double scrollY = _marqueeScrollViewer?.VerticalOffset ?? 0;
        double anchorViewportY = _marqueeAnchorContentY - scrollY;
        double clampedCurrentX = Math.Clamp(_marqueeCurrentViewportPoint.X, 0, viewportWidth);
        double clampedCurrentY = Math.Clamp(_marqueeCurrentViewportPoint.Y, 0, viewportHeight);

        double visualLeft = Math.Clamp(Math.Min(_marqueeAnchorContentX, clampedCurrentX), 0, viewportWidth);
        double visualRight = Math.Clamp(Math.Max(_marqueeAnchorContentX, clampedCurrentX), 0, viewportWidth);
        double visualTop = Math.Clamp(Math.Min(anchorViewportY, clampedCurrentY), 0, viewportHeight);
        double visualBottom = Math.Clamp(Math.Max(anchorViewportY, clampedCurrentY), 0, viewportHeight);

        Canvas.SetLeft(MarqueeSelectionBox, visualLeft);
        Canvas.SetTop(MarqueeSelectionBox, visualTop);
        MarqueeSelectionBox.Width = Math.Max(1, visualRight - visualLeft);
        MarqueeSelectionBox.Height = Math.Max(1, visualBottom - visualTop);

        double currentContentY = _marqueeCurrentViewportPoint.Y + scrollY;
        double contentMinX = Math.Min(_marqueeAnchorContentX, _marqueeCurrentViewportPoint.X);
        double contentMaxX = Math.Max(_marqueeAnchorContentX, _marqueeCurrentViewportPoint.X);
        double contentMinY = Math.Min(_marqueeAnchorContentY, currentContentY);
        double contentMaxY = Math.Max(_marqueeAnchorContentY, currentContentY);

        CollectRealizedTileBounds(_marqueeViewport, scrollY);

        var intersected = new HashSet<MediaItemViewModel>();
        foreach (var entry in _marqueeSeenBounds)
        {
            var rect = entry.Value;
            if (rect.Left < contentMaxX && rect.Right > contentMinX && rect.Top < contentMaxY && rect.Bottom > contentMinY)
            {
                intersected.Add(entry.Key);
            }
        }

        HashSet<MediaItemViewModel> desiredSet;
        if (_marqueeIsCtrlMode)
        {
            desiredSet = new HashSet<MediaItemViewModel>(_marqueeInitialSelection);
            desiredSet.SymmetricExceptWith(intersected);
        }
        else if (_marqueeIsShiftMode)
        {
            desiredSet = new HashSet<MediaItemViewModel>(_marqueeInitialSelection);
            desiredSet.UnionWith(intersected);
        }
        else
        {
            desiredSet = intersected;
        }

        ApplyMarqueeSelectionIfChanged(desiredSet);
    }

    private void CollectRealizedTileBounds(FrameworkElement viewport, double scrollY)
    {
        if (ViewModel.IsFlatUniformGridVisible)
        {
            if (MediaGridView.ItemsPanelRoot is null)
            {
                return;
            }
            int childCount = VisualTreeHelper.GetChildrenCount(MediaGridView.ItemsPanelRoot);
            for (int childIndex = 0; childIndex < childCount; childIndex++)
            {
                if (VisualTreeHelper.GetChild(MediaGridView.ItemsPanelRoot, childIndex) is GridViewItem { Content: MediaItemViewModel item } tileContainer
                    && tileContainer.ActualWidth > 0 && tileContainer.ActualHeight > 0)
                {
                    RecordMarqueeTileBounds(item, tileContainer, viewport, scrollY);
                }
            }
        }
        else if (ViewModel.IsFlatGeometryGridVisible)
        {
            CollectRepeaterTileBounds(FlatGeometryRepeater, viewport, scrollY);
        }
        else if (ViewModel.IsGroupedGridVisible)
        {
            int sectionCount = VisualTreeHelper.GetChildrenCount(GroupedSectionsRepeater);
            for (int sectionIndex = 0; sectionIndex < sectionCount; sectionIndex++)
            {
                if (VisualTreeHelper.GetChild(GroupedSectionsRepeater, sectionIndex) is DependencyObject sectionRoot)
                {
                    CollectGroupedSectionTileBounds(sectionRoot, viewport, scrollY);
                }
            }
        }
    }

    private void CollectGroupedSectionTileBounds(DependencyObject parent, FrameworkElement viewport, double scrollY)
    {
        int childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (int childIndex = 0; childIndex < childCount; childIndex++)
        {
            var child = VisualTreeHelper.GetChild(parent, childIndex);
            if (child is ItemsRepeater repeater)
            {
                if (repeater.Visibility == Visibility.Visible)
                {
                    CollectRepeaterTileBounds(repeater, viewport, scrollY);
                }
            }
            else if (child is FrameworkElement { Visibility: Visibility.Visible })
            {
                CollectGroupedSectionTileBounds(child, viewport, scrollY);
            }
        }
    }

    private void CollectRepeaterTileBounds(ItemsRepeater repeater, FrameworkElement viewport, double scrollY)
    {
        int childCount = VisualTreeHelper.GetChildrenCount(repeater);
        for (int childIndex = 0; childIndex < childCount; childIndex++)
        {
            if (VisualTreeHelper.GetChild(repeater, childIndex) is FrameworkElement { Tag: MediaItemViewModel item } tileElement
                && tileElement.ActualWidth > 0 && tileElement.ActualHeight > 0)
            {
                RecordMarqueeTileBounds(item, tileElement, viewport, scrollY);
            }
        }
    }

    private void RecordMarqueeTileBounds(MediaItemViewModel item, FrameworkElement tileElement, FrameworkElement viewport, double scrollY)
    {
        try
        {
            var origin = tileElement.TransformToVisual(viewport).TransformPoint(new Windows.Foundation.Point(0, 0));
            _marqueeSeenBounds[item] = new Windows.Foundation.Rect(origin.X, origin.Y + scrollY, tileElement.ActualWidth, tileElement.ActualHeight);
        }
        catch (ArgumentException)
        {
            // Tile is being recycled or detached.
        }
    }

    private void ApplyMarqueeSelectionIfChanged(HashSet<MediaItemViewModel> desiredSet)
    {
        if (desiredSet.Count == ViewModel.SelectedMediaItems.Count && desiredSet.SetEquals(ViewModel.SelectedMediaItems))
        {
            return;
        }

        if (!ViewModel.UsesRepeaterSelection)
        {
            if (MediaGridView.ItemsSource is null)
            {
                return;
            }

            _syncingFlatItemsSources = true;
            try
            {
                var currentSelected = MediaGridView.SelectedItems.OfType<MediaItemViewModel>().ToList();
                foreach (var existingItem in currentSelected)
                {
                    if (!desiredSet.Contains(existingItem))
                    {
                        MediaGridView.SelectedItems.Remove(existingItem);
                    }
                }

                var currentSet = currentSelected.ToHashSet();
                foreach (var targetItem in desiredSet)
                {
                    if (!currentSet.Contains(targetItem))
                    {
                        MediaGridView.SelectedItems.Add(targetItem);
                    }
                }
            }
            finally
            {
                _syncingFlatItemsSources = false;
            }

            SyncSelectionFromGrid(MediaGridView);
        }
        else
        {
            var orderedSelection = ViewModel.OrderInActiveDisplayOrder(desiredSet.ToList()).ToList();
            ApplyGroupedSelection(orderedSelection);
        }
    }

    private async Task<bool> ConfirmLargeBatchEditAsync(IReadOnlyList<MediaItemViewModel> targets, string actionSummary)
    {
        if (targets.Count < LargeBatchConfirmThreshold) return true;

        int cloudOnlyCount = targets.Count(item => item.IsCloudOnly);
        string cloudNote = cloudOnlyCount > 0
            ? $"\n\nNote: {cloudOnlyCount:N0} of these files are OneDrive online-only and will be downloaded to write metadata."
            : string.Empty;

        var dialog = CreateAppDialog(
            title: Strings.Format(Strings.DialogBatchApplyTitleFormat, targets.Count),
            content: Strings.Format(Strings.DialogBatchApplyContentFormat, actionSummary, targets.Count, cloudNote),
            primaryButtonText: Strings.CommonApply,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Close);

        return await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<bool> ConfirmFragmentedMp4WriteAsync(IReadOnlyList<MediaItemViewModel> fragmentedTargets)
    {
        bool hasFfmpeg = TagShelf.Core.Metadata.MediaFileHealthService.FindFfmpegPath() is not null;
        bool isSingle = fragmentedTargets.Count == 1;
        string title = isSingle
            ? Strings.FragmentedMp4TitleSingle
            : Strings.Format(Strings.FragmentedMp4TitleFormat, fragmentedTargets.Count);

        if (hasFfmpeg)
        {
            string message = isSingle
                ? Strings.Format(Strings.FragmentedMp4MessageSingleFormat, fragmentedTargets[0].FileName, Strings.FragmentedMp4ConvertSingle)
                : Strings.Format(Strings.FragmentedMp4MessageMultipleFormat, fragmentedTargets.Count, Strings.FragmentedMp4ConvertMultiple);

            var dialog = CreateAppDialog(
                title: title,
                content: message,
                primaryButtonText: Strings.FragmentedMp4ConvertAndSaveButton,
                closeButtonText: Strings.CommonCancel,
                defaultButton: ContentDialogButton.Primary);
            dialog.SecondaryButtonText = Strings.FragmentedMp4SaveViaXmpButton;

            var result = await ShowDialogWithScrimAsync(dialog);
            if (result == ContentDialogResult.Primary)
            {
                var (convertedCount, failures) = await ViewModel.RemuxFragmentedMp4sAsync(fragmentedTargets);
                if (failures.Count > 0)
                {
                    ViewModel.StatusMessage = Strings.Format(Strings.StatusConvertedMp4SummaryFormat, convertedCount, fragmentedTargets.Count, failures.Count, failures[0].Error);
                }
                return true;
            }

            return result == ContentDialogResult.Secondary;
        }
        else
        {
            string message = isSingle
                ? Strings.Format(Strings.FragmentedMp4MessageSingleFormat, fragmentedTargets[0].FileName, Strings.FragmentedMp4InstallFfmpegSingle)
                : Strings.Format(Strings.FragmentedMp4MessageMultipleFormat, fragmentedTargets.Count, Strings.FragmentedMp4InstallFfmpegMultiple);

            var dialog = CreateAppDialog(
                title: title,
                content: message,
                primaryButtonText: Strings.FragmentedMp4SaveViaXmpButton,
                closeButtonText: Strings.CommonCancel,
                defaultButton: ContentDialogButton.Primary);

            return await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary;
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
        var galleryLayout = currentRepeater?.Layout as MediaGalleryLayout;
        int cols = galleryLayout is null ? GetExactColumnCount(currentRepeater) : 1;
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
                if (galleryLayout is not null)
                {
                    targetItemIdx = galleryLayout.FindVerticalNeighborIndex(itemIdx, moveDown: false);
                    if (targetItemIdx < 0 && groupIdx > 0)
                    {
                        targetExpandedGroupIdx = groupIdx - 1;
                        var prevGroup = expandedGroups[targetExpandedGroupIdx];
                        int prevAllGroupIdx = ViewModel.GroupedMediaItems.IndexOf(prevGroup);
                        var prevGallery = FindInnerRepeaterForGroup(prevAllGroupIdx)?.Layout as MediaGalleryLayout;
                        targetItemIdx = galleryLayout.TryGetItemCenterX(itemIdx, out double centerX) && prevGallery is not null
                            ? prevGallery.FindEdgeItemNearX(centerX, fromTop: false)
                            : -1;
                        if (targetItemIdx < 0)
                        {
                            targetItemIdx = prevGroup.Items.Count - 1;
                        }
                    }
                }
                else if (itemIdx - cols >= 0)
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
                if (galleryLayout is not null)
                {
                    targetItemIdx = galleryLayout.FindVerticalNeighborIndex(itemIdx, moveDown: true);
                    if (targetItemIdx < 0 && groupIdx < expandedGroups.Count - 1)
                    {
                        targetExpandedGroupIdx = groupIdx + 1;
                        var nextGroup = expandedGroups[targetExpandedGroupIdx];
                        int nextAllGroupIdx = ViewModel.GroupedMediaItems.IndexOf(nextGroup);
                        var nextGallery = FindInnerRepeaterForGroup(nextAllGroupIdx)?.Layout as MediaGalleryLayout;
                        targetItemIdx = galleryLayout.TryGetItemCenterX(itemIdx, out double centerX) && nextGallery is not null
                            ? nextGallery.FindEdgeItemNearX(centerX, fromTop: true)
                            : -1;
                        if (targetItemIdx < 0)
                        {
                            targetItemIdx = 0;
                        }
                    }
                }
                else if (itemIdx + cols < groupItems.Count)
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
            _selectionAnchorItem = target;
            ApplyGroupedSelection(new List<MediaItemViewModel> { target });

            int targetAllGroupIdx = ViewModel.GroupedMediaItems.IndexOf(targetGroup);
            BringGroupedItemIntoView(targetAllGroupIdx, targetItemIdx);
        }
    }

    private void NavigateFlatGeometrySelection(VirtualKey key)
    {
        var current = ViewModel.PrimarySelectedItem;
        if (current is null) return;

        var items = ViewModel.MediaItems;
        if (items.Count == 0) return;

        int itemIdx = items.IndexOf(current);
        if (itemIdx < 0) return;

        int targetIdx = key switch
        {
            VirtualKey.Left => itemIdx > 0 ? itemIdx - 1 : -1,
            VirtualKey.Right => itemIdx < items.Count - 1 ? itemIdx + 1 : -1,
            VirtualKey.Up => FlatGeometryLayout.FindVerticalNeighborIndex(itemIdx, moveDown: false),
            VirtualKey.Down => FlatGeometryLayout.FindVerticalNeighborIndex(itemIdx, moveDown: true),
            _ => -1
        };

        if (targetIdx >= 0 && targetIdx < items.Count)
        {
            var target = items[targetIdx];
            _selectionAnchorItem = target;
            SyncGridSelectionToItem(target);
        }
    }

    /// <summary>The group's tile repeater that is showing (bound to its items), or null when the group is collapsed.</summary>
    private ItemsRepeater? FindInnerRepeaterForGroup(int allGroupIndex)
    {
        if (allGroupIndex < 0) return null;
        var container = GroupedSectionsRepeater.TryGetElement(allGroupIndex);
        return container is null ? null : GroupTileRepeaters(container).FirstOrDefault(repeater => repeater.ItemsSource is not null);
    }

    /// <summary>The tile repeaters (one per layout family) inside a group element of <see cref="GroupedSectionsRepeater"/>.</summary>
    private static IEnumerable<ItemsRepeater> GroupTileRepeaters(DependencyObject groupElement)
    {
        int count = VisualTreeHelper.GetChildrenCount(groupElement);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(groupElement, index);
            if (child is ItemsRepeater repeater)
            {
                yield return repeater;   // its own children are tiles
                continue;
            }
            foreach (var nested in GroupTileRepeaters(child)) yield return nested;
        }
    }

    // A group element the outer repeater lets go of (its group was filtered away, or the groups were rebuilt) goes to its pool
    // with its tile repeaters still bound, where nothing lays them out: their tiles, and the thumbnails, would stay. Unbinding
    // them clears the tiles now; when the element is used again its x:Bind binds them to its new group.
    private void GroupedSectionsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (FindGroupBodyGrid(args.Element) is Grid bodyGrid)
        {
            StopGroupBodyAnimation(bodyGrid, resetVisualState: true);
        }

        foreach (var tiles in GroupTileRepeaters(args.Element))
        {
            tiles.ItemsSource = null;
        }
    }

    private int GetExactColumnCount(ItemsRepeater? repeater)
    {
        if (repeater?.Layout is UniformVirtualizingGridLayout uniformLayout && uniformLayout.CurrentColumns > 0)
        {
            return uniformLayout.CurrentColumns;
        }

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

    private void BringGroupedItemIntoView(int allGroupIndex, int itemIndex, bool animateScroll = true)
    {
        var innerRepeater = FindInnerRepeaterForGroup(allGroupIndex);
        if (innerRepeater is null) return;

        var element = innerRepeater.GetOrCreateElement(itemIndex);
        element?.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = animateScroll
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

    // Sidebar navigation (Ctrl+Click on Tags/Folders multi-selects; Alt+Click excludes)
    private void TagRow_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            SetSidebarRowHoverState(rowBorder, isHovered: true, isPressed: false);
            if (FindFirstDescendant<Button>(rowBorder) is { } menuBtn)
            {
                menuBtn.Visibility = Visibility.Visible;
            }
        }
    }

    private void TagRow_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            SetSidebarRowHoverState(rowBorder, isHovered: false, isPressed: false);
            if (rowBorder.Child is Grid rowGrid && FindFirstDescendant<Button>(rowBorder) is { } menuBtn)
            {
                if (rowGrid.ContextFlyout is MenuFlyout { IsOpen: true }) return;
                menuBtn.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void SidebarRow_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            SetSidebarRowHoverState(rowBorder, isHovered: true, isPressed: false);
        }
    }

    private void SidebarRow_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            SetSidebarRowHoverState(rowBorder, isHovered: false, isPressed: false);
        }
    }

    private void SidebarRow_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            SetSidebarRowHoverState(rowBorder, isHovered: true, isPressed: true);
        }
    }

    private void SidebarRow_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            SetSidebarRowHoverState(rowBorder, isHovered: true, isPressed: false);
        }
    }

    private static void SetSidebarRowHoverState(Border rowBorder, bool isHovered, bool isPressed)
    {
        if (rowBorder.Parent is FrameworkElement parent
            && parent.FindName("RowHoverBackground") is Border hoverBackdrop)
        {
            if (isPressed)
            {
                hoverBackdrop.Background = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorTertiaryBrush");
            }
            else if (isHovered)
            {
                hoverBackdrop.Background = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
            }
            else
            {
                hoverBackdrop.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
        }
    }

    private void TagRowMenuButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button menuBtn &&
            menuBtn.Parent is Grid rowGrid &&
            rowGrid.ContextFlyout is MenuFlyout flyout)
        {
            void OnFlyoutClosed(object? s, object e)
            {
                flyout.Closed -= OnFlyoutClosed;
                menuBtn.Visibility = Visibility.Collapsed;
            }

            flyout.Closed += OnFlyoutClosed;
            flyout.ShowAt(menuBtn);
        }
    }

    private void TagsListView_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is TagSummaryViewModel tag)
        {
            bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            bool altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
            if (altDown)
            {
                ViewModel.ToggleExcludeTagFilter(tag.Name);
            }
            else if (ctrlDown)
            {
                ViewModel.ToggleTagFilter(tag.Name);
            }
            else
            {
                FolderTreeView.SelectedItem = null;
                ViewModel.SelectSingleTag(tag.Name);
            }
        }
    }

    private void FolderTreeView_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is FolderTreeNode node)
        {
            bool altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
            if (altDown)
            {
                ViewModel.ToggleExcludeFolderFilter(node.FullPath);
                return;
            }

            bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            ViewModel.SelectFolder(node.FullPath, combine: ctrlDown);
        }
    }

    private void RatingsListView_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is RatingSummaryViewModel rating)
        {
            bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            if (!ctrlDown) FolderTreeView.SelectedItem = null;
            ViewModel.SelectRating(rating.Rating, combine: ctrlDown);
        }
    }

    private void GroupHeader_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: MediaGroup group })
        {
            bool willExpand = !group.IsExpanded;
            int groupIndex = ViewModel.GroupedMediaItems.IndexOf(group);
            ViewModel.ToggleGroupExpanded(group, deferCollapseBody: true);
            AnimateGroupExpandCollapse(group, groupIndex, expanding: willExpand, onCompleted: () =>
                QueueActiveSectionDotUpdate());
        }
    }

    private static Grid? FindGroupBodyGrid(DependencyObject groupElement)
    {
        if (groupElement is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is Grid grid && Equals(grid.Tag, "GroupBody"))
                {
                    return grid;
                }
            }
        }
        return null;
    }

    private void StopGroupBodyAnimation(FrameworkElement bodyGrid, bool resetVisualState)
    {
        if (_groupBodyAnimations.Remove(bodyGrid, out var active))
        {
            active.Storyboard.Stop();
        }

        if (resetVisualState)
        {
            bodyGrid.MaxHeight = double.PositiveInfinity;
            bodyGrid.Opacity = 1.0;
            if (bodyGrid.RenderTransform is TranslateTransform translate)
            {
                translate.Y = 0;
            }
            ElementCompositionPreview.GetElementVisual(bodyGrid).Clip = null;
        }
    }

    private void AnimateGroupExpandCollapse(MediaGroup group, int groupIndex, bool expanding, Action? onCompleted = null)
    {
        if (groupIndex < 0 || GroupedSectionsRepeater.TryGetElement(groupIndex) is not FrameworkElement container ||
            FindGroupBodyGrid(container) is not Grid bodyGrid)
        {
            if (!expanding) group.CommitCollapsedBody();
            onCompleted?.Invoke();
            return;
        }

        bool wasAnimating = _groupBodyAnimations.TryGetValue(bodyGrid, out var previous);
        int nextGeneration = (wasAnimating ? previous.Generation : 0) + 1;

        double currentHeight = bodyGrid.ActualHeight;
        double currentOpacity = bodyGrid.Opacity;
        double currentY = bodyGrid.RenderTransform is TranslateTransform existingTranslate ? existingTranslate.Y : 0;

        if (wasAnimating)
        {
            previous.Storyboard.Stop();
            _groupBodyAnimations.Remove(bodyGrid);
        }

        double viewportHeight = GroupedMediaScrollViewer.ViewportHeight;
        if (viewportHeight <= 0) viewportHeight = 800;

        double fromHeight;
        double toHeight;
        double fromOpacity;
        double toOpacity;
        double fromY;
        double toY;

        if (expanding)
        {
            bodyGrid.MaxHeight = double.PositiveInfinity;
            double availableWidth = container.ActualWidth > 0 ? container.ActualWidth : GroupedMediaScrollViewer.ViewportWidth;
            if (availableWidth <= 0) availableWidth = 800;
            bodyGrid.Measure(new Size(availableWidth, double.PositiveInfinity));
            double desiredHeight = bodyGrid.DesiredSize.Height;

            if (desiredHeight <= 1)
            {
                StopGroupBodyAnimation(bodyGrid, resetVisualState: true);
                onCompleted?.Invoke();
                return;
            }

            double cappedTarget = Math.Min(desiredHeight, viewportHeight);
            fromHeight = wasAnimating ? Math.Min(currentHeight, cappedTarget) : 0;
            toHeight = cappedTarget;
            fromOpacity = wasAnimating ? currentOpacity : 0;
            toOpacity = 1;
            fromY = wasAnimating ? currentY : -10;
            toY = 0;
        }
        else
        {
            if (currentHeight <= 1)
            {
                StopGroupBodyAnimation(bodyGrid, resetVisualState: true);
                group.CommitCollapsedBody();
                onCompleted?.Invoke();
                return;
            }

            fromHeight = Math.Min(currentHeight, viewportHeight);
            toHeight = 0;
            fromOpacity = wasAnimating ? currentOpacity : 1;
            toOpacity = 0;
            fromY = wasAnimating ? currentY : 0;
            toY = -10;
        }

        var visual = ElementCompositionPreview.GetElementVisual(bodyGrid);
        visual.Clip = visual.Compositor.CreateInsetClip();

        if (bodyGrid.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            bodyGrid.RenderTransform = translate;
        }

        bodyGrid.MaxHeight = fromHeight;
        bodyGrid.Opacity = fromOpacity;
        translate.Y = fromY;

        var duration = TimeSpan.FromMilliseconds(expanding ? 220 : 190);
        var ease = new CubicEase { EasingMode = expanding ? EasingMode.EaseOut : EasingMode.EaseInOut };

        var heightAnim = new DoubleAnimation
        {
            From = fromHeight,
            To = toHeight,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(heightAnim, bodyGrid);
        Storyboard.SetTargetProperty(heightAnim, "MaxHeight");

        var opacityAnim = new DoubleAnimation
        {
            From = fromOpacity,
            To = toOpacity,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, bodyGrid);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var slideAnim = new DoubleAnimation
        {
            From = fromY,
            To = toY,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(slideAnim, translate);
        Storyboard.SetTargetProperty(slideAnim, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(heightAnim);
        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(slideAnim);

        _groupBodyAnimations[bodyGrid] = (storyboard, nextGeneration);

        storyboard.Completed += (_, _) =>
        {
            if (!_groupBodyAnimations.TryGetValue(bodyGrid, out var current) || current.Generation != nextGeneration)
            {
                return;
            }

            _groupBodyAnimations.Remove(bodyGrid);
            storyboard.Stop();

            if (!expanding)
            {
                group.CommitCollapsedBody();
            }

            bodyGrid.MaxHeight = double.PositiveInfinity;
            bodyGrid.Opacity = 1.0;
            translate.Y = 0;
            ElementCompositionPreview.GetElementVisual(bodyGrid).Clip = null;

            onCompleted?.Invoke();
        };

        storyboard.Begin();
    }

    private void AddTagToFilterMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: string tagName })
        {
            ViewModel.ToggleTagFilter(tagName);
        }
    }

    private void ExcludeTagFromFilterMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: string tagName })
        {
            ViewModel.ExcludeTagFromFilter(tagName);
        }
    }

    private void RemoveActiveFilterChip_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: ActiveFilterChip chip })
        {
            if (chip.Kind == FilterChipKind.Folder)
            {
                FolderTreeView.SelectedItem = null;
            }
            ViewModel.RemoveFilterChip(chip);
        }
    }

    private void ClearAllFiltersChip_Click(object sender, RoutedEventArgs args)
    {
        FolderTreeView.SelectedItem = null;
        ViewModel.SelectAllMedia();
    }

    private async void RenameTagMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: string oldTag }) return;

        var inputBox = new TextBox { Text = oldTag, Header = Strings.Format(Strings.DialogRenameTagHeaderFormat, oldTag) };
        var dialog = CreateAppDialog(
            title: Strings.DialogRenameTagTitle,
            content: inputBox,
            primaryButtonText: Strings.CommonRename,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary);

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(inputBox.Text))
        {
            await ViewModel.RenameTagGloballyAsync(oldTag, inputBox.Text);
        }
    }

    private async void DeleteTagMenu_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: string tagName }) return;

        var dialog = CreateAppDialog(
            title: Strings.DialogDeleteTagTitle,
            content: Strings.Format(Strings.DialogDeleteTagContentFormat, tagName),
            primaryButtonText: Strings.CommonDelete,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Close);

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteTagGloballyAsync(tagName);
        }
    }

    // The exact MediaItemViewModel each realized container/element was prepared for, so recycle/clear always decrements the
    // same item that was incremented (preventing _liveTiles drift from blanking visible tiles). It is stored on the element
    // itself, not in a ConditionalWeakTable keyed by it: the C# wrapper of a template-made element can be collected while the
    // element lives on, and the next event about it then hands over a new wrapper such a table has never seen. Measured on a
    // 26 000-photo library: about 500 tiles per full scroll were cleared that way, their items kept counting a tile none had,
    // and so their thumbnails were never released (about 0.5 MB each).
    private static readonly DependencyProperty TileOwnerProperty =
        DependencyProperty.RegisterAttached("TileOwner", typeof(object), typeof(MainPage), new PropertyMetadata(null));

    private void TrackTilePrepared(UIElement container, MediaItemViewModel item)
    {
        _lastTileActivity = Environment.TickCount64;
        if (container.GetValue(TileOwnerProperty) is MediaItemViewModel previous)
        {
            if (ReferenceEquals(previous, item))
            {
                _thumbnailReleaseCandidates.Remove(item);
                item.EnsureThumbnailLoaded(DispatcherQueue);
                return;
            }
            NoteTileGone(previous);
        }

        container.SetValue(TileOwnerProperty, item);
        NoteTileShown(item);
        item.EnsureThumbnailLoaded(DispatcherQueue);
    }

    private void TrackTileCleared(UIElement container)
    {
        _lastTileActivity = Environment.TickCount64;
        if (container.GetValue(TileOwnerProperty) is MediaItemViewModel previous)
        {
            container.ClearValue(TileOwnerProperty);
            NoteTileGone(previous);
        }
    }

    // Grid virtualization & selection
    private void MediaGridView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is null) return;
        if (args.InRecycleQueue)
        {
            TrackTileCleared(args.ItemContainer);
        }
        else if (args.Item is MediaItemViewModel itemVm)
        {
            TrackTilePrepared(args.ItemContainer, itemVm);
        }
    }

    private void GroupItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        // The card / tile tiles of the grouped view come from the template the plain grid uses, where the GridView itself starts
        // a drag (CanDragItems). Nothing does here, so a file could not be dragged onto a tag in that layout at all. Make these
        // tiles drag sources like the justified / masonry tiles, which declare CanDrag and the handlers in XAML (and so are skipped).
        if (args.Element is Border { CanDrag: false } dragTile)
        {
            dragTile.CanDrag = true;
            dragTile.DragStarting += MediaTile_DragStarting;
            dragTile.DropCompleted += MediaTile_DropCompleted;
        }

        if (sender.ItemsSource is IList<MediaItemViewModel> list && args.Index >= 0 && args.Index < list.Count)
        {
            TrackTilePrepared(args.Element, list[args.Index]);
        }
        else if (args.Element is FrameworkElement { Tag: MediaItemViewModel taggedVm })
        {
            TrackTilePrepared(args.Element, taggedVm);
        }
    }

    private void GroupItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        TrackTileCleared(args.Element);
    }

    // Thumbnails of tiles that have left the screen are released, but not at the instant the tile is recycled: a refresh
    // (an edit, a re-sort) clears and re-prepares the tiles of the very same items within the same layout pass, and
    // letting go of their thumbnails then would blank the whole grid until they are decoded again.
    // An item whose last tile went away keeps its thumbnail for ThumbnailReleaseGraceMs (so scrolling back to it is instant), then it
    // is released. Two bounds keep that from hurting a fast scroll through a big library:
    //  - at most ThumbnailRetainLimit thumbnails are kept this way, the oldest going first (without a cap, flicking through 26 000
    //    files held every thumbnail of the last 15 seconds: 7 GB);
    //  - they are let go in batches of ThumbnailReleaseBatch rather than all in one timer tick. A batch of 150 measures about 0.6 ms, so
    //    this only matters if a large backlog ever builds up; it is not what makes scrolling smooth.
    private const long ThumbnailReleaseGraceMs = 15_000;
    private const int ThumbnailRetainLimit = 1_500;
    private const int ThumbnailReleaseBatch = 150;
    private const int ThumbnailDrainIntervalMs = 40;
    private readonly Dictionary<MediaItemViewModel, long> _thumbnailReleaseCandidates = new();   // item -> TickCount64 when its last tile went
    private readonly Queue<(MediaItemViewModel Item, long WentAt)> _thumbnailReleaseOrder = new();   // oldest first; entries whose item was shown or noted again since are skipped
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _thumbnailReleaseTimer;
    private bool _thumbnailReleaseDraining;

    private void NoteTileGone(MediaItemViewModel? item)
    {
        if (item is null) return;
        item.NoteTileGone();
        long now = Environment.TickCount64;
        _thumbnailReleaseCandidates[item] = now;
        _thumbnailReleaseOrder.Enqueue((item, now));
        if (_thumbnailReleaseTimer is null)
        {
            _thumbnailReleaseTimer = DispatcherQueue.CreateTimer();
            _thumbnailReleaseTimer.Interval = TimeSpan.FromMilliseconds(ThumbnailReleaseGraceMs);
            _thumbnailReleaseTimer.IsRepeating = false;
            _thumbnailReleaseTimer.Tick += (_, _) => ReleaseDueThumbnails();
        }

        if (_thumbnailReleaseCandidates.Count > ThumbnailRetainLimit && !_thumbnailReleaseDraining)
        {
            // Over the cap: start letting the oldest go now instead of waiting out the grace period.
            _thumbnailReleaseDraining = true;
            _thumbnailReleaseTimer.Stop();
            _thumbnailReleaseTimer.Interval = TimeSpan.FromMilliseconds(ThumbnailDrainIntervalMs);
            _thumbnailReleaseTimer.Start();
        }
        else if (!_thumbnailReleaseTimer.IsRunning)
        {
            _thumbnailReleaseTimer.Start();
        }
    }

    private void ReleaseDueThumbnails()
    {
        long now = Environment.TickCount64;
        int released = 0;
        long nextDueInMs = ThumbnailReleaseGraceMs;
        bool tilesChanging = now - _lastTileActivity < TileQuietMs;
        while (_thumbnailReleaseOrder.Count > 0 && released < ThumbnailReleaseBatch)
        {
            var (item, wentAt) = _thumbnailReleaseOrder.Peek();
            if (!_thumbnailReleaseCandidates.TryGetValue(item, out long current) || current != wentAt)
            {
                _thumbnailReleaseOrder.Dequeue();   // shown again (or gone again later): this entry is out of date
                continue;
            }

            // Under the cap, nothing is released while tiles are coming and going (a scroll in progress): what is due goes
            // once the view has settled. Over the cap the oldest go regardless, as before.
            bool due = now - wentAt >= ThumbnailReleaseGraceMs;
            if (_thumbnailReleaseCandidates.Count <= ThumbnailRetainLimit && (!due || tilesChanging))
            {
                nextDueInMs = due ? TileQuietMs : wentAt + ThumbnailReleaseGraceMs - now;   // wake up when it is due
                break;
            }

            _thumbnailReleaseOrder.Dequeue();
            _thumbnailReleaseCandidates.Remove(item);
            item.ReleaseThumbnail();
            released++;
        }

        if (_thumbnailReleaseTimer is null) return;
        if (_thumbnailReleaseCandidates.Count == 0)
        {
            _thumbnailReleaseOrder.Clear();
            _thumbnailReleaseDraining = false;
            _thumbnailReleaseTimer.Interval = TimeSpan.FromMilliseconds(ThumbnailReleaseGraceMs);
            return;
        }

        // Still over the cap, or a full batch (so more are probably due right away): carry on shortly. Otherwise wake up when the
        // oldest one left is due, not a whole grace period from now (that kept thumbnails for up to twice as long).
        _thumbnailReleaseDraining = released == ThumbnailReleaseBatch || _thumbnailReleaseCandidates.Count > ThumbnailRetainLimit;
        long intervalMs = _thumbnailReleaseDraining
            ? ThumbnailDrainIntervalMs
            : Math.Clamp(nextDueInMs, ThumbnailDrainIntervalMs, ThumbnailReleaseGraceMs);
        _thumbnailReleaseTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        _thumbnailReleaseTimer.Start();
    }

    // When a tile was last set up or cleared: while that keeps happening the view is scrolling (or being laid out again).
    private long _lastTileActivity;
    private const long TileQuietMs = 400;

    // The pixels of dropped thumbnails are freed (see MediaItemViewModel.ReplaceThumbnail) once tiles have stopped coming and
    // going, a short slice at a time, rather than the moment each is dropped in the middle of a scroll. Unless the backlog
    // gets long: then a slice goes even while scrolling, so memory can't run away in a scroll that never stops.
    private const double ThumbnailFreeSliceMs = 2.0;
    private const int ThumbnailFreeIntervalMs = 30;
    private const int ThumbnailFreeBacklogLimit = 3_000;
    private readonly Queue<BitmapImage> _thumbnailsToFree = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _thumbnailFreeTimer;

    private void QueueThumbnailFree(BitmapImage bitmap)
    {
        _thumbnailsToFree.Enqueue(bitmap);
        if (_thumbnailFreeTimer is null)
        {
            _thumbnailFreeTimer = DispatcherQueue.CreateTimer();
            _thumbnailFreeTimer.IsRepeating = false;
            _thumbnailFreeTimer.Tick += (_, _) => FreeQueuedThumbnails();
        }
        if (!_thumbnailFreeTimer.IsRunning)
        {
            _thumbnailFreeTimer.Interval = TimeSpan.FromMilliseconds(TileQuietMs);
            _thumbnailFreeTimer.Start();
        }
    }

    private void FreeQueuedThumbnails()
    {
        if (_thumbnailFreeTimer is null) return;
        long sinceTiles = Environment.TickCount64 - _lastTileActivity;
        if (sinceTiles < TileQuietMs && _thumbnailsToFree.Count <= ThumbnailFreeBacklogLimit)
        {
            _thumbnailFreeTimer.Interval = TimeSpan.FromMilliseconds(TileQuietMs - sinceTiles);
            _thumbnailFreeTimer.Start();
            return;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_thumbnailsToFree.Count > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < ThumbnailFreeSliceMs)
        {
            FreeOwnBitmap(_thumbnailsToFree.Dequeue());
        }
        if (_thumbnailsToFree.Count > 0)
        {
            _thumbnailFreeTimer.Interval = TimeSpan.FromMilliseconds(ThumbnailFreeIntervalMs);
            _thumbnailFreeTimer.Start();
        }
    }

    // A tile that is shown again before the pause is over is not released: the item counts its live tiles, and
    // ReleaseThumbnail leaves an item alone while any is left.
    private void NoteTileShown(MediaItemViewModel item)
    {
        _thumbnailReleaseCandidates.Remove(item);
        item.NoteTileShown();
    }

    private void MediaGridView_Loaded(object sender, RoutedEventArgs args) => SyncFlatGridItemSize();

    // ───────────────────────────── Section Indicator Dot Rail ─────────────────────────────
    private MediaGroup? _activeSectionGroup;
    private bool _isScrubbingSectionRail;
    private bool _isPointerOverSectionRail;
    private int _lastScrubbedSectionIndex = -1;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sectionRailFadeTimer;

    private void WakeSectionDotRail()
    {
        if (!ViewModel.ShowSectionDotRail) return;
        SectionDotRail.Opacity = 1.0;
        SectionDotRailBackdrop.Opacity = 1.0;

        if (_sectionRailFadeTimer is null)
        {
            _sectionRailFadeTimer = DispatcherQueue.CreateTimer();
            // Matches AutoHideScrollBarHelper's 1.2s delay + 400ms ScalarTransition so both fade in sync.
            _sectionRailFadeTimer.Interval = TimeSpan.FromSeconds(1.2);
            _sectionRailFadeTimer.IsRepeating = false;
            _sectionRailFadeTimer.Tick += (_, _) =>
            {
                if (_isPointerOverSectionRail || _isScrubbingSectionRail) return;
                SectionDotRail.Opacity = 0.45;
                SectionDotRailBackdrop.Opacity = 0.0;
            };
        }

        _sectionRailFadeTimer.Stop();
        if (!_isPointerOverSectionRail && !_isScrubbingSectionRail)
        {
            _sectionRailFadeTimer.Start();
        }
    }

    private void SectionDotRail_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        _isPointerOverSectionRail = true;
        WakeSectionDotRail();
    }

    private void SectionDotRail_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        _isPointerOverSectionRail = false;
        if (!_isScrubbingSectionRail)
        {
            SectionDotScrubLabel.Visibility = Visibility.Collapsed;
            _sectionRailFadeTimer?.Stop();
            _sectionRailFadeTimer?.Start();
        }
    }

    private long _lastSectionDotScrollUpdateTicks;

    private void GroupedMediaScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_isScrubbingSectionRail) return;

        // Avoid running TransformToVisual across every section on every intermediate scroll frame.
        long nowTicks = Environment.TickCount64;
        if (args.IsIntermediate && nowTicks - _lastSectionDotScrollUpdateTicks < 100) return;

        _lastSectionDotScrollUpdateTicks = nowTicks;
        UpdateActiveSectionDotFromScroll();
    }

    private void GroupedMediaScrollViewer_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Height > 0)
        {
            SectionDotRail.MaxHeight = Math.Clamp(args.NewSize.Height - 48, 120, 460);
        }
        if (!_isScrubbingSectionRail)
        {
            UpdateActiveSectionDotFromScroll();
        }
    }

    private void ShowSectionDotFloatingLabel(string text, FrameworkElement anchorDot)
    {
        SectionDotScrubLabelText.Text = text;
        SectionDotScrubLabel.Visibility = Visibility.Visible;

        var dotPos = anchorDot.TransformToVisual(SectionDotRail).TransformPoint(new Point(0, 0));
        double dotCenterY = dotPos.Y + (anchorDot.ActualHeight / 2.0);
        double labelHeight = SectionDotScrubLabel.ActualHeight > 0 ? SectionDotScrubLabel.ActualHeight : 28.0;
        double maxY = Math.Max(0, SectionDotRail.ActualHeight - labelHeight);
        SectionDotScrubLabelTransform.Y = Math.Clamp(dotCenterY - (labelHeight / 2.0), 0, maxY);
    }

    private void SectionDot_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Grid { Children.Count: > 0 } dotHost && dotHost.Children[0] is FrameworkElement dotVisual)
        {
            float halfHeight = (float)Math.Max(3, dotVisual.ActualHeight / 2.0);
            dotVisual.CenterPoint = new System.Numerics.Vector3(3f, halfHeight, 0f);
            dotVisual.Scale = new System.Numerics.Vector3(1.35f, 1.35f, 1f);

            if (!_isScrubbingSectionRail && dotHost.Tag is MediaGroup group)
            {
                ShowSectionDotFloatingLabel(group.HeaderText, dotHost);
            }
        }
    }

    private void SectionDot_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Grid { Children.Count: > 0 } dotHost && dotHost.Children[0] is FrameworkElement dotVisual)
        {
            dotVisual.Scale = new System.Numerics.Vector3(1f, 1f, 1f);
        }
        if (!_isScrubbingSectionRail)
        {
            SectionDotScrubLabel.Visibility = Visibility.Collapsed;
        }
    }

    private void SectionDotRail_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var props = args.GetCurrentPoint(SectionDotRail).Properties;
        if (!props.IsLeftButtonPressed || !ViewModel.ShowSectionDotRail) return;

        args.Handled = true;
        _isScrubbingSectionRail = true;
        _lastScrubbedSectionIndex = -1;
        WakeSectionDotRail();
        SectionDotRail.CapturePointer(args.Pointer);

        int targetIndex = ResolveSectionDotIndexFromPointer(args);
        if (targetIndex >= 0)
        {
            _lastScrubbedSectionIndex = targetIndex;
            ScrollToSectionGroup(targetIndex, disableAnimation: false, autoExpand: true);
        }
    }

    private void SectionDotRail_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_isScrubbingSectionRail || !ViewModel.ShowSectionDotRail) return;

        args.Handled = true;
        int targetIndex = ResolveSectionDotIndexFromPointer(args);
        if (targetIndex < 0 || targetIndex >= ViewModel.GroupedMediaItems.Count) return;

        if (SectionDotRailRepeater.TryGetElement(targetIndex) is FrameworkElement dotHost)
        {
            ShowSectionDotFloatingLabel(ViewModel.GroupedMediaItems[targetIndex].HeaderText, dotHost);
        }
        else
        {
            SectionDotScrubLabelText.Text = ViewModel.GroupedMediaItems[targetIndex].HeaderText;
            SectionDotScrubLabel.Visibility = Visibility.Visible;
        }

        if (targetIndex != _lastScrubbedSectionIndex)
        {
            _lastScrubbedSectionIndex = targetIndex;
            ScrollToSectionGroup(targetIndex, disableAnimation: true, autoExpand: false);
        }
    }

    private void SectionDotRail_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_isScrubbingSectionRail) return;
        args.Handled = true;
        int finalIndex = _lastScrubbedSectionIndex;
        EndSectionRailScrub(args.Pointer);
        if (finalIndex >= 0 && finalIndex < ViewModel.GroupedMediaItems.Count && !ViewModel.GroupedMediaItems[finalIndex].IsExpanded)
        {
            ScrollToSectionGroup(finalIndex, disableAnimation: false, autoExpand: true);
        }
    }

    private void SectionDotRail_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (!_isScrubbingSectionRail) return;
        EndSectionRailScrub(pointer: null);
    }

    private void EndSectionRailScrub(Pointer? pointer)
    {
        _isScrubbingSectionRail = false;
        _lastScrubbedSectionIndex = -1;
        SectionDotScrubLabel.Visibility = Visibility.Collapsed;
        if (pointer is not null)
        {
            try { SectionDotRail.ReleasePointerCapture(pointer); } catch { }
        }
        if (!_isPointerOverSectionRail)
        {
            _sectionRailFadeTimer?.Stop();
            _sectionRailFadeTimer?.Start();
        }
    }

    private int ResolveSectionDotIndexFromPointer(PointerRoutedEventArgs args)
    {
        int count = ViewModel.GroupedMediaItems.Count;
        if (count == 0) return -1;

        double yInRepeater = args.GetCurrentPoint(SectionDotRailRepeater).Position.Y;
        int bestIndex = 0;
        double bestDistance = double.MaxValue;

        for (int index = 0; index < count; index++)
        {
            if (SectionDotRailRepeater.TryGetElement(index) is not FrameworkElement dotElement) continue;
            var topLeft = dotElement.TransformToVisual(SectionDotRailRepeater).TransformPoint(new Point(0, 0));
            double centerY = topLeft.Y + (dotElement.ActualHeight / 2.0);
            double distance = Math.Abs(yInRepeater - centerY);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    private void ScrollToFirstExpandedGroupOnStartup()
    {
        if (!ViewModel.IsGrouped || ViewModel.GroupedMediaItems.Count == 0) return;

        int firstExpandedIndex = -1;
        for (int groupIndex = 0; groupIndex < ViewModel.GroupedMediaItems.Count; groupIndex++)
        {
            if (ViewModel.GroupedMediaItems[groupIndex].IsExpanded)
            {
                firstExpandedIndex = groupIndex;
                break;
            }
        }

        // Stay at the top when the first group is already expanded or every group is collapsed.
        if (firstExpandedIndex <= 0) return;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ViewModel.IsGrouped || firstExpandedIndex >= ViewModel.GroupedMediaItems.Count) return;
            GroupedSectionsRepeater.UpdateLayout();
            ScrollToSectionGroup(firstExpandedIndex, disableAnimation: true, autoExpand: false);
        });
    }

    private void ScrollToSectionGroup(int index, bool disableAnimation, bool autoExpand)
    {
        if (index < 0 || index >= ViewModel.GroupedMediaItems.Count) return;

        var group = ViewModel.GroupedMediaItems[index];
        SetActiveSectionGroup(index);

        if (autoExpand && !group.IsExpanded)
        {
            ViewModel.ToggleGroupExpanded(group);
            // Wait one layout pass so the newly expanded section is measured before scrolling it into view.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ViewModel.ShowSectionDotRail) return;
                int currentIndex = ViewModel.GroupedMediaItems.IndexOf(group);
                if (currentIndex < 0) return;

                GroupedSectionsRepeater.UpdateLayout();
                if (GroupedSectionsRepeater.TryGetElement(currentIndex) is not FrameworkElement expandedElement) return;
                var topPoint = expandedElement.TransformToVisual(GroupedSectionsRepeater).TransformPoint(new Point(0, 0));
                double maxOffset = Math.Max(0, GroupedMediaScrollViewer.ScrollableHeight);
                double targetOffset = Math.Clamp(topPoint.Y, 0, maxOffset);
                SetActiveSectionGroup(currentIndex);
                GroupedMediaScrollViewer.ChangeView(null, targetOffset, null, disableAnimation);
            });
            return;
        }

        if (GroupedSectionsRepeater.TryGetElement(index) is not FrameworkElement sectionElement) return;

        var top = sectionElement.TransformToVisual(GroupedSectionsRepeater).TransformPoint(new Point(0, 0));
        double maxScroll = Math.Max(0, GroupedMediaScrollViewer.ScrollableHeight);
        double offset = Math.Clamp(top.Y, 0, maxScroll);
        GroupedMediaScrollViewer.ChangeView(null, offset, null, disableAnimation);
    }

    private bool _activeSectionDotUpdateQueued;

    // A rebuild raises one collection change per group, and every refresh forces a layout pass (TransformToVisual), so the
    // queued refresh is coalesced: one pending refresh covers the whole batch.
    private void QueueActiveSectionDotUpdate()
    {
        if (_activeSectionDotUpdateQueued) return;
        _activeSectionDotUpdateQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _activeSectionDotUpdateQueued = false;
            UpdateActiveSectionDotFromScroll();
        });
    }

    private void UpdateActiveSectionDotFromScroll()
    {
        if (!ViewModel.ShowSectionDotRail || ViewModel.GroupedMediaItems.Count == 0) return;

        double viewportTop = GroupedMediaScrollViewer.VerticalOffset;
        double viewportBottom = viewportTop + Math.Max(1.0, GroupedMediaScrollViewer.ViewportHeight);
        int firstVisibleExpandedIndex = -1;
        int fallbackTopmostIndex = 0;
        int count = ViewModel.GroupedMediaItems.Count;

        for (int index = 0; index < count; index++)
        {
            if (GroupedSectionsRepeater.TryGetElement(index) is not FrameworkElement sectionElement) continue;
            var topPoint = sectionElement.TransformToVisual(GroupedSectionsRepeater).TransformPoint(new Point(0, 0));
            double sectionTop = topPoint.Y;
            double sectionBottom = sectionTop + sectionElement.ActualHeight;

            if (sectionTop <= viewportTop + 28.0)
            {
                fallbackTopmostIndex = index;
            }

            if (firstVisibleExpandedIndex < 0 &&
                ViewModel.GroupedMediaItems[index].IsExpanded &&
                sectionBottom > viewportTop + 28.0 &&
                sectionTop < viewportBottom)
            {
                firstVisibleExpandedIndex = index;
            }

            if (sectionTop >= viewportBottom)
            {
                break;
            }
        }

        SetActiveSectionGroup(firstVisibleExpandedIndex >= 0 ? firstVisibleExpandedIndex : fallbackTopmostIndex);
    }

    private void SetActiveSectionGroup(int activeIndex)
    {
        if (activeIndex < 0 || activeIndex >= ViewModel.GroupedMediaItems.Count) return;

        var nextActive = ViewModel.GroupedMediaItems[activeIndex];
        if (ReferenceEquals(_activeSectionGroup, nextActive)) return;

        if (_activeSectionGroup is not null)
        {
            _activeSectionGroup.IsActiveSection = false;
        }
        _activeSectionGroup = nextActive;
        _activeSectionGroup.IsActiveSection = true;

        if (SectionDotRailScrollViewer.ScrollableHeight > 0.5 &&
            SectionDotRailRepeater.TryGetElement(activeIndex) is FrameworkElement dotElement)
        {
            dotElement.StartBringIntoView();
        }
    }

    // The grid follows what is typed after a short pause; Enter says "now".
    private void MediaSearchBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            ViewModel.ApplyPendingSearch();
        }
    }

    private bool _syncingFlatItemsSources;
    private double? _cardGridOffsetBeforeRebuild;
    private double? _flatGeometryOffsetBeforeRebuild;
    private double? _groupedOffsetBeforeRebuild;
    private ScrollViewer? _cardGridScrollViewer;

    /// <summary>
    /// A GridView whose items are replaced goes back to the top, wherever the user had scrolled to — which is what a delete,
    /// a rename or a rescan did to the card grid. The view-model says when such a refresh starts and ends; the position is
    /// noted before and put back after the new items are laid out.
    /// </summary>
    private void NoteCardGridScrollPosition()
    {
        _cardGridOffsetBeforeRebuild = MediaGridView.ItemsSource is not null ? CardGridScrollViewer()?.VerticalOffset : null;
        _flatGeometryOffsetBeforeRebuild = FlatGeometryRepeater.ItemsSource is not null ? FlatGeometryScrollViewer.VerticalOffset : null;
        _groupedOffsetBeforeRebuild = ViewModel.IsGrouped ? GroupedMediaScrollViewer.VerticalOffset : null;
    }

    private void RestoreCardGridScrollPosition()
    {
        if (_cardGridOffsetBeforeRebuild is { } cardOffset)
        {
            _cardGridOffsetBeforeRebuild = null;
            if (cardOffset > 0 && MediaGridView.ItemsSource is not null && CardGridScrollViewer() is { } cardViewer)
            {
                MediaGridView.UpdateLayout();   // the scroll extent has to know the new items before the offset can be put back
                cardViewer.ChangeView(null, cardOffset, null, disableAnimation: true);
                MediaGridView.UpdateLayout();   // and the change is applied now, not in a later frame that would show the top first

                // WinUI GridView can reset ScrollViewer.VerticalOffset asynchronously after an ObservableCollection Reset;
                // re-apply on the next dispatcher pass if the offset was overwritten.
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (MediaGridView.ItemsSource is not null && CardGridScrollViewer() is { } deferredViewer &&
                        Math.Abs(deferredViewer.VerticalOffset - cardOffset) > 2.0)
                    {
                        double targetOffset = Math.Min(cardOffset, deferredViewer.ScrollableHeight);
                        deferredViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
                    }
                });
            }
        }

        if (_flatGeometryOffsetBeforeRebuild is { } geoOffset)
        {
            _flatGeometryOffsetBeforeRebuild = null;
            if (geoOffset > 0 && FlatGeometryRepeater.ItemsSource is not null)
            {
                FlatGeometryScrollViewer.UpdateLayout();
                FlatGeometryScrollViewer.ChangeView(null, Math.Min(geoOffset, FlatGeometryScrollViewer.ScrollableHeight), null, disableAnimation: true);
            }
        }

        if (_groupedOffsetBeforeRebuild is { } groupedOffset)
        {
            _groupedOffsetBeforeRebuild = null;
            if (groupedOffset > 0 && ViewModel.IsGrouped)
            {
                GroupedMediaScrollViewer.UpdateLayout();
                GroupedMediaScrollViewer.ChangeView(null, Math.Min(groupedOffset, GroupedMediaScrollViewer.ScrollableHeight), null, disableAnimation: true);
            }
        }
    }

    private ScrollViewer? CardGridScrollViewer() => _cardGridScrollViewer ??= FindFirstDescendant<ScrollViewer>(MediaGridView);

    /// <summary>
    /// Selects, in the card grid, the items a rebuild of the same view created in place of the ones that were selected. The
    /// grid reports one selection-changed event per item added, so they are muted and the view-model is told once at the end.
    /// </summary>
    private void RestoreCardGridSelection(IReadOnlyList<MediaItemViewModel> items)
    {
        if (MediaGridView.ItemsSource is null) return;   // another layout is showing; the view-model holds that selection
        _syncingFlatItemsSources = true;
        try
        {
            MediaGridView.SelectedItems.Clear();
            foreach (var item in items) MediaGridView.SelectedItems.Add(item);
        }
        finally
        {
            _syncingFlatItemsSources = false;
        }
        SyncSelectionFromGrid(MediaGridView);
    }

    /// <summary>
    /// Binds <see cref="MainViewModel.MediaItems"/> to the flat view that is showing and to nothing else. Both flat views
    /// used to be bound to it all the time, so the hidden one reacted to every change in the collection and kept its tiles
    /// (with their decoded thumbnails) alive. A GridView that is bound again starts with no selection, so the current one
    /// is put back into it; the selection-changed event this causes is not the user's and is ignored.
    /// </summary>
    private void SyncFlatItemsSources()
    {
        bool gridWanted = ViewModel.IsFlatUniformGridVisible;
        bool geometryWanted = ViewModel.IsFlatGeometryGridVisible;

        if (gridWanted != (MediaGridView.ItemsSource is not null))
        {
            _syncingFlatItemsSources = true;
            try
            {
                MediaGridView.ItemsSource = gridWanted ? ViewModel.MediaItems : null;
                if (gridWanted && ViewModel.SelectedMediaItems.Count > 0)
                {
                    var present = new HashSet<MediaItemViewModel>(ViewModel.MediaItems);
                    foreach (var selected in ViewModel.SelectedMediaItems)
                    {
                        if (present.Contains(selected)) MediaGridView.SelectedItems.Add(selected);
                    }
                }
            }
            finally
            {
                _syncingFlatItemsSources = false;
            }
            if (gridWanted) SyncFlatGridItemSize();
        }

        if (geometryWanted != (FlatGeometryRepeater.ItemsSource is not null))
        {
            FlatGeometryRepeater.ItemsSource = geometryWanted ? ViewModel.MediaItems : null;
        }
    }

    private void SyncFlatGridItemSize()
    {
        if (MediaGridView.ItemsPanelRoot is ItemsWrapGrid wrapGrid)
        {
            wrapGrid.ItemWidth = ViewModel.TileSizing.CellWidth;
            wrapGrid.ItemHeight = ViewModel.TileSizing.CellHeight;
        }
    }

    private void ThumbnailSizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        if (ViewModel is null) return;
        if (Math.Abs(ViewModel.TileSizing.Width - args.NewValue) < 0.5 && double.IsNaN(_pendingThumbnailWidth)) return;

        _pendingThumbnailWidth = args.NewValue;
        if (!_thumbnailApplyTimer.IsRunning)
        {
            _thumbnailApplyTimer.Start();
        }
        _thumbnailSaveTimer.Stop();
        _thumbnailSaveTimer.Start();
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

    private void MediaTile_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: MediaItemViewModel hoveredItem })
        {
            _hoveredMediaTileItem = hoveredItem;
        }
        if (sender is DependencyObject tileRoot)
        {
            SetTileHoverState(tileRoot, isHovered: true);
        }
    }

    private void MediaTile_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: MediaItemViewModel exitedItem }
            && ReferenceEquals(_hoveredMediaTileItem, exitedItem))
        {
            _hoveredMediaTileItem = null;
        }
        if (sender is DependencyObject tileRoot)
        {
            SetTileHoverState(tileRoot, isHovered: false);
        }
    }

    private static void ThumbContainer_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is FrameworkElement { Clip: not null } container)
        {
            container.Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };
        }
    }

    private static void TileHoverImage_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is Image image)
        {
            image.CenterPoint = new Vector3((float)(args.NewSize.Width / 2.0), (float)(args.NewSize.Height / 2.0), 0f);
        }
    }

    private static void SetTileHoverState(DependencyObject parent, bool isHovered)
    {
        float scale = isHovered ? 1.06f : 1.0f;
        double labelOpacity = isHovered ? 1.0 : 0.0;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int idx = 0; idx < count; idx++)
        {
            var child = VisualTreeHelper.GetChild(parent, idx);
            if (child is Image { Tag: "TileHoverImage" } hoverImage)
            {
                if (hoverImage.Parent is FrameworkElement thumbContainer && thumbContainer.ActualWidth > 0 && thumbContainer.ActualHeight > 0)
                {
                    if (thumbContainer.Clip is null)
                    {
                        thumbContainer.Clip = new RectangleGeometry
                        {
                            Rect = new Rect(0, 0, thumbContainer.ActualWidth, thumbContainer.ActualHeight)
                        };
                        // The tile can be resized after this (Ctrl+wheel zoom, the size slider): a clip fixed at the size it
                        // had on hover would then cut the thumbnail off, and stay that way after the pointer left.
                        thumbContainer.SizeChanged -= ThumbContainer_SizeChanged;
                        thumbContainer.SizeChanged += ThumbContainer_SizeChanged;
                    }
                }
                hoverImage.CenterPoint = new Vector3(
                    (float)(hoverImage.ActualWidth / 2.0),
                    (float)(hoverImage.ActualHeight / 2.0),
                    0f);
                hoverImage.SizeChanged -= TileHoverImage_SizeChanged;
                hoverImage.SizeChanged += TileHoverImage_SizeChanged;
                hoverImage.Scale = new Vector3(scale, scale, 1f);
            }
            else if (child is FrameworkElement { Tag: "TileHoverLabel" } hoverLabel)
            {
                hoverLabel.Opacity = labelOpacity;
            }
            SetTileHoverState(child, isHovered);
        }
    }

    private void MediaTile_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (!ViewModel.UsesRepeaterSelection) return;
        if (sender is not FrameworkElement { Tag: MediaItemViewModel clicked }) return;

        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        if (shiftDown && _selectionAnchorItem is not null)
        {
            var ordered = ViewModel.GetActiveDisplayOrder();
            int anchorIdx = -1;
            int clickedIdx = -1;
            for (int idx = 0; idx < ordered.Count; idx++)
            {
                if (ReferenceEquals(ordered[idx], _selectionAnchorItem)) anchorIdx = idx;
                if (ReferenceEquals(ordered[idx], clicked)) clickedIdx = idx;
            }

            if (anchorIdx >= 0 && clickedIdx >= 0)
            {
                int rangeStart = Math.Min(anchorIdx, clickedIdx);
                int rangeEnd = Math.Max(anchorIdx, clickedIdx);
                var nextSelection = ctrlDown
                    ? ViewModel.SelectedMediaItems.ToList()
                    : new List<MediaItemViewModel>(rangeEnd - rangeStart + 1);
                var existingSet = nextSelection.ToHashSet();

                for (int idx = rangeStart; idx <= rangeEnd; idx++)
                {
                    if (existingSet.Add(ordered[idx]))
                    {
                        nextSelection.Add(ordered[idx]);
                    }
                }

                ApplyGroupedSelection(nextSelection);
                return;
            }
        }

        var updatedSelection = ctrlDown
            ? ViewModel.SelectedMediaItems.ToList()
            : new List<MediaItemViewModel>();

        if (ctrlDown && updatedSelection.Contains(clicked))
        {
            updatedSelection.Remove(clicked);
        }
        else if (!updatedSelection.Contains(clicked))
        {
            updatedSelection.Add(clicked);
        }

        _selectionAnchorItem = clicked;
        ApplyGroupedSelection(updatedSelection);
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
        // Not while the grid is being (un)bound, and not when it isn't the active view: then it only reports its selection
        // being emptied by the unbinding, which says nothing about what the user has selected.
        if (_syncingFlatItemsSources || MediaGridView.ItemsSource is null) return;
        SyncSelectionFromGrid(MediaGridView);
    }

    private void SyncGridSelectionToItem(MediaItemViewModel item, bool animateScroll = true)
    {
        if (!ViewModel.UsesRepeaterSelection)
        {
            if (!ReferenceEquals(MediaGridView.SelectedItem, item))
            {
                MediaGridView.SelectedItem = item;
                MediaGridView.ScrollIntoView(item);
            }
        }
        else if (!ViewModel.IsGrouped)
        {
            ApplyGroupedSelection(new List<MediaItemViewModel> { item });
            int itemIndex = ViewModel.MediaItems.IndexOf(item);
            if (itemIndex >= 0)
            {
                var element = FlatGeometryRepeater.GetOrCreateElement(itemIndex);
                element?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = animateScroll });
            }
        }
        else
        {
            ApplyGroupedSelection(new List<MediaItemViewModel> { item });
            for (int groupIndex = 0; groupIndex < ViewModel.GroupedMediaItems.Count; groupIndex++)
            {
                int itemIndex = ViewModel.GroupedMediaItems[groupIndex].Items.IndexOf(item);
                if (itemIndex >= 0)
                {
                    BringGroupedItemIntoView(groupIndex, itemIndex, animateScroll);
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
        var targets = ViewModel.SelectedMediaItems.ToList();
        var startTarget = ViewModel.PrimarySelectedItem ?? targets.FirstOrDefault();
        if (startTarget is null) return;
        OpenLightboxViewer(startTarget, targets.Count > 1 ? targets : null);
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
        if (!ViewModel.UsesRepeaterSelection)
        {
            if (MediaGridView.ContainerFromItem(item) is DependencyObject container)
            {
                return FindFirstDescendant<Image>(container);
            }
            return null;
        }

        if (!ViewModel.IsGrouped)
        {
            int idx = ViewModel.MediaItems.IndexOf(item);
            if (idx >= 0 && FlatGeometryRepeater.TryGetElement(idx) is DependencyObject geoContainer)
            {
                return FindFirstDescendant<Image>(geoContainer);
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

    /// <summary>
    /// Device pixels per layout unit (1.5 on a 150 % display). Layout is in device-independent units, an image's width in
    /// pixels is not: "100 %" and "never enlarge past 100 %" must compare against pixels / scale, or a 1000 px photo is
    /// drawn 1500 device pixels wide and called 100 %.
    /// </summary>
    private double DevicePixelScale => XamlRoot is { RasterizationScale: > 0 } root ? root.RasterizationScale : 1.0;

    private Rect ComputeLightboxFitRect(MediaItemViewModel item)
    {
        double hostWidth = Math.Max(320, RootGrid.ActualWidth - 16);
        double hostHeight = Math.Max(240, RootGrid.ActualHeight - 16);

        double pixelScale = DevicePixelScale;
        double imageWidth = item.Model.Width > 0 ? item.Model.Width / pixelScale : hostWidth;
        double imageHeight = item.Model.Height > 0 ? item.Model.Height / pixelScale : hostHeight;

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
        double pixelScale = DevicePixelScale;
        double imageWidth = item.Model.Width > 0 ? item.Model.Width / pixelScale : Math.Max(320, RootGrid.ActualWidth - 16);
        double imageHeight = item.Model.Height > 0 ? item.Model.Height / pixelScale : Math.Max(240, RootGrid.ActualHeight - 16);
        double left = imageWidth <= RootGrid.ActualWidth ? (RootGrid.ActualWidth - imageWidth) / 2.0 : 0;
        double top = imageHeight <= RootGrid.ActualHeight ? (RootGrid.ActualHeight - imageHeight) / 2.0 : 0;
        return new Rect(left, top, imageWidth, imageHeight);
    }

    private void RunMorphAnimation(ImageSource source, Rect fromRect, Rect toRect, int durationMs, Action onCompleted, bool hideOnComplete = true)
    {
        _activeMorphStoryboard?.Stop();

        LightboxMorphImage.Source = source;
        // A closing morph cut short (the lightbox reopened during it) never completes: free what it was waiting to free.
        FreeLightboxBitmapsAfterMorph();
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

    private void OpenLightboxViewer(MediaItemViewModel item, IReadOnlyList<MediaItemViewModel>? scopeItems = null)
    {
        // The tile's position is read before the view model opens anything: opening can expand a collapsed group.
        UIElement? sourceElem = !item.IsVideo ? FindTileImageElement(item) : null;
        Rect? sourceRect = null;
        if (sourceElem is FrameworkElement fe && fe.ActualWidth > 10 && fe.ActualHeight > 10)
        {
            sourceRect = fe.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
        }

        // The file may be gone from the grid already (removed a moment ago). Then there is nothing to show: stop before
        // anything else changes, instead of raising an empty black overlay with no way to tell why.
        if (!ViewModel.OpenLightbox(item, scopeItems))
        {
            ViewModel.StatusMessage = Strings.Format(Strings.StatusItemNoLongerInViewFormat, item.FileName);
            return;
        }

        StopLightboxSlideAnimation();
        UpdateLightboxTitleBarPassthrough();
        if (_deferredInspectorEdit is { HasChanges: true })
        {
            _ = FlushDeferredInspectorEditAsync();
        }
        ReleaseVideoPlayerSource(InspectorVideoPlayer);
        InspectorVideoPlayer.Visibility = Visibility.Collapsed;
        _lightboxFitToWindow = ViewModel.Settings.LightboxFitToWindow;
        _hostWindow?.SetTitleBar(null);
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

        DispatcherQueue.TryEnqueue(() => FocusActiveLightboxCloseButton());
    }

    /// <summary>
    /// Whether a picture is shown by one of the elements that hold an image object directly rather than through a tile's
    /// binding. Its pixels must not be freed while it is.
    /// </summary>
    private bool IsShownOutsideTiles(ImageSource source) =>
        ReferenceEquals(LightboxImage.Source, source) ||
        ReferenceEquals(LightboxMorphImage.Source, source) ||
        ReferenceEquals(LightboxSlideOutgoingImage.Source, source) ||
        ReferenceEquals(InspectorPreviewImage.Source, source);

    /// <summary>
    /// Frees the pixels of a dropped picture (the lightbox's, the inspector's, a thumbnail an item let go of) unless something
    /// still shows it: see MediaItemViewModel.ReplaceThumbnail. One decoded from a stream (SetSourceAsync: the lightbox's
    /// neighbours and sharper copies, video frames) can't be freed by the app: it has no source to clear, and pointing it at
    /// a 1x1 picture instead kept just as much (10 shown 12 MP photos: +205 MB either way). WinUI keeps only the last 4-5 of
    /// those, though: flipping through 20 photos in the lightbox levelled off.
    /// </summary>
    private void FreeOwnBitmap(ImageSource? source)
    {
        if (source is BitmapImage { UriSource: not null } bitmap && !IsShownOutsideTiles(bitmap))
        {
            bitmap.UriSource = null;
        }
    }

    private static (string FilePath, long LastWriteTicks, long SizeBytes) GetLightboxCacheKey(MediaItemViewModel item) =>
        (item.FilePath.ToUpperInvariant(), item.Model.LastWriteTimeUtc.Ticks, item.Model.FileSizeBytes);

    private void CancelLightboxPrefetch()
    {
        if (_lightboxPrefetchCts is not null)
        {
            try { _lightboxPrefetchCts.Cancel(); } catch { }
            _lightboxPrefetchCts.Dispose();
            _lightboxPrefetchCts = null;
        }
    }

    private void ScheduleLightboxAdjacentPrefetch(MediaItemViewModel currentItem, int preferredDirection)
    {
        CancelLightboxPrefetch();
        var adjacentItems = ViewModel.GetLightboxAdjacentItems(preferredDirection);

        // Retain only current + adjacent keys so memory stays capped at 3 decoded bitmaps.
        var keepKeys = new HashSet<(string FilePath, long LastWriteTicks, long SizeBytes)>
        {
            GetLightboxCacheKey(currentItem)
        };
        foreach (var adjacentItem in adjacentItems)
        {
            keepKeys.Add(GetLightboxCacheKey(adjacentItem));
        }

        foreach (var existingKey in _lightboxBitmapCache.Keys.ToList())
        {
            if (!keepKeys.Contains(existingKey) && _lightboxBitmapCache.Remove(existingKey, out var dropped))
            {
                FreeOwnBitmap(dropped);
            }
        }

        var prefetchTargets = adjacentItems
            .Where(candidate => !candidate.IsVideo && !candidate.IsCloudOnly &&
                                !_lightboxBitmapCache.ContainsKey(GetLightboxCacheKey(candidate)))
            .ToList();
        if (prefetchTargets.Count == 0) return;

        var prefetchCts = new CancellationTokenSource();
        _lightboxPrefetchCts = prefetchCts;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!prefetchCts.IsCancellationRequested && ViewModel.IsLightboxOpen)
            {
                _ = PrefetchLightboxBitmapsAsync(prefetchTargets, prefetchCts.Token);
            }
        });
    }

    private async Task PrefetchLightboxBitmapsAsync(
        IReadOnlyList<MediaItemViewModel> targets,
        CancellationToken cancellationToken)
    {
        foreach (var targetItem in targets)
        {
            if (cancellationToken.IsCancellationRequested || !ViewModel.IsLightboxOpen) return;

            var cacheKey = GetLightboxCacheKey(targetItem);
            if (_lightboxBitmapCache.ContainsKey(cacheKey)) continue;

            // Null is non-fatal (too big to prefetch, gone, undecodable): the normal load handles it if it is navigated to.
            var prefetchedBitmap = await DecodeLightboxBitmapAsync(
                targetItem.FilePath, GetLightboxDecodeWidth(targetItem, zoomedIn: false), LightboxPrefetchMaxBytes, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !ViewModel.IsLightboxOpen) return;
            if (prefetchedBitmap is not null)
            {
                _lightboxBitmapCache[cacheKey] = prefetchedBitmap;
            }
        }
    }

    /// <summary>
    /// Reads the file into memory (so it is never held open: edits and deletes aren't blocked) and decodes it, at
    /// <paramref name="decodeWidth"/> device pixels wide, or at full resolution when that is 0. Null if it can't.
    /// </summary>
    private const int MaxLightboxDecodeDimension = 4096;

    private static async Task<BitmapImage?> DecodeLightboxBitmapAsync(string filePath, int decodeWidth, long maxBytes, CancellationToken cancellationToken)
    {
        byte[]? imageBytes;
        try
        {
            imageBytes = await Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested || !File.Exists(filePath)) return null;
                var fileInfo = new FileInfo(filePath);
                if (fileInfo.Length <= 0 || fileInfo.Length > maxBytes) return null;
                using var fileStream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var buffer = new byte[fileInfo.Length];
                fileStream.ReadExactly(buffer);
                return buffer;
            }, cancellationToken);
        }
        catch
        {
            return null;
        }

        if (imageBytes is null || cancellationToken.IsCancellationRequested) return null;

        try
        {
            var bitmap = new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache };
            if (decodeWidth > 0)
            {
                bitmap.DecodePixelWidth = decodeWidth;
                bitmap.DecodePixelType = DecodePixelType.Physical;
            }
            using var memoryStream = new MemoryStream(imageBytes, writable: false);
            using var randomAccessStream = memoryStream.AsRandomAccessStream();
            await bitmap.SetSourceAsync(randomAccessStream);
            return bitmap.PixelWidth > 0 ? bitmap : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// How wide to decode a lightbox photo, in device pixels. In Fit mode at zoom 1 the picture is never drawn bigger than its
    /// fitted size, so it is decoded at that: a 24 MP photo takes about 96 MB decoded at full size and about 15 MB at the size of
    /// a 2800 x 1600 window, and the lightbox keeps three (the current one and both neighbours). 0 means full resolution when the
    /// photo fits within <see cref="MaxLightboxDecodeDimension"/>; larger photos are capped so WinUI's internal stream-bitmap cache
    /// cannot pin hundreds of megabytes per image.
    /// </summary>
    private int GetLightboxDecodeWidth(MediaItemViewModel item, bool zoomedIn)
    {
        int maxAllowedWidth = 0;
        int longestSide = Math.Max(item.Model.Width, item.Model.Height);
        if (longestSide > MaxLightboxDecodeDimension && item.Model.Width > 0 && item.Model.Height > 0)
        {
            maxAllowedWidth = item.Model.Width >= item.Model.Height
                ? MaxLightboxDecodeDimension
                : Math.Max(1, (int)Math.Round((double)item.Model.Width * MaxLightboxDecodeDimension / item.Model.Height));
        }

        if (!_lightboxFitToWindow || zoomedIn || item.Model.Width <= 0 || item.Model.Height <= 0)
        {
            return maxAllowedWidth;
        }

        var fit = ComputeLightboxFitRect(item);
        int needed = (int)Math.Ceiling(Math.Max(fit.Width, fit.Height) * DevicePixelScale);
        if (needed <= 0 || needed >= longestSide * 0.9)
        {
            return maxAllowedWidth;
        }
        return maxAllowedWidth > 0 ? Math.Min(needed, maxAllowedWidth) : needed;
    }

    private void CancelLightboxSharpen()
    {
        _lightboxSharpenTarget = null;
        var previous = Interlocked.Exchange(ref _lightboxSharpenCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    /// <summary>
    /// A photo decoded at window size (see <see cref="GetLightboxDecodeWidth"/>) is decoded again when more pixels are wanted:
    /// 100% mode, zooming in, a bigger window. The sharper copy replaces the shown one only once it has decoded, so the picture
    /// never blanks meanwhile.
    /// </summary>
    private void SharpenLightboxImageIfNeeded()
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is not { IsVideo: false } item) return;
        if (LightboxImage.Source is not BitmapImage { DecodePixelWidth: > 0 } shown) return;   // full resolution already
        var cacheKey = GetLightboxCacheKey(item);
        if (!_lightboxBitmapCache.TryGetValue(cacheKey, out var cached) || !ReferenceEquals(cached, shown)) return;   // e.g. the grid thumbnail standing in for a missing file

        bool zoomedIn = _lightboxFitToWindow && LightboxZoomViewer.ZoomFactor > 1.02f;
        int needed = GetLightboxDecodeWidth(item, zoomedIn);
        if (needed > 0 && needed <= shown.DecodePixelWidth) return;
        if (_lightboxSharpenTarget is { } pending && ReferenceEquals(pending.Item, item) && pending.DecodeWidth == needed) return;   // already on its way (or failed: not retried)

        CancelLightboxSharpen();
        var cts = new CancellationTokenSource();
        _lightboxSharpenCts = cts;
        _lightboxSharpenTarget = (item, needed);
        _ = SharpenLightboxImageAsync(item, cacheKey, shown, needed, cts.Token);
    }

    private async Task SharpenLightboxImageAsync(
        MediaItemViewModel item,
        (string FilePath, long LastWriteTicks, long SizeBytes) cacheKey,
        BitmapImage shown,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        var sharper = await DecodeLightboxBitmapAsync(item.FilePath, decodeWidth, long.MaxValue, cancellationToken);
        if (sharper is null || cancellationToken.IsCancellationRequested || !ViewModel.IsLightboxOpen ||
            !ReferenceEquals(ViewModel.LightboxItem, item) || !ReferenceEquals(LightboxImage.Source, shown))
        {
            return;
        }

        _lightboxSharpenTarget = null;
        _lightboxBitmapCache[cacheKey] = sharper;
        LightboxImage.Source = sharper;
        FreeOwnBitmap(shown);
        if (!_lightboxFitToWindow) ApplyLightboxViewMode(resetScroll: false);   // 100% is sized from the image's own pixels
    }

    private void LoadLightboxContent(int preferredPrefetchDirection = 1)
    {
        CancelLightboxSharpen();
        _suspendedLightboxVideoPath = null;
        ReleaseVideoPlayerSource(LightboxVideoPlayer, disposePlayer: ViewModel.LightboxItem is { IsVideo: false });
        LightboxVideoPlayer.Visibility = Visibility.Collapsed;
        LightboxVideoReplayOverlay.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
        LightboxZoomViewer.Visibility = Visibility.Collapsed;

        var item = ViewModel.LightboxItem;
        if (item is null) return;

        if (item.IsVideo)
        {
            StartLightboxVideoPlayback(item);
        }
        else
        {
            var cacheKey = GetLightboxCacheKey(item);
            if (_lightboxBitmapCache.TryGetValue(cacheKey, out var cachedBitmap))
            {
                LightboxImage.Source = cachedBitmap;
            }
            else if (File.Exists(item.FilePath))
            {
                var bitmap = new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache };
                int decodeWidth = GetLightboxDecodeWidth(item, zoomedIn: false);
                if (decodeWidth > 0)
                {
                    bitmap.DecodePixelWidth = decodeWidth;
                    bitmap.DecodePixelType = DecodePixelType.Physical;
                }
                bitmap.UriSource = new Uri(item.FilePath);
                // The decoded size isn't known until the image opens; 100% mode sizes the picture from it.
                bitmap.ImageOpened += (_, _) =>
                {
                    if (ReferenceEquals(LightboxImage.Source, bitmap) && !_lightboxFitToWindow)
                    {
                        ApplyLightboxViewMode(resetScroll: false);
                    }
                };
                _lightboxBitmapCache[cacheKey] = bitmap;
                LightboxImage.Source = bitmap;
            }
            else
            {
                LightboxImage.Source = item.Thumbnail;
            }
            LightboxZoomViewer.Visibility = Visibility.Visible;
            ApplyLightboxViewMode(resetScroll: true);
        }

        // Keep center-panel selection, metadata, and inspector preview synced in the same frame as the lightbox image.
        if (!ViewModel.IsLightboxScoped)
        {
            SyncGridSelectionToItem(item, animateScroll: false);
        }

        ScheduleLightboxAdjacentPrefetch(item, preferredPrefetchDirection);
    }

    private void StartLightboxVideoPlayback(MediaItemViewModel item, float initialZoomFactor = 1.0f)
    {
        if (!File.Exists(item.FilePath)) return;

        CancelLightboxReplayFrameLoad();
        LightboxVideoReplayOverlay.Visibility = Visibility.Collapsed;
        LightboxZoomViewer.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;

        ReleaseVideoPlayerSource(LightboxVideoPlayer);
        var mediaSource = MediaSource.CreateFromUri(new Uri(item.FilePath));
        LightboxVideoPlayer.Source = mediaSource;
        LightboxVideoPlayer.Visibility = Visibility.Visible;
        _lightboxVideoZoomFactor = Math.Clamp(initialZoomFactor, 0.25f, 8.0f);
        _lightboxVideoPanCenterX = 0.5;
        _lightboxVideoPanCenterY = 0.5;
        ApplyLightboxVideoViewMode(resetPan: false);

        if (LightboxVideoPlayer.MediaPlayer is { } player)
        {
            VideoPlaybackSpeedHelper.ApplyPlaybackRate(player);

            void OnOpened(Windows.Media.Playback.MediaPlayer sender, object args)
            {
                sender.MediaOpened -= OnOpened;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ViewModel.IsLightboxOpen && ReferenceEquals(ViewModel.LightboxItem, item) && LightboxVideoPlayer.Source is not null)
                    {
                        VideoPlaybackSpeedHelper.ApplyPlaybackRate(sender);
                        ApplyLightboxVideoViewMode(resetPan: false);
                    }
                });
            }

            void OnEnded(Windows.Media.Playback.MediaPlayer sender, object args)
            {
                sender.MediaEnded -= OnEnded;
                DispatcherQueue.TryEnqueue(() => OnLightboxVideoEnded(item));
            }

            player.MediaOpened += OnOpened;
            player.MediaEnded += OnEnded;
        }
    }

    private CancellationTokenSource? _lightboxReplayFrameCts;
    private CancellationTokenSource? _inspectorVideoFrameCts;

    private void CancelLightboxReplayFrameLoad()
    {
        var previous = Interlocked.Exchange(ref _lightboxReplayFrameCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private void CancelInspectorVideoFrameLoad()
    {
        var previous = Interlocked.Exchange(ref _inspectorVideoFrameCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private void OnLightboxVideoEnded(MediaItemViewModel item)
    {
        if (!ViewModel.IsLightboxOpen || !ReferenceEquals(ViewModel.LightboxItem, item)) return;

        // Release the file handle once playback finishes so edits, deletes, and external apps aren't blocked.
        ReleaseVideoPlayerSource(LightboxVideoPlayer);
        LightboxVideoPlayer.Visibility = Visibility.Collapsed;

        if (item.Thumbnail is not null)
        {
            LightboxImage.Source = item.Thumbnail;
            LightboxZoomViewer.Visibility = Visibility.Visible;
            LightboxZoomViewer.UpdateLayout();
            ApplyLightboxViewMode(resetScroll: false);
            RestoreReplayFrameZoom();
        }
        LightboxVideoReplayOverlay.Visibility = Visibility.Visible;

        if (!item.IsCloudOnly)
        {
            _ = LoadLightboxVideoReplayFrameAsync(item);
        }
    }

    private async Task LoadLightboxVideoReplayFrameAsync(MediaItemViewModel item)
    {
        CancelLightboxReplayFrameLoad();
        var cts = new CancellationTokenSource();
        _lightboxReplayFrameCts = cts;

        try
        {
            if (cts.IsCancellationRequested || !ViewModel.IsLightboxOpen ||
                !ReferenceEquals(ViewModel.LightboxItem, item) ||
                LightboxVideoReplayOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            // As big as the lightbox can show it (the box ComputeLightboxFitRect fits pictures into), in device pixels.
            double pixelScale = DevicePixelScale;
            int boxWidth = (int)Math.Ceiling(Math.Max(320, RootGrid.ActualWidth - 16) * pixelScale);
            int boxHeight = (int)Math.Ceiling(Math.Max(240, RootGrid.ActualHeight - 16) * pixelScale);
            var frame = await ShellThumbnailService.ExtractVideoFrameAsync(item.FilePath, boxWidth, boxHeight, DispatcherQueue, cts.Token);
            if (frame is null || cts.IsCancellationRequested || !ViewModel.IsLightboxOpen ||
                !ReferenceEquals(ViewModel.LightboxItem, item) ||
                LightboxVideoReplayOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            LightboxImage.Source = frame;
            LightboxZoomViewer.Visibility = Visibility.Visible;
            LightboxZoomViewer.UpdateLayout();
            ApplyLightboxViewMode(resetScroll: false);
            RestoreReplayFrameZoom();
        }
        catch
        {
            // Keep the grid thumbnail placeholder if frame extraction fails.
        }
    }

    private void RestoreReplayFrameZoom()
    {
        float targetZoom = Math.Clamp(_lightboxVideoZoomFactor, 0.25f, 8.0f);
        if (Math.Abs(targetZoom - 1.0f) >= 0.02f)
        {
            double viewportWidth = LightboxZoomViewer.ViewportWidth;
            double viewportHeight = LightboxZoomViewer.ViewportHeight;
            double targetOffsetX = Math.Max(0, (viewportWidth / 2.0) * targetZoom - viewportWidth / 2.0);
            double targetOffsetY = Math.Max(0, (viewportHeight / 2.0) * targetZoom - viewportHeight / 2.0);
            LightboxZoomViewer.ChangeView(targetOffsetX, targetOffsetY, targetZoom, disableAnimation: true);
        }
        else
        {
            LightboxZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
        }
        UpdateLightboxModeIndicator();
    }

    private void LightboxVideoReplay_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen && ViewModel.LightboxItem is { IsVideo: true } item)
        {
            float preservedZoom = LightboxZoomViewer.ZoomFactor;
            StartLightboxVideoPlayback(item, preservedZoom);
            DispatcherQueue.TryEnqueue(FocusActiveLightboxCloseButton);
        }
    }

    /// <summary>The shown image's size in pixels: what the decoder produced if it has by now, else what the index recorded.</summary>
    private (int Width, int Height) GetLightboxImagePixelSize()
    {
        // A picture decoded smaller than the file (DecodePixelWidth set) doesn't tell the file's own size: use the index's.
        if (LightboxImage.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 } bitmap &&
            (bitmap.DecodePixelWidth <= 0 || ViewModel.LightboxItem is not { Model.Width: > 0, Model.Height: > 0 }))
        {
            return (bitmap.PixelWidth, bitmap.PixelHeight);
        }
        return ViewModel.LightboxItem is { } item ? (item.Model.Width, item.Model.Height) : (0, 0);
    }

    private (int Width, int Height) GetLightboxVideoPixelSize()
    {
        var session = LightboxVideoPlayer.MediaPlayer?.PlaybackSession;
        if (session is { NaturalVideoWidth: > 0, NaturalVideoHeight: > 0 })
        {
            return ((int)session.NaturalVideoWidth, (int)session.NaturalVideoHeight);
        }
        return ViewModel.LightboxItem is { } item ? (item.Model.Width, item.Model.Height) : (0, 0);
    }

    private void UpdateLightboxTopLeftHudPosition()
    {
        if (!ViewModel.IsLightboxOpen)
        {
            LightboxTopLeftHud.VerticalAlignment = VerticalAlignment.Top;
            LightboxTopLeftHud.Margin = new Thickness(16, 12, 16, 0);
            return;
        }

        FrameworkElement activeHud = ViewModel.IsLightboxExpandedLayout
            ? LightboxExpandedBottomHud
            : LightboxControlsHud;

        bool hudAtTop = activeHud.Visibility == Visibility.Visible && activeHud.VerticalAlignment == VerticalAlignment.Top;
        if (!hudAtTop)
        {
            LightboxTopLeftHud.VerticalAlignment = VerticalAlignment.Top;
            LightboxTopLeftHud.Margin = new Thickness(16, 12, 16, 0);
            return;
        }

        double overlayWidth = LightboxOverlay.ActualWidth;
        double topLeftWidth = LightboxTopLeftHud.ActualWidth;
        double hudWidth = activeHud.ActualWidth;
        if (overlayWidth <= 0 || topLeftWidth <= 0 || hudWidth <= 0)
        {
            return;
        }

        double topLeftRight = 16 + topLeftWidth;
        double hudLeft = activeHud.HorizontalAlignment switch
        {
            HorizontalAlignment.Right => overlayWidth - 16 - hudWidth,
            HorizontalAlignment.Center => (overlayWidth - hudWidth) / 2.0,
            _ => 16
        };

        if (hudLeft < topLeftRight + 12)
        {
            LightboxTopLeftHud.VerticalAlignment = VerticalAlignment.Bottom;
            LightboxTopLeftHud.Margin = new Thickness(16, 0, 16, 20);
        }
        else
        {
            LightboxTopLeftHud.VerticalAlignment = VerticalAlignment.Top;
            LightboxTopLeftHud.Margin = new Thickness(16, 12, 16, 0);
        }
    }

    private void UpdateLightboxVideoBottomClearance()
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem?.IsVideo != true)
        {
            LightboxVideoTransportControls.Margin = new Thickness(0);
            return;
        }

        double overlayWidth = LightboxOverlay.ActualWidth;
        double overlayHeight = LightboxOverlay.ActualHeight;
        if (overlayWidth <= 0 || overlayHeight <= 0)
        {
            LightboxVideoTransportControls.Margin = new Thickness(0);
            return;
        }

        var transportBar = FindDescendantByName(LightboxVideoTransportControls, "ControlPanelGrid");
        double barLeft = 0;
        double barRight = overlayWidth;
        double barHeight = 88;
        if (transportBar is { ActualWidth: > 0, ActualHeight: > 0 })
        {
            var barTopLeft = transportBar.TransformToVisual(LightboxOverlay).TransformPoint(new Point(0, 0));
            barLeft = barTopLeft.X;
            barRight = barTopLeft.X + transportBar.ActualWidth;
            barHeight = transportBar.ActualHeight;
        }

        double naturalBarTop = overlayHeight - barHeight;
        double naturalBarBottom = overlayHeight;
        double maxClearance = 0;

        FrameworkElement activeHud = ViewModel.IsLightboxExpandedLayout
            ? LightboxExpandedBottomHud
            : LightboxControlsHud;

        FrameworkElement[] bottomCandidates = [activeHud, LightboxTopLeftHud];
        foreach (var candidate in bottomCandidates)
        {
            if (candidate.Visibility != Visibility.Visible || candidate.VerticalAlignment != VerticalAlignment.Bottom) continue;
            double candWidth = candidate.ActualWidth;
            double candHeight = candidate.ActualHeight;
            if (candWidth <= 0 || candHeight <= 0) continue;

            var candTopLeft = candidate.TransformToVisual(LightboxOverlay).TransformPoint(new Point(0, 0));
            double candLeft = candTopLeft.X;
            double candRight = candTopLeft.X + candWidth;
            double candTop = candTopLeft.Y;
            double candBottom = candTopLeft.Y + candHeight;

            bool overlapsHorizontally = candLeft < barRight && candRight > barLeft;
            bool overlapsVertically = candTop < naturalBarBottom && candBottom > naturalBarTop;
            if (overlapsHorizontally && overlapsVertically)
            {
                maxClearance = Math.Max(maxClearance, Math.Max(0, overlayHeight - candTop) + 8);
            }
        }

        LightboxVideoTransportControls.Margin = maxClearance > 0
            ? new Thickness(0, 0, 0, maxClearance)
            : new Thickness(0);
    }

    private void LightboxHud_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateLightboxTopLeftHudPosition();
        UpdateLightboxVideoBottomClearance();
    }

    private void ApplyLightboxVideoViewMode(bool resetPan)
    {
        if (resetPan)
        {
            _lightboxVideoZoomFactor = 1.0f;
            _lightboxVideoPanCenterX = 0.5;
            _lightboxVideoPanCenterY = 0.5;
        }

        UpdateLightboxVideoBottomClearance();
        double hostW = Math.Max(320, LightboxOverlay.ActualWidth > 32 ? LightboxOverlay.ActualWidth : RootGrid.ActualWidth);
        double hostH = Math.Max(240, LightboxOverlay.ActualHeight > 32 ? LightboxOverlay.ActualHeight : RootGrid.ActualHeight);
        var (pixelW, pixelH) = GetLightboxVideoPixelSize();

        // Keep LightboxVideoPlayer full-window at all times so MediaTransportControls stay docked to the bottom of the screen,
        // and size only the inner MediaPlayerPresenter to the desired video frame dimensions.
        LightboxVideoPlayer.HorizontalAlignment = HorizontalAlignment.Stretch;
        LightboxVideoPlayer.VerticalAlignment = VerticalAlignment.Stretch;
        LightboxVideoPlayer.Width = double.NaN;
        LightboxVideoPlayer.Height = double.NaN;
        LightboxVideoPlayer.Stretch = Stretch.Uniform;

        LightboxVideoPlayer.ApplyTemplate();
        var presenter = FindDescendantByName(LightboxVideoPlayer, "MediaPlayerPresenter");

        if (pixelW <= 0 || pixelH <= 0)
        {
            if (presenter is not null)
            {
                presenter.HorizontalAlignment = HorizontalAlignment.Stretch;
                presenter.VerticalAlignment = VerticalAlignment.Stretch;
                presenter.Width = double.NaN;
                presenter.Height = double.NaN;
            }
            _lightboxVideoDesiredWidth = hostW;
            _lightboxVideoDesiredHeight = hostH;
            TrySetVideoNormalizedSourceRect(new Rect(0, 0, 1, 1));
            UpdateLightboxModeIndicator();
            return;
        }

        double pixelScale = DevicePixelScale;
        double natW = pixelW / pixelScale;
        double natH = pixelH / pixelScale;
        double fitScale = Math.Min(hostW / natW, hostH / natH);
        if (!ViewModel.Settings.LightboxFitSmallImages && fitScale > 1.0)
        {
            fitScale = 1.0;
        }

        double baseScale = _lightboxFitToWindow ? fitScale : 1.0;
        double baseW = natW * baseScale;
        double baseH = natH * baseScale;
        double desiredW = baseW * _lightboxVideoZoomFactor;
        double desiredH = baseH * _lightboxVideoZoomFactor;
        _lightboxVideoDesiredWidth = desiredW;
        _lightboxVideoDesiredHeight = desiredH;

        // Always keep Stretch.Uniform and full NormalizedSourceRect so aspect ratio is never distorted or letterboxed,
        // and apply uniform GPU scale + pan via CompositeTransform on MediaPlayerPresenter.
        LightboxVideoPlayer.Stretch = Stretch.Uniform;
        TrySetVideoNormalizedSourceRect(new Rect(0, 0, 1, 1));

        var playerVisual = ElementCompositionPreview.GetElementVisual(LightboxVideoPlayer);
        playerVisual.Clip ??= playerVisual.Compositor.CreateInsetClip();

        if (presenter is not null)
        {
            presenter.HorizontalAlignment = HorizontalAlignment.Center;
            presenter.VerticalAlignment = VerticalAlignment.Center;
            presenter.Width = baseW;
            presenter.Height = baseH;

            double translateX = 0;
            if (desiredW > hostW + 0.5)
            {
                double halfVisibleW = (hostW / desiredW) / 2.0;
                _lightboxVideoPanCenterX = Math.Clamp(_lightboxVideoPanCenterX, halfVisibleW, 1.0 - halfVisibleW);
                translateX = (0.5 - _lightboxVideoPanCenterX) * desiredW;
            }
            else
            {
                _lightboxVideoPanCenterX = 0.5;
            }

            double translateY = 0;
            if (desiredH > hostH + 0.5)
            {
                double halfVisibleH = (hostH / desiredH) / 2.0;
                _lightboxVideoPanCenterY = Math.Clamp(_lightboxVideoPanCenterY, halfVisibleH, 1.0 - halfVisibleH);
                translateY = (0.5 - _lightboxVideoPanCenterY) * desiredH;
            }
            else
            {
                _lightboxVideoPanCenterY = 0.5;
            }

            if (presenter.RenderTransform is not CompositeTransform videoTransform)
            {
                videoTransform = new CompositeTransform();
                presenter.RenderTransform = videoTransform;
            }

            videoTransform.CenterX = baseW / 2.0;
            videoTransform.CenterY = baseH / 2.0;
            videoTransform.ScaleX = _lightboxVideoZoomFactor;
            videoTransform.ScaleY = _lightboxVideoZoomFactor;
            videoTransform.TranslateX = translateX;
            videoTransform.TranslateY = translateY;
        }

        UpdateLightboxModeIndicator();
    }

    private void TrySetVideoNormalizedSourceRect(Rect rect)
    {
        try
        {
            if (LightboxVideoPlayer.MediaPlayer?.PlaybackSession is { } session)
            {
                session.NormalizedSourceRect = rect;
            }
        }
        catch
        {
            // MediaPlayer pipeline may not be initialized yet; MediaOpened re-applies.
        }
    }

    private void ApplyLightboxViewMode(bool resetScroll)
    {
        if (ViewModel.LightboxItem?.IsVideo == true && LightboxVideoPlayer.Visibility == Visibility.Visible)
        {
            ApplyLightboxVideoViewMode(resetPan: resetScroll);
            return;
        }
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
            // Original 100%: one image pixel per device pixel. The size is spelled out (pixels / scale) because an image
            // left to its natural size is drawn at its pixel count in layout units, i.e. 150% too big on a 150% display.
            LightboxImage.MaxWidth = double.PositiveInfinity;
            LightboxImage.MaxHeight = double.PositiveInfinity;
            var (pixelWidth, pixelHeight) = GetLightboxImagePixelSize();
            if (pixelWidth > 0 && pixelHeight > 0)
            {
                double pixelScale = DevicePixelScale;
                LightboxImage.Width = pixelWidth / pixelScale;
                LightboxImage.Height = pixelHeight / pixelScale;
                LightboxImage.Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
            }
            else
            {
                // Size not known yet (the image is still opening; LoadLightboxContent re-applies this when it has).
                LightboxImage.Width = double.NaN;
                LightboxImage.Height = double.NaN;
                LightboxImage.Stretch = Microsoft.UI.Xaml.Media.Stretch.None;
            }
            if (resetScroll)
            {
                LightboxZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
            }
        }

        UpdateLightboxModeIndicator();

        // 100% always wants the full picture. In Fit a reset zoom may not have landed yet (the ZoomFactor read now can still be
        // the previous picture's), and at zoom 1 nothing more is needed anyway: ViewChanged checks again once it has settled.
        if (!resetScroll || !_lightboxFitToWindow) SharpenLightboxImageIfNeeded();
    }

    private bool IsLightboxVideoPlayerActive =>
        ViewModel.LightboxItem?.IsVideo == true && LightboxVideoPlayer.Visibility == Visibility.Visible;

    private bool _lightboxTitleBarDisabled;

    private void UpdateLightboxTitleBarPassthrough()
    {
        if (_hostWindow is null) return;
        bool shouldDisable = ViewModel.IsLightboxOpen;
        if (shouldDisable == _lightboxTitleBarDisabled) return;
        _lightboxTitleBarDisabled = shouldDisable;

        // Swap Window.SetTitleBar to a 0x0 element while Lightbox is open so rapid clicks on top HUD
        // buttons never trigger titlebar double-click, then restore AppTitleBar cleanly on close.
        _hostWindow.SetTitleBar(shouldDisable ? LightboxNoDragTitleBar : AppTitleBar);
    }

    private void UpdateLightboxModeIndicator()
    {
        float zoom = IsLightboxVideoPlayerActive ? _lightboxVideoZoomFactor : LightboxZoomViewer.ZoomFactor;
        bool isDefaultZoom = Math.Abs(zoom - 1.0f) < 0.02f;

        LightboxFitButton.IsChecked = _lightboxFitToWindow && isDefaultZoom;
        LightboxOriginalButton.IsChecked = !_lightboxFitToWindow && isDefaultZoom;
        LightboxExpandedFitButton.IsChecked = _lightboxFitToWindow && isDefaultZoom;
        LightboxExpandedOriginalButton.IsChecked = !_lightboxFitToWindow && isDefaultZoom;

        string zoomLabel = isDefaultZoom ? Strings.LightboxOriginalPercent : $"{Math.Round(zoom * 100)}%";
        LightboxOriginalButton.Content = zoomLabel;
        LightboxExpandedOriginalButton.Content = zoomLabel;

        UpdateLightboxPanCursor();
    }

    private void LightboxZoomViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (ViewModel.IsLightboxOpen)
        {
            UpdateLightboxModeIndicator();
            if (!args.IsIntermediate) SharpenLightboxImageIfNeeded();   // zoomed in past the fitted size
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
            ViewModel.PersistCurrentSettings();
        }
        ApplyLightboxViewMode(resetScroll: true);
        FocusActiveLightboxCloseButton();
    }

    private void LightboxOriginal_Click(object sender, RoutedEventArgs args)
    {
        _lightboxFitToWindow = false;
        if (ViewModel.Settings.LightboxFitToWindow)
        {
            ViewModel.Settings.LightboxFitToWindow = false;
            ViewModel.PersistCurrentSettings();
        }
        ApplyLightboxViewMode(resetScroll: true);
        FocusActiveLightboxCloseButton();
    }

    private void LightboxTopLeftHud_PointerEntered(object sender, PointerRoutedEventArgs args) => LightboxTopLeftHud.Opacity = 1.0;
    private void LightboxTopLeftHud_PointerExited(object sender, PointerRoutedEventArgs args) => LightboxTopLeftHud.Opacity = 0.45;

    private void LightboxOverlay_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateLightboxTopLeftHudPosition();
        UpdateLightboxVideoBottomClearance();
        if (ViewModel.IsLightboxOpen && ViewModel.LightboxItem?.IsVideo == true)
        {
            ApplyLightboxVideoViewMode(resetPan: false);
        }
    }

    private void ZoomLightboxImageCentered(float nextZoom)
    {
        float oldZoom = Math.Max(0.01f, LightboxZoomViewer.ZoomFactor);
        double viewportWidth = LightboxZoomViewer.ViewportWidth;
        double viewportHeight = LightboxZoomViewer.ViewportHeight;
        double centerX = (LightboxZoomViewer.HorizontalOffset + viewportWidth / 2.0) / oldZoom;
        double centerY = (LightboxZoomViewer.VerticalOffset + viewportHeight / 2.0) / oldZoom;
        double targetOffsetX = Math.Max(0, centerX * nextZoom - viewportWidth / 2.0);
        double targetOffsetY = Math.Max(0, centerY * nextZoom - viewportHeight / 2.0);
        LightboxZoomViewer.ChangeView(targetOffsetX, targetOffsetY, nextZoom);
    }

    private void LightboxZoomIn_Click(object sender, RoutedEventArgs args)
    {
        if (IsLightboxVideoPlayerActive)
        {
            _lightboxVideoZoomFactor = Math.Min(8.0f, _lightboxVideoZoomFactor * 1.25f);
            ApplyLightboxVideoViewMode(resetPan: false);
            FocusActiveLightboxCloseButton();
            return;
        }
        float nextZoom = Math.Min(8.0f, LightboxZoomViewer.ZoomFactor * 1.25f);
        ZoomLightboxImageCentered(nextZoom);
        UpdateLightboxModeIndicator();
        FocusActiveLightboxCloseButton();
    }

    private void LightboxZoomOut_Click(object sender, RoutedEventArgs args)
    {
        if (IsLightboxVideoPlayerActive)
        {
            _lightboxVideoZoomFactor = Math.Max(0.25f, _lightboxVideoZoomFactor / 1.25f);
            ApplyLightboxVideoViewMode(resetPan: false);
            FocusActiveLightboxCloseButton();
            return;
        }
        float nextZoom = Math.Max(0.25f, LightboxZoomViewer.ZoomFactor / 1.25f);
        ZoomLightboxImageCentered(nextZoom);
        UpdateLightboxModeIndicator();
        FocusActiveLightboxCloseButton();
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

    private bool CanPanLightboxVideo()
    {
        if (!ViewModel.IsLightboxOpen || LightboxVideoPlayer.Visibility != Visibility.Visible) return false;
        double hostW = LightboxOverlay.ActualWidth > 32 ? LightboxOverlay.ActualWidth : RootGrid.ActualWidth;
        double hostH = LightboxOverlay.ActualHeight > 32 ? LightboxOverlay.ActualHeight : RootGrid.ActualHeight;
        return _lightboxVideoDesiredWidth > hostW + 1 || _lightboxVideoDesiredHeight > hostH + 1;
    }

    private void UpdateLightboxPanCursor()
    {
        if (_isPanning || _isPanningVideo)
        {
            ProtectedCursor = _grabbingCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        }
        else if ((_isPointerOverLightboxImage && CanPanLightboxImage()) || (_isPointerOverLightboxVideo && CanPanLightboxVideo()))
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
        DispatcherQueue.TryEnqueue(() => FocusActiveLightboxCloseButton());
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
        DispatcherQueue.TryEnqueue(() => FocusActiveLightboxCloseButton());
    }

    private void LightboxZoomViewer_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        _isPanning = false;
        UpdateLightboxPanCursor();
    }

    private bool IsOverVideoTransportControls(PointerRoutedEventArgs args)
    {
        double playerHeight = LightboxVideoPlayer.ActualHeight;
        if (playerHeight <= 0) return true;
        double y = args.GetCurrentPoint(LightboxVideoPlayer).Position.Y;
        return y >= playerHeight - 92;
    }

    private void LightboxVideoPlayer_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        _isPointerOverLightboxVideo = !IsOverVideoTransportControls(args);
        UpdateLightboxPanCursor();
    }

    private void LightboxVideoPlayer_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        _isPointerOverLightboxVideo = false;
        if (!_isPanningVideo)
        {
            UpdateLightboxPanCursor();
        }
    }

    private void LightboxOverlay_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        // Defer until after MediaPlayerElement / MediaTransportControls / ScrollViewer finish pointer-release handling.
        DispatcherQueue.TryEnqueue(() => EnsureLightboxKeyboardFocus(onlyIfOutsideOverlay: false));
    }

    private void OnGlobalFocusLost(object? sender, FocusManagerLostFocusEventArgs args)
    {
        if (!ViewModel.IsLightboxOpen) return;
        DispatcherQueue.TryEnqueue(() => EnsureLightboxKeyboardFocus(onlyIfOutsideOverlay: true));
    }

    private void EnsureLightboxKeyboardFocus(bool onlyIfOutsideOverlay)
    {
        if (!ViewModel.IsLightboxOpen || XamlRoot is null ||
            DialogBackdropScrim.Visibility == Visibility.Visible ||
            _isLightboxRatingFlyoutOpen || _isLightboxTagsFlyoutOpen ||
            HasOpenLightDismissPopup())
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox or AutoSuggestBox) return;

        if (onlyIfOutsideOverlay)
        {
            if (focused is DependencyObject focusedDep && IsDescendantOf(focusedDep, LightboxOverlay))
            {
                return;
            }
        }
        else
        {
            if (focused is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or Slider)
            {
                return;
            }
        }

        FocusActiveLightboxCloseButton();
    }

    private bool HasOpenLightDismissPopup()
    {
        if (XamlRoot is null) return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
        {
            if (popup.IsLightDismissEnabled) return true;
        }
        return false;
    }

    private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void LightboxVideoPlayer_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (IsOverVideoTransportControls(args)) return;

        var props = args.GetCurrentPoint(LightboxVideoPlayer).Properties;
        if (props.IsLeftButtonPressed && CanPanLightboxVideo())
        {
            _isPanningVideo = true;
            _videoPanStartPoint = args.GetCurrentPoint(LightboxOverlay).Position;
            _videoPanStartCenterX = _lightboxVideoPanCenterX;
            _videoPanStartCenterY = _lightboxVideoPanCenterY;
            LightboxVideoPlayer.CapturePointer(args.Pointer);
            ProtectedCursor = _grabbingCursor ?? InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        }

        // Defer focus restore until after MediaPlayerElement finishes its internal pointer handling
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.IsLightboxOpen && !_isLightboxRatingFlyoutOpen && !_isLightboxTagsFlyoutOpen)
            {
                FocusActiveLightboxCloseButton();
            }
        });
    }

    private void LightboxVideoPlayer_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_isPanningVideo)
        {
            _isPointerOverLightboxVideo = !IsOverVideoTransportControls(args);
            UpdateLightboxPanCursor();
            return;
        }

        if (_lightboxVideoDesiredWidth <= 0 || _lightboxVideoDesiredHeight <= 0) return;
        var current = args.GetCurrentPoint(LightboxOverlay).Position;
        double deltaX = current.X - _videoPanStartPoint.X;
        double deltaY = current.Y - _videoPanStartPoint.Y;
        _lightboxVideoPanCenterX = _videoPanStartCenterX - (deltaX / _lightboxVideoDesiredWidth);
        _lightboxVideoPanCenterY = _videoPanStartCenterY - (deltaY / _lightboxVideoDesiredHeight);
        ApplyLightboxVideoViewMode(resetPan: false);
    }

    private void LightboxVideoPlayer_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_isPanningVideo)
        {
            _isPanningVideo = false;
            LightboxVideoPlayer.ReleasePointerCapture(args.Pointer);
            UpdateLightboxPanCursor();
        }
    }

    private void LightboxVideoPlayer_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        _isPanningVideo = false;
        UpdateLightboxPanCursor();
    }

    private void LightboxVideoPlayer_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem?.IsVideo != true) return;
        int delta = args.GetCurrentPoint(LightboxVideoPlayer).Properties.MouseWheelDelta;
        if (delta == 0) return;

        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrlDown)
        {
            float factor = delta > 0 ? 1.15f : (1.0f / 1.15f);
            _lightboxVideoZoomFactor = Math.Clamp(_lightboxVideoZoomFactor * factor, 0.25f, 8.0f);
            ApplyLightboxVideoViewMode(resetPan: false);
            args.Handled = true;
            return;
        }

        if (CanPanLightboxVideo()) return;

        var now = DateTime.UtcNow;
        if ((now - _lastLightboxWheelNavUtc).TotalMilliseconds >= 180)
        {
            _lastLightboxWheelNavUtc = now;
            NavigateLightbox(delta < 0 ? 1 : -1);
        }
        args.Handled = true;
    }

    private void CloseLightboxViewer()
    {
        StopLightboxSlideAnimation();
        UpdateLightboxTitleBarPassthrough();
        if (_deferredInspectorEdit is { HasChanges: true })
        {
            _ = FlushDeferredInspectorEditAsync();
        }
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
        _isPanningVideo = false;
        _isPointerOverLightboxVideo = false;
        _isLightboxRatingFlyoutOpen = false;
        _isLightboxTagsFlyoutOpen = false;
        _suspendedLightboxVideoPath = null;
        _lightboxTagsFlyoutTarget = null;
        _lightboxTagsInitialState = null;
        _lightboxTagsCurrentState = null;
        LightboxRatingFlyout.Hide();
        LightboxTagsFlyout.Hide();
        LightboxAddTagFlyout.Hide();
        UpdateLightboxTitleBarPassthrough();
        ProtectedCursor = null;

        CancelLightboxPrefetch();
        CancelLightboxSharpen();
        var lightboxBitmaps = _lightboxBitmapCache.Values.ToList();
        _lightboxBitmapCache.Clear();

        CancelLightboxReplayFrameLoad();
        ReleaseVideoPlayerSource(LightboxVideoPlayer, disposePlayer: true);
        LightboxVideoPlayer.Visibility = Visibility.Collapsed;
        LightboxVideoReplayOverlay.Visibility = Visibility.Collapsed;
        LightboxOverlay.Opacity = 0.0;
        LightboxOverlay.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
        LightboxImage.Opacity = 1.0;
        ViewModel.CloseLightbox();
        _hostWindow?.SetTitleBar(AppTitleBar);
        _ = FlushDeferredLightboxVideoEditAsync();

        // Return focus programmatically to the selected item in the center pane instead of letting WinUI
        // dump focus onto sidebar buttons or jump scroll back to the top of the grid.
        var focusTarget = ViewModel.PrimarySelectedItem ?? closingItem;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.IsGrouped)
            {
                GroupedMediaScrollViewer.Focus(FocusState.Programmatic);
                if (focusTarget is not null)
                {
                    for (int groupIndex = 0; groupIndex < ViewModel.GroupedMediaItems.Count; groupIndex++)
                    {
                        int itemIndex = ViewModel.GroupedMediaItems[groupIndex].Items.IndexOf(focusTarget);
                        if (itemIndex >= 0)
                        {
                            BringGroupedItemIntoView(groupIndex, itemIndex, animateScroll: false);
                            break;
                        }
                    }
                }
            }
            else if (ViewModel.IsGeometryLayout)
            {
                FlatGeometryScrollViewer.Focus(FocusState.Programmatic);
                if (focusTarget is not null)
                {
                    int itemIndex = ViewModel.MediaItems.IndexOf(focusTarget);
                    if (itemIndex >= 0)
                    {
                        var element = FlatGeometryRepeater.GetOrCreateElement(itemIndex);
                        element?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                    }
                }
            }
            else
            {
                if (focusTarget is not null)
                {
                    if (!ReferenceEquals(MediaGridView.SelectedItem, focusTarget) &&
                        !MediaGridView.SelectedItems.Contains(focusTarget))
                    {
                        MediaGridView.SelectedItem = focusTarget;
                    }
                    MediaGridView.ScrollIntoView(focusTarget, ScrollIntoViewAlignment.Default);
                    var container = MediaGridView.ContainerFromItem(focusTarget) as Control;
                    if (container is null)
                    {
                        MediaGridView.UpdateLayout();
                        container = MediaGridView.ContainerFromItem(focusTarget) as Control;
                    }
                    if (container is not null)
                    {
                        container.Focus(FocusState.Programmatic);
                        return;
                    }

                    // ScrollIntoView can realize the container asynchronously on the next frame; do not fall back to
                    // MediaGridView.Focus() here because that would jump focus and scroll back to item 0.
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (!ViewModel.IsLightboxOpen && !ViewModel.UsesRepeaterSelection &&
                            MediaGridView.ContainerFromItem(focusTarget) is Control deferredContainer)
                        {
                            deferredContainer.Focus(FocusState.Programmatic);
                        }
                    });
                    return;
                }
                MediaGridView.Focus(FocusState.Programmatic);
            }
        });

        // The lightbox's pictures are freed once nothing shows them: right away, or after the closing morph (which shows one).
        if (closingItem is not null && fromRect.HasValue && morphSource is not null &&
            FindTileImageElement(closingItem) is FrameworkElement targetFe && targetFe.ActualWidth > 10 && targetFe.ActualHeight > 10)
        {
            var toRect = targetFe.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, targetFe.ActualWidth, targetFe.ActualHeight));
            RunMorphAnimation(morphSource, fromRect.Value, toRect, durationMs: 280, FreeLightboxBitmapsAfterMorph);
            _lightboxBitmapsAfterMorph = lightboxBitmaps;
        }
        else
        {
            foreach (var bitmap in lightboxBitmaps) FreeOwnBitmap(bitmap);
        }
    }

    /// <summary>The closed lightbox's pictures, freed when its closing morph ends or another morph cuts it short.</summary>
    private List<BitmapImage>? _lightboxBitmapsAfterMorph;

    private void FreeLightboxBitmapsAfterMorph()
    {
        var bitmaps = _lightboxBitmapsAfterMorph;
        _lightboxBitmapsAfterMorph = null;
        if (bitmaps is null) return;
        foreach (var bitmap in bitmaps) FreeOwnBitmap(bitmap);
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

    private async void NavigateLightbox(int delta)
    {
        var previousItem = ViewModel.LightboxItem;
        if (previousItem is null) return;

        if (_deferredLightboxVideoEdit is { HasChanges: true } &&
            ReferenceEquals(_deferredLightboxVideoEdit.Item, previousItem))
        {
            await FlushDeferredLightboxVideoEditAsync();
            if (!ViewModel.IsLightboxOpen) return;
            if (!ReferenceEquals(ViewModel.LightboxItem, previousItem))
            {
                // Flushing removed previousItem from the active filter and auto-advanced to the next item.
                // Forward navigation is already on the right item; backward navigation steps back one.
                if (delta > 0) return;
                ViewModel.StepLightbox(delta);
                LoadAndSlideLightbox(null, null, delta);
                return;
            }
        }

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

        LoadAndSlideLightbox(outgoingSource, outgoingRect, delta);
    }

    private void LoadAndSlideLightbox(ImageSource? outgoingSource, Rect? outgoingRect, int delta)
    {
        StopLightboxSlideAnimation();
        UpdateLightboxTitleBarPassthrough();
        if (_deferredInspectorEdit is { HasChanges: true })
        {
            _ = FlushDeferredInspectorEditAsync();
        }
        LoadLightboxContent(delta);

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
        UpdateLightboxTitleBarPassthrough();
        if (_deferredInspectorEdit is { HasChanges: true })
        {
            _ = FlushDeferredInspectorEditAsync();
        }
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

    private void OnSelectionAutoAdvanced(MediaItemViewModel item)
    {
        SyncGridSelectionToItem(item);
        UpdateInspectorPreview();
        if (!ViewModel.UsesRepeaterSelection && !ViewModel.IsLightboxOpen &&
            MediaGridView.ContainerFromItem(item) is Control container)
        {
            container.Focus(FocusState.Programmatic);
        }
    }

    private void OnLightboxItemAutoAdvanced()
    {
        if (LightboxOverlay.Visibility != Visibility.Visible) return;

        ImageSource? outgoingSource = null;
        Rect? outgoingRect = null;
        if (LightboxZoomViewer.Visibility == Visibility.Visible &&
            LightboxImage.Source is not null &&
            LightboxImage.ActualWidth > 10 &&
            LightboxImage.ActualHeight > 10)
        {
            outgoingSource = LightboxImage.Source;
            outgoingRect = LightboxImage.TransformToVisual(LightboxOverlay)
                .TransformBounds(new Rect(0, 0, LightboxImage.ActualWidth, LightboxImage.ActualHeight));
        }

        LoadAndSlideLightbox(outgoingSource, outgoingRect, delta: 1);
    }

    private void OnLightboxCloseRequested()
    {
        if (LightboxOverlay.Visibility == Visibility.Visible)
        {
            CloseLightboxViewer();
        }
    }

    private void FocusActiveLightboxCloseButton()
    {
        var button = ViewModel.IsLightboxExpandedLayout ? LightboxExpandedCloseButton : LightboxCloseButton;
        button.Focus(FocusState.Programmatic);
    }

    private void OpenLightboxTagsFlyout()
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is null) return;
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }
        if (ViewModel.IsLightboxExpandedLayout)
        {
            ShowLightboxAddTagFlyoutAtFixedPosition();
        }
        else
        {
            LightboxTagsFlyout.ShowAt(LightboxTagsButton);
        }
    }

    private void LightboxAddTagButton_Click(object sender, RoutedEventArgs args)
    {
        ShowLightboxAddTagFlyoutAtFixedPosition();
    }

    private void ShowLightboxAddTagFlyoutAtFixedPosition()
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is null) return;
        // Anchor to LightboxOverlay at a fixed point so adding chips (which widens the bar) never shifts the flyout.
        bool isAtTop = ViewModel.Settings.LightboxControlsPosition < 2;
        double anchorY = isAtTop ? LightboxAddTagButton.ActualHeight : 0;
        var anchor = LightboxAddTagButton.TransformToVisual(LightboxOverlay)
            .TransformPoint(new Point(LightboxAddTagButton.ActualWidth / 2, anchorY));
        LightboxAddTagFlyout.ShowAt(LightboxOverlay, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = new Point(anchor.X, isAtTop ? anchor.Y + 8 : Math.Max(16, anchor.Y - 8)),
            Placement = isAtTop
                ? Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom
                : Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top
        });
    }

    private async void LightboxRemoveTagChip_Click(object sender, RoutedEventArgs args)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is not { } item) return;
        if (sender is not Button { Tag: string tagName } || string.IsNullOrWhiteSpace(tagName)) return;
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }

        if (ShouldDeferLightboxVideoEdit(item))
        {
            QueueDeferredLightboxVideoTags(item, Array.Empty<string>(), new[] { tagName });
        }
        else
        {
            await ViewModel.ApplyTagDiffToItemsAsync(new[] { item }, Array.Empty<string>(), new[] { tagName });
        }

        ViewModel.NotifyLightboxToolbarState();
        // Removing a chip destroys the clicked Button; restore focus so Left/Right/Esc shortcuts keep working.
        DispatcherQueue.TryEnqueue(FocusActiveLightboxCloseButton);
    }

    private void LightboxAddTagFlyout_Opening(object sender, object args)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is null)
        {
            LightboxAddTagFlyout.Hide();
            return;
        }
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            LightboxAddTagFlyout.Hide();
            return;
        }

        _isLightboxTagsFlyoutOpen = true;
        LightboxAddTagFilterBox.Text = string.Empty;
        LightboxAddTagScrollViewer.MaxHeight = Math.Max(200, RootGrid.ActualHeight - 210);
        RebuildLightboxAddTagList();
    }

    private void LightboxAddTagFlyout_Opened(object sender, object args)
    {
        LightboxAddTagFilterBox.Focus(FocusState.Programmatic);
    }

    private void LightboxAddTagFlyout_Closed(object sender, object args)
    {
        _isLightboxTagsFlyoutOpen = false;
        if (ViewModel.IsLightboxOpen)
        {
            DispatcherQueue.TryEnqueue(FocusActiveLightboxCloseButton);
        }
    }

    private void LightboxAddTagFilterBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        RebuildLightboxAddTagList();
    }

    private void LightboxAddTagFlyoutContent_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            LightboxAddTagFlyout.Hide();
        }
    }

    private async void LightboxAddTagFilterBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            await AssignTypedTagFromExpandedFlyoutAsync();
        }
        else if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            LightboxAddTagFlyout.Hide();
        }
    }

    private async void LightboxAddTagCreateNew_Click(object sender, RoutedEventArgs args)
    {
        await AssignTypedTagFromExpandedFlyoutAsync();
    }

    private async Task AssignTypedTagFromExpandedFlyoutAsync()
    {
        string typed = LightboxAddTagFilterBox.Text.Trim();
        if (typed.Length == 0) return;

        await AssignSingleTagInLightboxAsync(typed);
        LightboxAddTagFilterBox.Text = string.Empty;
        RebuildLightboxAddTagList();
    }

    private async Task AssignSingleTagInLightboxAsync(string tagName)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is not { } item) return;
        if (string.IsNullOrWhiteSpace(tagName)) return;
        if (item.Model.Tags.Contains(tagName, StringComparer.OrdinalIgnoreCase)) return;

        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }

        if (ShouldDeferLightboxVideoEdit(item))
        {
            QueueDeferredLightboxVideoTags(item, new[] { tagName }, Array.Empty<string>());
        }
        else
        {
            await ViewModel.ApplyTagDiffToItemsAsync(new[] { item }, new[] { tagName }, Array.Empty<string>());
        }

        ViewModel.NotifyLightboxToolbarState();
        // Removing a chip destroys the clicked Button; restore focus so Left/Right/Esc shortcuts keep working.
        DispatcherQueue.TryEnqueue(FocusActiveLightboxCloseButton);
    }

    private void RebuildLightboxAddTagList()
    {
        LightboxAddTagListPanel.Children.Clear();
        if (ViewModel.LightboxItem is not { } item) return;

        var assigned = new HashSet<string>(item.Model.Tags, StringComparer.OrdinalIgnoreCase);
        string filter = LightboxAddTagFilterBox.Text.Trim();

        var availableTags = ViewModel.AllTagNames
            .Where(tag => !assigned.Contains(tag) &&
                          (filter.Length == 0 || tag.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (availableTags.Count == 0)
        {
            LightboxAddTagListPanel.Children.Add(new TextBlock
            {
                Text = Strings.LightboxNoAvailableTags,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 6, 4, 6)
            });
            return;
        }

        foreach (string tag in availableTags)
        {
            var tagButton = new Button
            {
                Content = tag,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
                RequestedTheme = ElementTheme.Dark,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Padding = new Thickness(8, 6, 8, 6),
                Tag = tag
            };
            tagButton.Click += async (btnSender, _) =>
            {
                if (btnSender is Button { Tag: string chosenTag })
                {
                    LightboxAddTagFilterBox.Focus(FocusState.Programmatic);
                    await AssignSingleTagInLightboxAsync(chosenTag);
                    RebuildLightboxAddTagList();
                }
            };
            LightboxAddTagListPanel.Children.Add(tagButton);
        }
    }

    private async void LightboxExpandedRatingControl_ValueChanged(RatingControl sender, object args)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is not { } item) return;
        int stars = sender.Value > 0 ? (int)Math.Round(sender.Value) : 0;
        if (item.Rating == stars) return;
        await ApplyLightboxRatingAsync(stars);
        DispatcherQueue.TryEnqueue(FocusActiveLightboxCloseButton);
    }

    private async void LightboxClearRating_Click(object sender, RoutedEventArgs args)
    {
        await ApplyLightboxRatingAsync(0);
        DispatcherQueue.TryEnqueue(FocusActiveLightboxCloseButton);
    }

    private void LightboxTagsFlyout_Opening(object sender, object args)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is not { } item)
        {
            LightboxTagsFlyout.Hide();
            return;
        }
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            LightboxTagsFlyout.Hide();
            return;
        }

        _isLightboxTagsFlyoutOpen = true;
        _lightboxTagsFlyoutTarget = item;
        _lightboxTagsInitialState = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        _lightboxTagsCurrentState = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        var allTagSet = new HashSet<string>(ViewModel.AllTagNames, StringComparer.OrdinalIgnoreCase);
        foreach (var tag in item.Model.Tags)
        {
            allTagSet.Add(tag);
        }

        foreach (var tag in allTagSet)
        {
            bool hasTag = item.Model.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
            _lightboxTagsInitialState[tag] = hasTag;
            _lightboxTagsCurrentState[tag] = hasTag;
        }

        LightboxTagsFilterBox.Text = string.Empty;
        LightboxTagsScrollViewer.MaxHeight = Math.Max(220, RootGrid.ActualHeight - 190);
        RebuildLightboxTagsCheckBoxes();
    }

    private void LightboxTagsFlyout_Opened(object sender, object args)
    {
        LightboxTagsFilterBox.Focus(FocusState.Programmatic);
    }

    private async void LightboxTagsFlyout_Closed(object sender, object args)
    {
        _isLightboxTagsFlyoutOpen = false;
        var target = _lightboxTagsFlyoutTarget;
        var initial = _lightboxTagsInitialState;
        var current = _lightboxTagsCurrentState;
        _lightboxTagsFlyoutTarget = null;
        _lightboxTagsInitialState = null;
        _lightboxTagsCurrentState = null;

        if (target is not null && initial is not null && current is not null)
        {
            // Commit any typed new tag that doesn't match an existing tag name.
            var pendingText = LightboxTagsFilterBox.Text.Trim();
            if (pendingText.Length > 0 &&
                !current.Keys.Any(name => name.Contains(pendingText, StringComparison.OrdinalIgnoreCase)))
            {
                if (!initial.ContainsKey(pendingText)) initial[pendingText] = false;
                current[pendingText] = true;
            }

            var toAdd = new List<string>();
            var toRemove = new List<string>();
            foreach (var pair in current)
            {
                bool before = initial.TryGetValue(pair.Key, out var prev) && prev;
                if (pair.Value == before) continue;
                if (pair.Value) toAdd.Add(pair.Key);
                else toRemove.Add(pair.Key);
            }

            if (toAdd.Count > 0 || toRemove.Count > 0)
            {
                if (ShouldDeferLightboxVideoEdit(target))
                {
                    QueueDeferredLightboxVideoTags(target, toAdd, toRemove);
                }
                else
                {
                    await ViewModel.ApplyTagDiffToItemsAsync(new[] { target }, toAdd, toRemove);
                }
            }
        }

        if (ViewModel.IsLightboxOpen)
        {
            DispatcherQueue.TryEnqueue(() => FocusActiveLightboxCloseButton());
        }
    }

    private void LightboxTagsFilterBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        RebuildLightboxTagsCheckBoxes();
    }

    private void LightboxTagsFilterBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            AddNewLightboxTagFromBox();
        }
    }

    private void LightboxTagsAddNew_Click(object sender, RoutedEventArgs args)
    {
        AddNewLightboxTagFromBox();
    }

    private void AddNewLightboxTagFromBox()
    {
        if (_lightboxTagsCurrentState is null || _lightboxTagsInitialState is null) return;
        var newTag = LightboxTagsFilterBox.Text.Trim();
        if (newTag.Length == 0) return;

        if (!_lightboxTagsInitialState.ContainsKey(newTag))
        {
            _lightboxTagsInitialState[newTag] = false;
        }
        _lightboxTagsCurrentState[newTag] = true;
        LightboxTagsFilterBox.Text = string.Empty;
        RebuildLightboxTagsCheckBoxes();
    }

    private void RebuildLightboxTagsCheckBoxes()
    {
        LightboxTagsCheckBoxPanel.Children.Clear();
        if (_lightboxTagsCurrentState is null) return;

        var filter = LightboxTagsFilterBox.Text.Trim();
        var orderedTags = _lightboxTagsCurrentState.Keys
            .Where(name => filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(name => _lightboxTagsCurrentState[name])
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase);

        foreach (var tagName in orderedTags)
        {
            var checkBox = new CheckBox
            {
                Content = tagName,
                IsChecked = _lightboxTagsCurrentState[tagName],
                MinHeight = 30
            };
            checkBox.Checked += (_, _) =>
            {
                if (_lightboxTagsCurrentState is not null) _lightboxTagsCurrentState[tagName] = true;
            };
            checkBox.Unchecked += (_, _) =>
            {
                if (_lightboxTagsCurrentState is not null) _lightboxTagsCurrentState[tagName] = false;
            };
            LightboxTagsCheckBoxPanel.Children.Add(checkBox);
        }
    }

    private void LightboxRatingFlyout_Opening(object sender, object args)
    {
        _isLightboxRatingFlyoutOpen = true;
        int currentRating = ViewModel.LightboxItem?.Rating ?? 0;
        LightboxRating5Item.IsChecked = currentRating == 5;
        LightboxRating4Item.IsChecked = currentRating == 4;
        LightboxRating3Item.IsChecked = currentRating == 3;
        LightboxRating2Item.IsChecked = currentRating == 2;
        LightboxRating1Item.IsChecked = currentRating == 1;
        LightboxClearRatingItem.IsEnabled = currentRating > 0;
    }

    private void LightboxRatingFlyout_Closed(object sender, object args)
    {
        _isLightboxRatingFlyoutOpen = false;
    }

    private async void LightboxSetRating_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItemBase { Tag: string ratingStr } && int.TryParse(ratingStr, out int stars))
        {
            await ApplyLightboxRatingAsync(stars);
        }
    }

    private async Task ApplySelectionRatingFromShortcutAsync(int stars)
    {
        if (ViewModel.SelectedMediaItems.Count == 0) return;
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }

        var targets = ViewModel.SelectedMediaItems.ToList();
        if (targets.All(item => item.Rating == stars)) return;

        string actionSummary = stars == 0 ? "clear the star rating" : $"set rating to {stars}★";
        if (!await ConfirmLargeBatchEditAsync(targets, actionSummary)) return;
        await ViewModel.SetRatingOnItemsAsync(targets, stars);
    }

    private async Task ApplyLightboxRatingAsync(int stars)
    {
        if (!ViewModel.IsLightboxOpen || ViewModel.LightboxItem is not { } item) return;
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }
        if (item.Rating == stars) return;

        if (ShouldDeferLightboxVideoEdit(item))
        {
            QueueDeferredLightboxVideoRating(item, stars);
            return;
        }

        await ViewModel.SetRatingOnItemsAsync(new[] { item }, stars);
    }

    private bool ShouldDeferLightboxVideoEdit(MediaItemViewModel item) =>
        ViewModel.IsLightboxOpen &&
        ReferenceEquals(ViewModel.LightboxItem, item);

    private DeferredLightboxVideoEdit GetOrCreateDeferredVideoEdit(MediaItemViewModel item)
    {
        if (_deferredLightboxVideoEdit is not null && ReferenceEquals(_deferredLightboxVideoEdit.Item, item))
        {
            return _deferredLightboxVideoEdit;
        }

        _deferredLightboxVideoEdit = new DeferredLightboxVideoEdit
        {
            Item = item,
            OriginalRating = item.Model.Rating,
            OriginalTags = item.Model.Tags.ToList()
        };
        return _deferredLightboxVideoEdit;
    }

    private void QueueDeferredLightboxVideoRating(MediaItemViewModel item, int stars)
    {
        var edit = GetOrCreateDeferredVideoEdit(item);
        edit.PendingRating = stars == edit.OriginalRating ? null : stars;
        item.Model.Rating = stars;
        item.NotifyMetadataChanged();
        ViewModel.NotifyLightboxToolbarState();

        if (!edit.HasChanges)
        {
            _deferredLightboxVideoEdit = null;
        }
    }

    private void QueueDeferredLightboxVideoTags(MediaItemViewModel item, IReadOnlyList<string> toAdd, IReadOnlyList<string> toRemove)
    {
        var edit = GetOrCreateDeferredVideoEdit(item);
        var updatedTags = new HashSet<string>(item.Model.Tags, StringComparer.OrdinalIgnoreCase);

        foreach (var tag in toAdd)
        {
            updatedTags.Add(tag);
            if (!edit.PendingTagsToRemove.Remove(tag) &&
                !edit.OriginalTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                edit.PendingTagsToAdd.Add(tag);
            }
        }

        foreach (var tag in toRemove)
        {
            updatedTags.Remove(tag);
            if (!edit.PendingTagsToAdd.Remove(tag) &&
                edit.OriginalTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                edit.PendingTagsToRemove.Add(tag);
            }
        }

        item.Model.Tags = updatedTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        item.NotifyMetadataChanged();
        ViewModel.NotifyLightboxToolbarState();

        if (!edit.HasChanges)
        {
            _deferredLightboxVideoEdit = null;
        }
    }

    private async Task FlushDeferredLightboxVideoEditAsync()
    {
        var pending = _deferredLightboxVideoEdit;
        _deferredLightboxVideoEdit = null;
        if (pending is null || !pending.HasChanges) return;

        // Ensure the video handle is fully disposed before writing metadata to disk.
        if (LightboxVideoPlayer.Source is not null &&
            ReferenceEquals(ViewModel.LightboxItem, pending.Item))
        {
            ReleaseVideoPlayerSource(LightboxVideoPlayer);
            LightboxVideoPlayer.Visibility = Visibility.Collapsed;
        }

        // Restore the pre-edit in-memory values right before committing so TagEditService records
        // the exact before->after diff for Undo/Redo.
        pending.Item.Model.Rating = pending.OriginalRating;
        pending.Item.Model.Tags = pending.OriginalTags.ToList();

        bool hasRating = pending.PendingRating.HasValue;
        bool hasTags = pending.PendingTagsToAdd.Count > 0 || pending.PendingTagsToRemove.Count > 0;

        if (hasRating && hasTags)
        {
            await ViewModel.ApplyTagDiffAndRatingToItemsAsync(
                new[] { pending.Item },
                pending.PendingTagsToAdd.ToList(),
                pending.PendingTagsToRemove.ToList(),
                pending.PendingRating!.Value);
        }
        else if (hasRating)
        {
            await ViewModel.SetRatingOnItemsAsync(new[] { pending.Item }, pending.PendingRating!.Value);
        }
        else if (hasTags)
        {
            await ViewModel.ApplyTagDiffToItemsAsync(
                new[] { pending.Item },
                pending.PendingTagsToAdd.ToList(),
                pending.PendingTagsToRemove.ToList());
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
        ApplyLocalizedContextMenuText();
        if (_contextMenuTarget is null) return;
        if (!ViewModel.UsesRepeaterSelection)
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
            var targets = GetContextTargets();
            var flaggedCount = targets.Count(item => item.HasFileIssue);
            if (ContextFixFileIssueMenuItem is not null)
            {
                var issueVisibility = flaggedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                ContextFixFileIssueMenuItem.Visibility = issueVisibility;
                if (ContextFixFileIssueSeparator is not null) ContextFixFileIssueSeparator.Visibility = issueVisibility;
                ContextFixFileIssueMenuItem.Text = flaggedCount > 1
                    ? Strings.Format(Strings.ContextFixFileIssuesFormat, flaggedCount)
                    : Strings.ContextFixFileIssueSingle;
            }

            var openWithSubmenu = flyout.Items
                .OfType<MenuFlyoutSubItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, "OpenWithSubmenu", StringComparison.Ordinal));

            if (openWithSubmenu is not null)
            {
                PopulateOpenWithSubmenu(openWithSubmenu, targets, _contextMenuTarget);
            }
        }
    }

    private async void ContextFixFileIssue_Click(object sender, RoutedEventArgs args)
    {
        var flagged = GetContextTargets().Where(item => item.HasFileIssue).ToList();
        await PromptAndFixFileIssuesAsync(flagged);
    }

    private async void FileIssueBadge_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is FrameworkElement { DataContext: MediaItemViewModel item } && item.HasFileIssue)
        {
            await PromptAndFixFileIssuesAsync(new[] { item });
        }
    }

    private async Task PromptAndFixFileIssuesAsync(IReadOnlyList<MediaItemViewModel> flagged)
    {
        if (flagged.Count == 0) return;

        int fmp4Count = flagged.Count(item => item.FileIssue == MediaFileIssue.FragmentedMp4);
        int jpegXmpCount = flagged.Count(item => item.FileIssue == MediaFileIssue.MalformedJpegXmp);
        int wrongExtCount = flagged.Count(item => item.FileIssue == MediaFileIssue.WrongExtension);

        bool hasFfmpeg = TagShelf.Core.Metadata.MediaFileHealthService.FindFfmpegPath() is not null;
        if (fmp4Count > 0 && !hasFfmpeg)
        {
            var noFfmpegDialog = CreateAppDialog(
                title: Strings.FfmpegRequiredTitle,
                content: Strings.FfmpegRequiredMessage,
                closeButtonText: Strings.CommonClose,
                defaultButton: ContentDialogButton.Close);
            await ShowDialogWithScrimAsync(noFfmpegDialog);
            flagged = flagged.Where(item => item.FileIssue != MediaFileIssue.FragmentedMp4).ToList();
            if (flagged.Count == 0) return;
            fmp4Count = 0;
        }

        var lines = new List<string>();
        if (fmp4Count > 0)
        {
            lines.Add(Strings.Format(Strings.FixFileIssuesConvertLineFormat, fmp4Count));
        }
        if (jpegXmpCount > 0)
        {
            lines.Add(Strings.Format(Strings.FixFileIssuesRepairJpegLineFormat, jpegXmpCount));
        }
        if (wrongExtCount > 0)
        {
            lines.Add(Strings.Format(Strings.FixFileIssuesRenameLineFormat, wrongExtCount));
        }

        var dialog = CreateAppDialog(
            title: flagged.Count == 1
                ? Strings.Format(Strings.FixFileIssuesTitleSingleFormat, flagged[0].FileName)
                : Strings.Format(Strings.FixFileIssuesTitleFormat, flagged.Count),
            content: string.Join("\n", lines),
            primaryButtonText: Strings.CommonFix,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary);

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.FixFileIssuesAsync(flagged);
        }
    }

    private void PopulateOpenWithSubmenu(MenuFlyoutSubItem submenu, IReadOnlyList<MediaItemViewModel> targets, MediaItemViewModel primaryTarget)
    {
        const int maxOpenWithFiles = 15;
        const int confirmOpenWithThreshold = 5;

        submenu.Items.Clear();
        if (targets.Count == 0)
        {
            submenu.IsEnabled = false;
            return;
        }

        if (targets.Count > maxOpenWithFiles)
        {
            submenu.IsEnabled = false;
            ToolTipService.SetToolTip(submenu, Strings.Format(Strings.TooltipOpenWithLimitFormat, maxOpenWithFiles));
            return;
        }

        submenu.IsEnabled = true;
        ToolTipService.SetToolTip(submenu, null);

        var filePaths = targets.Select(t => t.FilePath).ToList();
        var handlers = OpenWithHelper.GetHandlersForExtension(Path.GetExtension(primaryTarget.FilePath));

        async Task LaunchAllWithHandlerAsync(OpenWithAppEntry chosen)
        {
            if (filePaths.Count > confirmOpenWithThreshold)
            {
                var confirm = CreateAppDialog(
                    title: Strings.Format(Strings.DialogOpenFilesTitleFormat, filePaths.Count),
                    content: Strings.Format(Strings.DialogOpenFilesInAppContentFormat, filePaths.Count, chosen.DisplayName),
                    primaryButtonText: Strings.CommonOpen,
                    closeButtonText: Strings.CommonCancel,
                    defaultButton: ContentDialogButton.Primary);
                if (await ShowDialogWithScrimAsync(confirm) != ContentDialogResult.Primary) return;
            }

            foreach (var path in filePaths)
            {
                try
                {
                    OpenWithHelper.LaunchWithHandler(path, chosen);
                }
                catch (Exception ex)
                {
                    // No association for the type, or the file is gone: report it and stop, as every further file would
                    // fail the same way (an escaping exception here would end the app).
                    ShowStatusToast(Strings.Format(Strings.StatusOpenFileErrorFormat, Path.GetFileName(path), ex.Message));
                    return;
                }
            }
        }

        bool addedSeparatorAfterDefault = false;
        foreach (var entry in handlers)
        {
            var capturedEntry = entry;
            var menuItem = new MenuFlyoutItem
            {
                Text = entry.DisplayName
            };
            menuItem.Click += async (_, _) => await LaunchAllWithHandlerAsync(capturedEntry);
            submenu.Items.Add(menuItem);

            if (entry.IsDefault && handlers.Count > 1 && !addedSeparatorAfterDefault)
            {
                submenu.Items.Add(new MenuFlyoutSeparator());
                addedSeparatorAfterDefault = true;
            }
        }

        if (filePaths.Count == 1)
        {
            submenu.Items.Add(new MenuFlyoutSeparator());
            var chooseAnother = new MenuFlyoutItem { Text = Strings.ContextChooseAnotherApp };
            chooseAnother.Click += (_, _) => OpenWithHelper.ShowChooseAnotherAppDialog(filePaths[0]);
            submenu.Items.Add(chooseAnother);
        }
    }

    private IReadOnlyList<MediaItemViewModel> GetContextTargets()
    {
        if (ViewModel.SelectedMediaItems.Count > 0) return ViewModel.SelectedMediaItems.ToList();
        return _contextMenuTarget is not null ? new[] { _contextMenuTarget } : Array.Empty<MediaItemViewModel>();
    }

    private void ContextOpenInApp_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        var startTarget = _contextMenuTarget ?? ViewModel.PrimarySelectedItem ?? targets.FirstOrDefault();
        if (startTarget is null) return;

        // If > 1 file is selected, scope the lightbox to cycle strictly through those selected files
        OpenLightboxViewer(startTarget, targets.Count > 1 ? targets : null);
    }

    private void ContextOpenDefault_Click(object sender, RoutedEventArgs args)
    {
        var target = _contextMenuTarget ?? ViewModel.PrimarySelectedItem;
        if (target is not null) LaunchDefaultApp(target.FilePath);
    }

    private async void ContextOpenLocation_Click(object sender, RoutedEventArgs args)
    {
        const int maxExplorerWindows = 10;
        const int confirmFolderThreshold = 3;

        var targets = GetContextTargets();
        if (targets.Count == 0) return;

        var filePaths = targets.Select(t => t.FilePath).ToList();
        int distinctFolderCount = filePaths
            .Select(Path.GetDirectoryName)
            .Where(dir => !string.IsNullOrEmpty(dir))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (distinctFolderCount > maxExplorerWindows)
        {
            ShowStatusToast(Strings.Format(Strings.StatusExplorerLimitFormat, distinctFolderCount, maxExplorerWindows));
            return;
        }

        if (distinctFolderCount > confirmFolderThreshold)
        {
            var confirm = CreateAppDialog(
                title: Strings.Format(Strings.DialogOpenExplorerWindowsTitleFormat, distinctFolderCount),
                content: Strings.Format(Strings.DialogOpenExplorerWindowsContentFormat, distinctFolderCount),
                primaryButtonText: Strings.CommonOpen,
                closeButtonText: Strings.CommonCancel,
                defaultButton: ContentDialogButton.Primary);
            if (await ShowDialogWithScrimAsync(confirm) != ContentDialogResult.Primary) return;
        }

        ShellMultiFileHelper.OpenFoldersAndSelectItems(filePaths);
    }

    private void ContextCopyFiles_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;
        CopyOrCutFilesToClipboard(targets, isCut: false);
    }

    private void ContextCutFiles_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;
        CopyOrCutFilesToClipboard(targets, isCut: true);
    }

    private void FolderContextMenu_Opening(object sender, object args)
    {
        if (sender is not MenuFlyout flyout) return;

        bool hasClipboardFiles = ShellFileOperationHelper.HasClipboardFiles();
        foreach (var item in flyout.Items)
        {
            if (item is not MenuFlyoutItem menuItem) continue;
            if (menuItem.Text == Strings.ContextPasteIntoFolder)
            {
                menuItem.IsEnabled = hasClipboardFiles;
            }
            else if ((menuItem.Text == Strings.FolderMenuAddToFilter || menuItem.Text == Strings.FolderMenuHideFilesFromFolder)
                     && menuItem.Tag is FolderTreeNode folderNode)
            {
                menuItem.IsEnabled = !folderNode.IsExcludedByAncestor;
            }
        }
    }

    private void FolderContextOpenInExplorer_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: FolderTreeNode folderNode } && !string.IsNullOrWhiteSpace(folderNode.FullPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folderNode.FullPath}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Warn("Explorer", $"Failed to open folder in Explorer: {ex.Message}");
            }
        }
    }

    private async void FolderContextPaste_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: FolderTreeNode folderNode } && !string.IsNullOrWhiteSpace(folderNode.FullPath))
        {
            await PasteClipboardFilesIntoFolderAsync(folderNode.FullPath);
        }
    }

    private void FolderContextAddToFilter_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: FolderTreeNode folderNode } && !string.IsNullOrWhiteSpace(folderNode.FullPath))
        {
            ViewModel.SelectFolder(folderNode.FullPath, combine: true);
        }
    }

    private void FolderContextExclude_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: FolderTreeNode folderNode } && !string.IsNullOrWhiteSpace(folderNode.FullPath))
        {
            ViewModel.ToggleExcludeFolderFilter(folderNode.FullPath);
        }
    }

    private async void FolderContextRemoveRoot_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: FolderTreeNode folderNode } || !folderNode.IsRoot)
        {
            return;
        }

        var rootFolder = ViewModel.FindRootFolderByPath(folderNode.FullPath);
        if (rootFolder is null)
        {
            return;
        }

        var confirmDialog = CreateAppDialog(
            title: Strings.DialogRemoveRootFolderTitle,
            content: new TextBlock
            {
                Text = Strings.Format(Strings.DialogRemoveRootFolderBodyFormat, rootFolder.DisplayName),
                TextWrapping = TextWrapping.Wrap
            },
            primaryButtonText: Strings.CommonRemove,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Close);

        if (await ShowDialogWithScrimAsync(confirmDialog) == ContentDialogResult.Primary)
        {
            ViewModel.RemoveRootFolder(rootFolder);
        }
    }

    private nint GetOwnerHwnd() => _hostWindow is not null ? WindowNative.GetWindowHandle(_hostWindow) : 0;

    private void OnSystemClipboardContentChanged(object? sender, object args)
    {
        if (_suppressNextClipboardChangeClear)
        {
            _suppressNextClipboardChangeClear = false;
            return;
        }
        ClearCutFileState();
    }

    private void ClearCutFileState()
    {
        if (_cutFilePaths.Count == 0) return;
        _cutFilePaths.Clear();
        foreach (var item in ViewModel.MediaItems)
        {
            if (item.IsCut) item.IsCut = false;
        }
    }

    private void CopyOrCutFilesToClipboard(IReadOnlyList<MediaItemViewModel> targets, bool isCut)
    {
        var filePaths = targets.Select(item => item.FilePath).Where(File.Exists).ToList();
        if (filePaths.Count == 0) return;

        _suppressNextClipboardChangeClear = true;
        if (!ShellFileOperationHelper.TrySetFileClipboard(GetOwnerHwnd(), filePaths, isCut))
        {
            _suppressNextClipboardChangeClear = false;
            ShowStatusToast(Strings.Format(Strings.StatusClipboardErrorFormat, "Clipboard busy"));
            return;
        }

        ClearCutFileState();
        if (isCut)
        {
            _cutFilePaths = new HashSet<string>(filePaths, StringComparer.OrdinalIgnoreCase);
            foreach (var item in ViewModel.MediaItems)
            {
                if (_cutFilePaths.Contains(item.FilePath))
                {
                    item.IsCut = true;
                }
            }
            ShowStatusToast(Strings.Format(Strings.StatusCutFilesFormat, filePaths.Count));
        }
        else
        {
            ShowStatusToast(Strings.Format(Strings.StatusCopiedFilesFormat, filePaths.Count));
        }
    }

    private async Task PasteClipboardFilesIntoFolderAsync(string destinationFolder)
    {
        if (!ShellFileOperationHelper.TryGetFileClipboard(GetOwnerHwnd(), out var filePaths, out bool isMove) || filePaths.Count == 0)
        {
            return;
        }

        await ExecuteShellCopyOrMoveAsync(filePaths, destinationFolder, isMove, clearClipboardAfterMove: true);
    }

    private async Task ExecuteShellCopyOrMoveAsync(
        IReadOnlyList<string> sourcePaths,
        string destinationFolder,
        bool isMove,
        bool clearClipboardAfterMove)
    {
        if (sourcePaths.Count == 0 || string.IsNullOrWhiteSpace(destinationFolder) || !Directory.Exists(destinationFolder))
        {
            return;
        }

        if (_deferredInspectorEdit is { HasChanges: true })
        {
            await FlushDeferredInspectorEditAsync();
        }

        string normalizedDest = Path.GetFullPath(destinationFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (isMove)
        {
            // Release any open video player file handles so Windows Explorer IFileOperation doesn't hit a lock error.
            var moveSet = new HashSet<string>(sourcePaths, StringComparer.OrdinalIgnoreCase);
            if (ViewModel.PrimarySelectedItem is { IsVideo: true } selectedVideo && moveSet.Contains(selectedVideo.FilePath))
            {
                ReleaseVideoPlayerSource(InspectorVideoPlayer);
            }
            if (ViewModel.LightboxItem is { IsVideo: true } lightboxVideo && moveSet.Contains(lightboxVideo.FilePath))
            {
                ReleaseVideoPlayerSource(LightboxVideoPlayer);
            }
        }

        ViewModel.SuppressWatcherForFileOp(sourcePaths, normalizedDest);
        var result = await ShellFileOperationHelper.CopyOrMoveFilesAsync(GetOwnerHwnd(), sourcePaths, normalizedDest, isMove);
        if (!result.Succeeded && !result.Aborted && !string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            ShowStatusToast(Strings.Format(Strings.StatusFileOperationFailedFormat, result.ErrorMessage));
            return;
        }

        if (result.ProcessedCount == 0 || result.Aborted)
        {
            return;
        }

        if (isMove)
        {
            ClearCutFileState();
            if (clearClipboardAfterMove)
            {
                ShellFileOperationHelper.ClearClipboardIfOwned(GetOwnerHwnd());
            }
        }

        string folderName = Path.GetFileName(normalizedDest);
        if (string.IsNullOrEmpty(folderName)) folderName = normalizedDest;
        ShowStatusToast(Strings.Format(
            isMove ? Strings.StatusPastedMovedFilesFormat : Strings.StatusPastedCopiedFilesFormat,
            result.ProcessedCount,
            folderName));

        await ViewModel.SyncFoldersAfterFileOpAsync(sourcePaths, normalizedDest);
    }

    private void ContextCopyPath_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;

        if (!TryCopyToClipboard(string.Join(Environment.NewLine, targets.Select(t => t.FilePath)))) return;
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
        await FlushDeferredInspectorEditAsync();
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

        var filterOrNewBox = new TextBox { PlaceholderText = Strings.DialogEditTagsPlaceholder };
        var addNewButton = new Button { Content = Strings.DialogEditTagsAddNew };
        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(filterOrNewBox, 0);
        Grid.SetColumn(addNewButton, 1);
        topRow.Children.Add(filterOrNewBox);
        topRow.Children.Add(addNewButton);

        double maxDialogHeight = GetAdaptiveDialogMaxHeight();
        var checkBoxPanel = new StackPanel { Spacing = 4 };
        var scrollViewer = new ScrollViewer
        {
            Content = checkBoxPanel,
            MaxHeight = Math.Max(200, maxDialogHeight - 200),
            MinHeight = 80
        };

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

        var dialog = CreateAppDialog(
            title: totalTargets == 1 ? $"Tags — {targets[0].FileName}" : $"Tags — {totalTargets} files",
            content: rootPanel,
            primaryButtonText: Strings.CommonSave,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary);

        if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary)
        {
            // A new tag that was typed but never confirmed with Enter / "+ Add" would otherwise vanish on Save. Text that
            // matches existing tags is a filter (the user may have typed it to find a tag and uncheck it), so it is left
            // alone; only text no existing tag contains is a new tag.
            var pendingText = filterOrNewBox.Text.Trim();
            if (pendingText.Length > 0 &&
                !currentState.Keys.Any(name => name.Contains(pendingText, StringComparison.OrdinalIgnoreCase)))
            {
                AddNewTagFromBox();
            }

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
                if (!await ConfirmLargeBatchEditAsync(targets, "save tag changes")) return;
                await ViewModel.ApplyTagDiffToItemsAsync(targets, toAdd, toRemove);
            }
        }
    }

    private async void ContextSetRating_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: string ratingStr } && int.TryParse(ratingStr, out int stars))
        {
            var targets = GetContextTargets();
            if (targets.Count == 0) return;
            string actionSummary = stars == 0 ? "clear the star rating" : $"set rating to {stars}★";
            if (!await ConfirmLargeBatchEditAsync(targets, actionSummary)) return;
            await ViewModel.SetRatingOnItemsAsync(targets, stars);
        }
    }

    private async void ContextRename_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;

        var primaryTarget = _contextMenuTarget ?? ViewModel.PrimarySelectedItem ?? targets[0];
        await ShowRenameDialogForItemsAsync(targets, primaryTarget);
    }

    private async Task ShowRenameDialogForItemsAsync(IReadOnlyList<MediaItemViewModel> targets, MediaItemViewModel primaryTarget)
    {
        if (targets.Count == 0) return;

        if (targets.Count == 1)
        {
            var inputBox = new TextBox
            {
                Text = primaryTarget.FileName,
                Header = Strings.DialogRenameFileHeader
            };
            var dialog = CreateAppDialog(
                title: Strings.DialogRenameFileTitle,
                content: inputBox,
                primaryButtonText: Strings.CommonRename,
                closeButtonText: Strings.CommonCancel,
                defaultButton: ContentDialogButton.Primary);

            dialog.Opened += (_, _) =>
            {
                inputBox.Focus(FocusState.Programmatic);
                int stemLength = Path.GetFileNameWithoutExtension(primaryTarget.FileName).Length;
                inputBox.Select(0, stemLength > 0 ? stemLength : primaryTarget.FileName.Length);
            };

            if (await ShowDialogWithScrimAsync(dialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(inputBox.Text))
            {
                ViewModel.RenameFile(primaryTarget, inputBox.Text);
            }
            return;
        }

        // Windows Explorer-style wrap-around batch rename:
        // Start from the right-clicked file -> (1), (2), ... wrapping around to the start of the selection.
        var ordered = ViewModel.OrderInActiveDisplayOrder(targets);
        int startIndex = 0;
        for (int idx = 0; idx < ordered.Count; idx++)
        {
            if (ReferenceEquals(ordered[idx], primaryTarget))
            {
                startIndex = idx;
                break;
            }
        }

        var rotated = new List<MediaItemViewModel>(ordered.Count);
        for (int offset = 0; offset < ordered.Count; offset++)
        {
            rotated.Add(ordered[(startIndex + offset) % ordered.Count]);
        }

        string initialBaseName = Path.GetFileNameWithoutExtension(primaryTarget.FileName);
        var batchInputBox = new TextBox
        {
            Text = initialBaseName,
            Header = Strings.DialogRenameMultipleHeader
        };
        var batchDialog = CreateAppDialog(
            title: Strings.Format(Strings.DialogRenameMultipleTitleFormat, rotated.Count),
            content: batchInputBox,
            primaryButtonText: Strings.CommonRenameAll,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary);

        batchDialog.Opened += (_, _) =>
        {
            batchInputBox.Focus(FocusState.Programmatic);
            batchInputBox.SelectAll();
        };

        if (await ShowDialogWithScrimAsync(batchDialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(batchInputBox.Text))
        {
            string baseName = batchInputBox.Text.Trim();
            int counter = 1;
            var plannedRenames = new List<(MediaItemViewModel Item, string NewFileName)>(rotated.Count);

            foreach (var item in rotated)
            {
                string ext = item.Model.Extension;
                string folder = Path.GetDirectoryName(item.FilePath) ?? string.Empty;
                string candidateName;
                string candidatePath;

                // Find next unused "Base (N).ext" in that file's folder
                do
                {
                    candidateName = $"{baseName} ({counter}){ext}";
                    candidatePath = Path.Combine(folder, candidateName);
                    counter++;
                }
                while (File.Exists(candidatePath) && !candidatePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase));

                plannedRenames.Add((item, candidateName));
            }

            // One call renames them all, rebuilds the views once and reports the real outcome in the status toast
            // (including how many failed and why), instead of a rebuild per file and a blanket "Renamed N files".
            ViewModel.RenameFiles(plannedRenames);
        }
    }

    private async void ContextDelete_Click(object sender, RoutedEventArgs args)
    {
        await ConfirmAndDeleteItemsAsync(GetContextTargets());
    }

    private async Task ConfirmAndDeleteItemsAsync(IReadOnlyList<MediaItemViewModel> targets)
    {
        if (targets.Count == 0) return;
        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }

        var message = targets.Count == 1
            ? $"Move '{targets[0].FileName}' to the Windows Recycle Bin?"
            : $"Move {targets.Count} selected files to the Windows Recycle Bin?";

        var dialog = CreateAppDialog(
            title: Strings.DialogMoveToRecycleBinTitle,
            content: message,
            primaryButtonText: Strings.DialogMoveToRecycleBinTitle,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Close);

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
    /// <summary>
    /// The selected items were replaced by fresh copies (the grid was rebuilt) or one of them just became a local file.
    /// Keep the shift-click anchor on the new copy of the same item, and show the preview of what is selected now.
    /// </summary>
    private void OnInspectorPreviewInvalidated()
    {
        var anchorPath = _selectionAnchorItem?.FilePath;
        _selectionAnchorItem = anchorPath is null
            ? null
            : ViewModel.SelectedMediaItems.FirstOrDefault(item => item.FilePath.Equals(anchorPath, StringComparison.OrdinalIgnoreCase))
              ?? ViewModel.SelectedMediaItems.FirstOrDefault();
        UpdateInspectorPreview();
    }

    private int _inspectorPreviewVersion;

    private static void ReleaseVideoPlayerSource(MediaPlayerElement player, bool disposePlayer = false)
    {
        var existingSource = player.Source;
        try
        {
            player.MediaPlayer?.Pause();
        }
        catch
        {
        }
        player.Source = null;
        if (existingSource is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
            }
        }
        if (disposePlayer)
        {
            var existingPlayer = player.MediaPlayer;
            if (existingPlayer is not null)
            {
                player.SetMediaPlayer(null);
                try
                {
                    existingPlayer.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    public void TrimIdleMemory()
    {
        // Never tear down an actively playing video when the user only clicked into another window.
        bool isPlayingVideo =
            InspectorVideoPlayer.MediaPlayer?.PlaybackSession?.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing ||
            LightboxVideoPlayer.MediaPlayer?.PlaybackSession?.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing;
        if (isPlayingVideo) return;

        if (InspectorVideoPlayer.Source is null)
        {
            ReleaseVideoPlayerSource(InspectorVideoPlayer, disposePlayer: true);
        }
        if (LightboxVideoPlayer.Source is null)
        {
            ReleaseVideoPlayerSource(LightboxVideoPlayer, disposePlayer: true);
        }

        _thumbnailReleaseTimer?.Stop();
        _thumbnailReleaseDraining = false;
        foreach (var item in _thumbnailReleaseCandidates.Keys.ToList())
        {
            _thumbnailReleaseCandidates.Remove(item);
            item.ReleaseThumbnail();
        }
        _thumbnailReleaseOrder.Clear();

        _thumbnailFreeTimer?.Stop();
        while (_thumbnailsToFree.Count > 0)
        {
            FreeOwnBitmap(_thumbnailsToFree.Dequeue());
        }

        ViewModel.ClearThumbnailCache();

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        try
        {
            using var process = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(process.Handle, (nint)(-1), (nint)(-1));
        }
        catch
        {
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    private void ReleaseActiveVideoHandles()
    {
        bool hadInspectorVideo = InspectorVideoPlayer.Source is not null;
        if (hadInspectorVideo)
        {
            ReleaseVideoPlayerSource(InspectorVideoPlayer, disposePlayer: true);
            InspectorVideoPlayer.Visibility = Visibility.Collapsed;
            var item = ViewModel.PrimarySelectedItem;
            if (ViewModel.IsSingleSelection && item is not null && item.IsVideo)
            {
                ShowInspectorThumbnail(item);
                if (!item.IsCloudOnly)
                {
                    InspectorVideoPlayOverlay.Visibility = Visibility.Visible;
                }
            }
        }

        if (LightboxVideoPlayer.Source is not null)
        {
            if (ViewModel.IsLightboxOpen && ViewModel.LightboxItem is { IsVideo: true } lightboxVideo)
            {
                _suspendedLightboxVideoPath = lightboxVideo.FilePath;
                var session = LightboxVideoPlayer.MediaPlayer?.PlaybackSession;
                _suspendedLightboxVideoPosition = session?.Position ?? TimeSpan.Zero;
                _suspendedLightboxVideoWasPlaying = session?.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing;
                _suspendedLightboxVideoPlaybackRate = session?.PlaybackRate is > 0 and double rate ? rate : 1.0;
            }
            ReleaseVideoPlayerSource(LightboxVideoPlayer);
            LightboxVideoPlayer.Visibility = Visibility.Collapsed;
        }
    }

    private void TryRestoreSuspendedLightboxVideo()
    {
        string? suspendedPath = _suspendedLightboxVideoPath;
        TimeSpan savedPosition = _suspendedLightboxVideoPosition;
        bool wasPlaying = _suspendedLightboxVideoWasPlaying;
        double savedPlaybackRate = _suspendedLightboxVideoPlaybackRate;
        _suspendedLightboxVideoPath = null;

        if (suspendedPath is null || !ViewModel.IsLightboxOpen || LightboxOverlay.Visibility != Visibility.Visible) return;
        if (ViewModel.LightboxItem is not { IsVideo: true } item) return;
        if (!item.FilePath.Equals(suspendedPath, StringComparison.OrdinalIgnoreCase)) return;
        if (LightboxVideoPlayer.Source is not null || !File.Exists(item.FilePath)) return;

        LightboxVideoPlayer.AutoPlay = wasPlaying;
        LightboxVideoPlayer.Source = MediaSource.CreateFromUri(new Uri(item.FilePath));
        LightboxVideoPlayer.Visibility = Visibility.Visible;

        if (LightboxVideoPlayer.MediaPlayer is { } player)
        {
            void OnOpened(Windows.Media.Playback.MediaPlayer sender, object args)
            {
                sender.MediaOpened -= OnOpened;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (LightboxVideoPlayer.Source is null) return;
                    if (savedPosition > TimeSpan.Zero)
                    {
                        sender.PlaybackSession.Position = savedPosition;
                    }
                    VideoPlaybackSpeedHelper.CurrentPlaybackRate = savedPlaybackRate;
                    VideoPlaybackSpeedHelper.ApplyPlaybackRate(sender);
                    if (wasPlaying) sender.Play();
                    else sender.Pause();
                    LightboxVideoPlayer.AutoPlay = true;
                    ApplyLightboxVideoViewMode(resetPan: false);
                });
            }
            player.MediaOpened += OnOpened;
        }
        else
        {
            LightboxVideoPlayer.AutoPlay = true;
        }
    }

    private BitmapImage? _inspectorOwnBitmap;   // the preview decoded for the inspector itself (CreateInspectorBitmap), freed when replaced

    private void ResetInspectorPreview()
    {
        CancelInspectorVideoFrameLoad();
        ReleaseVideoPlayerSource(InspectorVideoPlayer);
        InspectorVideoPlayer.Visibility = Visibility.Collapsed;
        InspectorVideoPlayOverlay.Visibility = Visibility.Collapsed;
        InspectorPreviewImage.Source = null;
        InspectorPreviewImage.Visibility = Visibility.Collapsed;
        InspectorPreviewBox.MinHeight = 0;

        // Every selection change comes through here; without this, stepping through photos kept the pixels of each preview.
        FreeOwnBitmap(_inspectorOwnBitmap);
        _inspectorOwnBitmap = null;
    }

    private void InspectorVideoPlay_Click(object sender, RoutedEventArgs args)
    {
        var item = ViewModel.PrimarySelectedItem;
        if (item is null || !item.IsVideo || item.IsCloudOnly || !File.Exists(item.FilePath)) return;

        ReleaseVideoPlayerSource(InspectorVideoPlayer);
        InspectorPreviewImage.Source = null;
        InspectorPreviewImage.Visibility = Visibility.Collapsed;
        InspectorVideoPlayOverlay.Visibility = Visibility.Collapsed;
        InspectorPreviewBox.MinHeight = 0;

        UpdateInspectorVideoHeight();
        InspectorVideoPlayer.Source = MediaSource.CreateFromUri(new Uri(item.FilePath));
        InspectorVideoPlayer.Visibility = Visibility.Visible;
        if (InspectorVideoPlayer.MediaPlayer is { } inspectorPlayer)
        {
            VideoPlaybackSpeedHelper.ApplyPlaybackRate(inspectorPlayer);
            void OnInspectorOpened(Windows.Media.Playback.MediaPlayer sender, object openedArgs)
            {
                sender.MediaOpened -= OnInspectorOpened;
                DispatcherQueue.TryEnqueue(() => VideoPlaybackSpeedHelper.ApplyPlaybackRate(sender));
            }
            void OnInspectorEnded(Windows.Media.Playback.MediaPlayer sender, object endedArgs)
            {
                sender.MediaEnded -= OnInspectorEnded;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(ViewModel.PrimarySelectedItem, item)) return;
                    ReleaseVideoPlayerSource(InspectorVideoPlayer);
                    InspectorVideoPlayer.Visibility = Visibility.Collapsed;
                    ShowInspectorThumbnail(item);
                    if (!item.IsCloudOnly)
                    {
                        InspectorVideoPlayOverlay.Visibility = Visibility.Visible;
                    }
                });
            }
            inspectorPlayer.MediaOpened += OnInspectorOpened;
            inspectorPlayer.MediaEnded += OnInspectorEnded;
            inspectorPlayer.Play();
        }
    }

    private bool _isInspectorSelectedFilesExpanded;
    private bool _inspectorSelectedFilesLayoutQueued;
    private int _renderedSelectedFilesVersion = -1;
    private int _renderedSelectedFilesCount = -1;
    private bool _renderedSelectedFilesExpanded;
    private MediaItemViewModel? _hoveredMediaTileItem;
    private MediaItemViewModel? _hoveredInspectorSelectedFile;
    private MediaItemViewModel? _activeInspectorSelectedFile;
    private MediaItemViewModel? _hoverCardWatchedItem;
    private int _hoverCardVersion;
    private TextBlock? _selectedFileMeasureBlock;
    private const double SelectedFileRowSpacing = 2.0;
    private const double SelectedFileRowHorizontalChrome = 64.0;
    private const double SelectedFileRowVerticalChrome = 10.0;
    private const double SelectedFileRowMinHeight = 30.0;
    private const double SelectedFilesSectionSpacing = 6.0;

    private void UpdateInspectorPreview()
    {
        ResetInspectorSelectedFilesOnSelectionChange();

        int version = ++_inspectorPreviewVersion;
        var item = ViewModel.PrimarySelectedItem;
        WatchInspectorThumbnail(null);   // whatever was waiting for a thumbnail belongs to the previous selection

        if (!ViewModel.IsSingleSelection || item is null)
        {
            ResetInspectorPreview();
            return;
        }

        if (item.IsCloudOnly)
        {
            // Not on this PC: the shell thumbnail is all there is to show (and nothing is read from the file).
            ResetInspectorPreview();
            ShowInspectorThumbnail(item);
            return;
        }

        if (!item.IsVideo && _lightboxBitmapCache.TryGetValue(GetLightboxCacheKey(item), out var cachedLightboxBitmap))
        {
            ResetInspectorPreview();
            InspectorPreviewImage.Source = cachedLightboxBitmap;
            InspectorPreviewImage.Visibility = Visibility.Visible;
            return;
        }

        _ = ShowLocalInspectorPreviewAsync(item, version);
    }

    private MediaItemViewModel ResolveF2RenamePrimaryTarget(IReadOnlyList<MediaItemViewModel> renameTargets)
    {
        if (_hoveredInspectorSelectedFile is not null && renameTargets.Contains(_hoveredInspectorSelectedFile))
        {
            return _hoveredInspectorSelectedFile;
        }
        if (_hoveredMediaTileItem is not null && renameTargets.Contains(_hoveredMediaTileItem))
        {
            return _hoveredMediaTileItem;
        }
        if (_activeInspectorSelectedFile is not null && renameTargets.Contains(_activeInspectorSelectedFile))
        {
            return _activeInspectorSelectedFile;
        }
        return ViewModel.PrimarySelectedItem ?? renameTargets[0];
    }

    private void ResetInspectorSelectedFilesOnSelectionChange()
    {
        _isInspectorSelectedFilesExpanded = false;
        _hoveredInspectorSelectedFile = null;
        _activeInspectorSelectedFile = null;
        HideInspectorFileHoverCard();

        if (!ViewModel.IsMultiSelection)
        {
            InspectorSelectedFilesList.ItemsSource = null;
            InspectorSelectedFilesOverflowButton.Visibility = Visibility.Collapsed;
            InspectorSelectedFilesShowLessButton.Visibility = Visibility.Collapsed;
            _renderedSelectedFilesVersion = -1;
            _renderedSelectedFilesCount = -1;
            _renderedSelectedFilesExpanded = false;
            return;
        }

        if (InspectorScrollViewer.VerticalOffset > 0)
        {
            InspectorScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }

        ScheduleInspectorSelectedFilesLayout();
    }

    private void InspectorSelectedFilesLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!ViewModel.IsMultiSelection || _isInspectorSelectedFilesExpanded)
        {
            return;
        }

        ScheduleInspectorSelectedFilesLayout();
    }

    private void ScheduleInspectorSelectedFilesLayout()
    {
        if (_inspectorSelectedFilesLayoutQueued)
        {
            return;
        }

        _inspectorSelectedFilesLayoutQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _inspectorSelectedFilesLayoutQueued = false;
            UpdateInspectorSelectedFilesLayout();
        });
    }

    private TextBlock EnsureSelectedFileMeasureBlock()
    {
        if (_selectedFileMeasureBlock is not null)
        {
            return _selectedFileMeasureBlock;
        }

        var measureBlock = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap
        };
        if (Application.Current.Resources.TryGetValue("CaptionTextBlockStyle", out object? styleObject)
            && styleObject is Style captionStyle)
        {
            measureBlock.Style = captionStyle;
        }
        else
        {
            measureBlock.FontSize = 12;
        }

        _selectedFileMeasureBlock = measureBlock;
        return measureBlock;
    }

    private void UpdateInspectorSelectedFilesLayout()
    {
        if (!ViewModel.IsMultiSelection)
        {
            return;
        }

        var selectedItems = ViewModel.SelectedMediaItems;
        int totalCount = selectedItems.Count;
        int selectionVersion = ViewModel.SelectionVersion;

        if (_isInspectorSelectedFilesExpanded)
        {
            if (_renderedSelectedFilesExpanded && _renderedSelectedFilesVersion == selectionVersion)
            {
                return;
            }

            InspectorSelectedFilesList.ItemsSource = selectedItems.ToList();
            InspectorSelectedFilesOverflowButton.Visibility = Visibility.Collapsed;
            InspectorSelectedFilesShowLessButton.Visibility = Visibility.Visible;
            _renderedSelectedFilesExpanded = true;
            _renderedSelectedFilesVersion = selectionVersion;
            _renderedSelectedFilesCount = totalCount;
            return;
        }

        double viewportHeight = InspectorScrollViewer.ActualHeight;
        double availableWidth = InspectorSelectedFilesList.ActualWidth > 0
            ? InspectorSelectedFilesList.ActualWidth
            : InspectorContentStack.ActualWidth;

        if (viewportHeight <= 0 || availableWidth <= 0)
        {
            return;
        }

        double listTopY;
        try
        {
            var transform = InspectorSelectedFilesList.TransformToVisual(InspectorContentStack);
            listTopY = transform.TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        }
        catch (ArgumentException)
        {
            return;
        }

        double availableHeight = viewportHeight - listTopY - 2.0;
        double textAvailableWidth = Math.Max(48.0, availableWidth - SelectedFileRowHorizontalChrome);
        var measureBlock = EnsureSelectedFileMeasureBlock();

        double overflowButtonHeight;
        if (InspectorSelectedFilesOverflowButton.ActualHeight > 0)
        {
            overflowButtonHeight = InspectorSelectedFilesOverflowButton.ActualHeight;
        }
        else
        {
            measureBlock.Text = Strings.Format(Strings.InspectorSelectedFilesMoreFormat, totalCount);
            measureBlock.Measure(new Windows.Foundation.Size(availableWidth, double.PositiveInfinity));
            overflowButtonHeight = Math.Ceiling(measureBlock.DesiredSize.Height) + 12.0;
        }

        double usedHeight = 0;
        int fitCountWithOverflow = 0;
        bool allFit = true;

        for (int itemIndex = 0; itemIndex < totalCount; itemIndex++)
        {
            measureBlock.Text = selectedItems[itemIndex].FileName;
            measureBlock.Measure(new Windows.Foundation.Size(textAvailableWidth, double.PositiveInfinity));
            double rowHeight = Math.Max(
                SelectedFileRowMinHeight,
                Math.Ceiling(measureBlock.DesiredSize.Height) + SelectedFileRowVerticalChrome);
            double nextHeight = itemIndex == 0 ? rowHeight : usedHeight + SelectedFileRowSpacing + rowHeight;

            if (nextHeight > availableHeight)
            {
                allFit = false;
                break;
            }

            usedHeight = nextHeight;

            if (usedHeight + SelectedFilesSectionSpacing + overflowButtonHeight <= availableHeight)
            {
                fitCountWithOverflow = itemIndex + 1;
            }
        }

        int displayCount = allFit ? totalCount : fitCountWithOverflow;
        int overflowCount = totalCount - displayCount;

        if (!_renderedSelectedFilesExpanded
            && _renderedSelectedFilesVersion == selectionVersion
            && _renderedSelectedFilesCount == displayCount)
        {
            return;
        }

        InspectorSelectedFilesList.ItemsSource = displayCount > 0
            ? selectedItems.GetRange(0, displayCount)
            : Array.Empty<MediaItemViewModel>();
        InspectorSelectedFilesShowLessButton.Visibility = Visibility.Collapsed;

        if (overflowCount > 0)
        {
            InspectorSelectedFilesOverflowText.Text = displayCount > 0
                ? Strings.Format(Strings.InspectorSelectedFilesMoreFormat, overflowCount)
                : Strings.Format(Strings.InspectorSelectedFilesShowAllFormat, totalCount);
            InspectorSelectedFilesOverflowButton.Visibility = Visibility.Visible;
        }
        else
        {
            InspectorSelectedFilesOverflowButton.Visibility = Visibility.Collapsed;
        }

        _renderedSelectedFilesExpanded = false;
        _renderedSelectedFilesVersion = selectionVersion;
        _renderedSelectedFilesCount = displayCount;
    }

    private void InspectorSelectedFilesOverflowButton_Click(object sender, RoutedEventArgs args)
    {
        if (!ViewModel.IsMultiSelection)
        {
            return;
        }

        _isInspectorSelectedFilesExpanded = true;
        UpdateInspectorSelectedFilesLayout();
    }

    private void InspectorSelectedFilesShowLessButton_Click(object sender, RoutedEventArgs args)
    {
        if (!ViewModel.IsMultiSelection)
        {
            return;
        }

        _isInspectorSelectedFilesExpanded = false;
        if (InspectorScrollViewer.VerticalOffset > 0)
        {
            InspectorScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }

        UpdateInspectorSelectedFilesLayout();
    }

    private void InspectorSelectedFilesList_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is Border rowBorder)
        {
            ApplyInspectorSelectedFileRowVisual(rowBorder, isHovered: false, isPressed: false);
        }
    }

    private void InspectorSelectedFileRow_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border { Tag: MediaItemViewModel item } rowBorder)
        {
            _hoveredInspectorSelectedFile = item;
            ApplyInspectorSelectedFileRowVisual(rowBorder, isHovered: true, isPressed: false);
            ShowInspectorFileHoverCard(item, rowBorder);
        }
    }

    private void InspectorSelectedFileRow_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border { Tag: MediaItemViewModel item } rowBorder)
        {
            if (ReferenceEquals(_hoveredInspectorSelectedFile, item))
            {
                _hoveredInspectorSelectedFile = null;
                ScheduleHideInspectorFileHoverCard();
            }
            ApplyInspectorSelectedFileRowVisual(rowBorder, isHovered: false, isPressed: false);
        }
    }

    private void InspectorSelectedFileRow_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Border rowBorder)
        {
            ApplyInspectorSelectedFileRowVisual(rowBorder, isHovered: true, isPressed: true);
        }
    }

    private void InspectorSelectedFileRow_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (sender is not Border { Tag: MediaItemViewModel item } rowBorder)
        {
            return;
        }

        // Ignore taps on the inline Rename button inside the row.
        var current = args.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, rowBorder))
        {
            if (current is Button)
            {
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        _activeInspectorSelectedFile = item;
        RefreshAllInspectorSelectedFileRowVisuals();
        ApplyInspectorSelectedFileRowVisual(rowBorder, isHovered: true, isPressed: false);

        // Move focus out of any text input (e.g. tag search box) so pressing F2 immediately triggers batch rename.
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or AutoSuggestBox)
        {
            InspectorScrollViewer.Focus(FocusState.Programmatic);
        }
    }

    private void InspectorScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (InspectorFileHoverCard.Visibility == Visibility.Visible)
        {
            HideInspectorFileHoverCard();
        }
    }

    private void ShowInspectorFileHoverCard(MediaItemViewModel item, Border rowBorder)
    {
        int version = ++_hoverCardVersion;

        if (!ReferenceEquals(_hoverCardWatchedItem, item))
        {
            if (_hoverCardWatchedItem is not null)
            {
                _hoverCardWatchedItem.PropertyChanged -= OnHoverCardWatchedItemChanged;
            }
            _hoverCardWatchedItem = item;
            item.PropertyChanged += OnHoverCardWatchedItemChanged;
        }

        PopulateInspectorFileHoverCard(item);
        PositionInspectorFileHoverCard(rowBorder);
        InspectorFileHoverCard.Visibility = Visibility.Visible;

        // Debounce on-demand thumbnail decode so scrubbing quickly across off-screen rows stays zero-cost.
        if (item.Thumbnail is null)
        {
            _ = DecodeHoverCardThumbnailAfterDelayAsync(item, version);
        }
    }

    private async Task DecodeHoverCardThumbnailAfterDelayAsync(MediaItemViewModel item, int version)
    {
        await Task.Delay(120);
        if (_hoverCardVersion != version || !ReferenceEquals(_hoverCardWatchedItem, item))
        {
            return;
        }

        if (item.Thumbnail is null)
        {
            item.EnsureThumbnailLoaded(DispatcherQueue);
        }
    }

    private void OnHoverCardWatchedItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is not MediaItemViewModel item || !ReferenceEquals(_hoverCardWatchedItem, item))
        {
            return;
        }

        if (args.PropertyName == nameof(MediaItemViewModel.Thumbnail))
        {
            HoverCardThumbnail.Source = item.Thumbnail;
        }
        else if (args.PropertyName is nameof(MediaItemViewModel.Rating)
                 or nameof(MediaItemViewModel.RatingDisplayText)
                 or nameof(MediaItemViewModel.TagsList))
        {
            PopulateInspectorFileHoverCard(item);
        }
    }

    private void PopulateInspectorFileHoverCard(MediaItemViewModel item)
    {
        HoverCardFileName.Text = item.FileName;
        HoverCardFallbackGlyph.Glyph = item.MediaTypeGlyph;
        HoverCardThumbnail.Source = item.Thumbnail;

        if (item.HasRating)
        {
            HoverCardRating.Text = item.RatingDisplayText;
            HoverCardRating.Visibility = Visibility.Visible;
            HoverCardUnrated.Visibility = Visibility.Collapsed;
        }
        else
        {
            HoverCardRating.Visibility = Visibility.Collapsed;
            HoverCardUnrated.Visibility = Visibility.Visible;
        }

        if (item.HasTags)
        {
            HoverCardTags.ItemsSource = item.TagsList;
            HoverCardTags.Visibility = Visibility.Visible;
            HoverCardUntagged.Visibility = Visibility.Collapsed;
        }
        else
        {
            HoverCardTags.ItemsSource = null;
            HoverCardTags.Visibility = Visibility.Collapsed;
            HoverCardUntagged.Visibility = Visibility.Visible;
        }
    }

    private void PositionInspectorFileHoverCard(Border rowBorder)
    {
        const double cardWidth = 264.0;
        const double gapFromInspector = 10.0;
        const double edgePadding = 8.0;

        try
        {
            var inspectorOrigin = RightInspectorBorder.TransformToVisual(MainBodyGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
            var rowOrigin = rowBorder.TransformToVisual(MainBodyGrid).TransformPoint(new Windows.Foundation.Point(0, 0));

            InspectorFileHoverCard.Measure(new Windows.Foundation.Size(cardWidth, double.PositiveInfinity));
            double cardHeight = Math.Max(92.0, InspectorFileHoverCard.DesiredSize.Height);

            double cardX = Math.Max(edgePadding, inspectorOrigin.X - cardWidth - gapFromInspector);
            double rowCenterY = rowOrigin.Y + (rowBorder.ActualHeight * 0.5);
            double maxCardY = Math.Max(edgePadding, MainBodyGrid.ActualHeight - cardHeight - edgePadding);
            double cardY = Math.Clamp(rowCenterY - (cardHeight * 0.5), edgePadding, maxCardY);

            InspectorFileHoverCardTransform.X = cardX;
            InspectorFileHoverCardTransform.Y = cardY;
        }
        catch (ArgumentException)
        {
            // Element not yet connected to visual tree.
        }
    }

    private async void ScheduleHideInspectorFileHoverCard()
    {
        int version = ++_hoverCardVersion;
        await Task.Delay(60);
        if (_hoverCardVersion == version && _hoveredInspectorSelectedFile is null)
        {
            HideInspectorFileHoverCard();
        }
    }

    private void HideInspectorFileHoverCard()
    {
        _hoverCardVersion++;
        if (_hoverCardWatchedItem is not null)
        {
            _hoverCardWatchedItem.PropertyChanged -= OnHoverCardWatchedItemChanged;
            _hoverCardWatchedItem = null;
        }
        InspectorFileHoverCard.Visibility = Visibility.Collapsed;
        HoverCardThumbnail.Source = null;
    }

    private async void InspectorSelectedFileRename_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: MediaItemViewModel clickedItem })
        {
            return;
        }

        if (ViewModel.IsWriting)
        {
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }

        var renameTargets = ViewModel.SelectedMediaItems.ToList();
        if (renameTargets.Count == 0)
        {
            return;
        }

        await ShowRenameDialogForItemsAsync(renameTargets, clickedItem);
    }

    private void RefreshAllInspectorSelectedFileRowVisuals()
    {
        int childCount = VisualTreeHelper.GetChildrenCount(InspectorSelectedFilesList);
        for (int childIndex = 0; childIndex < childCount; childIndex++)
        {
            if (VisualTreeHelper.GetChild(InspectorSelectedFilesList, childIndex) is Border rowBorder)
            {
                bool isHovered = rowBorder.Tag is MediaItemViewModel item
                    && ReferenceEquals(_hoveredInspectorSelectedFile, item);
                ApplyInspectorSelectedFileRowVisual(rowBorder, isHovered, isPressed: false);
            }
        }
    }

    private void ApplyInspectorSelectedFileRowVisual(Border rowBorder, bool isHovered, bool isPressed)
    {
        bool isActive = rowBorder.Tag is MediaItemViewModel item
            && ReferenceEquals(_activeInspectorSelectedFile, item);

        if (isPressed)
        {
            rowBorder.Background = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorTertiaryBrush");
        }
        else if (isHovered || isActive)
        {
            rowBorder.Background = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
        }
        else
        {
            rowBorder.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        if (rowBorder.Child is FrameworkElement rowContent
            && rowContent.FindName("RowRenameButton") is Button renameButton)
        {
            bool showAction = isHovered || isActive;
            renameButton.Opacity = showAction ? 1.0 : 0.0;
            renameButton.IsHitTestVisible = showAction;
        }
    }

    private void ShowInspectorThumbnail(MediaItemViewModel item)
    {
        if (item.Thumbnail is null)
        {
            // Not decoded yet: the item was just rebuilt (after an edit, a sort or a rescan) or its tile has not been shown.
            // A video preview is only this thumbnail until Play is pressed, so ask for it and fill the preview in the moment
            // it arrives — otherwise the panel stays an empty box with a Play button until the next selection.
            item.EnsureThumbnailLoaded(DispatcherQueue);
            WatchInspectorThumbnail(item);
        }
        if (item.IsVideo && item.Thumbnail is null) return;
        InspectorPreviewImage.Source = item.Thumbnail;
        InspectorPreviewImage.Visibility = Visibility.Visible;
    }

    private MediaItemViewModel? _inspectorThumbnailWatch;

    private void WatchInspectorThumbnail(MediaItemViewModel? item)
    {
        if (ReferenceEquals(_inspectorThumbnailWatch, item)) return;
        if (_inspectorThumbnailWatch is not null) _inspectorThumbnailWatch.PropertyChanged -= OnInspectorWatchedItemChanged;
        _inspectorThumbnailWatch = item;
        if (item is not null) item.PropertyChanged += OnInspectorWatchedItemChanged;
    }

    private void OnInspectorWatchedItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MediaItemViewModel.Thumbnail) || sender is not MediaItemViewModel item) return;
        if (item.Thumbnail is null || !ReferenceEquals(item, ViewModel.PrimarySelectedItem) || !ViewModel.IsSingleSelection) return;

        // Only an empty preview is filled in: not one that is playing the video, nor one already showing the picture itself.
        if (InspectorVideoPlayer.Source is not null || InspectorPreviewImage.Source is not null) return;
        InspectorPreviewImage.Source = item.Thumbnail;
        InspectorPreviewImage.Visibility = Visibility.Visible;
        InspectorPreviewBox.MinHeight = 0;
    }

    /// <summary>
    /// Shows the preview of a local file. Whether the file is still there is looked up off the UI thread (on a network
    /// share that lookup can take seconds, and this runs on every selection change, including arrow-key stepping); the
    /// previous preview stays up for that moment instead of collapsing and re-expanding the panel, and a result that
    /// arrives after the selection has moved on is dropped.
    /// </summary>
    private async Task ShowLocalInspectorPreviewAsync(MediaItemViewModel item, int version)
    {
        bool exists;
        try
        {
            string path = item.FilePath;
            exists = await Task.Run(() => File.Exists(path));
        }
        catch
        {
            exists = false;
        }
        if (version != _inspectorPreviewVersion) return;

        ResetInspectorPreview();
        if (item.IsVideo)
        {
            // Keep video preview as a static thumbnail + Play button until clicked, so selecting or tagging/rating
            // a video never holds an open Media Foundation file handle on disk.
            ShowInspectorThumbnail(item);
            if (exists)
            {
                if (item.Thumbnail is null)
                {
                    InspectorPreviewBox.MinHeight = 180;
                }
                InspectorVideoPlayOverlay.Visibility = Visibility.Visible;
                _ = LoadInspectorVideoFrameAsync(item, version);
            }
            return;
        }

        if (exists)
        {
            _inspectorOwnBitmap = CreateInspectorBitmap(item);
            InspectorPreviewImage.Source = _inspectorOwnBitmap;
            InspectorPreviewImage.Visibility = Visibility.Visible;
        }
        else
        {
            ShowInspectorThumbnail(item);
        }
    }

    private async Task LoadInspectorVideoFrameAsync(MediaItemViewModel item, int version)
    {
        CancelInspectorVideoFrameLoad();
        var cts = new CancellationTokenSource();
        _inspectorVideoFrameCts = cts;

        try
        {
            int maxWidth = (int)Math.Clamp(
                Math.Max(InspectorPreviewImage.ActualWidth, ViewModel.Settings.RightInspectorWidth) * DevicePixelScale,
                480,
                1200);
            var frame = await ShellThumbnailService.ExtractVideoFrameAsync(item.FilePath, maxWidth, 0, DispatcherQueue, cts.Token);
            if (frame is null || cts.IsCancellationRequested || version != _inspectorPreviewVersion ||
                InspectorVideoPlayer.Source is not null || !ReferenceEquals(ViewModel.PrimarySelectedItem, item))
            {
                return;
            }

            InspectorPreviewImage.Source = frame;
            InspectorPreviewImage.Visibility = Visibility.Visible;
            InspectorPreviewBox.MinHeight = 0;
        }
        catch
        {
            // Keep the shell thumbnail placeholder if frame extraction fails.
        }
    }

    /// <summary>
    /// The picture for the inspector, decoded no wider than the panel can show it. Without a decode width a 60-megapixel
    /// photo is decoded in full (about 240 MB) just to fill a 300-pixel-wide preview.
    /// </summary>
    private BitmapImage CreateInspectorBitmap(MediaItemViewModel item)
    {
        var bitmap = new BitmapImage
        {
            CreateOptions = BitmapCreateOptions.IgnoreImageCache,
            DecodePixelType = DecodePixelType.Logical
        };

        double previewWidth = Math.Max(InspectorPreviewImage.ActualWidth, ViewModel.Settings.RightInspectorWidth);
        int decodeWidth = (int)Math.Clamp(previewWidth, 320, 1600);
        if (item.Model.Width <= 0 || item.Model.Width > decodeWidth * DevicePixelScale)
        {
            bitmap.DecodePixelWidth = decodeWidth;   // only ever shrinks: a small photo is left at its own size
        }

        // The file can vanish between the existence check and the decode.
        bitmap.ImageFailed += (_, _) =>
        {
            if (ReferenceEquals(InspectorPreviewImage.Source, bitmap)) InspectorPreviewImage.Source = item.Thumbnail;
        };
        bitmap.UriSource = new Uri(item.FilePath);
        return bitmap;
    }

    private async void InspectorRatingControl_ValueChanged(RatingControl sender, object args)
    {
        if (_suppressRatingEvent || ViewModel.SelectedMediaItems.Count == 0) return;

        // The control is bound to InspectorRatingValue, so every change the view-model makes itself (undo/redo, or an
        // edit made from the context menu) also arrives here as a ValueChanged. Only a value that differs from what the
        // view-model reports was set by the user. Without this, undoing a rating on a mixed selection (value -1, "no
        // single rating") was read as "clear all ratings" and wiped the files that undo had just restored.
        if (Math.Abs(sender.Value - ViewModel.InspectorRatingValue) < 0.001) return;

        if (ViewModel.IsWriting)
        {
            // An earlier edit is still being written; put the control back instead of starting a second one.
            _suppressRatingEvent = true;
            try
            {
                sender.Value = ViewModel.InspectorRatingValue;
            }
            finally
            {
                _suppressRatingEvent = false;
            }
            ShowStatusToast(Strings.StatusStillSavingPreviousChange);
            return;
        }

        var targets = ViewModel.SelectedMediaItems.ToList();
        int stars = sender.Value < 0 ? 0 : (int)Math.Round(sender.Value);
        string actionSummary = stars == 0 ? "clear the star rating" : $"set rating to {stars}★";
        if (!await ConfirmLargeBatchEditAsync(targets, actionSummary))
        {
            _suppressRatingEvent = true;
            try
            {
                sender.Value = ViewModel.InspectorRatingValue;
            }
            finally
            {
                _suppressRatingEvent = false;
            }
            return;
        }
        if (targets.Count >= LargeBatchConfirmThreshold)
        {
            await ViewModel.SetRatingOnItemsAsync(targets, stars);
        }
        else
        {
            await QueueDeferredInspectorRatingAsync(targets, stars);
        }
    }

    private async void ClearRatingButton_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.SelectedMediaItems.Count == 0) return;
        var targets = ViewModel.SelectedMediaItems.ToList();
        if (!await ConfirmLargeBatchEditAsync(targets, "clear the star rating")) return;
        if (targets.Count >= LargeBatchConfirmThreshold)
        {
            await ViewModel.SetRatingOnItemsAsync(targets, 0);
        }
        else
        {
            await QueueDeferredInspectorRatingAsync(targets, 0);
        }
    }

    private sealed class DeferredInspectorEdit
    {
        public required List<MediaItemViewModel> Targets { get; init; }
        public required Dictionary<MediaItemViewModel, List<string>> OriginalTagsByItem { get; init; }
        public required Dictionary<MediaItemViewModel, int> OriginalRatingsByItem { get; init; }
        public HashSet<string> PendingTagsToRemove { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int? PendingRating { get; set; }
        public bool HasChanges => PendingTagsToRemove.Count > 0 || PendingRating.HasValue;

        public bool MatchesTargets(IReadOnlyList<MediaItemViewModel> current)
        {
            if (current.Count != Targets.Count) return false;
            var targetSet = new HashSet<MediaItemViewModel>(Targets);
            foreach (var item in current)
            {
                if (!targetSet.Contains(item)) return false;
            }
            return true;
        }
    }

    private void RestartInspectorEditDebounceTimer()
    {
        if (_inspectorEditDebounceTimer is null)
        {
            _inspectorEditDebounceTimer = DispatcherQueue.CreateTimer();
            _inspectorEditDebounceTimer.Interval = TimeSpan.FromMilliseconds(1500);
            _inspectorEditDebounceTimer.IsRepeating = false;
            _inspectorEditDebounceTimer.Tick += async (_, _) => await FlushDeferredInspectorEditAsync();
        }
        _inspectorEditDebounceTimer.Stop();
        _inspectorEditDebounceTimer.Start();
    }

    private async Task<DeferredInspectorEdit> GetOrCreateDeferredInspectorEditAsync(List<MediaItemViewModel> targets)
    {
        if (_deferredInspectorEdit is not null)
        {
            if (_deferredInspectorEdit.MatchesTargets(targets))
            {
                return _deferredInspectorEdit;
            }
            await FlushDeferredInspectorEditAsync();
        }

        var originalTags = new Dictionary<MediaItemViewModel, List<string>>(targets.Count);
        var originalRatings = new Dictionary<MediaItemViewModel, int>(targets.Count);
        foreach (var item in targets)
        {
            originalTags[item] = item.Model.Tags.ToList();
            originalRatings[item] = item.Model.Rating;
        }

        _deferredInspectorEdit = new DeferredInspectorEdit
        {
            Targets = targets,
            OriginalTagsByItem = originalTags,
            OriginalRatingsByItem = originalRatings
        };
        return _deferredInspectorEdit;
    }

    private async Task QueueDeferredInspectorRatingAsync(List<MediaItemViewModel> targets, int stars)
    {
        var edit = await GetOrCreateDeferredInspectorEditAsync(targets);
        bool differsFromOriginal = edit.OriginalRatingsByItem.Values.Any(original => original != stars);
        edit.PendingRating = differsFromOriginal ? stars : null;

        foreach (var item in edit.Targets)
        {
            item.Model.Rating = stars;
            item.NotifyMetadataChanged();
        }

        _suppressRatingEvent = true;
        try
        {
            ViewModel.RefreshInspectorTagsAndRating();
        }
        finally
        {
            _suppressRatingEvent = false;
        }

        if (!edit.HasChanges)
        {
            _deferredInspectorEdit = null;
            _inspectorEditDebounceTimer?.Stop();
            return;
        }

        RestartInspectorEditDebounceTimer();
    }

    private async Task QueueDeferredInspectorTagRemoveAsync(List<MediaItemViewModel> targets, string tagName)
    {
        var edit = await GetOrCreateDeferredInspectorEditAsync(targets);
        edit.PendingTagsToRemove.Add(tagName);

        foreach (var item in edit.Targets)
        {
            if (item.Model.Tags.RemoveAll(tag => string.Equals(tag, tagName, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                item.NotifyMetadataChanged();
            }
        }

        ViewModel.RefreshInspectorTagsAndRating();
        RestartInspectorEditDebounceTimer();
    }

    private async Task FlushDeferredInspectorEditAsync()
    {
        _inspectorEditDebounceTimer?.Stop();
        var pending = _deferredInspectorEdit;
        _deferredInspectorEdit = null;
        if (pending is null || !pending.HasChanges) return;

        // Release Inspector video handle if one of the edited targets is currently loaded in InspectorVideoPlayer.
        if (InspectorVideoPlayer.Source is not null &&
            ViewModel.PrimarySelectedItem is { IsVideo: true } inspectorVideo &&
            pending.Targets.Contains(inspectorVideo))
        {
            ReleaseVideoPlayerSource(InspectorVideoPlayer);
        }

        // Restore pre-edit in-memory values right before committing so Undo/Redo records the exact before->after diff.
        foreach (var item in pending.Targets)
        {
            if (pending.OriginalTagsByItem.TryGetValue(item, out var originalTags))
            {
                item.Model.Tags = originalTags.ToList();
            }
            if (pending.OriginalRatingsByItem.TryGetValue(item, out int originalRating))
            {
                item.Model.Rating = originalRating;
            }
        }

        bool hasRating = pending.PendingRating.HasValue;
        bool hasTags = pending.PendingTagsToRemove.Count > 0;

        if (hasRating && hasTags)
        {
            await ViewModel.ApplyTagDiffAndRatingToItemsAsync(
                pending.Targets,
                Array.Empty<string>(),
                pending.PendingTagsToRemove.ToList(),
                pending.PendingRating!.Value);
        }
        else if (hasRating)
        {
            await ViewModel.SetRatingOnItemsAsync(pending.Targets, pending.PendingRating!.Value);
        }
        else if (hasTags)
        {
            await ViewModel.ApplyTagDiffToItemsAsync(
                pending.Targets,
                Array.Empty<string>(),
                pending.PendingTagsToRemove.ToList());
        }
    }

    private void ContextProperties_Click(object sender, RoutedEventArgs args)
    {
        var targets = GetContextTargets();
        if (targets.Count == 0) return;

        if (targets.Count == 1)
        {
            ShowFilePropertiesDialog(targets[0].FilePath);
        }
        else
        {
            var paths = targets.Select(t => t.FilePath).ToList();
            if (!ShellMultiFileHelper.TryShowMultiFileProperties(paths))
            {
                ShowFilePropertiesDialog(paths[0]);
            }
        }
    }

    private void ShowProperties_Click(object sender, RoutedEventArgs args)
    {
        ShowPropertiesForItems(ViewModel.SelectedMediaItems.ToList());
    }

    private void ShowPropertiesForItems(IReadOnlyList<MediaItemViewModel> targets)
    {
        if (targets.Count == 0) return;
        if (targets.Count == 1)
        {
            ShowFilePropertiesDialog(targets[0].FilePath);
        }
        else
        {
            var paths = targets.Select(t => t.FilePath).ToList();
            if (!ShellMultiFileHelper.TryShowMultiFileProperties(paths))
            {
                ShowFilePropertiesDialog(paths[0]);
            }
        }
    }

    private void CopyFilename_Click(object sender, RoutedEventArgs args)
    {
        var name = ViewModel.PrimarySelectedItem?.FileName;
        if (string.IsNullOrEmpty(name)) return;
        if (!TryCopyToClipboard(name)) return;
        ShowStatusToast(Strings.StatusCopiedFilename);
    }

    private void CopyFilePath_Click(object sender, RoutedEventArgs args)
    {
        var path = ViewModel.PrimarySelectedItem?.FilePath;
        if (string.IsNullOrEmpty(path)) return;
        if (!TryCopyToClipboard(path)) return;
        ShowStatusToast(Strings.StatusCopiedFilePath);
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
            var targets = ViewModel.SelectedMediaItems.ToList();
            if (!await ConfirmLargeBatchEditAsync(targets, $"remove tag '{tagName}'")) return;
            if (targets.Count >= LargeBatchConfirmThreshold)
            {
                await ViewModel.RemoveTagFromSelectionAsync(tagName);
            }
            else
            {
                await QueueDeferredInspectorTagRemoveAsync(targets, tagName);
            }
        }
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs args) => ContextOpenLocation_Click(sender, args);

    private async void OpenExternal_Click(object sender, RoutedEventArgs args)
    {
        const int maxOpenFiles = 15;
        const int confirmThreshold = 5;

        var targets = ViewModel.SelectedMediaItems.ToList();
        if (targets.Count == 0) return;

        if (targets.Count > maxOpenFiles)
        {
            ShowStatusToast(Strings.Format(Strings.StatusDefaultAppLimitFormat, maxOpenFiles));
            return;
        }

        if (targets.Count > confirmThreshold)
        {
            var confirm = CreateAppDialog(
                title: Strings.Format(Strings.DialogOpenFilesTitleFormat, targets.Count),
                content: Strings.Format(Strings.DialogOpenFilesDefaultAppContentFormat, targets.Count),
                primaryButtonText: Strings.CommonOpen,
                closeButtonText: Strings.CommonCancel,
                defaultButton: ContentDialogButton.Primary);
            if (await ShowDialogWithScrimAsync(confirm) != ContentDialogResult.Primary) return;
        }

        foreach (var item in targets)
        {
            // A failure (no app for the type, file gone) is reported once; don't repeat it for every file.
            if (!LaunchDefaultApp(item.FilePath)) break;
        }
    }

    private static void OpenInExplorer(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    /// <summary>
    /// Opens a file in its default app. Windows throws when the type has no association (.mov, .heic and .avif on some
    /// machines) or the file is gone; from a click handler that would end the app, so report it instead.
    /// </summary>
    private bool LaunchDefaultApp(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            ShowStatusToast(Strings.Format(Strings.StatusOpenFileErrorFormat, Path.GetFileName(path), ex.Message));
            return false;
        }
    }

    /// <summary>Copies text to the clipboard; false (with a message) when another app has the clipboard locked.</summary>
    private bool TryCopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex)
        {
            ShowStatusToast(Strings.Format(Strings.StatusClipboardErrorFormat, ex.Message));
            return false;
        }
    }

    private async void AddFolderQuick_Click(object sender, RoutedEventArgs args)
    {
        var folderPath = await PickFolderAsync();
        if (!string.IsNullOrEmpty(folderPath))
        {
            await ViewModel.AddRootFolderAsync(folderPath);
        }
    }

    private void AppearanceButton_Click(object sender, RoutedEventArgs args)
    {
        if (AppearanceFlyoutBackdrop.Visibility == Visibility.Visible)
        {
            CloseAppearancePanel();
        }
        else
        {
            OpenAppearancePanel();
        }
    }

    private void OpenAppearancePanel()
    {
        Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
        AppearanceFlyoutHost.Children.Clear();
        AppearanceFlyoutHost.Children.Add(BuildAppearancePanelContent());
        AppearanceFlyoutBackdrop.Visibility = Visibility.Visible;
        AppearanceFlyoutPanel.Translation = new Vector3(0, 0, 32);
        AppearanceFlyoutPanel.Opacity = 1.0;
    }

    private void CloseAppearancePanel()
    {
        if (AppearanceFlyoutBackdrop.Visibility != Visibility.Visible) return;
        AppearanceFlyoutPanel.Translation = new Vector3(0, -14, 32);
        AppearanceFlyoutPanel.Opacity = 0.0;
        AppearanceFlyoutBackdrop.Visibility = Visibility.Collapsed;
    }

    private void AppearanceBackdrop_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        CloseAppearancePanel();
    }

    private void AppearancePanel_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        // Keep the panel open when clicking anywhere inside it
        args.Handled = true;
    }

    private UIElement BuildAppearancePanelContent()
    {
        var bodyStrongStyle = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var secondaryTextBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var cardBackgroundBrush = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush");
        var cardStrokeBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");
        var accentFillBrush = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush");
        var onAccentTextBrush = Converters.ThemeBrushHelper.ResolveBrush("TextOnAccentFillColorPrimaryBrush");
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        Border CreateDivider() => new()
        {
            Height = 1,
            Background = dividerBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        FrameworkElement CreateSectionCard(string sectionTitle, params UIElement[] rows)
        {
            var cardStack = new StackPanel();
            for (int index = 0; index < rows.Length; index++)
            {
                if (index > 0) cardStack.Children.Add(CreateDivider());
                cardStack.Children.Add(rows[index]);
            }

            var cardBorder = new Border
            {
                Background = cardBackgroundBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 2, 14, 2),
                Child = cardStack
            };

            var sectionStack = new StackPanel { Spacing = 6 };
            sectionStack.Children.Add(new TextBlock
            {
                Text = sectionTitle,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = secondaryTextBrush,
                Margin = new Thickness(2, 0, 0, 0)
            });
            sectionStack.Children.Add(cardBorder);
            return sectionStack;
        }

        Grid CreateComboRow(string title, string? subtitle, ComboBox combo)
        {
            var row = new Grid
            {
                ColumnSpacing = 12,
                Padding = new Thickness(0, 10, 0, 10)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            labelStack.Children.Add(new TextBlock { Text = title, Style = bodyStrongStyle, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(subtitle))
            {
                labelStack.Children.Add(new TextBlock
                {
                    Text = subtitle,
                    Style = captionStyle,
                    Foreground = secondaryTextBrush,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            Grid.SetColumn(labelStack, 0);
            Grid.SetColumn(combo, 1);
            row.Children.Add(labelStack);
            row.Children.Add(combo);
            return row;
        }

        // 1. Appearance (Theme + Backdrop)
        int selectedAppTheme = Math.Clamp(ViewModel.Settings.AppTheme, 0, 2);

        Button CreateThemeSegmentButton(string label) => new()
        {
            Content = label,
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            UseSystemFocusVisuals = false
        };

        var systemThemeBtn = CreateThemeSegmentButton("System");
        var lightThemeBtn = CreateThemeSegmentButton("Light");
        var darkThemeBtn = CreateThemeSegmentButton("Dark");

        var themeSegmentStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        themeSegmentStack.Children.Add(systemThemeBtn);
        themeSegmentStack.Children.Add(lightThemeBtn);
        themeSegmentStack.Children.Add(darkThemeBtn);

        var themeSegmentBorder = new Border
        {
            Background = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush"),
            BorderBrush = cardStrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = themeSegmentStack
        };

        void RefreshThemeSegmentVisuals()
        {
            void StyleSegment(Button btn, bool active)
            {
                btn.Background = active ? accentFillBrush : transparentBrush;
                if (active) btn.Foreground = onAccentTextBrush;
                else btn.ClearValue(Control.ForegroundProperty);
            }

            StyleSegment(systemThemeBtn, selectedAppTheme == 0);
            StyleSegment(lightThemeBtn, selectedAppTheme == 1);
            StyleSegment(darkThemeBtn, selectedAppTheme == 2);
        }
        RefreshThemeSegmentVisuals();

        var themeRow = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(0, 10, 0, 10)
        };
        themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var themeLabelStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        themeLabelStack.Children.Add(new TextBlock { Text = Strings.AppearanceAppTheme, Style = bodyStrongStyle });
        Grid.SetColumn(themeLabelStack, 0);
        Grid.SetColumn(themeSegmentBorder, 1);
        themeRow.Children.Add(themeLabelStack);
        themeRow.Children.Add(themeSegmentBorder);

        var backdropCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = Math.Clamp(ViewModel.Settings.BackdropMode, 0, 2)
        };
        backdropCombo.Items.Add(Strings.BackdropMica);
        backdropCombo.Items.Add(Strings.BackdropMicaAlt);
        backdropCombo.Items.Add(Strings.BackdropAcrylic);
        Shell.ComboBoxSizingHelper.SetAutoMinWidth(backdropCombo, true);
        var backdropRow = CreateComboRow(Strings.AppearanceWindowBackdrop, null, backdropCombo);

        // 2. Layout (Style, Thumbnail scaling, Card view primary & secondary labels)
        var layoutStyleCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = Math.Clamp(ViewModel.LayoutStyle, 0, 3)
        };
        layoutStyleCombo.Items.Add(Strings.LayoutCardView);
        layoutStyleCombo.Items.Add(Strings.LayoutTileView);
        layoutStyleCombo.Items.Add(Strings.LayoutJustifiedView);
        layoutStyleCombo.Items.Add(Strings.LayoutMasonryView);
        Shell.ComboBoxSizingHelper.SetAutoMinWidth(layoutStyleCombo, true);
        var layoutStyleRow = CreateComboRow(Strings.LayoutStyleLabel, null, layoutStyleCombo);

        var thumbScalingCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = Math.Clamp(ViewModel.Settings.ThumbnailScaling, 0, 1)
        };
        thumbScalingCombo.Items.Add(Strings.LayoutFitEntirePhoto);
        thumbScalingCombo.Items.Add(Strings.LayoutCropToFill);
        Shell.ComboBoxSizingHelper.SetAutoMinWidth(thumbScalingCombo, true);
        var thumbScalingRow = CreateComboRow(Strings.LayoutThumbnailScaling, Strings.LayoutThumbnailScalingSubtitle, thumbScalingCombo);

        (int Value, string Label)[] cardLabelOptions =
        [
            (0, Strings.CardLabelEmpty),
            (1, Strings.SortName),
            (8, Strings.SortCreated),
            (9, Strings.SortModified),
            (4, Strings.SortDimension),
            (6, Strings.CardLabelFolder),
            (7, Strings.CardLabelFormat),
            (3, Strings.SortSize),
            (2, Strings.SidebarTags)
        ];

        int IndexForLabelValue(int labelValue)
        {
            for (int idx = 0; idx < cardLabelOptions.Length; idx++)
            {
                if (cardLabelOptions[idx].Value == labelValue) return idx;
            }
            return 0;
        }

        int GetComboLabelValue(ComboBox combo) =>
            combo.SelectedIndex >= 0 && combo.SelectedIndex < cardLabelOptions.Length
                ? cardLabelOptions[combo.SelectedIndex].Value
                : 0;

        ComboBox CreateCardLabelCombo(int selectedValue)
        {
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var option in cardLabelOptions)
            {
                combo.Items.Add(option.Label);
            }
            combo.SelectedIndex = IndexForLabelValue(selectedValue);
            Shell.ComboBoxSizingHelper.SetAutoMinWidth(combo, true);
            return combo;
        }

        int prevPrimaryLabel = Math.Clamp(ViewModel.Settings.CardPrimaryLabel, 0, 9);
        int prevSecondaryLabel = Math.Clamp(ViewModel.Settings.CardSecondaryLabel, 0, 9);
        if (prevPrimaryLabel != 0 && prevPrimaryLabel == prevSecondaryLabel)
        {
            prevSecondaryLabel = 0;
        }
        bool suppressLabelSync = false;

        var primaryLabelCombo = CreateCardLabelCombo(prevPrimaryLabel);
        var secondaryLabelCombo = CreateCardLabelCombo(prevSecondaryLabel);
        var hoverLabelCombo = CreateCardLabelCombo(Math.Clamp(ViewModel.Settings.HoverLabel, 0, 9));
        var primaryLabelRow = CreateComboRow(Strings.LayoutCardPrimaryLabel, null, primaryLabelCombo);
        var secondaryLabelRow = CreateComboRow(Strings.LayoutCardSecondaryLabel, null, secondaryLabelCombo);
        var hoverLabelRow = CreateComboRow(Strings.LayoutHoverLabel, Strings.LayoutHoverLabelSubtitle, hoverLabelCombo);

        void RefreshLayoutOptionStates()
        {
            int style = Math.Clamp(layoutStyleCombo.SelectedIndex, 0, 3);
            bool isUniform = style is 0 or 1;
            bool isCard = style == 0;
            thumbScalingCombo.IsEnabled = isUniform;
            thumbScalingRow.Opacity = isUniform ? 1.0 : 0.45;
            primaryLabelCombo.IsEnabled = isCard;
            primaryLabelRow.Opacity = isCard ? 1.0 : 0.45;
            secondaryLabelCombo.IsEnabled = isCard;
            secondaryLabelRow.Opacity = isCard ? 1.0 : 0.45;
            hoverLabelCombo.IsEnabled = !isCard;
            hoverLabelRow.Opacity = !isCard ? 1.0 : 0.45;
        }
        RefreshLayoutOptionStates();

        void SaveAppearanceInstant(bool rebuildPanelTheme = false)
        {
            int newBackdropMode = Math.Clamp(backdropCombo.SelectedIndex, 0, 2);
            int newLayoutStyle = Math.Clamp(layoutStyleCombo.SelectedIndex, 0, 3);
            int newThumbScaling = Math.Clamp(thumbScalingCombo.SelectedIndex, 0, 1);
            int newPrimaryLabel = GetComboLabelValue(primaryLabelCombo);
            int newSecondaryLabel = GetComboLabelValue(secondaryLabelCombo);
            int newHoverLabel = GetComboLabelValue(hoverLabelCombo);

            var current = ViewModel.Settings;
            bool layoutStyleChanging = newLayoutStyle != ViewModel.LayoutStyle;
            var anchorItem = layoutStyleChanging ? FindFirstVisibleItem() : null;
            ViewModel.SaveSettings(new AppSettings
            {
                OpenInAppViewerOnDoubleClick = current.OpenInAppViewerOnDoubleClick,
                RememberLastSession = current.RememberLastSession,
                AppTheme = selectedAppTheme,
                BackdropMode = newBackdropMode,
                LayoutStyle = newLayoutStyle,
                ThumbnailScaling = newThumbScaling,
                CardPrimaryLabel = newPrimaryLabel,
                CardSecondaryLabel = newSecondaryLabel,
                HoverLabel = newHoverLabel,
                IncludeSubfoldersInFolderView = current.IncludeSubfoldersInFolderView,
                PreserveDateModified = current.PreserveDateModified,
                MetadataWriteMode = current.MetadataWriteMode,
                WatchFoldersForChanges = current.WatchFoldersForChanges,
                GroupByPath = ViewModel.GroupByMode == 4,
                GroupByMode = ViewModel.GroupByMode,
                ThumbnailSize = ViewModel.TileSizing.Width,
                SortOrderIndex = ViewModel.SortOrderIndex,
                SortDescending = ViewModel.SortDescending,
                TagSortOrderIndex = ViewModel.TagSortOrderIndex,
                TagsPanelHeight = current.TagsPanelHeight,
                TagsPanelAutoFit = current.TagsPanelAutoFit,
                TagsSectionExpanded = current.TagsSectionExpanded,
                FoldersPanelHeight = current.FoldersPanelHeight,
                FoldersPanelAutoFit = current.FoldersPanelAutoFit,
                FoldersSectionExpanded = current.FoldersSectionExpanded,
                RatingsSectionExpanded = current.RatingsSectionExpanded,
                LeftSidebarWidth = current.LeftSidebarWidth,
                RightInspectorWidth = current.RightInspectorWidth,
                LightboxControlsPosition = current.LightboxControlsPosition,
                LightboxViewerLayout = current.LightboxViewerLayout,
                LightboxFitToWindow = current.LightboxFitToWindow,
                LightboxFitSmallImages = current.LightboxFitSmallImages,
                VideoPlaybackRate = current.VideoPlaybackRate,
                LastViewMode = (int)ViewModel.ViewMode,
                LastSelectedTags = string.Join('\u001F', ViewModel.ActiveTags),
                LastExcludedTags = string.Join('\u001F', ViewModel.ExcludedTags),
                LastCollapsedGroups = ViewModel.GetCollapsedGroupsSetting(),
                LastCollapsedRootFolders = ViewModel.GetCollapsedRootFoldersSetting(),
                LastSelectedFolderPath = ViewModel.ActiveFolderPath,
                LastSelectedRating = ViewModel.ActiveRatingFilter,
                KindFilterIndex = ViewModel.KindFilterIndex,
                CustomExifToolPath = current.CustomExifToolPath,
                VerboseLogging = current.VerboseLogging
            });
            SyncFlatGridItemSize();
            if (layoutStyleChanging)
            {
                RestoreScrollAnchorAfterLayout(anchorItem);
            }
            (_hostWindow as MainWindow)?.ApplyAppearance(selectedAppTheme, newBackdropMode);

            if (rebuildPanelTheme)
            {
                Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
                AppearanceFlyoutHost.Children.Clear();
                AppearanceFlyoutHost.Children.Add(BuildAppearancePanelContent());
            }
        }

        void SelectAppTheme(int themeIndex)
        {
            if (selectedAppTheme == themeIndex) return;
            selectedAppTheme = themeIndex;
            RefreshThemeSegmentVisuals();
            SaveAppearanceInstant(rebuildPanelTheme: true);
        }

        systemThemeBtn.Click += (_, _) => SelectAppTheme(0);
        lightThemeBtn.Click += (_, _) => SelectAppTheme(1);
        darkThemeBtn.Click += (_, _) => SelectAppTheme(2);
        backdropCombo.SelectionChanged += (_, _) => SaveAppearanceInstant();
        layoutStyleCombo.SelectionChanged += (_, _) =>
        {
            RefreshLayoutOptionStates();
            SaveAppearanceInstant();
        };
        thumbScalingCombo.SelectionChanged += (_, _) => SaveAppearanceInstant();
        primaryLabelCombo.SelectionChanged += (_, _) =>
        {
            if (suppressLabelSync) return;
            int nextPrimary = GetComboLabelValue(primaryLabelCombo);
            if (nextPrimary != 0 && nextPrimary == GetComboLabelValue(secondaryLabelCombo))
            {
                suppressLabelSync = true;
                try
                {
                    secondaryLabelCombo.SelectedIndex = IndexForLabelValue(prevPrimaryLabel);
                    prevSecondaryLabel = prevPrimaryLabel;
                }
                finally
                {
                    suppressLabelSync = false;
                }
            }
            prevPrimaryLabel = nextPrimary;
            SaveAppearanceInstant();
        };
        secondaryLabelCombo.SelectionChanged += (_, _) =>
        {
            if (suppressLabelSync) return;
            int nextSecondary = GetComboLabelValue(secondaryLabelCombo);
            if (nextSecondary != 0 && nextSecondary == GetComboLabelValue(primaryLabelCombo))
            {
                suppressLabelSync = true;
                try
                {
                    primaryLabelCombo.SelectedIndex = IndexForLabelValue(prevSecondaryLabel);
                    prevPrimaryLabel = prevSecondaryLabel;
                }
                finally
                {
                    suppressLabelSync = false;
                }
            }
            prevSecondaryLabel = nextSecondary;
            SaveAppearanceInstant();
        };
        hoverLabelCombo.SelectionChanged += (_, _) => SaveAppearanceInstant();

        // 3. Panels (Side Panels: Library / Details toggle pills, two-way synced with headers & edge tabs)
        var subtlePillBrush = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");

        Button CreatePanelTogglePill(string label) => new()
        {
            Content = label,
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            UseSystemFocusVisuals = false
        };

        var libraryPanelPill = CreatePanelTogglePill(Strings.AppearancePanelLibrary);
        var detailsPanelPill = CreatePanelTogglePill(Strings.AppearancePanelDetails);

        void RefreshPanelTogglePillVisuals()
        {
            bool leftVisible = LeftSidebarBorder.Visibility == Visibility.Visible;
            bool rightVisible = RightInspectorBorder.Visibility == Visibility.Visible;

            void StylePill(Button pill, bool expanded)
            {
                pill.Background = expanded ? accentFillBrush : subtlePillBrush;
                pill.BorderBrush = expanded ? accentFillBrush : cardStrokeBrush;
                if (expanded) pill.Foreground = onAccentTextBrush;
                else pill.ClearValue(Control.ForegroundProperty);
            }

            StylePill(libraryPanelPill, leftVisible);
            StylePill(detailsPanelPill, rightVisible);
        }

        _refreshAppearancePanelPills = RefreshPanelTogglePillVisuals;
        RefreshPanelTogglePillVisuals();

        libraryPanelPill.Click += (_, _) =>
        {
            if (_layoutTier == LayoutTier.Wide)
            {
                _wideLeftVisible = !_wideLeftVisible;
                _leftDrawerOpen = false;
                ApplyAdaptiveSidebarLayout();
            }
            else
            {
                ToggleLeftPaneButton_Click(libraryPanelPill, new RoutedEventArgs());
            }
        };

        detailsPanelPill.Click += (_, _) =>
        {
            if (_layoutTier == LayoutTier.Wide)
            {
                _wideRightVisible = !_wideRightVisible;
                _rightDrawerOpen = false;
                ApplyAdaptiveSidebarLayout();
            }
            else
            {
                ToggleRightPaneButton_Click(detailsPanelPill, new RoutedEventArgs());
            }
        };

        var panelPillsStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        panelPillsStack.Children.Add(libraryPanelPill);
        panelPillsStack.Children.Add(detailsPanelPill);

        var sidePanelsRow = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(0, 8, 0, 8)
        };
        sidePanelsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sidePanelsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sidePanelsLabel = new TextBlock
        {
            Text = Strings.AppearanceSidePanels,
            Style = bodyStrongStyle,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(sidePanelsLabel, 0);
        Grid.SetColumn(panelPillsStack, 1);
        sidePanelsRow.Children.Add(sidePanelsLabel);
        sidePanelsRow.Children.Add(panelPillsStack);

        var rootStack = new StackPanel { Spacing = 14 };
        rootStack.Children.Add(CreateSectionCard(Strings.AppearanceSectionTitle, themeRow, backdropRow));
        rootStack.Children.Add(CreateSectionCard(Strings.LayoutSectionTitle, layoutStyleRow, thumbScalingRow, primaryLabelRow, secondaryLabelRow, hoverLabelRow));
        rootStack.Children.Add(CreateSectionCard(Strings.PanelsSectionTitle, sidePanelsRow));
        return rootStack;
    }

    private double? _cachedSettingsTabHeight;

    private async void SettingsButton_Click(object sender, RoutedEventArgs args)
    {
        await OpenSettingsDialogAsync(initialTabIndex: 1);
    }

    private async Task OpenSettingsDialogAsync(int initialTabIndex = 1)
    {
        CloseAppearancePanel();
        Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
        ContentDialog? settingsDialog = null;
        int currentTabIndex = Math.Clamp(initialTabIndex, 0, 3);
        string? pendingDataFolderPath = null;
        bool openResetDataFolderAfterClose = false;
        UpdateReleaseInfo? pendingUpdateToInstall = null;

        async void RequestChangeDataFolder()
        {
            string? picked = await PickFolderAsync();
            if (string.IsNullOrWhiteSpace(picked) || AppPaths.PathsEqual(picked, AppPaths.GetDataDirectory()))
            {
                return;
            }

            pendingDataFolderPath = picked;
            settingsDialog?.Hide();
        }

        void RequestResetDataFolder()
        {
            openResetDataFolderAfterClose = true;
            settingsDialog?.Hide();
        }

        void RequestInstallUpdate(UpdateReleaseInfo release)
        {
            pendingUpdateToInstall = release;
            settingsDialog?.Hide();
        }

        // Instant-rendering Fluent 2 segmented tab strip (avoids SelectorBar's deferred ItemsView pop-in delay)
        var tabGrid = new Grid { ColumnSpacing = 4 };
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Button CreateTabButton(string label, string glyph)
        {
            return new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = glyph, FontSize = 13 },
                        new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
        }

        var libraryTabBtn = CreateTabButton(Strings.TabLibrary, "\uE8B7");
        var settingsTabBtn = CreateTabButton(Strings.TabSettings, "\uE713");
        var helpTabBtn = CreateTabButton(Strings.TabHelp, "\uE897");
        var aboutTabBtn = CreateTabButton(Strings.TabAbout, "\uE946");

        var aboutTabBadge = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
            Visibility = HasAvailableUpdate ? Visibility.Visible : Visibility.Collapsed
        };
        if (aboutTabBtn.Content is StackPanel aboutTabContent)
        {
            aboutTabContent.Children.Add(aboutTabBadge);
        }

        Grid.SetColumn(libraryTabBtn, 0);
        Grid.SetColumn(settingsTabBtn, 1);
        Grid.SetColumn(helpTabBtn, 2);
        Grid.SetColumn(aboutTabBtn, 3);
        tabGrid.Children.Add(libraryTabBtn);
        tabGrid.Children.Add(settingsTabBtn);
        tabGrid.Children.Add(helpTabBtn);
        tabGrid.Children.Add(aboutTabBtn);

        var tabStripBorder = new Border
        {
            Background = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Child = tabGrid
        };

        double maxModalContentHeight = Math.Max(340.0, GetAdaptiveDialogMaxHeight() - 180.0);
        double modalContentWidth = Math.Min(612, Math.Max(420, RootGrid.ActualWidth - 96));
        var libraryTabView = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var helpTabHost = new Grid();
        var aboutTabHost = new Grid();
        var settingsTabHost = new Grid();

        double initialContentHeight = _cachedSettingsTabHeight.HasValue
            ? Math.Min(_cachedSettingsTabHeight.Value, maxModalContentHeight)
            : Math.Min(700.0, maxModalContentHeight);
        var contentHost = new Grid { Width = modalContentWidth, Height = initialContentHeight, Margin = new Thickness(0, 14, 0, 0) };
        contentHost.Children.Add(libraryTabView);
        contentHost.Children.Add(settingsTabHost);
        contentHost.Children.Add(helpTabHost);
        contentHost.Children.Add(aboutTabHost);

        var tabViews = new UIElement[] { libraryTabView, settingsTabHost, helpTabHost, aboutTabHost };
        var inactiveBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Microsoft.UI.Xaml.Media.Animation.Storyboard? activeTabTransition = null;
        bool isViewingDiagnostics = false;
        Action? closeInlineDiagnostics = null;
        bool isViewingChangelog = false;
        Action? closeInlineChangelog = null;

        void SelectTab(int tabIndex, bool animate = true)
        {
            int previousTabIndex = currentTabIndex;
            bool shouldAnimate = animate && previousTabIndex != tabIndex;
            currentTabIndex = tabIndex;

            if (activeTabTransition is not null)
            {
                activeTabTransition.Stop();
                activeTabTransition = null;
            }

            if (shouldAnimate)
            {
                UIElement outgoing = tabViews[previousTabIndex];
                UIElement incoming = tabViews[tabIndex];
                for (int idx = 0; idx < tabViews.Length; idx++)
                {
                    if (idx != previousTabIndex && idx != tabIndex)
                    {
                        tabViews[idx].Visibility = Visibility.Collapsed;
                        tabViews[idx].Opacity = 1.0;
                        tabViews[idx].IsHitTestVisible = true;
                        if (tabViews[idx].RenderTransform is TranslateTransform t) t.X = 0.0;
                    }
                }
                activeTabTransition = AnimateAboutSubpageTransition(outgoing, incoming, forward: tabIndex > previousTabIndex);
            }
            else
            {
                for (int idx = 0; idx < tabViews.Length; idx++)
                {
                    tabViews[idx].Visibility = idx == tabIndex ? Visibility.Visible : Visibility.Collapsed;
                    tabViews[idx].Opacity = 1.0;
                    tabViews[idx].IsHitTestVisible = true;
                    if (tabViews[idx].RenderTransform is TranslateTransform t) t.X = 0.0;
                }
            }

            var activeBg = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush");
            var activeFg = Converters.ThemeBrushHelper.ResolveBrush("TextOnAccentFillColorPrimaryBrush");

            void StyleTab(Button tabBtn, bool active)
            {
                tabBtn.Background = active ? activeBg : inactiveBg;
                if (active) tabBtn.Foreground = activeFg;
                else tabBtn.ClearValue(Control.ForegroundProperty);
            }

            StyleTab(libraryTabBtn, tabIndex == 0);
            StyleTab(settingsTabBtn, tabIndex == 1);
            StyleTab(helpTabBtn, tabIndex == 2);
            StyleTab(aboutTabBtn, tabIndex == 3);
            aboutTabBadge.Fill = tabIndex == 3 ? activeFg : activeBg;
            ApplyLibraryScanButton();
        }

        void ApplyLibraryScanButton()
        {
            if (settingsDialog is null) return;
            bool onLibraryTab = currentTabIndex == 0;
            bool showBack = (currentTabIndex == 1 && isViewingDiagnostics)
                || (currentTabIndex == 3 && isViewingChangelog);
            settingsDialog.PrimaryButtonText = onLibraryTab ? Strings.LibraryScanFileIssues : string.Empty;
            settingsDialog.IsPrimaryButtonEnabled = onLibraryTab && ViewModel.IsNotScanning;
            settingsDialog.SecondaryButtonText = showBack ? Strings.CommonBack : string.Empty;
        }

        void RebuildDialogTabs()
        {
            isViewingDiagnostics = false;
            closeInlineDiagnostics = null;
            isViewingChangelog = false;
            closeInlineChangelog = null;
            tabStripBorder.Background = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush");
            tabStripBorder.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");
            libraryTabView.Content = BuildLibraryTabContent();
            helpTabHost.Children.Clear();
            helpTabHost.Children.Add(BuildHelpTabContent());
            aboutTabHost.Children.Clear();
            aboutTabHost.Children.Add(BuildAboutTabContent(
                RequestInstallUpdate,
                (visible, backAction) =>
                {
                    isViewingChangelog = visible;
                    closeInlineChangelog = backAction;
                    ApplyLibraryScanButton();
                }));
            settingsTabHost.Children.Clear();
            UIElement? inlineDiagnosticsView = null;
            UIElement? settingsElement = null;
            void CloseInlineDiagnostics()
            {
                if (inlineDiagnosticsView is not null && settingsElement is not null)
                {
                    AnimateAboutSubpageTransition(inlineDiagnosticsView, settingsElement, forward: false);
                }
                isViewingDiagnostics = false;
                closeInlineDiagnostics = null;
                ApplyLibraryScanButton();
            }
            void OpenInlineDiagnostics()
            {
                if (settingsElement is null) return;
                if (inlineDiagnosticsView is null)
                {
                    inlineDiagnosticsView = BuildInlineDiagnosticsView();
                    inlineDiagnosticsView.Visibility = Visibility.Collapsed;
                    settingsTabHost.Children.Add(inlineDiagnosticsView);
                }
                AnimateAboutSubpageTransition(settingsElement, inlineDiagnosticsView, forward: true);
                isViewingDiagnostics = true;
                closeInlineDiagnostics = CloseInlineDiagnostics;
                ApplyLibraryScanButton();
            }
            settingsElement = BuildSettingsTabContent(
                theme =>
                {
                    if (settingsDialog is not null) settingsDialog.RequestedTheme = theme;
                    Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
                    RebuildDialogTabs();
                },
                OpenInlineDiagnostics,
                RequestChangeDataFolder,
                RequestResetDataFolder);
            settingsTabHost.Children.Add(settingsElement);

            // Size all 4 tabs to the Settings tab's exact laid-out height once it enters the live visual tree.
            // VerticalAlignment.Top prevents ScrollViewer from stretching settingsInner to fill contentHost.Height.
            // When opening directly on another tab (e.g. F1 -> Help) before the height is cached, briefly keep
            // settingsTabHost Visible at Opacity=0 so WinUI lays out settingsInner immediately on open.
            bool measuringHiddenSettings = currentTabIndex != 1 && !_cachedSettingsTabHeight.HasValue;
            if (settingsElement is ScrollViewer { Content: FrameworkElement settingsInner })
            {
                settingsInner.VerticalAlignment = VerticalAlignment.Top;
                void SyncDialogHeightToSettings()
                {
                    if (settingsInner.ActualHeight > 100)
                    {
                        double natural = Math.Ceiling(settingsInner.ActualHeight) + 2.0;
                        _cachedSettingsTabHeight = natural;
                        double target = Math.Min(natural, maxModalContentHeight);
                        if (Math.Abs(contentHost.Height - target) > 1.0)
                        {
                            contentHost.Height = target;
                        }
                        if (measuringHiddenSettings)
                        {
                            measuringHiddenSettings = false;
                            settingsTabHost.Opacity = 1.0;
                            settingsTabHost.IsHitTestVisible = true;
                            if (currentTabIndex != 1)
                            {
                                settingsTabHost.Visibility = Visibility.Collapsed;
                            }
                        }
                    }
                }
                settingsInner.Loaded += (_, _) => SyncDialogHeightToSettings();
                settingsInner.SizeChanged += (_, _) => SyncDialogHeightToSettings();
            }
            SelectTab(currentTabIndex, animate: false);
            if (measuringHiddenSettings)
            {
                settingsTabHost.Opacity = 0.0;
                settingsTabHost.IsHitTestVisible = false;
                settingsTabHost.Visibility = Visibility.Visible;
            }
        }

        libraryTabBtn.Click += (_, _) => SelectTab(0);
        settingsTabBtn.Click += (_, _) => SelectTab(1);
        helpTabBtn.Click += (_, _) => SelectTab(2);
        aboutTabBtn.Click += (_, _) => SelectTab(3);

        // Always open on Settings tab
        RebuildDialogTabs();

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(tabStripBorder, 0);
        Grid.SetRow(contentHost, 1);
        rootGrid.Children.Add(tabStripBorder);
        rootGrid.Children.Add(contentHost);

        bool scanFileIssues = false;
        settingsDialog = CreateAppDialog(
            content: rootGrid,
            closeButtonText: Strings.CommonClose,
            defaultButton: ContentDialogButton.Close,
            maxWidth: 660.0);
        settingsDialog.PrimaryButtonClick += (_, _) => scanFileIssues = true;
        settingsDialog.SecondaryButtonClick += (_, args) =>
        {
            if (currentTabIndex == 1 && isViewingDiagnostics && closeInlineDiagnostics is not null)
            {
                args.Cancel = true;
                closeInlineDiagnostics();
            }
            else if (currentTabIndex == 3 && isViewingChangelog && closeInlineChangelog is not null)
            {
                args.Cancel = true;
                closeInlineChangelog();
            }
        };
        ApplyLibraryScanButton();

        void OnDialogUpdateStateChanged() => DispatcherQueue.TryEnqueue(() =>
        {
            aboutTabBadge.Visibility = HasAvailableUpdate ? Visibility.Visible : Visibility.Collapsed;
        });
        _updateStateChanged += OnDialogUpdateStateChanged;
        try
        {
            await ShowDialogWithScrimAsync(settingsDialog, dismissOnOutsideClick: true);
        }
        finally
        {
            _updateStateChanged -= OnDialogUpdateStateChanged;
        }

        if (scanFileIssues)
        {
            await ViewModel.ScanFileIssuesAsync();
        }

        if (!string.IsNullOrWhiteSpace(pendingDataFolderPath))
        {
            await HandleChangeDataFolderAsync(pendingDataFolderPath);
        }

        if (openResetDataFolderAfterClose)
        {
            await HandleResetDataFolderAsync();
        }

        if (pendingUpdateToInstall is not null)
        {
            await ShowUpdateInstallDialogAsync(pendingUpdateToInstall);
        }
    }

    private UIElement BuildLibraryTabContent()
    {
        var panel = new StackPanel { Spacing = 10 };
        var addButton = new Button
        {
            Content = Strings.LibraryAddFolder,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            UseSystemFocusVisuals = false
        };

        var scanRing = new ProgressRing
        {
            Width = 14,
            Height = 14,
            IsActive = ViewModel.IsScanning,
            VerticalAlignment = VerticalAlignment.Center
        };
        var scanStatusText = new TextBlock
        {
            Text = ViewModel.StatusMessage,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var scanStatusBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Visibility = ViewModel.IsScanning ? Visibility.Visible : Visibility.Collapsed
        };
        scanStatusBar.Children.Add(scanRing);
        scanStatusBar.Children.Add(scanStatusText);

        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12
        };
        headerRow.Children.Add(addButton);
        headerRow.Children.Add(scanStatusBar);

        void SyncScanningStatus()
        {
            bool scanning = ViewModel.IsScanning;
            scanRing.IsActive = scanning;
            scanStatusBar.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
            scanStatusText.Text = ViewModel.StatusMessage;
            addButton.IsEnabled = !scanning;
        }

        void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MainViewModel.IsScanning) or nameof(MainViewModel.StatusMessage))
            {
                DispatcherQueue.TryEnqueue(SyncScanningStatus);
            }
        }

        panel.Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            SyncScanningStatus();
        };
        panel.Unloaded += (_, _) => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        void RebuildFolderList()
        {
            panel.Children.Clear();
            panel.Children.Add(headerRow);

            if (ViewModel.RootFolders.Count == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = Strings.LibraryEmptyHint,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0)
                });
                return;
            }

            foreach (var root in ViewModel.RootFolders)
            {
                var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 8, 10, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var textStack = new StackPanel { Spacing = 2 };
                textStack.Children.Add(new TextBlock
                {
                    Text = root.DisplayName,
                    Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
                });
                textStack.Children.Add(new TextBlock
                {
                    Text = Strings.Format(Strings.LibraryFolderCountFormat, root.FolderPath, root.FileCount),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var removeBtn = new Button { Content = Strings.CommonRemove, Tag = root, UseSystemFocusVisuals = false };
                removeBtn.Click += (_, _) =>
                {
                    ViewModel.RemoveRootFolder(root);
                    RebuildFolderList();
                };

                Grid.SetColumn(textStack, 0);
                Grid.SetColumn(removeBtn, 1);
                row.Children.Add(textStack);
                row.Children.Add(removeBtn);

                panel.Children.Add(new Border
                {
                    Background = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush"),
                    BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = row
                });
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
        return panel;
    }

    private UIElement BuildSettingsTabContent(
        Action<ElementTheme>? onThemeChanged = null,
        Action? onOpenDiagnostics = null,
        Action? onChangeDataFolder = null,
        Action? onResetDataFolder = null)
    {
        var bodyStrongStyle = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var secondaryTextBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var cardBackgroundBrush = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush");
        var cardStrokeBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");

        Border CreateDivider() => new()
        {
            Height = 1,
            Background = dividerBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        FrameworkElement CreateSectionCard(string sectionTitle, params UIElement[] rows)
        {
            var cardStack = new StackPanel();
            for (int index = 0; index < rows.Length; index++)
            {
                if (index > 0)
                {
                    cardStack.Children.Add(CreateDivider());
                }
                cardStack.Children.Add(rows[index]);
            }

            var cardBorder = new Border
            {
                Background = cardBackgroundBrush,
                BorderBrush = cardStrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 2, 16, 2),
                Child = cardStack
            };

            var sectionStack = new StackPanel { Spacing = 6 };
            sectionStack.Children.Add(new TextBlock
            {
                Text = sectionTitle,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = secondaryTextBrush,
                Margin = new Thickness(2, 0, 0, 0)
            });
            sectionStack.Children.Add(cardBorder);
            return sectionStack;
        }

        (Grid Row, ToggleSwitch Toggle, TextBlock Subtitle) CreateToggleRow(string title, string initialSubtitle, bool initialValue)
        {
            var subtitleBlock = new TextBlock
            {
                Text = initialSubtitle,
                Style = captionStyle,
                Foreground = secondaryTextBrush,
                TextWrapping = TextWrapping.Wrap
            };

            var labelStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };
            labelStack.Children.Add(new TextBlock
            {
                Text = title,
                Style = bodyStrongStyle,
                TextWrapping = TextWrapping.Wrap
            });
            labelStack.Children.Add(subtitleBlock);

            var toggle = new ToggleSwitch
            {
                IsOn = initialValue,
                OnContent = string.Empty,
                OffContent = string.Empty,
                MinWidth = 0,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };

            var row = new Grid
            {
                ColumnSpacing = 16,
                Padding = new Thickness(0, 10, 0, 10)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(labelStack, 0);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(labelStack);
            row.Children.Add(toggle);

            return (row, toggle, subtitleBlock);
        }

        // 1. Startup & Browsing
        string RememberSubtitle(bool isOn) => isOn
            ? Strings.SettingsRememberSessionOn
            : Strings.SettingsRememberSessionOff;

        string SubfoldersSubtitle(bool isOn) => isOn
            ? Strings.SettingsIncludeSubfoldersOn
            : Strings.SettingsIncludeSubfoldersOff;

        var (rememberRow, rememberToggle, rememberSubtitle) = CreateToggleRow(
            Strings.SettingsRememberSessionTitle,
            RememberSubtitle(ViewModel.Settings.RememberLastSession),
            ViewModel.Settings.RememberLastSession);

        var (subfoldersRow, subfoldersToggle, subfoldersSubtitle) = CreateToggleRow(
            Strings.SettingsIncludeSubfoldersTitle,
            SubfoldersSubtitle(ViewModel.Settings.IncludeSubfoldersInFolderView),
            ViewModel.Settings.IncludeSubfoldersInFolderView);

        bool isExplorerMenuSupported = ExplorerContextMenuRegistrar.IsSupportedOnCurrentBuild;
        Grid? explorerMenuRow = null;
        if (isExplorerMenuSupported)
        {
            bool initialExplorerMenuOn = ExplorerContextMenuRegistrar.IsRegistered();

            var (row, explorerMenuToggle, explorerMenuSubtitle) = CreateToggleRow(
                Strings.SettingsExplorerMenuTitle,
                Strings.SettingsExplorerMenuSubtitleOn,
                initialExplorerMenuOn);
            explorerMenuRow = row;

            bool suppressExplorerToggle = false;
            explorerMenuToggle.Toggled += (_, _) =>
            {
                if (suppressExplorerToggle) return;
                try
                {
                    if (explorerMenuToggle.IsOn)
                    {
                        ExplorerContextMenuRegistrar.Register();
                    }
                    else
                    {
                        ExplorerContextMenuRegistrar.Unregister();
                    }
                    explorerMenuSubtitle.Text = Strings.SettingsExplorerMenuSubtitleOn;
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Warn("Shell", "Failed to toggle Explorer context menu.", ex);
                    suppressExplorerToggle = true;
                    explorerMenuToggle.IsOn = ExplorerContextMenuRegistrar.IsRegistered();
                    suppressExplorerToggle = false;
                    explorerMenuSubtitle.Text = Strings.Format(Strings.SettingsExplorerMenuErrorFormat, ex.Message);
                }
            };
        }

        // 2. Media Viewer
        var (doubleClickRow, doubleClickToggle, _) = CreateToggleRow(
            Strings.SettingsDoubleClickViewerTitle,
            Strings.SettingsDoubleClickViewerSubtitle,
            ViewModel.Settings.OpenInAppViewerOnDoubleClick);

        var viewerLayoutCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = Math.Clamp(ViewModel.Settings.LightboxViewerLayout, 0, 1)
        };
        viewerLayoutCombo.Items.Add(Strings.ViewerToolbarStyleUnified);
        viewerLayoutCombo.Items.Add(Strings.ViewerToolbarStyleSplit);
        Shell.ComboBoxSizingHelper.SetAutoMinWidth(viewerLayoutCombo, true);

        var viewerLayoutRow = new Grid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(0, 10, 0, 10)
        };
        viewerLayoutRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        viewerLayoutRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        static string ViewerToolbarStyleSubtitle(int layoutIndex) =>
            layoutIndex == 1 ? Strings.ViewerToolbarStyleSplitSubtitle : Strings.ViewerToolbarStyleUnifiedSubtitle;

        var viewerLayoutLabelStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        viewerLayoutLabelStack.Children.Add(new TextBlock
        {
            Text = Strings.SettingsViewerToolbarStyle,
            Style = bodyStrongStyle,
            TextWrapping = TextWrapping.Wrap
        });
        var viewerLayoutSubtitle = new TextBlock
        {
            Text = ViewerToolbarStyleSubtitle(viewerLayoutCombo.SelectedIndex),
            Style = captionStyle,
            Foreground = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        };
        viewerLayoutLabelStack.Children.Add(viewerLayoutSubtitle);
        Grid.SetColumn(viewerLayoutLabelStack, 0);
        Grid.SetColumn(viewerLayoutCombo, 1);
        viewerLayoutRow.Children.Add(viewerLayoutLabelStack);
        viewerLayoutRow.Children.Add(viewerLayoutCombo);

        var hudPositionCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = ViewModel.Settings.LightboxControlsPosition
        };
        hudPositionCombo.Items.Add(Strings.HudPositionTopCenter);
        hudPositionCombo.Items.Add(Strings.HudPositionTopRight);
        hudPositionCombo.Items.Add(Strings.HudPositionBottomLeft);
        hudPositionCombo.Items.Add(Strings.HudPositionBottomCenter);
        hudPositionCombo.Items.Add(Strings.HudPositionBottomRight);
        Shell.ComboBoxSizingHelper.SetAutoMinWidth(hudPositionCombo, true);

        var hudPositionRow = new Grid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(0, 10, 0, 10)
        };
        hudPositionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hudPositionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var hudPositionLabel = new TextBlock
        {
            Text = Strings.SettingsViewerToolbarPosition,
            Style = bodyStrongStyle,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(hudPositionLabel, 0);
        Grid.SetColumn(hudPositionCombo, 1);
        hudPositionRow.Children.Add(hudPositionLabel);
        hudPositionRow.Children.Add(hudPositionCombo);

        var fitBehaviorCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = ViewModel.Settings.LightboxFitSmallImages ? 0 : 1
        };
        fitBehaviorCombo.Items.Add(Strings.ViewerFitAllImages);
        fitBehaviorCombo.Items.Add(Strings.ViewerFitLargeImagesOnly);

        var fitBehaviorRow = new StackPanel
        {
            Spacing = 6,
            Padding = new Thickness(0, 10, 0, 10)
        };
        fitBehaviorRow.Children.Add(new TextBlock
        {
            Text = Strings.SettingsViewerFitBehavior,
            Style = bodyStrongStyle,
            TextWrapping = TextWrapping.Wrap
        });
        fitBehaviorRow.Children.Add(fitBehaviorCombo);

        // 3. Files & Metadata
        static string MetadataStorageSubtitle(int modeIndex) => modeIndex switch
        {
            1 => Strings.MetadataStorageSidecarSubtitle,
            2 => Strings.MetadataStorageBothSubtitle,
            _ => Strings.MetadataStorageEmbeddedSubtitle
        };

        var metadataStorageCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = Math.Clamp((int)ViewModel.Settings.MetadataWriteMode, 0, 2)
        };
        metadataStorageCombo.Items.Add(Strings.MetadataStorageEmbedded);
        metadataStorageCombo.Items.Add(Strings.MetadataStorageSidecar);
        metadataStorageCombo.Items.Add(Strings.MetadataStorageBoth);
        Shell.ComboBoxSizingHelper.SetAutoMinWidth(metadataStorageCombo, true);

        var metadataStorageRow = new Grid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(0, 10, 0, 10)
        };
        metadataStorageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metadataStorageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var metadataStorageLabels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        metadataStorageLabels.Children.Add(new TextBlock
        {
            Text = Strings.SettingsMetadataStorageTitle,
            Style = bodyStrongStyle,
            TextWrapping = TextWrapping.Wrap
        });
        var metadataStorageSubtitle = new TextBlock
        {
            Text = MetadataStorageSubtitle(metadataStorageCombo.SelectedIndex),
            Style = captionStyle,
            Foreground = secondaryTextBrush,
            TextWrapping = TextWrapping.Wrap
        };
        metadataStorageLabels.Children.Add(metadataStorageSubtitle);
        Grid.SetColumn(metadataStorageLabels, 0);
        Grid.SetColumn(metadataStorageCombo, 1);
        metadataStorageRow.Children.Add(metadataStorageLabels);
        metadataStorageRow.Children.Add(metadataStorageCombo);

        var (preserveRow, preserveToggle, _) = CreateToggleRow(
            Strings.SettingsPreserveDateModifiedTitle,
            Strings.SettingsPreserveDateModifiedSubtitle,
            ViewModel.Settings.PreserveDateModified);

        var (watchRow, watchToggle, _) = CreateToggleRow(
            Strings.SettingsWatchFoldersTitle,
            Strings.SettingsWatchFoldersSubtitle,
            ViewModel.Settings.WatchFoldersForChanges);

        // 4. Troubleshooting & Diagnostics
        var (verboseRow, verboseToggle, _) = CreateToggleRow(
            Strings.SettingsVerboseLoggingTitle,
            Strings.SettingsVerboseLoggingSubtitle,
            ViewModel.Settings.VerboseLogging);

        var reportBugRow = new Grid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(0, 10, 0, 10)
        };
        reportBugRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        reportBugRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var reportBugLabels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        reportBugLabels.Children.Add(new TextBlock
        {
            Text = Strings.SettingsReportBugTitle,
            Style = bodyStrongStyle,
            TextWrapping = TextWrapping.Wrap
        });
        reportBugLabels.Children.Add(new TextBlock
        {
            Text = Strings.SettingsReportBugSubtitle,
            Style = captionStyle,
            Foreground = secondaryTextBrush,
            TextWrapping = TextWrapping.Wrap
        });

        var reportBugBtn = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 6, 12, 6),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uEBE8", FontSize = 14 },
                    new TextBlock { Text = Strings.SettingsReportBugButton, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        reportBugBtn.Click += (_, _) => onOpenDiagnostics?.Invoke();

        Grid.SetColumn(reportBugLabels, 0);
        Grid.SetColumn(reportBugBtn, 1);
        reportBugRow.Children.Add(reportBugLabels);
        reportBugRow.Children.Add(reportBugBtn);

        void SaveInstant()
        {
            int newHudPos = Math.Clamp(hudPositionCombo.SelectedIndex, 0, 4);
            var current = ViewModel.Settings;
            ViewModel.SaveSettings(new AppSettings
            {
                OpenInAppViewerOnDoubleClick = doubleClickToggle.IsOn,
                RememberLastSession = rememberToggle.IsOn,
                AppTheme = current.AppTheme,
                BackdropMode = current.BackdropMode,
                LayoutStyle = ViewModel.LayoutStyle,
                ThumbnailScaling = current.ThumbnailScaling,
                CardPrimaryLabel = current.CardPrimaryLabel,
                CardSecondaryLabel = current.CardSecondaryLabel,
                HoverLabel = current.HoverLabel,
                IncludeSubfoldersInFolderView = subfoldersToggle.IsOn,
                PreserveDateModified = preserveToggle.IsOn,
                MetadataWriteMode = (MetadataWriteMode)Math.Clamp(metadataStorageCombo.SelectedIndex, 0, 2),
                WatchFoldersForChanges = watchToggle.IsOn,
                GroupByPath = ViewModel.GroupByMode == 4,
                GroupByMode = ViewModel.GroupByMode,
                ThumbnailSize = ViewModel.TileSizing.Width,
                SortOrderIndex = ViewModel.SortOrderIndex,
                SortDescending = ViewModel.SortDescending,
                TagSortOrderIndex = ViewModel.TagSortOrderIndex,
                TagsPanelHeight = current.TagsPanelHeight,
                TagsPanelAutoFit = current.TagsPanelAutoFit,
                TagsSectionExpanded = current.TagsSectionExpanded,
                FoldersPanelHeight = current.FoldersPanelHeight,
                FoldersPanelAutoFit = current.FoldersPanelAutoFit,
                FoldersSectionExpanded = current.FoldersSectionExpanded,
                RatingsSectionExpanded = current.RatingsSectionExpanded,
                LeftSidebarWidth = current.LeftSidebarWidth,
                RightInspectorWidth = current.RightInspectorWidth,
                LightboxControlsPosition = newHudPos,
                LightboxViewerLayout = Math.Clamp(viewerLayoutCombo.SelectedIndex, 0, 1),
                LightboxFitToWindow = current.LightboxFitToWindow,
                LightboxFitSmallImages = fitBehaviorCombo.SelectedIndex == 0,
                VideoPlaybackRate = current.VideoPlaybackRate,
                LastViewMode = (int)ViewModel.ViewMode,
                LastSelectedTags = string.Join('\u001F', ViewModel.ActiveTags),
                LastExcludedTags = string.Join('\u001F', ViewModel.ExcludedTags),
                LastCollapsedGroups = ViewModel.GetCollapsedGroupsSetting(),
                LastCollapsedRootFolders = ViewModel.GetCollapsedRootFoldersSetting(),
                LastSelectedFolderPath = ViewModel.ActiveFolderPath,
                LastSelectedRating = ViewModel.ActiveRatingFilter,
                KindFilterIndex = ViewModel.KindFilterIndex,
                CustomExifToolPath = current.CustomExifToolPath,
                VerboseLogging = verboseToggle.IsOn,
                CompareFolderHistory = current.CompareFolderHistory,
                CheckForUpdatesAutomatically = current.CheckForUpdatesAutomatically,
                LastUpdateCheckUtc = current.LastUpdateCheckUtc,
                SkippedUpdateVersion = current.SkippedUpdateVersion,
                LastUpdateCheckETag = current.LastUpdateCheckETag
            });
            ApplyLightboxControlsPosition(newHudPos);
        }

        rememberToggle.Toggled += (_, _) =>
        {
            rememberSubtitle.Text = RememberSubtitle(rememberToggle.IsOn);
            SaveInstant();
        };
        subfoldersToggle.Toggled += (_, _) =>
        {
            subfoldersSubtitle.Text = SubfoldersSubtitle(subfoldersToggle.IsOn);
            SaveInstant();
        };
        doubleClickToggle.Toggled += (_, _) => SaveInstant();
        viewerLayoutCombo.SelectionChanged += (_, _) =>
        {
            viewerLayoutSubtitle.Text = ViewerToolbarStyleSubtitle(viewerLayoutCombo.SelectedIndex);
            SaveInstant();
            UpdateLightboxVideoBottomClearance();
        };
        hudPositionCombo.SelectionChanged += (_, _) => SaveInstant();
        fitBehaviorCombo.SelectionChanged += (_, _) => SaveInstant();
        metadataStorageCombo.SelectionChanged += (_, _) =>
        {
            metadataStorageSubtitle.Text = MetadataStorageSubtitle(metadataStorageCombo.SelectedIndex);
            SaveInstant();
        };
        preserveToggle.Toggled += (_, _) => SaveInstant();
        watchToggle.Toggled += (_, _) => SaveInstant();
        verboseToggle.Toggled += (_, _) => SaveInstant();

        var sectionsStack = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(0, 0, 4, 4)
        };
        // Data folder row (lets Store / Setup / Lite builds share a single folder outside %LocalAppData%)
        var dataFolderRow = new Grid
        {
            ColumnSpacing = 14,
            Padding = new Thickness(0, 10, 0, 10)
        };
        dataFolderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dataFolderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string activeDataDir = AppPaths.GetDataDirectory();
        string dataFolderDisplay = AppPaths.IsUsingCustomDataDirectory
            ? activeDataDir
            : Strings.Format(Strings.SettingsDataFolderDefaultSuffix, activeDataDir);

        var dataFolderLabels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        dataFolderLabels.Children.Add(new TextBlock
        {
            Text = Strings.SettingsDataFolderLabel,
            Style = bodyStrongStyle,
            TextWrapping = TextWrapping.Wrap
        });
        var dataFolderPathText = new TextBlock
        {
            Text = dataFolderDisplay,
            Style = captionStyle,
            Foreground = secondaryTextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(dataFolderPathText, activeDataDir);
        dataFolderLabels.Children.Add(dataFolderPathText);

        var dataFolderButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (AppPaths.IsUsingCustomDataDirectory)
        {
            var resetDataFolderBtn = new Button
            {
                Content = Strings.SettingsDataFolderResetButton,
                Padding = new Thickness(10, 6, 10, 6),
                VerticalAlignment = VerticalAlignment.Center
            };
            resetDataFolderBtn.Click += (_, _) => onResetDataFolder?.Invoke();
            dataFolderButtons.Children.Add(resetDataFolderBtn);
        }
        var changeDataFolderBtn = new Button
        {
            Content = Strings.SettingsDataFolderChangeButton,
            Padding = new Thickness(12, 6, 12, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        changeDataFolderBtn.Click += (_, _) => onChangeDataFolder?.Invoke();
        dataFolderButtons.Children.Add(changeDataFolderBtn);

        Grid.SetColumn(dataFolderLabels, 0);
        Grid.SetColumn(dataFolderButtons, 1);
        dataFolderRow.Children.Add(dataFolderLabels);
        dataFolderRow.Children.Add(dataFolderButtons);

        UIElement[] startupRows = explorerMenuRow is not null
            ? [rememberRow, subfoldersRow, explorerMenuRow]
            : [rememberRow, subfoldersRow];
        sectionsStack.Children.Add(CreateSectionCard(Strings.SettingsSectionStartupBrowsing, startupRows));
        sectionsStack.Children.Add(CreateSectionCard(Strings.SettingsSectionMediaViewer, doubleClickRow, viewerLayoutRow, hudPositionRow, fitBehaviorRow));
        sectionsStack.Children.Add(CreateSectionCard(Strings.SettingsSectionFilesMetadata, metadataStorageRow, preserveRow, watchRow, dataFolderRow));
        sectionsStack.Children.Add(CreateSectionCard(Strings.SettingsSectionTroubleshooting, verboseRow, reportBugRow));

        return new ScrollViewer
        {
            Content = sectionsStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }

    private static UIElement BuildHelpTabContent()
    {
        var bodyStrongStyle = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        var bodyStyle = (Style)Application.Current.Resources["BodyTextBlockStyle"];
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var secondaryTextBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var cardBackgroundBrush = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush");
        var cardStrokeBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");

        var sections = HelpMarkdownParser.LoadFromBundledFile();
        var searchBox = new TextBox
        {
            PlaceholderText = Strings.HelpSearchPlaceholder,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var resultsStack = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 10, 24) };

        RichTextBlock CreateFormattedTextBlock(string text, bool isStrong = false)
        {
            var rtb = new RichTextBlock
            {
                FontSize = 14,
                LineHeight = 25,
                FontWeight = isStrong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = false
            };
            var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
            MarkdownTextHelper.AppendFormattedInlines(paragraph.Inlines, text, isBold: isStrong, isItalic: false);
            rtb.Blocks.Add(paragraph);
            return rtb;
        }

        UIElement BuildBodyLinesPanel(IReadOnlyList<HelpBodyLine> lines)
        {
            var stack = new StackPanel { Spacing = 10 };
            foreach (var line in lines)
            {
                if (line.TableRows is { Count: > 0 } tableRows)
                {
                    int columnCount = tableRows.Max(row => row.Count);
                    var tableGrid = new Grid();
                    for (int col = 0; col < columnCount; col++)
                    {
                        var width = (columnCount == 2 && col == 0)
                            ? GridLength.Auto
                            : new GridLength(1, GridUnitType.Star);
                        tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
                    }

                    var headerBg = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
                    for (int rowIndex = 0; rowIndex < tableRows.Count; rowIndex++)
                    {
                        tableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        var row = tableRows[rowIndex];
                        bool isHeader = rowIndex == 0;

                        if (isHeader)
                        {
                            var headerBackdrop = new Border { Background = headerBg };
                            Grid.SetRow(headerBackdrop, rowIndex);
                            Grid.SetColumnSpan(headerBackdrop, columnCount);
                            tableGrid.Children.Add(headerBackdrop);
                        }
                        else
                        {
                            var rowDivider = new Border
                            {
                                Height = 1,
                                Background = dividerBrush,
                                VerticalAlignment = VerticalAlignment.Top
                            };
                            Grid.SetRow(rowDivider, rowIndex);
                            Grid.SetColumnSpan(rowDivider, columnCount);
                            tableGrid.Children.Add(rowDivider);
                        }

                        for (int colIndex = 0; colIndex < Math.Min(row.Count, columnCount); colIndex++)
                        {
                            var cellText = CreateFormattedTextBlock(row[colIndex], isStrong: isHeader);
                            cellText.Margin = new Thickness(10, 7, 10, 7);
                            Grid.SetRow(cellText, rowIndex);
                            Grid.SetColumn(cellText, colIndex);
                            tableGrid.Children.Add(cellText);
                        }
                    }

                    stack.Children.Add(new Border
                    {
                        BorderBrush = cardStrokeBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Margin = new Thickness(0, 2, 0, 2),
                        Child = tableGrid
                    });
                }
                else if (line.IsBullet)
                {
                    var row = new Grid
                    {
                        ColumnSpacing = 8,
                        Margin = new Thickness(line.IndentLevel * 14, 0, 0, 0)
                    };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var bullet = new TextBlock
                    {
                        Text = line.IndentLevel > 0 ? "◦" : "•",
                        Foreground = secondaryTextBrush,
                        Style = bodyStyle,
                        LineHeight = 25
                    };
                    var contentTb = CreateFormattedTextBlock(line.Text);
                    Grid.SetColumn(bullet, 0);
                    Grid.SetColumn(contentTb, 1);
                    row.Children.Add(bullet);
                    row.Children.Add(contentTb);
                    stack.Children.Add(row);
                }
                else
                {
                    stack.Children.Add(CreateFormattedTextBlock(line.Text));
                }
            }
            return stack;
        }

        void RenderHelp(string rawQuery)
        {
            resultsStack.Children.Clear();
            var query = rawQuery.Trim().ToLowerInvariant();
            bool isSearching = query.Length > 0;

            if (sections.Count == 0)
            {
                resultsStack.Children.Add(new TextBlock
                {
                    Text = Strings.HelpLoadError,
                    Style = captionStyle,
                    Foreground = secondaryTextBrush
                });
                return;
            }

            int renderedSections = 0;
            foreach (var section in sections)
            {
                var matchingItems = isSearching
                    ? section.Items.Where(item => item.SearchHaystack.Contains(query, StringComparison.Ordinal)).ToList()
                    : section.Items.ToList();

                bool introMatches = section.IntroLines.Count > 0 && (
                    !isSearching ||
                    section.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    section.IntroLines.Any(line => line.Text.Contains(query, StringComparison.OrdinalIgnoreCase)));

                if (matchingItems.Count == 0 && !introMatches) continue;
                renderedSections++;

                bool categoryExpanded = isSearching || renderedSections == 1;
                var categoryChevron = new FontIcon
                {
                    Glyph = categoryExpanded ? "\uE70D" : "\uE76C",
                    FontSize = 10,
                    Foreground = secondaryTextBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var categoryHeaderRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8
                };
                categoryHeaderRow.Children.Add(categoryChevron);
                categoryHeaderRow.Children.Add(new TextBlock
                {
                    Text = section.Title,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = secondaryTextBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (matchingItems.Count > 0)
                {
                    categoryHeaderRow.Children.Add(new TextBlock
                    {
                        Text = $"({matchingItems.Count})",
                        Style = captionStyle,
                        Foreground = secondaryTextBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                var categoryHeaderButton = new Button
                {
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(6, 5, 6, 5),
                    CornerRadius = new CornerRadius(6),
                    UseSystemFocusVisuals = false,
                    Content = categoryHeaderRow
                };

                var sectionStack = new StackPanel { Spacing = 6 };
                sectionStack.Children.Add(categoryHeaderButton);

                var cardStack = new StackPanel();
                bool hasRow = false;

                if (introMatches)
                {
                    cardStack.Children.Add(new Border
                    {
                        Padding = new Thickness(14, 10, 14, 10),
                        Child = BuildBodyLinesPanel(section.IntroLines)
                    });
                    hasRow = true;
                }

                for (int itemIndex = 0; itemIndex < matchingItems.Count; itemIndex++)
                {
                    var item = matchingItems[itemIndex];
                    if (hasRow)
                    {
                        cardStack.Children.Add(new Border
                        {
                            Height = 1,
                            Background = dividerBrush,
                            HorizontalAlignment = HorizontalAlignment.Stretch
                        });
                    }

                    bool isFirstRow = !introMatches && itemIndex == 0;
                    bool isLastRow = itemIndex == matchingItems.Count - 1;
                    bool expanded = isSearching;

                    CornerRadius ComputeHeaderCornerRadius(bool isExpanded)
                    {
                        double topRadius = isFirstRow ? 9 : 0;
                        double bottomRadius = isLastRow && !isExpanded ? 9 : 0;
                        return new CornerRadius(topRadius, topRadius, bottomRadius, bottomRadius);
                    }

                    var chevron = new FontIcon
                    {
                        Glyph = expanded ? "\uE70D" : "\uE76C",
                        FontSize = 11,
                        Foreground = secondaryTextBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    };

                    var headerGrid = new Grid { ColumnSpacing = 10 };
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var questionBlock = new TextBlock
                    {
                        Text = item.Question,
                        Style = bodyStrongStyle,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(questionBlock, 0);
                    Grid.SetColumn(chevron, 1);
                    headerGrid.Children.Add(questionBlock);
                    headerGrid.Children.Add(chevron);

                    var headerButton = new Button
                    {
                        Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(14, 10, 14, 10),
                        CornerRadius = ComputeHeaderCornerRadius(expanded),
                        UseSystemFocusVisuals = false,
                        Content = headerGrid
                    };

                    var bodyContainer = new Border
                    {
                        Padding = new Thickness(14, 0, 14, 12),
                        Visibility = expanded ? Visibility.Visible : Visibility.Collapsed,
                        Child = BuildBodyLinesPanel(item.Body)
                    };

                    headerButton.Click += (_, _) =>
                    {
                        expanded = !expanded;
                        bodyContainer.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                        chevron.Glyph = expanded ? "\uE70D" : "\uE76C";
                        headerButton.CornerRadius = ComputeHeaderCornerRadius(expanded);
                    };

                    var itemStack = new StackPanel();
                    itemStack.Children.Add(headerButton);
                    itemStack.Children.Add(bodyContainer);
                    cardStack.Children.Add(itemStack);
                    hasRow = true;
                }

                var cardBorder = new Border
                {
                    Background = cardBackgroundBrush,
                    BorderBrush = cardStrokeBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Visibility = categoryExpanded ? Visibility.Visible : Visibility.Collapsed,
                    Child = cardStack
                };

                categoryHeaderButton.Click += (_, _) =>
                {
                    categoryExpanded = !categoryExpanded;
                    cardBorder.Visibility = categoryExpanded ? Visibility.Visible : Visibility.Collapsed;
                    categoryChevron.Glyph = categoryExpanded ? "\uE70D" : "\uE76C";
                };

                sectionStack.Children.Add(cardBorder);
                resultsStack.Children.Add(sectionStack);
            }

            if (renderedSections == 0)
            {
                resultsStack.Children.Add(new TextBlock
                {
                    Text = Strings.Format(Strings.HelpNoMatchesFormat, rawQuery.Trim()),
                    Style = captionStyle,
                    Foreground = secondaryTextBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 24, 0, 0)
                });
            }
        }

        searchBox.TextChanged += (_, _) => RenderHelp(searchBox.Text);
        RenderHelp(string.Empty);

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var scrollViewer = new ScrollViewer
        {
            Content = resultsStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        Grid.SetRow(searchBox, 0);
        Grid.SetRow(scrollViewer, 1);
        rootGrid.Children.Add(searchBox);
        rootGrid.Children.Add(scrollViewer);
        return rootGrid;
    }

    private UIElement BuildAboutTabContent(
        Action<UpdateReleaseInfo>? onRequestInstallUpdate = null,
        Action<bool, Action?>? onChangelogVisibilityChanged = null)
    {
        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var chipBackgroundBrush = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        string variantLabel = AppPaths.IsLocalDevMsix
            ? Strings.VariantMsixLocal
            : GetVariantDisplayName(AppVariantDetector.CurrentVariant);

        Action? openInlineChangelog = null;

        Border CreateHeaderChip(string text) => new()
        {
            Background = chipBackgroundBrush,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Style = captionStyle,
                Foreground = secondaryBrush
            }
        };

        // Two-row layout: Row 0 (*) centers the hero block vertically; Row 1 (Auto) anchors cards to the bottom.
        var rootGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heroStack = new StackPanel
        {
            Spacing = 14,
            Margin = new Thickness(0, 14, 0, 14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Header: TagShelf, tagline, and centered (version) (variant) chips row below tagline
        var headerStack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        headerStack.Children.Add(new TextBlock
        {
            Text = AppPaths.IsLocalDevMsix ? Strings.AppNameLocal : Strings.AppName,
            FontSize = 24,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = Strings.AboutTagline,
            Style = captionStyle,
            Foreground = secondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        var chipsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };
        chipsRow.Children.Add(CreateHeaderChip($"v{AppVariantDetector.CurrentVersionText}"));
        if (!string.IsNullOrEmpty(variantLabel))
        {
            chipsRow.Children.Add(CreateHeaderChip(variantLabel));
        }
        headerStack.Children.Add(chipsRow);
        heroStack.Children.Add(headerStack);

        // Faces row: TagShelf icon + circular Bikram author photo (matching Remember's About modal)
        var facesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 20,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var appIconBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(24),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new Border
            {
                Width = 88,
                Height = 88,
                CornerRadius = new CornerRadius(20),
                Child = new Image
                {
                    Width = 108,
                    Height = 108,
                    Margin = new Thickness(-10),
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.png")),
                    Stretch = Stretch.UniformToFill
                }
            }
        };
        ToolTipService.SetToolTip(appIconBtn, Strings.AboutWebsiteTooltip);
        appIconBtn.Click += (_, _) => OpenUrl("https://bikram-agarwal.github.io/tagshelf/");

        var authorPhotoBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(52),
            Content = new Border
            {
                Width = 96,
                Height = 96,
                CornerRadius = new CornerRadius(48),
                Child = new Image
                {
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/About/author.webp")),
                    Stretch = Stretch.UniformToFill
                }
            }
        };
        ToolTipService.SetToolTip(authorPhotoBtn, Strings.AboutAuthorTooltip);
        authorPhotoBtn.Click += (_, _) => OpenUrl("https://bikram-agarwal.github.io/");

        facesRow.Children.Add(appIconBtn);
        facesRow.Children.Add(authorPhotoBtn);
        heroStack.Children.Add(facesRow);

        heroStack.Children.Add(new TextBlock
        {
            Text = Strings.AboutMadeBy,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            HorizontalAlignment = HorizontalAlignment.Center
        });

        // Primary action pill: Star on GitHub
        var starButton = new Button
        {
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(18, 8, 18, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE735", FontSize = 14 },
                    new TextBlock { Text = Strings.AboutStarOnGitHub, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        starButton.Click += (_, _) => OpenUrl("https://github.com/bikram-agarwal/TagShelf");
        heroStack.Children.Add(starButton);

        Grid.SetRow(heroStack, 0);
        rootGrid.Children.Add(heroStack);

        var bottomStack = new StackPanel
        {
            Spacing = 14,
            Padding = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // Updates section
        if (BuildAboutUpdatesCard(
                release => onRequestInstallUpdate?.Invoke(release),
                () => openInlineChangelog?.Invoke()) is { } updatesCard)
        {
            bottomStack.Children.Add(updatesCard);
        }
        else
        {
            var msixChangelogBtn = new Button
            {
                Content = Strings.UpdateChangelogButton,
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            msixChangelogBtn.Click += (_, _) => openInlineChangelog?.Invoke();
            bottomStack.Children.Add(msixChangelogBtn);
        }

        // "More from Bikram" section
        var moreStack = new StackPanel { Spacing = 8 };
        moreStack.Children.Add(new TextBlock
        {
            Text = Strings.AboutMoreFromBikram,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            Foreground = secondaryBrush
        });

        moreStack.Children.Add(BuildAboutAppCard(
            "Remember",
            Strings.AboutAppRememberTagline,
            "ms-appx:///Assets/About/remember.png",
            "https://bikram-agarwal.github.io/remember/"));
        moreStack.Children.Add(BuildAboutAppCard(
            "FilePipe",
            Strings.AboutAppFilePipeTagline,
            "ms-appx:///Assets/About/filepipe.png",
            "https://bikram-agarwal.github.io/filepipe"));
        moreStack.Children.Add(BuildAboutAppCard(
            "ObtainX",
            Strings.AboutAppObtainXTagline,
            "ms-appx:///Assets/About/obtainx.png",
            "https://bikram-agarwal.github.io/obtainx"));

        bottomStack.Children.Add(moreStack);
        Grid.SetRow(bottomStack, 1);
        rootGrid.Children.Add(bottomStack);

        var aboutScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = rootGrid
        };
        void SyncAboutViewportHeight()
        {
            if (aboutScroll.ViewportHeight > 0)
            {
                rootGrid.MinHeight = aboutScroll.ViewportHeight;
            }
        }
        aboutScroll.SizeChanged += (_, _) => SyncAboutViewportHeight();
        aboutScroll.Loaded += (_, _) => SyncAboutViewportHeight();

        var aboutContainer = new Grid();
        aboutContainer.Children.Add(aboutScroll);

        UIElement? changelogView = null;
        Action? ensureChangelogLoaded = null;

        void CloseInlineChangelog()
        {
            if (changelogView is not null)
            {
                AnimateAboutSubpageTransition(changelogView, aboutScroll, forward: false);
            }
            onChangelogVisibilityChanged?.Invoke(false, null);
        }

        openInlineChangelog = () =>
        {
            if (changelogView is null)
            {
                var (view, ensureLoaded) = BuildInlineChangelogView();
                changelogView = view;
                ensureChangelogLoaded = ensureLoaded;
                changelogView.Visibility = Visibility.Collapsed;
                aboutContainer.Children.Add(changelogView);
            }

            ensureChangelogLoaded?.Invoke();
            AnimateAboutSubpageTransition(aboutScroll, changelogView, forward: true);
            onChangelogVisibilityChanged?.Invoke(true, CloseInlineChangelog);
        };

        return aboutContainer;
    }

    private Button BuildAboutAppCard(string appName, string tagline, string iconUri, string url)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBorder = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Child = new Image
            {
                Source = new BitmapImage(new Uri(iconUri)),
                Stretch = Stretch.UniformToFill
            }
        };
        Grid.SetColumn(iconBorder, 0);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = appName,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });
        textStack.Children.Add(new TextBlock
        {
            Text = tagline,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textStack, 1);

        var chevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 12,
            Foreground = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(chevron, 2);

        grid.Children.Add(iconBorder);
        grid.Children.Add(textStack);
        grid.Children.Add(chevron);

        var cardButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            Background = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            UseSystemFocusVisuals = false,
            Content = grid
        };
        cardButton.Click += (_, _) => OpenUrl(url);
        return cardButton;
    }

    private const string GitHubBugReportUrl = "https://github.com/bikram-agarwal/TagShelf/issues/new?template=bug_report.yml";

    private async void CrashBannerSaveLogs_Click(object sender, RoutedEventArgs args)
    {
        bool saved = await SaveDiagnosticLogFileAsync();
        if (saved)
        {
            CrashRecoveryInfoBar.IsOpen = false;
        }
    }

    private async void CrashBannerReportBug_Click(object sender, RoutedEventArgs args)
    {
        CrashRecoveryInfoBar.IsOpen = false;
        await ShowDiagnosticsDialogAsync();
    }

    private UIElement BuildDiagnosticsPanelContent(bool includeHeader)
    {
        Converters.ThemeBrushHelper.CurrentTheme = ActualTheme;
        var bodyStrongStyle = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var secondaryTextBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var cardBackgroundBrush = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush");
        var cardStrokeBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");

        var logSizeText = new TextBlock
        {
            Style = captionStyle,
            Foreground = secondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var feedbackText = new TextBlock
        {
            Style = captionStyle,
            Foreground = secondaryTextBrush,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        void RefreshLogSize()
        {
            long bytes = DiagnosticLog.GetCurrentLogSizeBytes();
            logSizeText.Text = Strings.Format(Strings.DiagnosticsLogSizeFormat, FormatLogSize(bytes), FormatLogSize(DiagnosticLog.MaxTotalLogBytes));
        }

        void ShowFeedback(string message)
        {
            feedbackText.Text = message;
            feedbackText.Visibility = Visibility.Visible;
        }

        RefreshLogSize();

        var verboseToggle = new ToggleSwitch
        {
            IsOn = ViewModel.Settings.VerboseLogging,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        verboseToggle.Toggled += (_, _) =>
        {
            ViewModel.SetVerboseLogging(verboseToggle.IsOn);
            RefreshLogSize();
            ShowFeedback(verboseToggle.IsOn
                ? Strings.DiagnosticsVerboseEnabledFeedback
                : Strings.DiagnosticsVerboseDisabledFeedback);
        };

        var verboseRow = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 10, 0, 10) };
        verboseRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        verboseRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var verboseLabels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        verboseLabels.Children.Add(new TextBlock { Text = Strings.SettingsVerboseLoggingTitle, Style = bodyStrongStyle });
        verboseLabels.Children.Add(new TextBlock
        {
            Text = Strings.DiagnosticsVerboseSubtitle,
            Style = captionStyle,
            Foreground = secondaryTextBrush,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(verboseLabels, 0);
        Grid.SetColumn(verboseToggle, 1);
        verboseRow.Children.Add(verboseLabels);
        verboseRow.Children.Add(verboseToggle);

        var logStatusRow = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 10, 0, 10) };
        logStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        logStatusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var logStatusLabel = new TextBlock
        {
            Text = Strings.DiagnosticsCurrentLogSize,
            Style = bodyStrongStyle,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(logStatusLabel, 0);
        Grid.SetColumn(logSizeText, 1);
        logStatusRow.Children.Add(logStatusLabel);
        logStatusRow.Children.Add(logSizeText);

        var statusCardStack = new StackPanel();
        statusCardStack.Children.Add(logStatusRow);
        statusCardStack.Children.Add(new Border { Height = 1, Background = dividerBrush });
        statusCardStack.Children.Add(verboseRow);

        var statusCard = new Border
        {
            Background = cardBackgroundBrush,
            BorderBrush = cardStrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 2, 14, 2),
            Child = statusCardStack
        };

        // Primary actions: Save Diagnostic Log + Report a Bug on GitHub
        var primaryActionsGrid = new Grid { ColumnSpacing = 10 };
        primaryActionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        primaryActionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var saveLogBtn = new Button
        {
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 9, 12, 9),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE74E", FontSize = 14 },
                    new TextBlock { Text = Strings.DiagnosticsSaveLogButton, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        saveLogBtn.Click += async (_, _) =>
        {
            if (await SaveDiagnosticLogFileAsync())
            {
                ShowFeedback(Strings.DiagnosticsSavedFeedback);
            }
        };

        var openGithubBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 9, 12, 9),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE8A7", FontSize = 14 },
                    new TextBlock { Text = Strings.DiagnosticsOpenGitHubButton, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        openGithubBtn.Click += async (_, _) =>
        {
            if (await OpenGitHubBugReportWithLogAsync())
            {
                ShowFeedback(Strings.DiagnosticsOpenedGitHubFeedback);
            }
        };

        Grid.SetColumn(saveLogBtn, 0);
        Grid.SetColumn(openGithubBtn, 1);
        primaryActionsGrid.Children.Add(saveLogBtn);
        primaryActionsGrid.Children.Add(openGithubBtn);

        // Secondary utility row: Copy / Open Folder / Clear
        var utilityGrid = new Grid { ColumnSpacing = 8 };
        utilityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        utilityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        utilityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var copyBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 7, 10, 7),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE8C8", FontSize = 13 },
                    new TextBlock { Text = Strings.DiagnosticsCopyLogsButton, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                string report = ViewModel.BuildDiagnosticReport();
                var package = new DataPackage();
                package.SetText(report);
                Clipboard.SetContent(package);
                ShowFeedback(Strings.DiagnosticsCopiedFeedback);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Diagnostics", "Failed to copy diagnostic report to clipboard.", ex);
                ShowFeedback(Strings.Format(Strings.DiagnosticsCopyErrorFormat, ex.Message));
            }
        };

        var openFolderBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 7, 10, 7),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE838", FontSize = 13 },
                    new TextBlock { Text = Strings.DiagnosticsOpenFolderButton, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        openFolderBtn.Click += (_, _) => OpenLogsFolder();

        var clearBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 7, 10, 7),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE74D", FontSize = 13 },
                    new TextBlock { Text = Strings.DiagnosticsClearLogsButton, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        clearBtn.Click += (_, _) =>
        {
            DiagnosticLog.ClearLogs();
            DiagnosticLog.Flush(TimeSpan.FromSeconds(1));
            RefreshLogSize();
            ShowFeedback(Strings.DiagnosticsClearedFeedback);
        };

        Grid.SetColumn(copyBtn, 0);
        Grid.SetColumn(openFolderBtn, 1);
        Grid.SetColumn(clearBtn, 2);
        utilityGrid.Children.Add(copyBtn);
        utilityGrid.Children.Add(openFolderBtn);
        utilityGrid.Children.Add(clearBtn);

        var rootStack = new StackPanel { Spacing = 14, MinWidth = includeHeader ? 0 : 480 };
        if (includeHeader)
        {
            rootStack.Children.Add(new TextBlock
            {
                Text = Strings.DiagnosticsDialogTitle,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                FontSize = 18
            });
            rootStack.Children.Add(new Border
            {
                Height = 1,
                Background = dividerBrush
            });
        }
        rootStack.Children.Add(new TextBlock
        {
            Text = Strings.DiagnosticsDialogDescription,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = secondaryTextBrush,
            TextWrapping = TextWrapping.Wrap
        });
        rootStack.Children.Add(statusCard);
        rootStack.Children.Add(primaryActionsGrid);
        rootStack.Children.Add(utilityGrid);
        rootStack.Children.Add(feedbackText);

        return rootStack;
    }

    private UIElement BuildInlineDiagnosticsView()
    {
        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = BuildDiagnosticsPanelContent(includeHeader: true),
            Padding = new Thickness(0, 0, 4, 4)
        };
    }

    private async Task ShowDiagnosticsDialogAsync()
    {
        var dialog = CreateAppDialog(
            title: Strings.DiagnosticsDialogTitle,
            content: BuildDiagnosticsPanelContent(includeHeader: false),
            closeButtonText: Strings.CommonClose,
            defaultButton: ContentDialogButton.Close,
            maxWidth: 580.0);

        await ShowDialogWithScrimAsync(dialog, dismissOnOutsideClick: true);
    }

    private async Task<bool> SaveDiagnosticLogFileAsync()
    {
        if (_hostWindow is null) return false;

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.Desktop,
                SuggestedFileName = $"tagshelf-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}"
            };
            picker.FileTypeChoices.Add(Strings.DiagnosticsSavePickerFileType, [".txt"]);

            IntPtr hwnd = WindowNative.GetWindowHandle(_hostWindow);
            InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSaveFileAsync();
            if (file is null) return false;

            string report = await Task.Run(() => ViewModel.BuildDiagnosticReport());
            await File.WriteAllTextAsync(file.Path, report, System.Text.Encoding.UTF8);

            ShowStatusToast(Strings.Format(Strings.DiagnosticsSavedToastFormat, file.Name));
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Diagnostics", "Failed to save diagnostic log file.", ex);
            ShowStatusToast(Strings.Format(Strings.DiagnosticsSaveErrorToastFormat, ex.Message));
            return false;
        }
    }

    private async Task<bool> OpenGitHubBugReportWithLogAsync()
    {
        try
        {
            string logsDir = DiagnosticLog.DiagnosticsDirectory;
            if (string.IsNullOrEmpty(logsDir))
            {
                logsDir = Path.Combine(AppPaths.GetDataDirectory(), "diagnostics");
            }
            Directory.CreateDirectory(logsDir);

            string exportPath = Path.Combine(logsDir, $"tagshelf-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            string report = await Task.Run(() => ViewModel.BuildDiagnosticReport());
            DiagnosticLog.DeleteExportedReports();   // each one holds the whole log: keep only the one being made now
            await File.WriteAllTextAsync(exportPath, report, System.Text.Encoding.UTF8);

            // Highlight the newly generated log file in Explorer so the user can drag & drop it straight into GitHub.
            using (var explorer = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{exportPath}\"") { UseShellExecute = true }))
            {
            }

            string deviceInfo = ViewModel.BuildGitHubDeviceInfoSummary();
            string url = $"{GitHubBugReportUrl}&device_info={Uri.EscapeDataString(deviceInfo)}";
            OpenUrl(url);
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Diagnostics", "Failed to prepare GitHub bug report with diagnostic log.", ex);
            ShowStatusToast(Strings.Format(Strings.DiagnosticsSaveErrorToastFormat, ex.Message));
            return false;
        }
    }

    private void OpenLogsFolder()
    {
        try
        {
            string logsDir = DiagnosticLog.DiagnosticsDirectory;
            if (string.IsNullOrEmpty(logsDir))
            {
                logsDir = Path.Combine(AppPaths.GetDataDirectory(), "diagnostics");
            }
            Directory.CreateDirectory(logsDir);
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{logsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Diagnostics", "Failed to open logs folder.", ex);
            ShowStatusToast(Strings.Format(Strings.DiagnosticsOpenFolderErrorToastFormat, ex.Message));
        }
    }

    private static string FormatLogSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }

    private static string FormatDragAddTagCaption(string tagName, IReadOnlyList<MediaItemViewModel> targets) =>
        targets.Count == 1
            ? Strings.Format(Strings.DragAddTagSingleFileFormat, tagName, targets[0].FileName)
            : Strings.Format(Strings.DragAddTagMultipleFilesFormat, tagName, targets.Count);

    private IReadOnlyList<MediaItemViewModel> ResolveTileDropTargets(MediaItemViewModel tileItem) =>
        ViewModel.SelectedMediaItems.Contains(tileItem)
            ? ViewModel.SelectedMediaItems
            : [tileItem];

    private void TagsListView_DragItemsStarting(object sender, DragItemsStartingEventArgs args)
    {
        var tagVm = args.Items.OfType<TagSummaryViewModel>().FirstOrDefault();
        if (tagVm is null || string.IsNullOrWhiteSpace(tagVm.Name))
        {
            args.Cancel = true;
            return;
        }

        _draggingTagName = tagVm.Name;
        _draggingMediaItems = null;
        args.Data.RequestedOperation = DataPackageOperation.Copy;
        args.Data.Properties["TagShelf.TagName"] = tagVm.Name;
    }

    private void TagsListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _draggingTagName = null;
    }

    private void MediaGridView_DragItemsStarting(object sender, DragItemsStartingEventArgs args)
    {
        var dragged = args.Items.OfType<MediaItemViewModel>().ToList();
        if (dragged.Count == 0)
        {
            args.Cancel = true;
            return;
        }

        _draggingMediaItems = dragged.Count == 1 && ViewModel.SelectedMediaItems.Contains(dragged[0])
            ? ViewModel.SelectedMediaItems.ToList()
            : dragged;
        _draggingTagName = null;
        args.Data.RequestedOperation = DataPackageOperation.Copy;
        args.Data.Properties["TagShelf.MediaCount"] = _draggingMediaItems.Count;
    }

    private void MediaGridView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _draggingMediaItems = null;
    }

    private bool IsInternalDragActive =>
        _draggingMediaItems is { Count: > 0 } || !string.IsNullOrEmpty(_draggingTagName);

    private void RootGrid_DragOver(object sender, DragEventArgs args)
    {
        if (!IsInternalDragActive) return;
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.IsGlyphVisible = false;
        args.DragUIOverride.IsCaptionVisible = false;
        args.DragUIOverride.IsContentVisible = true;
        args.Handled = true;
    }

    private void RootGrid_Drop(object sender, DragEventArgs args)
    {
        if (!IsInternalDragActive) return;
        args.Handled = true;
    }

    private void TagsListView_DragOver(object sender, DragEventArgs args)
    {
        if (_draggingMediaItems is not { Count: > 0 }) return;
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.IsContentVisible = false;
        args.DragUIOverride.IsCaptionVisible = false;
        args.DragUIOverride.IsGlyphVisible = false;
        args.Handled = true;
    }

    private static Border? ResolveTagRowBorder(object sender) =>
        sender is Border border ? border : (sender as Panel)?.Children.OfType<Border>().FirstOrDefault();

    private void TagRow_DragOver(object sender, DragEventArgs args)
    {
        if (_draggingMediaItems is not { Count: > 0 } draggedItems ||
            sender is not FrameworkElement { DataContext: TagSummaryViewModel tagVm } ||
            ResolveTagRowBorder(sender) is not { } border)
        {
            return;
        }

        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.Caption = FormatDragAddTagCaption(tagVm.Name, draggedItems);
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
        args.DragUIOverride.IsContentVisible = false;
        border.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush");
        args.Handled = true;
    }

    private void TagRow_DragLeave(object sender, DragEventArgs args)
    {
        if (ResolveTagRowBorder(sender) is { } border)
        {
            border.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }

    private async void TagRow_Drop(object sender, DragEventArgs args)
    {
        if (ResolveTagRowBorder(sender) is { } border)
        {
            border.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        if (_draggingMediaItems is not { Count: > 0 } draggedItems ||
            sender is not FrameworkElement { DataContext: TagSummaryViewModel tagVm })
        {
            return;
        }

        var targets = draggedItems.ToList();
        string tagName = tagVm.Name;
        _draggingMediaItems = null;
        args.Handled = true;

        if (!await ConfirmLargeBatchEditAsync(targets, Strings.Format(Strings.DragBatchActionAddTagFormat, tagName))) return;
        await ViewModel.AddTagToItemsAsync(targets, tagName);
    }

    private async void MediaTile_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: MediaItemViewModel tileItem })
        {
            args.Cancel = true;
            return;
        }

        _draggingMediaItems = ViewModel.SelectedMediaItems.Contains(tileItem)
            ? ViewModel.SelectedMediaItems.ToList()
            : [tileItem];
        _draggingTagName = null;
        args.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        args.Data.Properties["TagShelf.MediaCount"] = _draggingMediaItems.Count;

        // Also populate StorageItems so tiles can be dragged out to Windows Explorer and external apps.
        var deferral = args.GetDeferral();
        try
        {
            var storageItems = new List<IStorageItem>(_draggingMediaItems.Count);
            foreach (var item in _draggingMediaItems)
            {
                if (!File.Exists(item.FilePath)) continue;
                try
                {
                    var storageFile = await StorageFile.GetFileFromPathAsync(item.FilePath);
                    storageItems.Add(storageFile);
                }
                catch
                {
                    // Skip inaccessible files
                }
            }

            if (storageItems.Count > 0)
            {
                args.Data.SetStorageItems(storageItems, readOnly: false);
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void MediaTile_DropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        bool wasMovedExternally = args.DropResult == DataPackageOperation.Move && _draggingMediaItems is { Count: > 0 };
        _draggingMediaItems = null;
        if (wasMovedExternally)
        {
            await ViewModel.RescanAllAsync();
        }
    }

    private static bool ResolveShouldMoveForDrop(DragEventArgs args, string destinationFolder, string? sampleSourcePath)
    {
        bool ctrlDown = args.Modifiers.HasFlag(DragDropModifiers.Control);
        bool shiftDown = args.Modifiers.HasFlag(DragDropModifiers.Shift);

        if (ctrlDown && !shiftDown) return false;
        if (shiftDown && !ctrlDown) return true;

        if (!string.IsNullOrWhiteSpace(sampleSourcePath))
        {
            return ShellFileOperationHelper.IsSameVolume(sampleSourcePath, destinationFolder);
        }

        // External drop without sync path inspection: default to Move if allowed, else Copy.
        return args.AllowedOperations.HasFlag(DataPackageOperation.Move);
    }

    private void FolderTreeView_DragOver(object sender, DragEventArgs args)
    {
        if (_draggingMediaItems is not { Count: > 0 } && !args.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.IsContentVisible = false;
        args.DragUIOverride.IsCaptionVisible = false;
        args.DragUIOverride.IsGlyphVisible = false;
        args.Handled = true;
    }

    private void FolderTreeItem_DragOver(object sender, DragEventArgs args)
    {
        if (sender is not Border { Tag: FolderTreeNode folderNode } border || string.IsNullOrWhiteSpace(folderNode.FullPath))
        {
            return;
        }

        bool hasInternalMedia = _draggingMediaItems is { Count: > 0 };
        bool hasExternalFiles = !hasInternalMedia && args.DataView.Contains(StandardDataFormats.StorageItems);
        if (!hasInternalMedia && !hasExternalFiles) return;

        string? sampleSourcePath = hasInternalMedia ? _draggingMediaItems![0].FilePath : null;
        bool isMove = ResolveShouldMoveForDrop(args, folderNode.FullPath, sampleSourcePath);

        args.AcceptedOperation = isMove ? DataPackageOperation.Move : DataPackageOperation.Copy;
        if (hasInternalMedia)
        {
            args.DragUIOverride.Caption = Strings.Format(
                isMove ? Strings.DragMoveToFolderFormat : Strings.DragCopyToFolderFormat,
                _draggingMediaItems!.Count,
                folderNode.Name);
        }
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
        args.DragUIOverride.IsContentVisible = false;

        border.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush");
        args.Handled = true;
    }

    private void FolderTreeItem_DragLeave(object sender, DragEventArgs args)
    {
        if (sender is Border border)
        {
            border.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }

    private async void FolderTreeItem_Drop(object sender, DragEventArgs args)
    {
        if (sender is Border border)
        {
            border.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        if (sender is not Border { Tag: FolderTreeNode folderNode } || string.IsNullOrWhiteSpace(folderNode.FullPath))
        {
            return;
        }

        if (_draggingMediaItems is { Count: > 0 } draggedItems)
        {
            var sourcePaths = draggedItems.Select(item => item.FilePath).ToList();
            bool isMove = ResolveShouldMoveForDrop(args, folderNode.FullPath, sourcePaths.FirstOrDefault());
            _draggingMediaItems = null;
            args.Handled = true;
            await ExecuteShellCopyOrMoveAsync(sourcePaths, folderNode.FullPath, isMove, clearClipboardAfterMove: false);
            return;
        }

        if (args.DataView.Contains(StandardDataFormats.StorageItems))
        {
            args.Handled = true;
            var deferral = args.GetDeferral();
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                var sourcePaths = items.OfType<StorageFile>().Select(file => file.Path).Where(File.Exists).ToList();
                if (sourcePaths.Count > 0)
                {
                    bool isMove = ResolveShouldMoveForDrop(args, folderNode.FullPath, sourcePaths[0]);
                    await ExecuteShellCopyOrMoveAsync(sourcePaths, folderNode.FullPath, isMove, clearClipboardAfterMove: false);
                }
            }
            finally
            {
                deferral.Complete();
            }
        }
    }

    private void CenterPane_DragOver(object sender, DragEventArgs args)
    {
        if (IsInternalDragActive) return;
        if (ViewModel.ViewMode != LibraryViewMode.Folder || string.IsNullOrWhiteSpace(ViewModel.ActiveFolderPath)) return;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;

        bool isMove = ResolveShouldMoveForDrop(args, ViewModel.ActiveFolderPath, sampleSourcePath: null);
        args.AcceptedOperation = isMove ? DataPackageOperation.Move : DataPackageOperation.Copy;
        args.Handled = true;
    }

    private async void CenterPane_Drop(object sender, DragEventArgs args)
    {
        if (IsInternalDragActive) return;
        if (ViewModel.ViewMode != LibraryViewMode.Folder || string.IsNullOrWhiteSpace(ViewModel.ActiveFolderPath)) return;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;

        args.Handled = true;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            var sourcePaths = items.OfType<StorageFile>().Select(file => file.Path).Where(File.Exists).ToList();
            if (sourcePaths.Count > 0)
            {
                bool isMove = ResolveShouldMoveForDrop(args, ViewModel.ActiveFolderPath, sourcePaths[0]);
                await ExecuteShellCopyOrMoveAsync(sourcePaths, ViewModel.ActiveFolderPath, isMove, clearClipboardAfterMove: false);
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void MediaTile_DragOver(object sender, DragEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_draggingTagName) ||
            sender is not Border { Tag: MediaItemViewModel tileItem } border)
        {
            return;
        }

        var targets = ResolveTileDropTargets(tileItem);
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.Caption = FormatDragAddTagCaption(_draggingTagName, targets);
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
        args.DragUIOverride.IsContentVisible = false;
        border.BorderThickness = new Thickness(2);
        border.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush");
        args.Handled = true;
    }

    private void MediaTile_DragLeave(object sender, DragEventArgs args)
    {
        if (sender is Border border)
        {
            border.BorderThickness = new Thickness(0);
            border.BorderBrush = null;
        }
    }

    private async void MediaTile_Drop(object sender, DragEventArgs args)
    {
        if (sender is Border border)
        {
            border.BorderThickness = new Thickness(0);
            border.BorderBrush = null;
        }

        if (string.IsNullOrWhiteSpace(_draggingTagName) ||
            sender is not FrameworkElement { Tag: MediaItemViewModel tileItem })
        {
            return;
        }

        string tagName = _draggingTagName;
        var targets = ResolveTileDropTargets(tileItem).ToList();
        _draggingTagName = null;
        args.Handled = true;

        if (!await ConfirmLargeBatchEditAsync(targets, Strings.Format(Strings.DragBatchActionAddTagFormat, tagName))) return;
        await ViewModel.AddTagToItemsAsync(targets, tagName);
    }

    private void RightInspector_DragOver(object sender, DragEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_draggingTagName) || ViewModel.SelectedMediaItems.Count == 0)
        {
            return;
        }

        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.Caption = FormatDragAddTagCaption(_draggingTagName, ViewModel.SelectedMediaItems);
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
        args.DragUIOverride.IsContentVisible = false;
        RightInspectorBorder.BorderThickness = new Thickness(2);
        RightInspectorBorder.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("AccentFillColorDefaultBrush");
        args.Handled = true;
    }

    private void RightInspector_DragLeave(object sender, DragEventArgs args)
    {
        RightInspectorBorder.BorderThickness = new Thickness(1);
        RightInspectorBorder.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");
    }

    private async void RightInspector_Drop(object sender, DragEventArgs args)
    {
        RightInspectorBorder.BorderThickness = new Thickness(1);
        RightInspectorBorder.BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush");

        if (string.IsNullOrWhiteSpace(_draggingTagName) || ViewModel.SelectedMediaItems.Count == 0)
        {
            return;
        }

        string tagName = _draggingTagName;
        var targets = ViewModel.SelectedMediaItems.ToList();
        _draggingTagName = null;
        args.Handled = true;

        if (!await ConfirmLargeBatchEditAsync(targets, Strings.Format(Strings.DragBatchActionAddTagFormat, tagName))) return;
        await ViewModel.AddTagToItemsAsync(targets, tagName);
    }

    private void OpenUrl(string url)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // No default browser configured, or the shell refused: report it instead of ending the app.
            ShowStatusToast(Strings.Format(Strings.StatusOpenLinkErrorFormat, ex.Message));
        }
    }

    private void OpenCompareWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_compareWindow is not null)
        {
            _compareWindow.Activate();
            return;
        }

        _compareWindow = new CompareWindow(
            ViewModel.MetadataService,
            ViewModel.Database,
            ViewModel.SyncComparedFilesInLibrary,
            ViewModel.GetCompareHistory,
            ViewModel.AddCompareHistory,
            ViewModel.RemoveCompareHistory,
            ViewModel.ClearCompareHistory,
            ViewModel.Settings.AppTheme,
            ViewModel.Settings.BackdropMode);
        _compareWindow.Closed += (_, _) => _compareWindow = null;
        _compareWindow.Activate();
    }

    private void OpenPhotoFinderWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_photoFinderWindow is not null)
        {
            _photoFinderWindow.Activate();
            return;
        }

        _photoFinderWindow = new PhotoFinderWindow(
            ViewModel.MetadataService,
            ViewModel.Database,
            ViewModel.Settings.AppTheme,
            ViewModel.Settings.BackdropMode);
        _photoFinderWindow.Closed += (_, _) => _photoFinderWindow = null;
        _photoFinderWindow.Activate();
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

    private async Task HandleChangeDataFolderAsync(string picked)
    {
        string destDbPath = Path.Combine(picked, "library.db");
        int destSchemaVersion = TagShelf.Core.Storage.LibraryDatabase.ReadSchemaVersion(destDbPath);
        if (destSchemaVersion > TagShelf.Core.Storage.LibraryDatabase.CurrentSchemaVersion)
        {
            var incompatibleDialog = CreateAppDialog(
                title: Strings.SettingsDataFolderNewerSchemaTitle,
                content: new TextBlock
                {
                    Text = Strings.Format(Strings.SettingsDataFolderNewerSchemaMessage, picked),
                    TextWrapping = TextWrapping.Wrap
                },
                closeButtonText: Strings.CommonClose,
                defaultButton: ContentDialogButton.Close);
            await ShowDialogWithScrimAsync(incompatibleDialog, dismissOnOutsideClick: true);
            await OpenSettingsDialogAsync(initialTabIndex: 1);
            return;
        }

        bool hasExistingDb = File.Exists(destDbPath);
        var confirmDialog = CreateAppDialog(
            title: Strings.SettingsDataFolderDialogTitle,
            content: new TextBlock
            {
                Text = Strings.Format(
                    hasExistingDb ? Strings.SettingsDataFolderExistingMessage : Strings.SettingsDataFolderEmptyMessage,
                    picked),
                TextWrapping = TextWrapping.Wrap
            },
            primaryButtonText: hasExistingDb
                ? Strings.SettingsDataFolderUseExistingButton
                : Strings.SettingsDataFolderCopyAndRestartButton,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary);
        confirmDialog.SecondaryButtonText = hasExistingDb
            ? Strings.SettingsDataFolderOverwriteButton
            : Strings.SettingsDataFolderStartFreshButton;

        ContentDialogResult result = await ShowDialogWithScrimAsync(confirmDialog, dismissOnOutsideClick: true);
        if (result == ContentDialogResult.None)
        {
            await OpenSettingsDialogAsync(initialTabIndex: 1);
            return;
        }

        bool shouldCopyCurrentData = hasExistingDb
            ? result == ContentDialogResult.Secondary
            : result == ContentDialogResult.Primary;

        try
        {
            Directory.CreateDirectory(picked);
            if (shouldCopyCurrentData)
            {
                ViewModel.PersistCurrentSettings();
                ViewModel.Database.CopyDatabaseTo(destDbPath);
            }

            AppPaths.SetCustomDataDirectory(picked);
            RestartApplication();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("DataFolder", "Failed to switch data folder.", ex);
            var errDialog = CreateAppDialog(
                title: Strings.SettingsDataFolderDialogTitle,
                content: new TextBlock
                {
                    Text = Strings.Format(Strings.SettingsDataFolderErrorFormat, ex.Message),
                    TextWrapping = TextWrapping.Wrap
                },
                closeButtonText: Strings.CommonClose,
                defaultButton: ContentDialogButton.Close);
            await ShowDialogWithScrimAsync(errDialog, dismissOnOutsideClick: true);
        }
    }

    private async Task HandleResetDataFolderAsync()
    {
        string defaultDir = AppPaths.GetDefaultDataDirectory();
        var confirmDialog = CreateAppDialog(
            title: Strings.SettingsDataFolderResetTitle,
            content: new TextBlock
            {
                Text = Strings.Format(Strings.SettingsDataFolderResetMessage, defaultDir),
                TextWrapping = TextWrapping.Wrap
            },
            primaryButtonText: Strings.SettingsDataFolderResetConfirmButton,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary);

        ContentDialogResult result = await ShowDialogWithScrimAsync(confirmDialog, dismissOnOutsideClick: true);
        if (result != ContentDialogResult.Primary)
        {
            await OpenSettingsDialogAsync(initialTabIndex: 1);
            return;
        }

        try
        {
            AppPaths.SetCustomDataDirectory(null);
            RestartApplication();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("DataFolder", "Failed to reset data folder.", ex);
            var errDialog = CreateAppDialog(
                title: Strings.SettingsDataFolderResetTitle,
                content: new TextBlock
                {
                    Text = Strings.Format(Strings.SettingsDataFolderErrorFormat, ex.Message),
                    TextWrapping = TextWrapping.Wrap
                },
                closeButtonText: Strings.CommonClose,
                defaultButton: ContentDialogButton.Close);
            await ShowDialogWithScrimAsync(errDialog, dismissOnOutsideClick: true);
        }
    }

    private void RestartApplication()
    {
        try
        {
            ViewModel.PersistCurrentSettings();
            ViewModel.Database.Dispose();
        }
        catch { }

        SingleInstanceGuard.Release();

        if (AppVariantDetector.IsStoreBuild)
        {
            Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty);
            return;
        }

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
        }

        Application.Current.Exit();
    }

    private void TemporaryBannerAddToLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ViewModel.TemporaryFolderPath)) return;
        if (Application.Current is App app)
        {
            app.PromoteTemporaryFolderToMainLibrary(ViewModel.TemporaryFolderPath, _hostWindow);
        }
    }

    private void TemporaryBannerBackToLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLightboxOpen)
        {
            CloseLightboxViewer();
        }
        if (Application.Current is App app)
        {
            app.OpenMainLibraryWindowAndClose(_hostWindow);
        }
    }

    private bool _startupInitialized;
    private LaunchCommand? _pendingColdLaunchCommand;
    private string? _pendingAddFolderPath;

    internal void AddAndSelectFolderInLibrary(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;

        if (!_startupInitialized)
        {
            _pendingAddFolderPath = folderPath;
            return;
        }

        _ = RunAddAndSelectFolderAsync(folderPath);
    }

    private async Task RunAddAndSelectFolderAsync(string folderPath)
    {
        if (ViewModel.IsLightboxOpen)
        {
            CloseLightboxViewer();
        }
        await ViewModel.AddRootFolderAsync(folderPath);
        ViewModel.SelectFolder(folderPath, combine: false);
        SyncFolderTreeSelection();
    }

    internal void ExecuteLaunchCommand(LaunchCommand command)
    {
        if (command.IsEmpty) return;

        if (!_startupInitialized)
        {
            _pendingColdLaunchCommand = command;
            return;
        }

        _ = RunLaunchCommandAsync(command);
    }

    private async Task RunLaunchCommandAsync(LaunchCommand command)
    {
        switch (command.Kind)
        {
            case LaunchCommandKind.JumpAction:
                switch (command.JumpAction)
                {
                    case JumpListManager.ActionCompare:
                        OpenCompareWindow_Click(this, new RoutedEventArgs());
                        break;
                    case JumpListManager.ActionFinder:
                        OpenPhotoFinderWindow_Click(this, new RoutedEventArgs());
                        break;
                    case JumpListManager.ActionSettings:
                        _ = OpenSettingsDialogAsync(initialTabIndex: 1);
                        break;
                }
                break;

            case LaunchCommandKind.OpenFolder when !string.IsNullOrWhiteSpace(command.FolderPath):
                if (ViewModel.IsLightboxOpen)
                {
                    CloseLightboxViewer();
                }
                ViewModel.SelectFolder(command.FolderPath, combine: false);
                SyncFolderTreeSelection();
                break;

            case LaunchCommandKind.EditFiles when command.FilePaths is { Count: > 0 }:
            {
                if (ViewModel.IsLightboxOpen)
                {
                    CloseLightboxViewer();
                }

                var normalizedPaths = command.FilePaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(Path.GetFullPath)
                    .ToList();
                var distinctDirs = normalizedPaths
                    .Select(Path.GetDirectoryName)
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Select(d => TagShelf.Core.Storage.PathNormalizer.TrimFolder(d!))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (distinctDirs.Count == 1)
                {
                    ViewModel.SelectFolder(distinctDirs[0], combine: false);
                    SyncFolderTreeSelection();
                }
                else
                {
                    ViewModel.SelectAllMedia();
                }

                await ViewModel.EnsureFilesIndexedInLibraryAsync(normalizedPaths);

                var pathSet = new HashSet<string>(normalizedPaths, StringComparer.OrdinalIgnoreCase);
                var matched = ViewModel.MediaItems.Where(item => pathSet.Contains(item.FilePath)).ToList();
                if (matched.Count == 1)
                {
                    SelectItemsInActiveGrid(matched);
                    OpenLightboxViewer(matched[0], matched);
                }
                else if (matched.Count > 1)
                {
                    SelectItemsInActiveGrid(matched);
                }
                break;
            }
        }
    }

    private void SelectItemsInActiveGrid(IReadOnlyList<MediaItemViewModel> items)
    {
        if (items.Count == 0) return;
        if (ViewModel.UsesRepeaterSelection)
        {
            ViewModel.UpdateSelection(items);
            UpdateInspectorPreview();
        }
        else
        {
            RestoreCardGridSelection(items);
        }

        // Defer scroll until after XAML layout realizes the updated folder/grid items (works across all layouts).
        var firstItem = items[0];
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ViewModel.MediaItems.Contains(firstItem))
            {
                RestoreScrollAnchor(firstItem);
            }
        });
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
