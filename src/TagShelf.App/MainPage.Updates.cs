using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Services;
using Windows.Services.Store;

namespace TagShelf.App;

public sealed partial class MainPage
{
    private readonly AppUpdateService _updateService = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _periodicUpdateTimer;
    private UpdateCheckResult? _lastUpdateCheckResult;
    private IReadOnlyList<StorePackageUpdate>? _pendingStoreUpdates;
    private string? _lastStoreUpdateError;
    private bool _storeUpdateCompleted;
    private bool _storeUpdateBannerDismissedThisSession;
    private bool _isInstallingStoreUpdate;
    private bool _lastUpdateCheckWasManual;
    private bool _isCheckingForUpdates;
    private event Action? _updateStateChanged;

    private static readonly TimeSpan PeriodicUpdateCheckInterval = TimeSpan.FromHours(12);

    private bool HasPendingStoreUpdate => _pendingStoreUpdates is { Count: > 0 } && !_storeUpdateCompleted;

    private bool HasAvailableUpdate => AppVariantDetector.IsStoreBuild
        ? HasPendingStoreUpdate
        : _lastUpdateCheckResult is { Status: UpdateCheckStatus.UpdateAvailable, Release: not null };

    private static Window? GetMainWindow() => (Application.Current as App)?.MainWindow;

    private void TriggerStartupUpdateCheckIfDue()
    {
        InitializeUpdateBannerShadow();
        if (AppVariantDetector.IsSelfUpdateSupported)
        {
            _ = Task.Run(AppUpdateApplier.CleanupPreviousUpdateArtifacts);
        }

        if (!AppVariantDetector.IsUpdateCheckSupported)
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
        if (AppVariantDetector.IsStoreBuild)
        {
            await RunStoreUpdateCheckAsync(isManual);
            return;
        }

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

    private async Task RunStoreUpdateCheckAsync(bool isManual)
    {
        if (_isCheckingForUpdates || _isInstallingStoreUpdate)
        {
            return;
        }

        _isCheckingForUpdates = true;
        _lastUpdateCheckWasManual = isManual;
        _lastStoreUpdateError = null;
        NotifyUpdateStateChanged();

        try
        {
            StoreUpdateCheckResult result = await StoreUpdateService.CheckForUpdatesAsync(GetMainWindow());
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                _lastStoreUpdateError = result.ErrorMessage;
                DiagnosticLog.Warn("Update", $"Microsoft Store update check failed: {result.ErrorMessage}");
            }
            else
            {
                _pendingStoreUpdates = result.HasUpdate ? result.Updates : Array.Empty<StorePackageUpdate>();
                if (result.HasUpdate)
                {
                    _storeUpdateCompleted = false;
                }
                ViewModel.Settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.ToString("O");
                ViewModel.PersistCurrentSettings();
            }

            UpdateHomeScreenUpdateIndicator(isManual);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Update", "Unexpected error while checking Microsoft Store updates.", ex);
            _lastStoreUpdateError = ex.Message;
        }
        finally
        {
            _isCheckingForUpdates = false;
            NotifyUpdateStateChanged();
        }
    }

