using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BoviID.Windows;

public static class InterfaceMotion
{
    private static readonly ConditionalWeakTable<ScrollViewer, SmoothWheel> Wheels = new();
    public static readonly DependencyProperty ReducedProperty = DependencyProperty.RegisterAttached(
        "Reduced", typeof(bool), typeof(InterfaceMotion),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetReduced(DependencyObject target) => (bool)target.GetValue(ReducedProperty);
    public static void SetReduced(DependencyObject target, bool value) => target.SetValue(ReducedProperty, value);

    internal static bool Allows(DependencyObject target) => !GetReduced(target) && SystemParameters.ClientAreaAnimation;

    public static readonly DependencyProperty FeedbackProperty = DependencyProperty.RegisterAttached(
        "Feedback", typeof(double), typeof(InterfaceMotion), new PropertyMetadata(0d, OnFeedbackChanged));

    public static double GetFeedback(DependencyObject target) => (double)target.GetValue(FeedbackProperty);
    public static void SetFeedback(DependencyObject target, double value) => target.SetValue(FeedbackProperty, value);

    private static void OnFeedbackChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not UIElement overlay)
            return;

        var from = overlay.Opacity;
        var to = (double)args.NewValue;
        overlay.SetCurrentValue(UIElement.OpacityProperty, to);
        var duration = to > .1 ? 90 : 145;
        var effect = Allows(overlay) && Math.Abs(from - to) > .001 ? Ui.Ease(from, to, duration) : null;
        overlay.BeginAnimation(UIElement.OpacityProperty, effect, HandoffBehavior.SnapshotAndReplace);
    }

    internal static void Enter(FrameworkElement element, double travel = 5, int duration = 165)
    {
        Ui.FadeIn(element, .88, duration);
        var offset = new TranslateTransform();
        element.RenderTransform = offset;
        offset.BeginAnimation(TranslateTransform.YProperty, Ui.Ease(travel, 0, duration));
    }

    internal static ScrollViewer Smooth(ScrollViewer viewer)
    {
        _ = Wheels.GetValue(viewer, control => new SmoothWheel(control));
        return viewer;
    }

    internal static void ForwardWheel(ScrollViewer viewer, MouseWheelEventArgs args)
    {
        if (!Wheels.GetValue(viewer, control => new SmoothWheel(control)).TryScroll(args))
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset - args.Delta * .65);
        args.Handled = true;
    }

    private sealed class SmoothWheel
    {
        private readonly ScrollViewer viewer;
        private double start;
        private double target;
        private long since;
        private bool active;

        public SmoothWheel(ScrollViewer viewer)
        {
            this.viewer = viewer;
            viewer.PreviewMouseWheel += OnWheel;
            viewer.PreviewMouseDown += (_, _) => Stop();
            viewer.PreviewKeyDown += (_, _) => Stop();
            viewer.Unloaded += (_, _) => Stop();
        }

        private void OnWheel(object sender, MouseWheelEventArgs args)
        {
            // Вложенная таблица или поле ввода получает колесо раньше внешней страницы.
            if (!ReferenceEquals(NearestViewer(args.OriginalSource as DependencyObject), viewer))
                return;
            if (TryScroll(args))
            {
                args.Handled = true;
                return;
            }
            var parent = NearestViewer(VisualTreeHelper.GetParent(viewer));
            if (parent is not null && Wheels.TryGetValue(parent, out var outer) &&
                (args.Delta > 0 ? viewer.VerticalOffset <= 0 : viewer.VerticalOffset >= viewer.ScrollableHeight) &&
                outer.TryScroll(args))
                args.Handled = true;
        }

        public bool TryScroll(MouseWheelEventArgs args)
        {
            if (!Allows(viewer) || args.Delta == 0 || args.Delta % Mouse.MouseWheelDeltaForOneLine != 0 ||
                Keyboard.Modifiers != ModifierKeys.None || SystemParameters.WheelScrollLines == 0)
                return false;
            var step = SystemParameters.WheelScrollLines < 0
                ? viewer.ViewportHeight * .85
                : 26 * SystemParameters.WheelScrollLines;
            var origin = active ? target : viewer.VerticalOffset;
            var next = Math.Clamp(origin - step * args.Delta / Mouse.MouseWheelDeltaForOneLine, 0, viewer.ScrollableHeight);
            if (Math.Abs(origin - next) < .5)
                return false;

            start = viewer.VerticalOffset;
            target = next;
            since = Stopwatch.GetTimestamp();
            if (!active)
            {
                active = true;
                CompositionTarget.Rendering += Render;
            }
            return true;
        }

        private static ScrollViewer? NearestViewer(DependencyObject? item)
        {
            while (item is not null)
            {
                if (item is ScrollViewer scroll)
                    return scroll;
                item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item);
            }

            return null;
        }

        private void Render(object? sender, EventArgs args)
        {
            var progress = Math.Min(1, Stopwatch.GetElapsedTime(since).TotalMilliseconds / 145);
            var eased = 1 - Math.Pow(1 - progress, 3);
            var destination = Math.Min(target, viewer.ScrollableHeight);
            viewer.ScrollToVerticalOffset(start + (destination - start) * eased);
            if (progress >= 1 || !Allows(viewer))
                Stop();
        }

        private void Stop()
        {
            if (!active)
                return;
            active = false;
            CompositionTarget.Rendering -= Render;
        }
    }
}

internal sealed class MotionGrid : DataGrid
{
    private readonly HashSet<int> revealedRows = [];

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("DG_ScrollViewer") is ScrollViewer viewer)
            InterfaceMotion.Smooth(viewer);
    }

    protected override void OnItemsSourceChanged(IEnumerable oldValue, IEnumerable newValue)
    {
        revealedRows.Clear();
        base.OnItemsSourceChanged(oldValue, newValue);
    }

    protected override void OnLoadingRow(DataGridRowEventArgs args)
    {
        base.OnLoadingRow(args);
        var index = args.Row.GetIndex();
        // Recycling дальше работает без анимации на каждом шаге прокрутки.
        if (index is >= 0 and < 10 && InterfaceMotion.Allows(this) && revealedRows.Add(index))
            Ui.FadeIn(args.Row, .42, 150 + index * 6);
    }

    protected override void OnUnloadingRow(DataGridRowEventArgs args)
    {
        args.Row.BeginAnimation(OpacityProperty, null);
        base.OnUnloadingRow(args);
    }
}
