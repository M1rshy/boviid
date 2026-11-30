using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BoviID.Core;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private FrameworkElement BuildMilkPlot(
        IReadOnlyList<MilkPoint> initialPoints, int currentDays, Action<int> saveDays, bool columns = false)
    {
        const string unitsLabel = "Контрольные дойки, кг";
        var body = new DockPanel();
        var filters = new DockPanel { Margin = new Thickness(0, 1, 0, 0) };
        var periods = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var units = Ui.Text(unitsLabel, 12, "Muted");
        units.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(units, AutomationLiveSetting.Polite);

        var chart = new MilkChart(initialPoints, columns, Animate);
        Ui.Label(chart, "Удой по дням, килограммы");
        var empty = Ui.Text("В журнале пока нет данных об удое.", 13, "Muted");
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Center;

        var buttons = new Dictionary<int, Button>();
        var requestedDays = currentDays;
        var latestRequest = 0;
        var generation = pageGeneration;
        var db = database;
        var user = User;
        foreach (int days in new[] { 7, 14, 30 })
        {
            var period = Ui.Button($"{days} дн.", async (_, _) => await ChangePeriod(days),
                style: currentDays == days ? "SelectedButton" : "QuietButton");
            period.Padding = new Thickness(8, 5, 8, 5);
            period.MinHeight = 34;
            periods.Children.Add(period);
            buttons.Add(days, period);
        }

        var periodControl = new Border { Child = periods, CornerRadius = new CornerRadius(13), Padding = new Thickness(3) };
        periodControl.SetResourceReference(Border.BackgroundProperty, "Soft");
        DockPanel.SetDock(periodControl, Dock.Right);
        filters.Children.Add(periodControl);
        filters.Children.Add(units);
        DockPanel.SetDock(filters, Dock.Top);
        body.Children.Add(filters);

        var plot = new Grid { Height = columns ? 132 : 180, Margin = new Thickness(0, 6, 0, 0) };
        plot.Children.Add(chart);
        plot.Children.Add(empty);
        body.Children.Add(plot);
        ShowPlotState(initialPoints);
        return body;

        void ShowPlotState(IReadOnlyList<MilkPoint> points)
        {
            var hasData = points.Any(point => point.Value.HasValue);
            chart.Visibility = hasData ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = hasData ? Visibility.Collapsed : Visibility.Visible;
        }

        async Task ChangePeriod(int days)
        {
            if (requestedDays == days)
                return;
            requestedDays = days;
            var request = ++latestRequest;
            units.Text = "Обновляем удои…";

            try
            {
                var points = await Task.Run(() => db.MilkTrend(user, days));
                // Быстрые переключения могут завершиться в другом порядке.
                if (request != latestRequest || generation != pageGeneration)
                    return;
                currentDays = days;
                saveDays(days);
                foreach (var (period, button) in buttons)
                    button.SetResourceReference(StyleProperty, period == days ? "SelectedButton" : "QuietButton");
                ShowPlotState(points);
                chart.Update(points, Animate && chart.IsVisible);
                units.Text = unitsLabel;
            }
            catch (Exception)
            {
                if (request != latestRequest || generation != pageGeneration)
                    return;
                requestedDays = currentDays;
                units.Text = "Не удалось обновить график. Выберите период ещё раз.";
            }
        }
    }
}

internal sealed class MilkChart : FrameworkElement
{
    private static readonly DependencyProperty LineProperty = RegisterBrush("GridLine", Brushes.Gray);
    private static readonly DependencyProperty InkProperty = RegisterBrush("Ink", Brushes.Blue);
    private static readonly DependencyProperty LabelProperty = RegisterBrush("Label", Brushes.Gray);
    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(MilkChart),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly Typeface LabelTypeface = Ui.AppTypeface(FontWeights.Normal);

    private readonly bool columns;
    private IReadOnlyList<MilkPoint> points;
    private ValueTransition[] transitions = [];
    private PlotRange from;
    private PlotRange to;

    public MilkChart(IReadOnlyList<MilkPoint> points, bool columns, bool animate)
    {
        this.columns = columns;
        this.points = points;
        from = to = Measure(points);
        SetResourceReference(LineProperty, "Line");
        SetResourceReference(InkProperty, "Primary");
        SetResourceReference(LabelProperty, "Muted");
        if (animate)
            Loaded += Reveal;
    }

