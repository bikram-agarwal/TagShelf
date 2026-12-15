using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Services;

namespace TagShelf.App;

public sealed partial class MainPage
{
    private readonly AppUpdateService _updateService = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _periodicUpdateTimer;
    private UpdateCheckResult? _lastUpdateCheckResult;
    private bool _lastUpdateCheckWasManual;
    private bool _isCheckingForUpdates;
    private event Action? _updateStateChanged;

    private static readonly TimeSpan PeriodicUpdateCheckInterval = TimeSpan.FromHours(12);

    private bool HasAvailableUpdate =>
        _lastUpdateCheckResult is { Status: UpdateCheckStatus.UpdateAvailable, Release: not null };

    private void TriggerStartupUpdateCheckIfDue()
    {
        InitializeUpdateBannerShadow();
        _ = Task.Run(AppUpdateApplier.CleanupPreviousUpdateArtifacts);

        if (!AppVariantDetector.IsSelfUpdateSupported)
        {
            return;
        }

        EnsurePeriodicUpdateTimer();

        if (!ViewModel.Settings.CheckForUpdatesAutomatically)
        {
            return;
        }

        _ = RunUpdateCheckAsync(isManual: false);
    }

    private void EnsurePeriodicUpdateTimer()
    {
        if (_periodicUpdateTimer is not null) return;
        _periodicUpdateTimer = DispatcherQueue.CreateTimer();
        _periodicUpdateTimer.Interval = PeriodicUpdateCheckInterval;
        _periodicUpdateTimer.IsRepeating = true;
        _periodicUpdateTimer.Tick += (_, _) =>
        {
            if (ViewModel.Settings.CheckForUpdatesAutomatically)
            {
                _ = RunUpdateCheckAsync(isManual: false);
            }
        };
        _periodicUpdateTimer.Start();
    }

    private void StopPeriodicUpdateTimer()
    {
        _periodicUpdateTimer?.Stop();
        _periodicUpdateTimer = null;
    }

    private async Task RunUpdateCheckAsync(bool isManual)
    {
        if (!AppVariantDetector.IsSelfUpdateSupported || _isCheckingForUpdates)
        {
            return;
        }

        _isCheckingForUpdates = true;
        _lastUpdateCheckWasManual = isManual;
        NotifyUpdateStateChanged();

        try
        {
            // Only send ETag when we already have an in-memory result from this session;
            // on a fresh launch we need the full release payload to populate the banner and About tab.
            string? etagToSend = (isManual || _lastUpdateCheckResult is null)
                ? null
                : ViewModel.Settings.LastUpdateCheckETag;
            UpdateCheckResult result = await _updateService.CheckForUpdateAsync(
                AppVariantDetector.CurrentVersion,
                AppVariantDetector.CurrentVariant,
                RuntimeInformation.ProcessArchitecture,
                etag: etagToSend);

            if (!result.NotModified || _lastUpdateCheckResult is null)
            {
                _lastUpdateCheckResult = result;
            }

            if (result.Status != UpdateCheckStatus.Error)
            {
                ViewModel.Settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.ToString("O");
                if (!string.IsNullOrWhiteSpace(result.ETag))
                {
                    ViewModel.Settings.LastUpdateCheckETag = result.ETag;
                }
                ViewModel.PersistCurrentSettings();
            }
            else
            {
                DiagnosticLog.Warn("Update", $"Update check failed: {result.ErrorMessage}");
            }

            UpdateHomeScreenUpdateIndicator(isManual);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Update", "Unexpected error while checking for updates.", ex);
            _lastUpdateCheckResult = new UpdateCheckResult(UpdateCheckStatus.Error, ErrorMessage: ex.Message);
        }
        finally
        {
            _isCheckingForUpdates = false;
            NotifyUpdateStateChanged();
        }
    }

    private bool _updateBannerShadowInitialized;

    private void InitializeUpdateBannerShadow()
    {
        if (_updateBannerShadowInitialized) return;
        _updateBannerShadowInitialized = true;
        try
        {
            var shadow = new ThemeShadow();
            shadow.Receivers.Add(MainBodyGrid);
            UpdateAvailableInfoBar.Shadow = shadow;
            UpdateAvailableInfoBar.Translation = new Vector3(0, 0, 32);
        }
        catch
        {
            // Non-fatal if composition shadow is unavailable.
        }
    }

