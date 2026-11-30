using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BoviID.Core;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private FrameworkElement BuildDashboard(DashboardData data, string destination)
    {
        var actions = new List<Button>();
        if (FarmRules.EditPassport(User.Role))
            actions.Add(Ui.Button("Добавить животное", async (_, _) => await EditAnimal(), "plus", "PrimaryButton"));
        if (data.Total == 0 && FarmRules.ManageData(User.Role))
            actions.Add(Ui.Button("Импорт Excel", async (_, _) => await Navigate("Импорт и шаблоны"), "file-up"));
        var view = Page(destination, DateTime.Today.ToString("dddd, d MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU")), actions);
        var grid = new Grid();
        for (int i = 0; i < 6; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 6; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var passport = DashboardCard("Полнота паспортов", "id-card", async () => await Navigate("Цифровые паспорта"), true);
        passport.Body.Children.Add(new MetricRing(data.Complete, data.Total, Animate) { Height = 144, Margin = new Thickness(0, 1, 0, 2) });
        var completeness = Ui.Text($"Основные поля заполнены: {data.Complete:N0} из {data.Total:N0}", 14, "OnAccent");
        completeness.TextAlignment = TextAlignment.Center;
        passport.Body.Children.Add(completeness);
        var milk = DashboardCard("Динамика удоев", "chart-no-axes-combined",
            FarmRules.RecordKind(User.Role, "Удой") ? () => Navigate("Дойки") : null);
        milk.Body.Children.Add(BuildMilkPlot(data.Milk, dashboardDays, days => dashboardDays = days));

        var headcount = DashboardCard("Общее поголовье", "layers", async () => await Navigate("Животные"));
        AddDashboardMetric(headcount.Body, data.Total.ToString("N0"), $"{data.Active:N0} в стаде или у ветеринара");
        var shift = DashboardCard("Текущая смена", "clock-3", async () => await Navigate("Рабочие смены"));
        AddDashboardMetric(shift.Body, preferences.Shift, $"Сотрудников с записями сегодня · {data.Staff.Count:N0}");
        var alerts = DashboardCard("Активные предупреждения", "triangle-alert", ShowNotifications);
        if (data.MissingMilk + data.MilkHolds == 0)
            AddDashboardMetric(alerts.Body, "Нет активных", null, "Success");
        else
        {
            alerts.Card.SetResourceReference(Border.BackgroundProperty, "WarningSurface");
            AddDashboardMetric(alerts.Body, "Требует внимания", null, "Warning");
            if (data.MissingMilk > 0)
                alerts.Body.Children.Add(Ui.Text($"Без записи удоя сегодня · {data.MissingMilk:N0}", 13, "Warning"));
            if (data.MilkHolds > 0)
                alerts.Body.Children.Add(Ui.Text($"Ограничения по молоку · {data.MilkHolds:N0}", 13, "Danger"));
        }
        var groups = DashboardCard("Животные по группам", "layers", async () => await Navigate("Группы животных"));
        if (data.Groups.Count == 0)
            groups.Body.Children.Add(Ui.Text("В реестре пока нет животных.", 13, "Muted"));
        var max = Math.Max(1, data.Groups.Select(item => item.Total).DefaultIfEmpty().Max());
        foreach (var group in data.Groups.Take(5))
        {
            var distribution = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
            var count = Ui.Text(group.Total.ToString("N0"), 13, bold: true);
            count.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(count, Dock.Right);
            distribution.Children.Add(count);
            distribution.Children.Add(Ui.Text(group.Name, 13));
            groups.Body.Children.Add(distribution);
            var track = new Grid
            {
                Height = 6,
                Margin = new Thickness(0, 5, 0, 9)
            };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(group.Total, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(max - group.Total, GridUnitType.Star) });
            var bg = new Border
            {
                CornerRadius = new CornerRadius(4)
            };
            bg.SetResourceReference(Border.BackgroundProperty, "Soft");
            Grid.SetColumnSpan(bg, 2);
            track.Children.Add(bg);
            var fill = new Border
            {
                CornerRadius = new CornerRadius(4)
            };
            fill.SetResourceReference(Border.BackgroundProperty, "Primary");
            if (Animate && group.Total > 0)
                fill.Loaded += (_, _) =>
                {
                    if (InterfaceMotion.Allows(fill))
                        Ui.RevealFill(fill);
                };
            track.Children.Add(fill);
            groups.Body.Children.Add(track);
        }

        var calendar = DashboardCard("Предстоящие мероприятия", "calendar-days", async () => await Navigate("Расписание"));
        if (data.Upcoming.Count == 0)
            calendar.Body.Children.Add(Ui.Text("Предстоящих событий в журнале нет.", 13, "Muted"));
        foreach (var item in data.Upcoming.Take(4))
        {
            calendar.Body.Children.Add(Ui.Text($"{item.DateLabel} · {item.Kind}", 12, bold: true));
            var label = Ui.Text(item.Animal, 12, "Muted");
            label.Margin = new Thickness(0, 0, 0, 7);
            calendar.Body.Children.Add(label);
        }

        var employees = DashboardCard("Сотрудники в журналах", "users", async () => await Navigate("Сотрудники"));
        employees.Body.Children.Add(Ui.Text("Записи за сегодня в выбранной смене", 12, "Muted"));
        if (data.Staff.Count == 0)
            employees.Body.Children.Add(Ui.Text("Записей за смену пока нет.", 13, "Muted"));
        foreach (var item in data.Staff.Take(5))
        {
            var caption = Ui.Text($"{item.Name}  ·  записей {item.Entries}", 13);
            caption.Margin = new Thickness(0, 5, 0, 0);
            employees.Body.Children.Add(caption);
        }

        var recent = DashboardCard("Последние события", "history", async () => await Navigate("Журнал изменений"));
        if (data.Events.Count == 0)
            recent.Body.Children.Add(Ui.Text("Журнал событий пока пуст.", 13, "Muted"));
        else
        {
            var table = Ui.Table(("Дата", "DateLabel", 106), ("Событие", "Kind", 148), ("Животное", "Animal", 0));
            table.Height = 37 * data.Events.Count + 35;
            table.ItemsSource = data.Events;
            table.PreviewMouseWheel += (_, e) =>
            {
                var parent = FindScrollParent(table);
                if (parent is null)
                    return;
                InterfaceMotion.ForwardWheel(parent, e);
            };
            Ui.Activate(table, item =>
            {
                if (item is AnimalEvent { PassportAvailable: true } entry)
                    _ = OpenPassport(entry.Number);
                else if (item is AnimalEvent historical)
                    ShowEvent(historical);
            });
            recent.Body.Children.Add(table);
        }

        var intelligence = DashboardCard("BoviID Intelligence", "sparkles", FarmRules.ManageFeed(User.Role) ? async () => await Navigate("BoviID Intelligence") : null);
        intelligence.Body.Children.Add(Ui.Text($"Проверка данных · {data.Total - data.Complete} неполных паспортов", 13));
        var excerpt = lastAi.ReplaceLineEndings(" ");
        intelligence.Body.Children.Add(Ui.Text(excerpt.Length == 0 ? "В этом сеансе анализ ещё не запускали." : excerpt.Length > 160 ? excerpt[..157] + "…" : excerpt, 12, "Muted"));
        Border[] cards = [headcount.Card, shift.Card, alerts.Card, milk.Card, passport.Card, groups.Card, recent.Card, calendar.Card, employees.Card, intelligence.Card];
        foreach (var card in cards)
        {
            card.Margin = new Thickness(5);
            grid.Children.Add(card);
        }

        var scroll = Scroll(grid);
        view.Content.Children.Add(scroll);
        int current = 0;
        void Layout(double width)
        {
            var mode = width >= 875 ? 6 : 4;
            if (mode == current)
                return;
            current = mode;
            for (int i = 0; i < 6; i++)
                grid.ColumnDefinitions[i].Width = i < mode ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            (int Row, int Column, int Span)[] positions = mode == 6
                ? [(0, 0, 2), (0, 2, 2), (0, 4, 2), (1, 0, 4), (1, 4, 2), (2, 0, 2), (2, 2, 4), (3, 0, 2), (3, 2, 2), (3, 4, 2)]
                : [(0, 0, 2), (0, 2, 2), (3, 0, 2), (1, 0, 4), (2, 0, 2), (2, 2, 2), (4, 0, 4), (3, 2, 2), (5, 0, 2), (5, 2, 2)];
            for (int i = 0; i < cards.Length; i++)
            {
                Grid.SetRow(cards[i], positions[i].Row);
                Grid.SetColumn(cards[i], positions[i].Column);
                Grid.SetColumnSpan(cards[i], positions[i].Span);
            }
        }

        Layout(page.ActualWidth);
        scroll.SizeChanged += (_, e) => Layout(e.NewSize.Width);
        return view.Root;
    }

    private static void AddDashboardMetric(Panel body, string value, string? description, string? color = null)
    {
        var metric = Ui.Text(value, color is null ? 28 : 23, color, bold: true);
        metric.Margin = new Thickness(0, 2, 0, 3);
        body.Children.Add(metric);
        if (description is not null)
            body.Children.Add(Ui.Text(description, 13, "Muted"));
    }

    private static ScrollViewer? FindScrollParent(DependencyObject element)
    {
        for (var item = VisualTreeHelper.GetParent(element); item is not null; item = VisualTreeHelper.GetParent(item))
            if (item is ScrollViewer scroll)
                return scroll;
        return null;
    }

    private static (Border Card, StackPanel Body) DashboardCard(string title, string icon, Func<Task>? action = null, bool accent = false)
    {
        var body = new StackPanel();
        var card = Ui.Card(body, accent, padding: 15);
        var heading = new DockPanel
        {
            LastChildFill = true,
            Margin = new Thickness(0, 0, 0, 7),
            MinHeight = 29
        };
        if (action is not null)
        {
            var go = Ui.Button(title, async (_, _) => await action(), style: "QuietButton", iconOnly: true);
            go.Content = Ui.Icon("chevron-right", accent ? "OnAccent" : "Primary", 15);
            go.Padding = new Thickness(5);
            go.MinHeight = 26;
            DockPanel.SetDock(go, Dock.Right);
            heading.Children.Add(go);
        }

        var mark = Ui.IconTile(icon, accent ? "AccentTint" : "Soft", accent ? "OnAccent" : "Primary");
        mark.Margin = new Thickness(0, 0, 9, 0);
        heading.Children.Add(mark);
        var label = Ui.Text(title, 15, accent ? "OnAccent" : null, true);
        label.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(label);
        body.Children.Add(heading);
        return (card, body);
    }
}

