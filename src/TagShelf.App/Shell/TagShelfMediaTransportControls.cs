using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Media.Playback;

namespace TagShelf.App.Shell;

/// <summary>
/// Customizes a native <see cref="MediaTransportControls"/> instance's playback-rate flyout with
/// 0.25×, 0.5×, 1×, 1.25×, 1.5×, 1.75×, 2× presets, persists the chosen speed across videos,
/// and drives a deterministic auto-hide timer so the transport bar never flashes away immediately
/// when playback starts.
/// </summary>
public static class VideoPlaybackSpeedHelper
{
    private static readonly (double Rate, string Label)[] SpeedPresets =
    [
        (0.25, "0.25×"),
        (0.5, "0.5×"),
        (1.0, "1×"),
        (1.25, "1.25×"),
        (1.5, "1.5×"),
        (1.75, "1.75×"),
        (2.0, "2×")
    ];

    private static readonly TimeSpan AutoHideDelay = TimeSpan.FromSeconds(3.5);
    private static readonly FontFamily SpeedLabelFontFamily = new("Segoe UI Variable Text, Segoe UI");
    private static readonly List<Action> SpeedDisplayUpdaters = [];

    public static double CurrentPlaybackRate { get; set; } = 1.0;

    private static string FormatSpeedLabel(double rate)
    {
        foreach (var (presetRate, label) in SpeedPresets)
        {
            if (Math.Abs(presetRate - rate) < 0.01) return label;
        }
        return $"{rate:0.##}×";
    }

    private static void NotifySpeedDisplayChanged()
    {
        foreach (var update in SpeedDisplayUpdaters)
        {
            update();
        }
    }

    public static void Attach(MediaTransportControls controls, MediaPlayerElement hostPlayer)
    {
        controls.ShowAndHideAutomatically = false;

        MenuFlyout? customFlyout = null;
        var rateItems = new List<(double Rate, ToggleMenuFlyoutItem Item)>(SpeedPresets.Length);
        AppBarButton? hookedButton = null;
        long flyoutCallbackToken = 0;

        var speedIcon = new FontIcon
        {
            FontFamily = SpeedLabelFontFamily,
            FontSize = controls.IsCompact ? 11 : 12,
            FontWeight = FontWeights.SemiBold,
            Glyph = FormatSpeedLabel(CurrentPlaybackRate)
        };

        void UpdateSpeedBadge()
        {
            string label = FormatSpeedLabel(CurrentPlaybackRate);
            speedIcon.Glyph = label;
            if (hookedButton is not null)
            {
                if (!ReferenceEquals(hookedButton.Icon, speedIcon))
                {
                    hookedButton.Icon = speedIcon;
                }
                ToolTipService.SetToolTip(hookedButton, $"Playback speed ({label})");
            }
        }

        SpeedDisplayUpdaters.Add(UpdateSpeedBadge);

        FrameworkElement? controlPanelGrid = null;
        MediaPlayer? hookedPlayer = null;
        bool isPointerOverBar = false;
        bool isFlyoutOpen = false;
        Point? lastPointerPosition = null;

        var hideTimer = controls.DispatcherQueue.CreateTimer();
        hideTimer.Interval = AutoHideDelay;
        hideTimer.IsRepeating = false;

        bool ShouldAutoHide()
        {
            if (hostPlayer.Visibility != Visibility.Visible || isPointerOverBar || isFlyoutOpen)
            {
                return false;
            }
            if (controls.XamlRoot is { } xamlRoot)
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
                {
                    if (popup.IsLightDismissEnabled) return false;
                }
            }
            var state = hostPlayer.MediaPlayer?.PlaybackSession?.PlaybackState;
            return state == MediaPlaybackState.Playing;
        }

        void ShowControlsAndResetTimer()
        {
            controls.Show();
            hideTimer.Stop();
            if (ShouldAutoHide())
            {
                hideTimer.Start();
            }
        }

        hideTimer.Tick += (_, _) =>
        {
            if (ShouldAutoHide())
            {
                controls.Hide();
            }
        };

        void HookControlPanelGrid()
        {
            if (controlPanelGrid is not null) return;
            var panel = FindDescendantByName<FrameworkElement>(controls, "ControlPanelGrid");
            if (panel is null) return;

            controlPanelGrid = panel;
            panel.PointerEntered += (_, _) =>
            {
                isPointerOverBar = true;
                hideTimer.Stop();
                controls.Show();
            };
            panel.PointerExited += (_, _) =>
            {
                isPointerOverBar = false;
                if (ShouldAutoHide())
                {
                    hideTimer.Stop();
                    hideTimer.Start();
                }
            };
        }

