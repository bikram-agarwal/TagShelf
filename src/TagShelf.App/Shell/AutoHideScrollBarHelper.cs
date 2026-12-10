using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TagShelf.App.Shell;

/// <summary>
/// Smoothly fades scrollbars in on scroll/hover and fades them out over 400ms after 2.5 seconds of inactivity
/// using WinUI 3 Composition ScalarTransition on each ScrollViewer's internal ScrollBars.
/// </summary>
public static class AutoHideScrollBarHelper
{
    private static readonly HashSet<ScrollViewer> AttachedViewers = [];

    public static void AttachRecursive(DependencyObject root, DispatcherQueue dispatcher)
    {
        if (root is ScrollViewer viewer)
        {
            Attach(viewer, dispatcher);
        }

        int childCount = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < childCount; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            AttachRecursive(child, dispatcher);
        }
    }

    public static void Attach(ScrollViewer viewer, DispatcherQueue dispatcher)
    {
        if (!AttachedViewers.Add(viewer)) return;

        var scrollBars = new List<ScrollBar>();
        bool pointerOverBar = false;

        var hideTimer = dispatcher.CreateTimer();
        hideTimer.Interval = TimeSpan.FromSeconds(1.2);
        hideTimer.IsRepeating = false;
        hideTimer.Tick += (_, _) =>
        {
            if (pointerOverBar) return;
            EnsureScrollBarsDiscovered();
            foreach (var bar in scrollBars)
            {
                bar.Opacity = 0.0;
            }
        };

        bool CanScroll(ScrollBar bar) =>
            bar.Orientation == Orientation.Vertical
                ? viewer.ScrollableHeight > 0.5
                : viewer.ScrollableWidth > 0.5;

        void EnsureScrollBarsDiscovered()
        {
            if (scrollBars.Count > 0) return;
            FindScrollBars(viewer, scrollBars);
            foreach (var bar in scrollBars)
            {
                bar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(400) };
                bar.PointerEntered += (_, _) =>
                {
                    if (!CanScroll(bar)) return;
                    pointerOverBar = true;
                    hideTimer.Stop();
                    bar.Opacity = 1.0;
                };
                bar.PointerExited += (_, _) =>
                {
                    pointerOverBar = false;
                    hideTimer.Stop();
                    hideTimer.Start();
                };
            }
        }

        long lastTimerResetTicks = 0;

        void ShowAndResetTimer(bool isIntermediateScroll)
        {
            EnsureScrollBarsDiscovered();
            bool anyVisible = false;
            foreach (var bar in scrollBars)
            {
                double targetOpacity = CanScroll(bar) ? 1.0 : 0.0;
                if (targetOpacity > 0.5) anyVisible = true;
                if (Math.Abs(bar.Opacity - targetOpacity) > 0.01)
                {
                    bar.Opacity = targetOpacity;
                }
            }

            long nowTicks = Environment.TickCount64;
            if (isIntermediateScroll && hideTimer.IsRunning && nowTicks - lastTimerResetTicks < 250)
            {
                return;
            }

            lastTimerResetTicks = nowTicks;
            hideTimer.Stop();
            if (anyVisible)
            {
                hideTimer.Start();
            }
        }

        viewer.ViewChanged += (_, args) => ShowAndResetTimer(args.IsIntermediate);
        viewer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => ShowAndResetTimer(isIntermediateScroll: true)), handledEventsToo: true);
        viewer.Unloaded += (_, _) =>
        {
            hideTimer.Stop();
            AttachedViewers.Remove(viewer);
        };

        // Fade out gently after initial load idle
        hideTimer.Start();
    }

    private static void FindScrollBars(DependencyObject parent, List<ScrollBar> results)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollBar bar)
            {
                results.Add(bar);
            }
            else if (child is not ScrollViewer) // Don't steal bars belonging to nested ScrollViewers
            {
                FindScrollBars(child, results);
            }
        }
    }
}
