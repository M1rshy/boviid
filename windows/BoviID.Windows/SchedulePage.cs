using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BoviID.Core;
using WinForms = System.Windows.Forms;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private readonly DispatcherTimer reminderTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(15)
    };
    private bool reminderRefreshActive;
    private bool reminderRefreshQueued;
    private Button? notificationsButton;
    private Border? notificationBadge;
    private TextBlock? notificationCount;
    private Action<MilkSchedule>? updateScheduleView;
    private WinForms.NotifyIcon? reminderTray;
    private System.Drawing.Icon? reminderIcon;

    private void InitializeReminderService()
    {
        reminderTimer.Tick += async (_, _) => await RefreshReminders();
        Activated += async (_, _) => await RefreshReminders();
        Microsoft.Win32.SystemEvents.TimeChanged += OnSystemTimeChanged;
        Closed += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.TimeChanged -= OnSystemTimeChanged;
            StopReminders();
            reminderIcon?.Dispose();
        };
    }

    private void OnSystemTimeChanged(object? sender, EventArgs args)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            TimeZoneInfo.ClearCachedData();
            await RefreshReminders();
        });
    }

    private void StartReminders()
    {
        if (session is not { } user || !FarmRules.RecordKind(user.Role, "Удой"))
            return;
        reminderTimer.Start();
        _ = RefreshReminders();
    }

    private void StopReminders()
    {
        reminderTimer.Stop();
        reminderTray?.Dispose();
        reminderTray = null;
        SetReminderBadge(0);
    }

    private async Task RefreshReminders()
    {
        if (session is not { } user || !FarmRules.RecordKind(user.Role, "Удой"))
            return;
        if (reminderRefreshActive)
        {
            reminderRefreshQueued = true;
            return;
        }

        reminderRefreshActive = true;
        var db = database;
        var now = DateTime.Now;
        try
        {
            var (schedule, due) = await Task.Run(() =>
                (db.GetMilkSchedule(user, now), db.ClaimMilkNotices(user, now)));
            if (!reminderTimer.IsEnabled || !ReferenceEquals(session, user) || !ReferenceEquals(database, db))
                return;

            SetReminderBadge(schedule.Occurrences.Count(item => item.NeedsEntry));
            updateScheduleView?.Invoke(schedule);
            if (due.Count > 0)
                ShowMilkReminder(due);
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Сбой фонового опроса не мешает работе с журналом. Следующий опрос повторит проверку.
            System.Diagnostics.Trace.WriteLine(error);
        }
        finally
        {
            reminderRefreshActive = false;
            if (reminderRefreshQueued)
            {
                reminderRefreshQueued = false;
                _ = Dispatcher.InvokeAsync(RefreshReminders, DispatcherPriority.Background);
            }
        }
    }

    private Button BuildNotificationsButton()
    {
        var button = Ui.Button("Уведомления", async (_, _) => await ShowNotifications(), "bell", "QuietButton", true);
        var content = new Grid();
        content.Children.Add(Ui.Icon("bell"));
        var count = Ui.Text("", 9, "OnPrimary", true);
        count.HorizontalAlignment = HorizontalAlignment.Center;
        count.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Border
        {
            MinWidth = 15,
            Height = 15,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -6, -8, 0),
            Padding = new Thickness(2, 0, 2, 0),
            Child = count,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Primary");
        content.Children.Add(badge);
        button.Content = content;
        notificationsButton = button;
        notificationBadge = badge;
        notificationCount = count;
        return button;
    }

    private void SetReminderBadge(int pending)
    {
        if (notificationsButton is null || notificationBadge is null || notificationCount is null)
            return;
        var label = pending > 0 ? $"Уведомления · требуется запись: {pending}" : "Уведомления";
        notificationCount.Text = pending > 9 ? "9+" : pending.ToString(CultureInfo.CurrentCulture);
        notificationBadge.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        notificationsButton.ToolTip = label;
        Ui.Label(notificationsButton, label);
    }

    private void ShowMilkReminder(IReadOnlyList<MilkReminder> reminders)
    {
        if (reminderTray is null)
        {
            reminderIcon ??= Environment.ProcessPath is { } executable
                ? System.Drawing.Icon.ExtractAssociatedIcon(executable) : null;
            reminderTray = new WinForms.NotifyIcon
            {
                Icon = reminderIcon ?? System.Drawing.SystemIcons.Information,
                Text = "BoviID · напоминания об удое",
                Visible = true
            };
            reminderTray.BalloonTipClicked += OpenScheduleFromTray;
            reminderTray.DoubleClick += OpenScheduleFromTray;
        }

        var body = string.Join("\n", reminders.Take(3).Select(item => $"{item.Shift} · срок {item.DueAt:HH:mm}"));
        if (reminders.Count > 3)
            body += $"\nЕщё {reminders.Count - 3} в расписании";
        reminderTray.ShowBalloonTip(8000, "BoviID · пора внести удой", body, WinForms.ToolTipIcon.Info);
    }

    private void OpenScheduleFromTray(object? sender, EventArgs args)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (session is null)
                return;
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            await Navigate("Расписание");
        });
    }

    private static void AddMilkNotifications(Panel panel, MilkSchedule schedule)
    {
        var outstanding = schedule.Occurrences.Where(reminder => reminder.NeedsEntry)
            .OrderByDescending(reminder => reminder.DueAt).Take(5).ToArray();
        var upcoming = schedule.Occurrences.FirstOrDefault(reminder => reminder.State == MilkReminderState.Planned);
        foreach (var reminder in outstanding)
        {
            var line = Ui.Text($"{reminder.DueLabel} · {reminder.Shift} · {reminder.StateLabel}", 14, "Warning");
            line.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(line);
        }
        if (upcoming is not null)
        {
            var line = Ui.Text($"Следующий ввод удоя · {upcoming.DueLabel} · {upcoming.Shift}", 14, "Muted");
            line.Margin = new Thickness(0, 0, 0, 11);
            panel.Children.Add(line);
        }
    }

    private async Task<FrameworkElement> BuildCalendar(FarmDatabase db, FarmSession user)
    {
        var showMilk = FarmRules.RecordKind(user.Role, "Удой");
        var (calendar, schedule) = await Task.Run(() => (db.Calendar(user), showMilk ? db.GetMilkSchedule(user) : null));
        var actions = new List<Button>();
        if (showMilk)
        {
            if (FarmRules.ManageData(user.Role))
                actions.Add(Ui.Button("Настроить напоминания", async (_, _) => await EditMilkReminders(db, user),
                    "bell", "PrimaryButton"));
            actions.Add(Ui.Button("Открыть дойки", async (_, _) => await Navigate("Дойки"), "droplet"));
        }

        var view = Page("Расписание", "Сроки ввода удоев и мероприятия хозяйства.", actions);
        var stack = new StackPanel();
        view.Content.Children.Add(Scroll(stack));
        if (schedule is not null)
            AddScheduleCards(view.Root, stack, schedule);

        stack.Children.Add(await BuildShiftRoster(db, user, "Расписание"));
        var events = DashboardCard("Мероприятия хозяйства", "calendar-days");
        if (calendar.Count == 0)
            events.Body.Children.Add(Ui.Text("Предстоящих событий в журнале нет.", 13, "Muted"));
        else
        {
            var table = Ui.Table(("Дата", "DateLabel", 115), ("Мероприятие", "Kind", 240), ("Животное", "Animal", 0));
            table.Height = Math.Min(330, 35 + 37 * calendar.Count);
            table.ItemsSource = calendar;
            Ui.Activate(table, item => _ = OpenPassport(((CalendarItem)item).Key));
            events.Body.Children.Add(table);
        }
        stack.Children.Add(events.Card);
        return view.Root;
    }

    private void AddScheduleCards(FrameworkElement view, Panel stack, MilkSchedule initial)
    {
        var rules = DashboardCard("Ежедневные напоминания об удое", "bell");
        var clock = Ui.Text("", 13, "Muted");
        rules.Body.Children.Add(clock);
        var current = Ui.Text("", 14, bold: true);
        current.Margin = new Thickness(0, 6, 0, 6);
        rules.Body.Children.Add(current);
        var clockActions = new WrapPanel();
        var sync = Ui.Button("Сверить с часами Windows", async (_, _) =>
        {
            TimeZoneInfo.ClearCachedData();
            UpdateClock();
            await RefreshReminders();
        }, "clock-3");
        sync.Margin = new Thickness(0, 0, 6, 4);
        clockActions.Children.Add(sync);
        var settings = Ui.Button("Настройки времени Windows", (_, _) =>
        {
            try
            {
                using var launcher = System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo("ms-settings:dateandtime") { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(this, "Откройте «Время и язык → Дата и время» в параметрах Windows.", "Системное время");
            }
        }, "settings");
        settings.Margin = new Thickness(0, 0, 0, 4);
        clockActions.Children.Add(settings);
        rules.Body.Children.Add(clockActions);
        rules.Card.Margin = new Thickness(0, 0, 0, 8);
        stack.Children.Add(rules.Card);

        var history = DashboardCard("Сроки и выполненные записи", "history");
        var empty = Ui.Text("Сроки появятся после настройки напоминания.", 13, "Muted");
        history.Body.Children.Add(empty);
        var table = Ui.Table(("Срок ввода", "DueLabel", 145), ("Смена", "Shift", 97), ("Статус", "StateLabel", 0),
            ("Первый ввод", "RecordedLabel", 146), ("Записей", "Records", 82));
        history.Body.Children.Add(table);
        history.Card.Margin = new Thickness(0, 0, 0, 8);
        stack.Children.Add(history.Card);
        MilkSchedule? displayed = null;

        void UpdateClock() => clock.Text = $"Местное время Windows · {DateTimeOffset.Now:HH:mm:ss} (UTC{DateTimeOffset.Now:zzz})";
        void Render(MilkSchedule schedule)
        {
            UpdateClock();
            if (displayed is not null && displayed.Rules.SequenceEqual(schedule.Rules) &&
                displayed.Occurrences.SequenceEqual(schedule.Occurrences))
                return;
            displayed = schedule;
            current.Text = schedule.Rules.Count == 0
                ? "Нет включённых напоминаний."
                : string.Join(" · ", schedule.Rules.Select(rule => $"{rule.DeadlineLabel}  {rule.Shift}"));
            table.ItemsSource = schedule.Occurrences;
            table.Height = Math.Min(333, 36 + 37 * schedule.Occurrences.Count);
            table.Visibility = schedule.Occurrences.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            empty.Visibility = schedule.Occurrences.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        Render(initial);
        view.Loaded += (_, _) => updateScheduleView = Render;
        view.Unloaded += (_, _) =>
        {
            if (updateScheduleView == Render)
                updateScheduleView = null;
        };
    }

    private async Task EditMilkReminders(FarmDatabase db, FarmSession user)
    {
        MilkSchedule model;
        try { model = await Task.Run(() => db.GetMilkSchedule(user)); }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Напоминания об удое");
            return;
        }
        if (!ReferenceEquals(session, user))
            return;
        var dialog = PageDialog("Напоминание об удое",
            "У каждой смены своё ежедневное время. Если срок сегодня уже прошёл, новое время начнёт действовать завтра.", 560, 430);
        var shift = Ui.Choices(FarmRules.Shifts, preferences.Shift);
        var enabled = new CheckBox { Content = "Напоминание включено", Margin = new Thickness(0, 12, 0, 0) };
        var time = new TextBox { Tag = "Например, 07:30", MaxLength = 5 };
        AddField(dialog.Fields, "Смена", shift);
        dialog.Fields.Children.Add(enabled);
        AddField(dialog.Fields, "Время по часам Windows (ЧЧ:ММ)", time);
        var help = Ui.Text("Windows показывает уведомление, пока BoviID запущен. Просроченные сроки остаются в расписании.", 13, "Muted");
        help.Margin = new Thickness(0, 13, 0, 0);
        dialog.Fields.Children.Add(help);

        void Fill()
        {
            var current = model.Rules.SingleOrDefault(rule => rule.Shift == Ui.Selected<string>(shift));
            enabled.IsChecked = current is not null;
            time.Text = current?.DeadlineLabel ?? "";
            time.IsEnabled = enabled.IsChecked == true;
        }
        Fill();
        shift.SelectionChanged += (_, _) => Fill();
        enabled.Checked += (_, _) => { time.IsEnabled = true; time.Focus(); };
        enabled.Unchecked += (_, _) => time.IsEnabled = false;
        dialog.Save("Сохранить", () =>
        {
            var selected = Ui.Selected<string>(shift);
            TimeOnly? value = null;
            if (enabled.IsChecked == true)
            {
                if (!TimeOnly.TryParseExact(time.Text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var clock))
                    throw new ArgumentException("Введите время в формате ЧЧ:ММ, например 07:30.");
                value = clock;
            }
            return Task.Run(() => db.SaveMilkSchedule(user, selected, value));
        });
        dialog.ShowDialog();
        if (dialog.Saved)
        {
            await Navigate("Расписание");
            await RefreshReminders();
        }
    }
}