    private void NotifyUpdateStateChanged()
    {
        _updateStateChanged?.Invoke();
    }

    private void UpdateHomeScreenUpdateIndicator(bool isManual)
    {
        if (_lastUpdateCheckResult is { Status: UpdateCheckStatus.UpdateAvailable, Release: { } release })
        {
            SettingsUpdateBadge.Visibility = Visibility.Visible;

            bool isSkipped = string.Equals(
                ViewModel.Settings.SkippedUpdateVersion,
                release.VersionText,
                StringComparison.OrdinalIgnoreCase);

            if (!isManual && !isSkipped)
            {
                UpdateAvailableInfoBar.Title = Strings.Format(Strings.UpdateAvailableTitleFormat, release.VersionText);
                UpdateAvailableInfoBar.Message = Strings.Format(
                    Strings.UpdateAvailableMessageFormat,
                    AppVariantDetector.CurrentVersionText);
                UpdateAvailableInfoBar.IsOpen = true;
            }
        }
        else
        {
            SettingsUpdateBadge.Visibility = Visibility.Collapsed;
            UpdateAvailableInfoBar.IsOpen = false;
        }
    }

    private async void UpdateBannerInstall_Click(object sender, RoutedEventArgs args)
    {
        if (_lastUpdateCheckResult?.Release is not { } release)
        {
            return;
        }

        UpdateAvailableInfoBar.IsOpen = false;
        await ShowUpdateInstallDialogAsync(release);
    }

    private void UpdateBannerViewRelease_Click(object sender, RoutedEventArgs args)
    {
        string url = _lastUpdateCheckResult?.Release?.HtmlUrl ?? AppUpdateService.ReleasesPageUrl;
        OpenUrl(url);
    }

    private void UpdateBanner_CloseButtonClick(InfoBar sender, object args)
    {
        // Remember dismissal for this version so auto-checks don't nag again on the home screen.
        if (_lastUpdateCheckResult?.Release is { } release)
        {
            ViewModel.Settings.SkippedUpdateVersion = release.VersionText;
            ViewModel.PersistCurrentSettings();
        }
    }