        void HookMediaPlayer()
        {
            var player = hostPlayer.MediaPlayer;
            if (player is null || ReferenceEquals(player, hookedPlayer)) return;
            hookedPlayer = player;
            player.PlaybackSession.PlaybackStateChanged += (session, _) =>
            {
                var state = session.PlaybackState;
                controls.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(hostPlayer.MediaPlayer, player)) return;
                    if (state == MediaPlaybackState.Playing)
                    {
                        ShowControlsAndResetTimer();
                    }
                    else
                    {
                        hideTimer.Stop();
                        controls.Show();
                    }
                });
            };
        }

        void EnsureCustomFlyout()
        {
            HookControlPanelGrid();

            var button = hookedButton ?? FindDescendantByName<AppBarButton>(controls, "PlaybackRateButton");
            if (button is null) return;

            if (!ReferenceEquals(button, hookedButton))
            {
                if (hookedButton is not null && flyoutCallbackToken != 0)
                {
                    hookedButton.UnregisterPropertyChangedCallback(Button.FlyoutProperty, flyoutCallbackToken);
                }
                hookedButton = button;
                flyoutCallbackToken = button.RegisterPropertyChangedCallback(
                    Button.FlyoutProperty,
                    (_, _) => EnsureCustomFlyout());
            }

            if (customFlyout is null)
            {
                var flyout = new MenuFlyout();
                rateItems.Clear();

                foreach (var (rate, label) in SpeedPresets)
                {
                    double capturedRate = rate;
                    var menuItem = new ToggleMenuFlyoutItem { Text = label };
                    menuItem.Click += (_, _) =>
                    {
                        CurrentPlaybackRate = capturedRate;
                        ApplyPlaybackRate(hostPlayer.MediaPlayer);
                        NotifySpeedDisplayChanged();
                    };
                    flyout.Items.Add(menuItem);
                    rateItems.Add((rate, menuItem));
                }

                flyout.Opening += (_, _) =>
                {
                    isFlyoutOpen = true;
                    hideTimer.Stop();
                    controls.Show();
                    double activeRate = hostPlayer.MediaPlayer?.PlaybackSession?.PlaybackRate ?? CurrentPlaybackRate;
                    foreach (var (rate, menuItem) in rateItems)
                    {
                        menuItem.IsChecked = Math.Abs(activeRate - rate) < 0.01;
                    }
                };

                flyout.Closed += (_, _) =>
                {
                    isFlyoutOpen = false;
                    if (ShouldAutoHide())
                    {
                        hideTimer.Stop();
                        hideTimer.Start();
                    }
                };

                customFlyout = flyout;
            }

            if (!ReferenceEquals(button.Flyout, customFlyout))
            {
                button.Flyout = customFlyout;
            }

            UpdateSpeedBadge();
        }

        hostPlayer.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) =>
        {
            var position = args.GetCurrentPoint(hostPlayer).Position;
            if (lastPointerPosition is { } previous &&
                Math.Abs(position.X - previous.X) < 2.0 &&
                Math.Abs(position.Y - previous.Y) < 2.0)
            {
                return;
            }
            lastPointerPosition = position;

            if (controlPanelGrid is null && hostPlayer.ActualHeight > 0)
            {
                isPointerOverBar = position.Y >= hostPlayer.ActualHeight - 96;
            }

            ShowControlsAndResetTimer();
        }), handledEventsToo: true);

        hostPlayer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            ShowControlsAndResetTimer();
        }), handledEventsToo: true);

        hostPlayer.PointerExited += (_, _) =>
        {
            isPointerOverBar = false;
            lastPointerPosition = null;
            if (ShouldAutoHide())
            {
                hideTimer.Stop();
                hideTimer.Start();
            }
        };

        hostPlayer.RegisterPropertyChangedCallback(MediaPlayerElement.SourceProperty, (_, _) =>
        {
            HookMediaPlayer();
            if (hostPlayer.Source is not null)
            {
                ShowControlsAndResetTimer();
            }
            else
            {
                hideTimer.Stop();
            }
        });

        hostPlayer.RegisterPropertyChangedCallback(MediaPlayerElement.MediaPlayerProperty, (_, _) =>
        {
            HookMediaPlayer();
        });

        controls.Loaded += (_, _) =>
        {
            EnsureCustomFlyout();
            HookMediaPlayer();
        };
        controls.LayoutUpdated += (_, _) =>
        {
            if (hookedButton is null || controlPanelGrid is null)
            {
                EnsureCustomFlyout();
            }
        };
    }

    public static void ApplyPlaybackRate(MediaPlayer? player)
    {
        if (player is null) return;
        try
        {
            player.PlaybackSession.PlaybackRate = CurrentPlaybackRate;
        }
        catch
        {
            // MediaPlayer pipeline may not be ready yet; MediaOpened re-applies.
        }
    }

    private static T? FindDescendantByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
            {
                return match;
            }
            var nested = FindDescendantByName<T>(child, name);
            if (nested is not null) return nested;
        }
        return null;
    }
}
