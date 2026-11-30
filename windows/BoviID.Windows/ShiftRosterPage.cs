using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BoviID.Core;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private async Task<Border> BuildShiftRoster(FarmDatabase db, FarmSession user, string destination)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var assignments = await Task.Run(() => db.GetShiftAssignments(user, today.AddDays(-1), today.AddDays(6)));
        var card = DashboardCard("График сотрудников", "users");
        card.Card.Margin = new Thickness(0, 0, 0, 10);
        var onDuty = Ui.Text("", 15, bold: true);
        card.Body.Children.Add(onDuty);
        var clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        clock.Tick += (_, _) => RefreshOnDuty();
        card.Card.Loaded += (_, _) => { RefreshOnDuty(); clock.Start(); };
        card.Card.Unloaded += (_, _) => clock.Stop();
        RefreshOnDuty();

        var table = Ui.Table(("Дата", "DayLabel", 112), ("Смена", "Shift", 108), ("Сотрудник", "Employee", 0), ("Рабочее время", "Hours", 168));
        table.Height = Math.Min(280, 36 + 38 * assignments.Count);
        table.ItemsSource = assignments;
        if (assignments.Count > 0)
            card.Body.Children.Add(table);
        if (FarmRules.ManageData(user.Role))
        {
            var controls = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
            controls.Children.Add(Ui.Button("Назначить сотрудника", async (_, _) => await EditShift(db, user, destination, null), "plus", "PrimaryButton"));
            var edit = Ui.Button("Изменить время", async (_, _) =>
            {
                if (table.SelectedItem is ShiftAssignment item)
                    await EditShift(db, user, destination, item);
            });
            var remove = Ui.Button("Снять назначение", async (_, _) =>
            {
                if (table.SelectedItem is not ShiftAssignment item ||
                    MessageBox.Show(this, $"Снять назначение {item.Employee} на {item.DayLabel}?", "График",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                try
                {
                    await Task.Run(() => db.RemoveShiftAssignment(user, item));
                    if (ReferenceEquals(session, user))
                        await Navigate(destination);
                }
                catch (Exception error) { MessageBox.Show(this, error.Message, "График сотрудников"); }
            });
            edit.Margin = remove.Margin = new Thickness(7, 0, 0, 0);
            edit.IsEnabled = remove.IsEnabled = false;
            table.SelectionChanged += (_, _) => edit.IsEnabled = remove.IsEnabled = table.SelectedItem is ShiftAssignment;
            controls.Children.Add(edit);
            controls.Children.Add(remove);
            card.Body.Children.Add(controls);
        }
        return card.Card;

        void RefreshOnDuty()
        {
            var now = DateTime.Now;
            var names = assignments.Where(item => item.Covers(now)).Select(item => $"{item.Employee} ({item.Shift})").ToArray();
            onDuty.Text = names.Length == 0 ? "Сейчас по графику никто не назначен." : "Сейчас по графику · " + string.Join(", ", names);
        }
    }

    private async Task EditShift(FarmDatabase db, FarmSession user, string destination, ShiftAssignment? item)
    {
        IReadOnlyList<Account> accounts;
        try { accounts = await Task.Run(() => db.GetAccounts(user).Where(account => account.IsActive).ToArray()); }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Назначение смены");
            return;
        }
        if (accounts.Count == 0 || !ReferenceEquals(session, user))
            return;

        var dialog = PageDialog(item is null ? "Назначить сотрудника" : "Изменить часы смены",
            "Используйте местное время. Если окончание раньше начала, смена закончится на следующий день.", 570, 600);
        var account = Ui.Choices(accounts, accounts.FirstOrDefault(value => value.Login == item?.Login) ?? accounts[0]);
        account.DisplayMemberPath = nameof(Account.Name);
        var shift = Ui.Choices(FarmRules.Shifts, item?.Shift ?? preferences.Shift);
        var day = new DatePicker { SelectedDate = item?.Day.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today };
        account.IsEnabled = shift.IsEnabled = day.IsEnabled = item is null;
        var start = new TextBox { Text = item?.Starts.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "08:00", MaxLength = 5 };
        var end = new TextBox { Text = item?.Ends.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "17:00", MaxLength = 5 };
        AddField(dialog.Fields, "Сотрудник", account);
        AddField(dialog.Fields, "Смена", shift);
        AddField(dialog.Fields, "Дата начала", day);
        AddField(dialog.Fields, "Начало (ЧЧ:ММ)", start);
        AddField(dialog.Fields, "Окончание (ЧЧ:ММ)", end);
        dialog.Save("Сохранить назначение", () =>
        {
            if (day.SelectedDate is not { } selectedDay ||
                !TimeOnly.TryParseExact(start.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var starts) ||
                !TimeOnly.TryParseExact(end.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ends))
                throw new ArgumentException("Укажите дату и время в формате ЧЧ:ММ.");
            var login = Ui.Selected<Account>(account).Login;
            var selectedShift = Ui.Selected<string>(shift);
            return Task.Run(() => db.SaveShiftAssignment(user, DateOnly.FromDateTime(selectedDay), selectedShift, login, starts, ends));
        });
        dialog.ShowDialog();
        if (dialog.Saved)
            await Navigate(destination);
    }
}