    private static DependencyProperty RegisterBrush(string name, Brush initial) =>
        DependencyProperty.Register(name, typeof(Brush), typeof(MilkChart),
            new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    private void Reveal(object sender, RoutedEventArgs args)
    {
        Loaded -= Reveal;
        if (!IsVisible || !InterfaceMotion.Allows(this) || !points.Any(point => point.Value.HasValue))
            return;
        transitions = points.Select(point => new ValueTransition(
            point.Day, point.Value.HasValue ? 0 : null, point.Value)).ToArray();
        BeginAnimation(ProgressProperty, Ui.Ease(0, 1, 210), HandoffBehavior.SnapshotAndReplace);
    }

    public void Update(IReadOnlyList<MilkPoint> next, bool animate)
    {
        var progress = (double)GetValue(ProgressProperty);
        from = CurrentRange(progress);
        to = Measure(next);
        if (!animate)
        {
            points = next;
            transitions = [];
            BeginAnimation(ProgressProperty, null);
            InvalidateVisual();
            return;
        }

        // Сохраняем текущий кадр, чтобы новый период продолжал движение с видимых значений.
        var current = VisiblePoints(progress).ToDictionary(point => point.Day, point => point.Value);
        var target = next.ToDictionary(point => point.Day, point => point.Value);
        transitions = current.Keys.Union(target.Keys).Order()
            .Select(day => new ValueTransition(day, current.GetValueOrDefault(day), target.GetValueOrDefault(day)))
            .ToArray();
        points = next;
        BeginAnimation(ProgressProperty, Ui.Ease(0, 1, 220), HandoffBehavior.SnapshotAndReplace);
        InvalidateVisual();
    }

    private PlotRange CurrentRange(double progress) => new(
        Mix(from.RightDay, to.RightDay, progress),
        Mix(from.Span, to.Span, progress),
        Mix(from.Maximum, to.Maximum, progress));

    private PlotRange Measure(IReadOnlyList<MilkPoint> source)
    {
        if (source.Count < 2)
            return new(0, 1, 1);
        var padding = columns ? .5 : 0;
        return new(
            source[^1].Day.DayNumber + padding,
            Math.Max(1, source[^1].Day.DayNumber - source[0].Day.DayNumber + padding * 2),
            Math.Max(1, source.Max(point => point.Value ?? 0) * 1.1));
    }

    private IEnumerable<MilkPoint> VisiblePoints(double progress) =>
        progress >= 1 ? points : transitions.Select(sample => sample.At(progress));

    private static double Mix(double start, double end, double progress) => start + (end - start) * progress;
    private readonly record struct PlotRange(double RightDay, double Span, double Maximum);
    private readonly record struct ValueTransition(DateOnly Day, double? From, double? To)
    {
        public MilkPoint At(double progress) => new(Day,
            From.HasValue || To.HasValue ? Mix(From ?? 0, To ?? 0, progress) : null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 92 || ActualHeight < 40 || points.Count < 2)
            return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ink = (Brush)GetValue(InkProperty);
        var muted = (Brush)GetValue(LabelProperty);
        var axis = new Pen((Brush)GetValue(LineProperty), 1) { DashStyle = DashStyles.Dash };
        var signal = new Pen(ink, 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var progress = (double)GetValue(ProgressProperty);
        var range = CurrentRange(progress);
        const double left = 42;
        const double top = 12;
        var right = ActualWidth - 17;
        var bottom = ActualHeight - 22;
        double X(DateOnly day) => right - (right - left) * (range.RightDay - day.DayNumber) / range.Span;

        for (int i = 0; i <= 3; i++)
        {
            var y = top + (bottom - top) * i / 3;
            dc.DrawLine(axis, new Point(left, y), new Point(right, y));
            var label = Label($"{range.Maximum * (3 - i) / 3:0}", muted, dpi);
            dc.DrawText(label, new Point(left - label.Width - 6, y - label.Height / 2));
        }

        var lastLabel = left - 52;
        foreach (var sample in points)
        {
            var x = X(sample.Day);
            if (x < left - .01 || x > right + .01 || x - lastLabel < 51.99)
                continue;
            var label = Label(sample.Day.ToString("dd.MM"), muted, dpi);
            dc.DrawText(label, new Point(x - label.Width / 2, bottom + 5));
            lastLabel = x;
        }

        dc.PushClip(new RectangleGeometry(new Rect(left - 3, top - 3, right - left + 6, bottom - top + 6)));
        var barWidth = Math.Clamp((right - left) / range.Span * .56, 2, 24);
        Point? previous = null;
        foreach (var sample in VisiblePoints(progress))
        {
            if (sample.Value is not double value)
            {
                previous = null;
                continue;
            }

            var x = X(sample.Day);
            var height = (bottom - top) * value / range.Maximum;
            var point = new Point(x, bottom - height);
            if (columns)
            {
                var visibleHeight = Math.Max(1, height);
                var radius = Math.Min(3, visibleHeight / 2);
                dc.DrawRoundedRectangle(ink, null, new Rect(x - barWidth / 2, bottom - visibleHeight, barWidth, visibleHeight), radius, radius);
            }
            else
            {
                if (previous is { } start)
                    dc.DrawLine(signal, start, point);
                dc.DrawEllipse(ink, null, point, 2.7, 2.7);
                previous = point;
            }
        }

        dc.Pop();
    }

    private static FormattedText Label(string text, Brush ink, double dpi) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelTypeface, 10, ink, dpi);
}