    private UIElement? BuildAboutUpdatesCard(
        Action<UpdateReleaseInfo> onRequestInstallUpdate,
        Action onRequestOpenChangelog)
    {
        if (!AppVariantDetector.IsSelfUpdateSupported)
        {
            return null;
        }

        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var chipBackgroundBrush = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        string variantLabel = GetVariantDisplayName(AppVariantDetector.CurrentVariant);

        var cardStack = new StackPanel { Spacing = 8 };

        // Row 1: "Check for updates automatically" toggle
        var autoRow = new Grid { ColumnSpacing = 12 };
        autoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        autoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var autoLabels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        autoLabels.Children.Add(new TextBlock
        {
            Text = Strings.UpdateAutoCheckLabel,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"]
        });
        autoLabels.Children.Add(new TextBlock
        {
            Text = Strings.UpdateAutoCheckSubtitle,
            Style = captionStyle,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });

        var autoToggle = new ToggleSwitch
        {
            IsOn = ViewModel.Settings.CheckForUpdatesAutomatically,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        autoToggle.Toggled += (_, _) =>
        {
            if (ViewModel.Settings.CheckForUpdatesAutomatically == autoToggle.IsOn) return;
            ViewModel.Settings.CheckForUpdatesAutomatically = autoToggle.IsOn;
            ViewModel.PersistCurrentSettings();
        };

        Grid.SetColumn(autoLabels, 0);
        Grid.SetColumn(autoToggle, 1);
        autoRow.Children.Add(autoLabels);
        autoRow.Children.Add(autoToggle);
        cardStack.Children.Add(autoRow);

        cardStack.Children.Add(new Border
        {
            Height = 1,
            Background = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush")
        });

        // Footer row: adapts cleanly in place between up-to-date and update-available states
        var footerRow = new Grid { ColumnSpacing = 10, MinHeight = 32 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var statusPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        var checkingRing = new ProgressRing
        {
            Width = 14,
            Height = 14,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusText = new TextBlock
        {
            Style = captionStyle,
            Foreground = secondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var versionPillText = new TextBlock
        {
            Style = captionStyle,
            Foreground = Converters.ThemeBrushHelper.ResolveBrush("AccentTextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var versionPillButton = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Background = chipBackgroundBrush,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Content = versionPillText
        };
        ToolTipService.SetToolTip(versionPillButton, Strings.UpdateViewReleaseTooltip);
        versionPillButton.Click += (_, _) =>
        {
            string url = _lastUpdateCheckResult?.Release?.HtmlUrl ?? AppUpdateService.ReleasesPageUrl;
            OpenUrl(url);
        };

        statusPanel.Children.Add(checkingRing);
        statusPanel.Children.Add(statusText);
        statusPanel.Children.Add(versionPillButton);

        var buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        var changelogButton = new Button
        {
            Content = Strings.UpdateChangelogButton,
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        changelogButton.Click += (_, _) => onRequestOpenChangelog();

        var checkButton = new Button
        {
            Content = Strings.UpdateCheckButton,
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        checkButton.Click += async (_, _) => await RunUpdateCheckAsync(isManual: true);

        var updateNowButton = new Button
        {
            Content = Strings.UpdateActionUpdate,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = new Thickness(12, 5, 12, 5),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        updateNowButton.Click += (_, _) =>
        {
            if (_lastUpdateCheckResult?.Release is { } release)
            {
                onRequestInstallUpdate(release);
            }
        };

        var refreshIconButton = new Button
        {
            Width = 32,
            Height = 30,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Content = new FontIcon { Glyph = "\uE72C", FontSize = 13 }
        };
        ToolTipService.SetToolTip(refreshIconButton, Strings.UpdateRefreshTooltip);
        refreshIconButton.Click += async (_, _) => await RunUpdateCheckAsync(isManual: true);

        buttonsPanel.Children.Add(refreshIconButton);
        buttonsPanel.Children.Add(changelogButton);
        buttonsPanel.Children.Add(checkButton);
        buttonsPanel.Children.Add(updateNowButton);

        Grid.SetColumn(statusPanel, 0);
        Grid.SetColumn(buttonsPanel, 1);
        footerRow.Children.Add(statusPanel);
        footerRow.Children.Add(buttonsPanel);
        cardStack.Children.Add(footerRow);

        void SyncCardState()
        {
            bool hasUpdate = _lastUpdateCheckResult is
                { Status: UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.NoMatchingAsset, Release: not null };

            checkingRing.IsActive = _isCheckingForUpdates;
            checkingRing.Visibility = _isCheckingForUpdates ? Visibility.Visible : Visibility.Collapsed;
            checkButton.IsEnabled = !_isCheckingForUpdates;
            refreshIconButton.IsEnabled = !_isCheckingForUpdates;
            updateNowButton.IsEnabled = !_isCheckingForUpdates;

            if (_isCheckingForUpdates)
            {
                statusText.Text = Strings.UpdateCheckingStatus;
                statusText.Foreground = secondaryBrush;
                ToolTipService.SetToolTip(statusText, null);
                versionPillButton.Visibility = Visibility.Collapsed;
                if (hasUpdate)
                {
                    checkButton.Visibility = Visibility.Collapsed;
                    updateNowButton.Visibility = _lastUpdateCheckResult?.Status == UpdateCheckStatus.UpdateAvailable
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Visible;
                }
                else
                {
                    checkButton.Visibility = Visibility.Visible;
                    updateNowButton.Visibility = Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Collapsed;
                }
                return;
            }

            if (_lastUpdateCheckResult is null)
            {
                statusText.Text = Strings.UpdateFooterUpToDate;
                statusText.Foreground = secondaryBrush;
                ToolTipService.SetToolTip(statusText, null);
                versionPillButton.Visibility = Visibility.Collapsed;
                checkButton.Visibility = Visibility.Visible;
                updateNowButton.Visibility = Visibility.Collapsed;
                refreshIconButton.Visibility = Visibility.Collapsed;
                return;
            }

            switch (_lastUpdateCheckResult.Status)
            {
                case UpdateCheckStatus.UpdateAvailable when _lastUpdateCheckResult.Release is { } release:
                    statusText.Text = Strings.UpdateFooterNewVersionLabel;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(statusText, null);
                    versionPillText.Text = $"v{release.VersionText} \u2197";
                    versionPillButton.Visibility = Visibility.Visible;
                    checkButton.Visibility = Visibility.Collapsed;
                    updateNowButton.Visibility = Visibility.Visible;
                    refreshIconButton.Visibility = Visibility.Visible;
                    break;

                case UpdateCheckStatus.NoMatchingAsset when _lastUpdateCheckResult.Release is { } release:
                    statusText.Text = Strings.UpdateFooterNewVersionLabel;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(
                        statusText,
                        Strings.Format(Strings.UpdateNoMatchingAssetMessageFormat, release.VersionText, variantLabel));
                    versionPillText.Text = $"v{release.VersionText} \u2197";
                    versionPillButton.Visibility = Visibility.Visible;
                    checkButton.Visibility = Visibility.Collapsed;
                    updateNowButton.Visibility = Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Visible;
                    break;

                case UpdateCheckStatus.Error when _lastUpdateCheckWasManual:
                    string errorDetail = Strings.Format(
                        Strings.UpdateCheckFailedMessageFormat,
                        _lastUpdateCheckResult.ErrorMessage ?? "Unknown error");
                    statusText.Text = errorDetail;
                    statusText.Foreground = Converters.ThemeBrushHelper.ResolveBrush("SystemFillColorCriticalBrush");
                    ToolTipService.SetToolTip(statusText, errorDetail);
                    versionPillButton.Visibility = Visibility.Collapsed;
                    checkButton.Visibility = Visibility.Visible;
                    updateNowButton.Visibility = Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Collapsed;
                    break;

                default:
                    statusText.Text = Strings.UpdateFooterUpToDate;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(statusText, null);
                    versionPillButton.Visibility = Visibility.Collapsed;
                    checkButton.Visibility = Visibility.Visible;
                    updateNowButton.Visibility = Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Collapsed;
                    break;
            }
        }

        SyncCardState();

        var cardBorder = new Border
        {
            Background = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Child = cardStack
        };

        void OnStateChanged() => DispatcherQueue.TryEnqueue(SyncCardState);
        _updateStateChanged += OnStateChanged;
        cardBorder.Unloaded += (_, _) => _updateStateChanged -= OnStateChanged;

        return cardBorder;
    }

    private async Task ShowChangelogDialogAsync()
    {
        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        double maxDialogHeight = Math.Max(300.0, GetAdaptiveDialogMaxHeight() - 180.0);

        var contentHost = new Grid
        {
            MinWidth = 460,
            MaxHeight = maxDialogHeight
        };

        var loadingPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 32, 0, 32)
        };
        loadingPanel.Children.Add(new ProgressRing { Width = 18, Height = 18, IsActive = true });
        loadingPanel.Children.Add(new TextBlock
        {
            Text = Strings.UpdateChangelogLoading,
            Style = captionStyle,
            Foreground = secondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        var changelogScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };

        var retryButton = new Button { Content = Strings.UpdateActionRetry };
        var githubButton = new Button { Content = Strings.UpdateChangelogViewOnGitHub };
        githubButton.Click += (_, _) => OpenUrl(AppUpdateService.RemoteChangelogPageUrl);

        var errorActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 10)
        };
        errorActions.Children.Add(retryButton);
        errorActions.Children.Add(githubButton);

        var errorBar = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsClosable = false,
            IsOpen = false,
            Visibility = Visibility.Collapsed,
            Content = errorActions
        };

        contentHost.Children.Add(loadingPanel);
        contentHost.Children.Add(changelogScroll);
        contentHost.Children.Add(errorBar);

        CancellationTokenSource? fetchCts = null;

        async Task LoadChangelogAsync()
        {
            fetchCts?.Cancel();
            fetchCts?.Dispose();
            fetchCts = new CancellationTokenSource();
            CancellationToken token = fetchCts.Token;

            loadingPanel.Visibility = Visibility.Visible;
            changelogScroll.Visibility = Visibility.Collapsed;
            errorBar.IsOpen = false;
            errorBar.Visibility = Visibility.Collapsed;

            try
            {
                var (success, markdown, errorMessage) = await _updateService.FetchRemoteChangelogAsync(
                    AppVariantDetector.CurrentVersion,
                    cancellationToken: token);

                if (token.IsCancellationRequested)
                {
                    return;
                }

                loadingPanel.Visibility = Visibility.Collapsed;

                if (success && !string.IsNullOrWhiteSpace(markdown))
                {
                    changelogScroll.Content = BuildRenderedChangelogContent(markdown);
                    changelogScroll.Visibility = Visibility.Visible;
                }
                else
                {
                    errorBar.Title = Strings.UpdateChangelogDialogTitle;
                    errorBar.Message = Strings.Format(
                        Strings.UpdateChangelogFailedFormat,
                        errorMessage ?? "Empty response");
                    errorBar.Visibility = Visibility.Visible;
                    errorBar.IsOpen = true;
                }
            }
            catch (OperationCanceledException)
            {
                // Dialog was closed or retry triggered.
            }
            catch (Exception ex)
            {
                loadingPanel.Visibility = Visibility.Collapsed;
                errorBar.Title = Strings.UpdateChangelogDialogTitle;
                errorBar.Message = Strings.Format(Strings.UpdateChangelogFailedFormat, ex.Message);
                errorBar.Visibility = Visibility.Visible;
                errorBar.IsOpen = true;
            }
        }

        retryButton.Click += async (_, _) => await LoadChangelogAsync();

        var dialog = CreateAppDialog(
            title: Strings.UpdateChangelogDialogTitle,
            content: contentHost,
            closeButtonText: Strings.CommonBack,
            defaultButton: ContentDialogButton.Close,
            maxWidth: 620.0);

        dialog.Opened += (_, _) => _ = LoadChangelogAsync();
        dialog.Closed += (_, _) =>
        {
            fetchCts?.Cancel();
            fetchCts?.Dispose();
            fetchCts = null;
        };

        await ShowDialogWithScrimAsync(dialog, dismissOnOutsideClick: true);
    }

    private UIElement BuildRenderedChangelogContent(string markdown)
    {
        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");
        var codeBgBrush = Converters.ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
        var codeBorderBrush = Converters.ThemeBrushHelper.ResolveBrush("ControlStrokeColorDefaultBrush");
        var codeFontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New");

        void AppendFormattedRuns(
            Microsoft.UI.Xaml.Documents.InlineCollection inlines,
            string text,
            bool isBold = false,
            bool isItalic = false)
        {
            Microsoft.UI.Xaml.Documents.Run MakeRun(string segment)
            {
                var run = new Microsoft.UI.Xaml.Documents.Run { Text = segment };
                if (isBold) run.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                if (isItalic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                return run;
            }

            int idx = 0;
            while (idx < text.Length)
            {
                int nextBold = text.IndexOf("**", idx, StringComparison.Ordinal);
                int nextCode = text.IndexOf('`', idx);
                int nextLink = text.IndexOf('[', idx);
                int nextItalic = text.IndexOf('*', idx);
                while (nextItalic >= 0 && nextItalic + 1 < text.Length && text[nextItalic + 1] == '*')
                {
                    nextItalic = text.IndexOf('*', nextItalic + 2);
                }

                int earliest = int.MaxValue;
                int kind = 0;
                if (nextBold >= 0 && nextBold < earliest) { earliest = nextBold; kind = 1; }
                if (nextCode >= 0 && nextCode < earliest) { earliest = nextCode; kind = 2; }
                if (nextItalic >= 0 && nextItalic < earliest) { earliest = nextItalic; kind = 3; }
                if (nextLink >= 0 && nextLink < earliest) { earliest = nextLink; kind = 4; }

                if (kind == 0)
                {
                    inlines.Add(MakeRun(text[idx..]));
                    break;
                }

                if (earliest > idx)
                {
                    inlines.Add(MakeRun(text[idx..earliest]));
                }

                if (kind == 1)
                {
                    int close = text.IndexOf("**", earliest + 2, StringComparison.Ordinal);
                    if (close > earliest + 2)
                    {
                        AppendFormattedRuns(inlines, text[(earliest + 2)..close], isBold: true, isItalic);
                        idx = close + 2;
                        continue;
                    }
                }
                else if (kind == 2)
                {
                    int close = text.IndexOf('`', earliest + 1);
                    if (close > earliest + 1)
                    {
                        var badge = new Border
                        {
                            Background = codeBgBrush,
                            BorderBrush = codeBorderBrush,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(4, 1, 4, 1),
                            Margin = new Thickness(2, 0, 2, 0),
                            Child = new TextBlock
                            {
                                Text = text[(earliest + 1)..close],
                                FontFamily = codeFontFamily,
                                FontSize = 12
                            }
                        };
                        inlines.Add(new Microsoft.UI.Xaml.Documents.InlineUIContainer { Child = badge });
                        idx = close + 1;
                        continue;
                    }
                }
                else if (kind == 3)
                {
                    int close = text.IndexOf('*', earliest + 1);
                    if (close > earliest + 1)
                    {
                        AppendFormattedRuns(inlines, text[(earliest + 1)..close], isBold, isItalic: true);
                        idx = close + 1;
                        continue;
                    }
                }
                else if (kind == 4)
                {
                    int labelEnd = text.IndexOf("](", earliest + 1, StringComparison.Ordinal);
                    if (labelEnd > earliest + 1)
                    {
                        int urlEnd = text.IndexOf(')', labelEnd + 2);
                        if (urlEnd > labelEnd + 2)
                        {
                            string linkLabel = text[(earliest + 1)..labelEnd];
                            string rawUrl = text[(labelEnd + 2)..urlEnd].Trim();
                            string resolvedUrl = ResolveChangelogLinkUrl(rawUrl);

                            var hyperlink = new Microsoft.UI.Xaml.Documents.Hyperlink();
                            AppendFormattedRuns(hyperlink.Inlines, linkLabel, isBold, isItalic);
                            hyperlink.Click += (_, _) => OpenUrl(resolvedUrl);
                            inlines.Add(hyperlink);
                            idx = urlEnd + 1;
                            continue;
                        }
                    }
                }

                inlines.Add(MakeRun(text[earliest..(earliest + 1)]));
                idx = earliest + 1;
            }
        }

        RichTextBlock BuildRichLine(string text, double fontSize, bool bold = false)
        {
            var rtb = new RichTextBlock
            {
                FontSize = fontSize,
                LineHeight = fontSize + 8,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
            AppendFormattedRuns(paragraph.Inlines, text, isBold: bold);
            rtb.Blocks.Add(paragraph);
            return rtb;
        }

        var rootStack = new StackPanel { Spacing = 8, Padding = new Thickness(0, 2, 10, 4) };
        bool seenFirstHeading = false;

        using var reader = new StringReader(markdown);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed == "---" || trimmed == "***")
            {
                rootStack.Children.Add(new Border
                {
                    Height = 1,
                    Background = dividerBrush,
                    Margin = new Thickness(0, 4, 0, 4)
                });
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                if (seenFirstHeading)
                {
                    rootStack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = dividerBrush,
                        Margin = new Thickness(0, 6, 0, 2)
                    });
                }
                seenFirstHeading = true;
                rootStack.Children.Add(BuildRichLine(trimmed[3..].Trim(), fontSize: 16, bold: true));
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                seenFirstHeading = true;
                rootStack.Children.Add(BuildRichLine(trimmed[2..].Trim(), fontSize: 18, bold: true));
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                var subHeading = BuildRichLine(trimmed[4..].Trim(), fontSize: 14, bold: true);
                subHeading.Margin = new Thickness(0, 4, 0, 0);
                rootStack.Children.Add(subHeading);
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                int leadingSpaces = rawLine.Length - rawLine.TrimStart(' ').Length;
                int indentLevel = leadingSpaces / 2;

                var bulletGrid = new Grid
                {
                    ColumnSpacing = 8,
                    Margin = new Thickness(indentLevel * 16, 0, 0, 0)
                };
                bulletGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                bulletGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new TextBlock
                {
                    Text = indentLevel > 0 ? "◦" : "•",
                    Foreground = secondaryBrush,
                    FontSize = 13,
                    Margin = new Thickness(2, 1, 0, 0)
                };
                var textBlock = BuildRichLine(trimmed[2..].Trim(), fontSize: 13.5);
                Grid.SetColumn(dot, 0);
                Grid.SetColumn(textBlock, 1);
                bulletGrid.Children.Add(dot);
                bulletGrid.Children.Add(textBlock);
                rootStack.Children.Add(bulletGrid);
                continue;
            }

            rootStack.Children.Add(BuildRichLine(trimmed, fontSize: 13.5));
        }

        return rootStack;
    }

    private async Task ShowUpdateInstallDialogAsync(UpdateReleaseInfo release)
    {
        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        double maxSettingsContentHeight = Math.Max(340.0, GetAdaptiveDialogMaxHeight() - 180.0);
        double settingsPanelHeightCap = _cachedSettingsTabHeight.HasValue
            ? Math.Min(_cachedSettingsTabHeight.Value, maxSettingsContentHeight)
            : Math.Min(700.0, maxSettingsContentHeight);
        double modalContentWidth = Math.Min(612, Math.Max(420, RootGrid.ActualWidth - 96));
        double notesMaxHeight = Math.Max(220.0, settingsPanelHeightCap - 100.0);

        var contentStack = new StackPanel { Spacing = 12, Width = modalContentWidth };

        if (release.AssetSizeBytes > 0)
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = Strings.Format(Strings.UpdateDialogSummaryFormat, FormatByteSize(release.AssetSizeBytes)),
                Style = captionStyle,
                Foreground = secondaryBrush
            });
        }