internal sealed class MetricRing : FrameworkElement
{
    private static readonly Typeface MetricTypeface = Ui.AppTypeface(FontWeights.Bold);
    private readonly int total;
    private readonly double ratio;
    public MetricRing(int complete, int total, bool animate)
    {
        this.total = total;
        ratio = total > 0 ? (double)complete / total : 0;
        SetResourceReference(InkProperty, "OnAccent");
        SetValue(ArcProperty, ratio);
        if (animate && ratio > 0)
            Loaded += (_, _) =>
            {
                if (InterfaceMotion.Allows(this))
                    BeginAnimation(ArcProperty, Ui.Ease(0, ratio, 210));
            };
    }

    private static readonly DependencyProperty InkProperty = DependencyProperty.Register("Ink", typeof(Brush), typeof(MetricRing), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty ArcProperty = DependencyProperty.Register("Arc", typeof(double), typeof(MetricRing), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    protected override void OnRender(DrawingContext dc)
    {
        var ink = (Brush)GetValue(InkProperty);
        var faint = ink.Clone();
        faint.Opacity = .24;
        var radius = Math.Max(0, Math.Min(54, Math.Min(ActualWidth, ActualHeight) / 2 - 9));
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(null, new Pen(faint, 9), center, radius, radius);
        var arc = (double)GetValue(ArcProperty);
        if (arc >= 1)
            dc.DrawEllipse(null, new Pen(ink, 9), center, radius, radius);
        else if (arc > 0)
        {
            var curve = new StreamGeometry();
            var angle = arc * 2 * Math.PI;
            using (var context = curve.Open())
            {
                context.BeginFigure(new Point(center.X, center.Y - radius), false, false);
                context.ArcTo(new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)), new Size(radius, radius), 0, arc > .5, SweepDirection.Clockwise, true, false);
            }

            var pen = new Pen(ink, 9)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawGeometry(null, pen, curve);
        }

        var display = total == 0 ? "—" : ratio.ToString("P0", CultureInfo.InvariantCulture).Replace(" ", "");
        var label = new FormattedText(display, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, MetricTypeface, 29, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label, new Point(center.X - label.Width / 2, center.Y - label.Height / 2));
    }
}