    private async Task InstallStoreUpdateAsync()
    {
        if (_isInstallingStoreUpdate || _pendingStoreUpdates is not { Count: > 0 } updates)
        {
            return;
        }

        _isInstallingStoreUpdate = true;
        _lastStoreUpdateError = null;
        UpdateAvailableInfoBar.IsOpen = false;
        NotifyUpdateStateChanged();

        try
        {
            StorePackageUpdateState state = await StoreUpdateService.RequestDownloadAndInstallAsync(
                GetMainWindow(),
                updates);
            switch (state)
            {
                case StorePackageUpdateState.Completed:
                    _storeUpdateCompleted = true;
                    _pendingStoreUpdates = Array.Empty<StorePackageUpdate>();
                    SettingsUpdateBadge.Visibility = Visibility.Collapsed;
                    break;
                case StorePackageUpdateState.Canceled:
                    break;
                default:
                    _lastStoreUpdateError = state.ToString();
                    DiagnosticLog.Warn("Update", $"Microsoft Store update ended with state: {state}");
                    break;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Update", "Failed to install Microsoft Store update.", ex);
            _lastStoreUpdateError = ex.Message;
        }
        finally
        {
            _isInstallingStoreUpdate = false;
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
        if (AppVariantDetector.IsStoreBuild)
        {
            if (HasPendingStoreUpdate)
            {
                SettingsUpdateBadge.Visibility = Visibility.Visible;
                if (!isManual && !_storeUpdateBannerDismissedThisSession)
                {
                    UpdateAvailableInfoBar.Title = Strings.UpdateAvailableStoreTitle;
                    UpdateAvailableInfoBar.Message = string.Empty;
                    UpdateAvailableInfoBar.IsOpen = true;
                }
            }
            else
            {
                SettingsUpdateBadge.Visibility = Visibility.Collapsed;
                UpdateAvailableInfoBar.IsOpen = false;
            }
            return;
        }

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
                UpdateAvailableInfoBar.Message = string.Empty;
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
        if (AppVariantDetector.IsStoreBuild)
        {
            await InstallStoreUpdateAsync();
            return;
        }

        if (_lastUpdateCheckResult?.Release is not { } release)
        {
            return;
        }

        UpdateAvailableInfoBar.IsOpen = false;
        await ShowUpdateInstallDialogAsync(release);
    }

    private void UpdateBannerViewRelease_Click(object sender, RoutedEventArgs args)
    {
        if (AppVariantDetector.IsStoreBuild)
        {
            OpenUrl(StoreUpdateService.StoreProductUrl);
            return;
        }

        string url = _lastUpdateCheckResult?.Release?.HtmlUrl ?? AppUpdateService.ReleasesPageUrl;
        OpenUrl(url);
    }

    private void UpdateBanner_CloseButtonClick(InfoBar sender, object args)
    {
        if (AppVariantDetector.IsStoreBuild)
        {
            _storeUpdateBannerDismissedThisSession = true;
            return;
        }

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
        if (!AppVariantDetector.IsUpdateCheckSupported)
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
            Text = AppVariantDetector.IsStoreBuild
                ? Strings.UpdateAutoCheckStoreSubtitle
                : Strings.UpdateAutoCheckSubtitle,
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
        updateNowButton.Click += async (_, _) =>
        {
            if (AppVariantDetector.IsStoreBuild)
            {
                await InstallStoreUpdateAsync();
                return;
            }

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
            if (AppVariantDetector.IsStoreBuild)
            {
                bool isBusy = _isCheckingForUpdates || _isInstallingStoreUpdate;
                checkingRing.IsActive = isBusy;
                checkingRing.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
                checkButton.IsEnabled = !isBusy;
                refreshIconButton.IsEnabled = !isBusy;
                updateNowButton.IsEnabled = !isBusy;
                versionPillButton.Visibility = Visibility.Collapsed;

                if (_isInstallingStoreUpdate)
                {
                    statusText.Text = Strings.UpdateStoreInstallingStatus;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(statusText, null);
                    checkButton.Visibility = Visibility.Collapsed;
                    updateNowButton.Visibility = Visibility.Visible;
                    refreshIconButton.Visibility = Visibility.Collapsed;
                    return;
                }

                if (_isCheckingForUpdates)
                {
                    statusText.Text = Strings.UpdateCheckingStatus;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(statusText, null);
                    checkButton.Visibility = HasPendingStoreUpdate ? Visibility.Collapsed : Visibility.Visible;
                    updateNowButton.Visibility = HasPendingStoreUpdate ? Visibility.Visible : Visibility.Collapsed;
                    refreshIconButton.Visibility = HasPendingStoreUpdate ? Visibility.Visible : Visibility.Collapsed;
                    return;
                }

                if (_storeUpdateCompleted)
                {
                    statusText.Text = Strings.UpdateStoreCompletedStatus;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(statusText, null);
                    checkButton.Visibility = Visibility.Collapsed;
                    updateNowButton.Visibility = Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Collapsed;
                    return;
                }

                if (HasPendingStoreUpdate)
                {
                    statusText.Text = Strings.UpdateStoreAvailableStatus;
                    statusText.Foreground = secondaryBrush;
                    ToolTipService.SetToolTip(statusText, null);
                    checkButton.Visibility = Visibility.Collapsed;
                    updateNowButton.Visibility = Visibility.Visible;
                    refreshIconButton.Visibility = Visibility.Visible;
                    return;
                }

                if (!string.IsNullOrWhiteSpace(_lastStoreUpdateError) && _lastUpdateCheckWasManual)
                {
                    string errorDetail = Strings.Format(Strings.UpdateCheckFailedMessageFormat, _lastStoreUpdateError);
                    statusText.Text = errorDetail;
                    statusText.Foreground = Converters.ThemeBrushHelper.ResolveBrush("SystemFillColorCriticalBrush");
                    ToolTipService.SetToolTip(statusText, errorDetail);
                    checkButton.Visibility = Visibility.Visible;
                    updateNowButton.Visibility = Visibility.Collapsed;
                    refreshIconButton.Visibility = Visibility.Collapsed;
                    return;
                }

                statusText.Text = Strings.UpdateFooterUpToDate;
                statusText.Foreground = secondaryBrush;
                ToolTipService.SetToolTip(statusText, null);
                checkButton.Visibility = Visibility.Visible;
                updateNowButton.Visibility = Visibility.Collapsed;
                refreshIconButton.Visibility = Visibility.Collapsed;
                return;
            }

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

    private (UIElement View, Action EnsureLoaded) BuildInlineChangelogView()
    {
        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");
        var captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        var container = new Grid();
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top Fluent subpage header: "Changelog" title + "View on GitHub"
        var headerGrid = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 10) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = Strings.UpdateChangelogDialogTitle,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            FontSize = 18,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 0);
        headerGrid.Children.Add(titleText);

        var headerGithubButton = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding = new Thickness(8, 5, 8, 5),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = Strings.UpdateChangelogViewOnGitHub, Style = captionStyle, VerticalAlignment = VerticalAlignment.Center },
                    new FontIcon { Glyph = "\uE8A7", FontSize = 11 }
                }
            }
        };
        headerGithubButton.Click += (_, _) => OpenUrl(AppUpdateService.RemoteChangelogPageUrl);
        Grid.SetColumn(headerGithubButton, 1);
        headerGrid.Children.Add(headerGithubButton);

        Grid.SetRow(headerGrid, 0);
        container.Children.Add(headerGrid);

        var headerDivider = new Border
        {
            Height = 1,
            Background = dividerBrush,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(headerDivider, 1);
        container.Children.Add(headerDivider);

        var contentHost = new Grid();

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
            VerticalAlignment = VerticalAlignment.Top,
            Content = errorActions
        };

        contentHost.Children.Add(loadingPanel);
        contentHost.Children.Add(changelogScroll);
        contentHost.Children.Add(errorBar);

        Grid.SetRow(contentHost, 2);
        container.Children.Add(contentHost);

        CancellationTokenSource? fetchCts = null;
        bool hasLoaded = false;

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
                    hasLoaded = true;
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
                // View was unloaded or retry triggered.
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
        container.Unloaded += (_, _) =>
        {
            fetchCts?.Cancel();
            fetchCts?.Dispose();
            fetchCts = null;
        };

        void EnsureLoaded()
        {
            if (!hasLoaded)
            {
                _ = LoadChangelogAsync();
            }
        }

        return (container, EnsureLoaded);
    }

    private static Microsoft.UI.Xaml.Media.Animation.Storyboard AnimateAboutSubpageTransition(
        UIElement outgoing,
        UIElement incoming,
        bool forward)
    {
        double outgoingTargetX = forward ? -24.0 : 24.0;
        double incomingStartX = forward ? 28.0 : -28.0;

        if (outgoing.RenderTransform is not TranslateTransform outgoingTransform)
        {
            outgoingTransform = new TranslateTransform();
            outgoing.RenderTransform = outgoingTransform;
        }
        if (incoming.RenderTransform is not TranslateTransform incomingTransform)
        {
            incomingTransform = new TranslateTransform();
            incoming.RenderTransform = incomingTransform;
        }

        outgoing.IsHitTestVisible = false;
        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0.0;
        incoming.IsHitTestVisible = true;
        incomingTransform.X = incomingStartX;

        var easeOut = new Microsoft.UI.Xaml.Media.Animation.CubicEase
        {
            EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
        };

        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

        var outOpacity = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(140)),
            EasingFunction = easeOut
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(outOpacity, outgoing);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(outOpacity, "Opacity");
        storyboard.Children.Add(outOpacity);

        var outSlide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = outgoingTargetX,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = easeOut
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(outSlide, outgoingTransform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(outSlide, "X");
        storyboard.Children.Add(outSlide);

        var inOpacity = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            BeginTime = TimeSpan.FromMilliseconds(40),
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = easeOut
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(inOpacity, incoming);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(inOpacity, "Opacity");
        storyboard.Children.Add(inOpacity);

        var inSlide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = incomingStartX,
            To = 0.0,
            BeginTime = TimeSpan.FromMilliseconds(40),
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = easeOut
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(inSlide, incomingTransform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(inSlide, "X");
        storyboard.Children.Add(inSlide);

        storyboard.Completed += (_, _) =>
        {
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1.0;
            outgoingTransform.X = 0.0;
        };
        storyboard.Begin();
        return storyboard;
    }

    private UIElement BuildRenderedChangelogContent(string markdown)
    {
        var secondaryBrush = Converters.ThemeBrushHelper.ResolveBrush("TextFillColorSecondaryBrush");
        var dividerBrush = Converters.ThemeBrushHelper.ResolveBrush("DividerStrokeColorDefaultBrush");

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
            MarkdownTextHelper.AppendFormattedInlines(
                paragraph.Inlines,
                text,
                isBold: bold,
                codeFontSize: 12,
                resolveLinkUrl: ResolveChangelogLinkUrl,
                onOpenLink: OpenUrl);
            rtb.Blocks.Add(paragraph);
            return rtb;
        }

        var rootStack = new StackPanel { Spacing = 8, Padding = new Thickness(0, 2, 10, 4) };
        bool seenFirstHeading = false;
        bool lastAddedDivider = false;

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
                if (rootStack.Children.Count > 0 && !lastAddedDivider)
                {
                    rootStack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = dividerBrush,
                        Margin = new Thickness(0, 6, 0, 2)
                    });
                    lastAddedDivider = true;
                }
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                // Non-top H2 without an explicit `---` divider right before it gets a divider automatically.
                if (seenFirstHeading && !lastAddedDivider)
                {
                    rootStack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = dividerBrush,
                        Margin = new Thickness(0, 6, 0, 2)
                    });
                }
                seenFirstHeading = true;
                lastAddedDivider = false;
                rootStack.Children.Add(BuildRichLine(trimmed[3..].Trim(), fontSize: 16, bold: true));
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                seenFirstHeading = true;
                lastAddedDivider = false;
                rootStack.Children.Add(BuildRichLine(trimmed[2..].Trim(), fontSize: 18, bold: true));
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                lastAddedDivider = false;
                var subHeading = BuildRichLine(trimmed[4..].Trim(), fontSize: 14, bold: true);
                subHeading.Margin = new Thickness(0, 4, 0, 0);
                rootStack.Children.Add(subHeading);
                continue;
            }

            lastAddedDivider = false;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                int leadingSpaces = rawLine.Length - rawLine.TrimStart(' ').Length;
                int indentLevel = leadingSpaces / 2;

                var bulletGrid = new Grid
                {
                    ColumnSpacing = 8,
                    Margin = new Thickness(8 + indentLevel * 16, 0, 0, 0)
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