        string notesText = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? Strings.UpdateDialogNoReleaseNotes
            : release.ReleaseNotes;

        var notesBorder = new Border
        {
            Background = Converters.ThemeBrushHelper.ResolveBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Converters.ThemeBrushHelper.ResolveBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            MaxHeight = notesMaxHeight,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = BuildRenderedChangelogContent(notesText)
            }
        };
        contentStack.Children.Add(notesBorder);

        var releaseLink = new HyperlinkButton
        {
            Content = Strings.UpdateActionViewRelease,
            Padding = new Thickness(0),
            Margin = new Thickness(0, -4, 0, 0)
        };
        releaseLink.Click += (_, _) => OpenUrl(release.HtmlUrl);
        contentStack.Children.Add(releaseLink);

        var progressPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        var progressStatusText = new TextBlock
        {
            Style = captionStyle,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            IsIndeterminate = false
        };
        progressPanel.Children.Add(progressStatusText);
        progressPanel.Children.Add(progressBar);
        contentStack.Children.Add(progressPanel);

        var manualDownloadButton = new Button
        {
            Content = Strings.UpdateActionDownloadManually,
            Margin = new Thickness(0, 0, 0, 10)
        };
        manualDownloadButton.Click += (_, _) => OpenUrl(release.HtmlUrl);

        var errorBar = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsClosable = false,
            IsOpen = false,
            Visibility = Visibility.Collapsed,
            Content = manualDownloadButton
        };
        contentStack.Children.Add(errorBar);

        CancellationTokenSource? downloadCts = null;
        bool isDownloading = false;

        var dialog = CreateAppDialog(
            title: Strings.Format(Strings.UpdateDialogTitleFormat, release.VersionText),
            content: contentStack,
            primaryButtonText: Strings.UpdateDialogInstallNow,
            closeButtonText: Strings.CommonCancel,
            defaultButton: ContentDialogButton.Primary,
            maxWidth: 660.0);

        dialog.CloseButtonClick += (_, _) =>
        {
            downloadCts?.Cancel();
        };

        dialog.PrimaryButtonClick += async (_, clickArgs) =>
        {
            clickArgs.Cancel = true;
            if (isDownloading)
            {
                return;
            }

            isDownloading = true;
            dialog.IsPrimaryButtonEnabled = false;
            errorBar.IsOpen = false;
            errorBar.Visibility = Visibility.Collapsed;
            progressPanel.Visibility = Visibility.Visible;
            progressBar.IsIndeterminate = true;
            progressStatusText.Text = Strings.Format(
                Strings.UpdateDialogDownloadingUnknownFormat,
                release.AssetName ?? release.TagName,
                "0 B");

            downloadCts?.Dispose();
            downloadCts = new CancellationTokenSource();
            CancellationToken token = downloadCts.Token;

            try
            {
                string destinationPath = AppUpdateApplier.GetDownloadFilePath(release);
                var progress = new Progress<UpdateDownloadProgress>(update =>
                {
                    if (update.TotalBytes is > 0)
                    {
                        progressBar.IsIndeterminate = false;
                        progressBar.Value = (update.Fraction ?? 0) * 100.0;
                        progressStatusText.Text = Strings.Format(
                            Strings.UpdateDialogDownloadingFormat,
                            release.AssetName ?? release.TagName,
                            FormatByteSize(update.BytesReceived),
                            FormatByteSize(update.TotalBytes.Value));
                    }
                    else
                    {
                        progressBar.IsIndeterminate = true;
                        progressStatusText.Text = Strings.Format(
                            Strings.UpdateDialogDownloadingUnknownFormat,
                            release.AssetName ?? release.TagName,
                            FormatByteSize(update.BytesReceived));
                    }
                });

                await _updateService.DownloadAndVerifyAssetAsync(
                    release,
                    destinationPath,
                    AppVariantDetector.CurrentVersion,
                    progress,
                    token);

                progressBar.IsIndeterminate = true;
                progressStatusText.Text = Strings.UpdateDialogPreparing;

                PreparedUpdate prepared = await Task.Run(
                    () => AppUpdateApplier.PrepareUpdate(AppVariantDetector.CurrentVariant, destinationPath),
                    token);

                progressStatusText.Text = Strings.UpdateDialogRestarting;

                await FlushPendingEditsBeforeCloseAsync();
                SingleInstanceGuard.Release();
                AppUpdateApplier.LaunchPreparedUpdate(prepared);

                dialog.Hide();
                CloseAllWindowsAndExit();
            }
            catch (OperationCanceledException)
            {
                progressPanel.Visibility = Visibility.Collapsed;
                dialog.PrimaryButtonText = Strings.UpdateDialogInstallNow;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Update", "Failed to download or apply update.", ex);
                progressPanel.Visibility = Visibility.Collapsed;
                errorBar.Message = Strings.Format(Strings.UpdateDialogFailedFormat, ex.Message);
                errorBar.Visibility = Visibility.Visible;
                errorBar.IsOpen = true;
                dialog.PrimaryButtonText = Strings.UpdateActionRetry;
                dialog.IsPrimaryButtonEnabled = true;
            }
            finally
            {
                isDownloading = false;
            }
        };

        await ShowDialogWithScrimAsync(dialog, dismissOnOutsideClick: false);
        downloadCts?.Dispose();
    }

    private void CloseAllWindowsAndExit()
    {
        try { _compareWindow?.Close(); } catch { }
        try { _photoFinderWindow?.Close(); } catch { }
        try { _hostWindow?.Close(); } catch { }
        try { Application.Current.Exit(); } catch { }
    }

    private static string ResolveChangelogLinkUrl(string rawUrl)
    {
        if (rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return rawUrl;
        }

        string relative = rawUrl.TrimStart('/');
        if (relative.StartsWith("./", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        return $"https://github.com/{AppUpdateService.DefaultRepositoryOwner}/{AppUpdateService.DefaultRepositoryName}/blob/main/{relative}";
    }

    private static string GetVariantDisplayName(AppDistributionVariant variant)
    {
        return variant switch
        {
            AppDistributionVariant.Setup => Strings.UpdateVariantSetup,
            AppDistributionVariant.Portable => Strings.UpdateVariantPortable,
            AppDistributionVariant.Lite => Strings.UpdateVariantLite,
            _ => string.Empty
        };
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }
}
