using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using UniformGrid = System.Windows.Controls.Primitives.UniformGrid;
using BoviID.Core;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private async Task<FrameworkElement> BuildEventPage(string destination, string? category, int offset)
    {
        var db = database;
        var user = User;
        var days = milkingDays;
        var (events, milk) = await Task.Run(() =>
        (
            db.Events(user, category: category, offset: offset, limit: 101),
            category == "Удой" ? db.MilkTrend(user, days) : null
        ));
        Task ReturnToJournal() => Navigate(destination, preserveOffset: offset);
        var actions = new List<Button>();
        var initial = category switch
        {
            "Удой" => "Удой",
            "Здоровье" => "Лечение",
            "Воспроизводство" => "Осеменение",
            _ => "Примечание"
        };
        if (FarmRules.RecordKind(user.Role, initial))
            actions.Add(Ui.Button("Добавить запись", async (_, _) =>
            {
                var animal = await ChooseAnimal();
                if (animal is not null)
                    await AddEvent(animal, initial, ReturnToJournal);
            }, "plus", "PrimaryButton"));
        if (category is null && FarmRules.ManageData(user.Role))
            actions.Add(Ui.Button("Действия сотрудников", async (_, _) => await AuditLog(), "history"));
        var view = Page(destination, "Записи сотрудников с датой, временем и сменой.", actions);
        var table = MakeEventTable();
        table.ItemsSource = events.Take(100).ToArray();
        Ui.Activate(table, item => ShowEvent((AnimalEvent)item));
        var panel = new DockPanel();
        view.Content.Children.Add(panel);
        if (milk is not null)
        {
            var trend = DashboardCard("Удои по дням", "chart-no-axes-combined");
            trend.Body.Children.Add(BuildMilkPlot(milk, days, value => milkingDays = value, columns: true));
            trend.Card.Margin = new Thickness(0, 0, 0, 9);
            DockPanel.SetDock(trend.Card, Dock.Top);
            panel.Children.Add(trend.Card);
        }
        var open = Ui.Button("Открыть паспорт", async (_, _) =>
        {
            if (table.SelectedItem is AnimalEvent { PassportAvailable: true } selected)
                await OpenPassport(selected.Number, ReturnToJournal);
        }, "id-card");
        open.IsEnabled = false;
        table.SelectionChanged += (_, _) => open.IsEnabled = table.SelectedItem is AnimalEvent { PassportAvailable: true };
        var pager = Pager(Ui.Text(events.Count == 0 ? "В журнале пока нет записей." : $"Строки {offset + 1}–{offset + Math.Min(100, events.Count)}", 12, "Muted"), PagedButton("Назад", offset > 0, async () => await Navigate(destination, preserveOffset: Math.Max(0, offset - 100))), PagedButton("Далее", events.Count > 100, async () => await Navigate(destination, preserveOffset: offset + 100)), open);
        DockPanel.SetDock(pager, Dock.Bottom);
        panel.Children.Add(pager);
        panel.Children.Add(Ui.Card(table, padding: 6));
        return view.Root;
    }

    private static Button PagedButton(string caption, bool enabled, Func<Task> action)
    {
        var button = Ui.Button(caption, async (_, _) => await action());
        button.IsEnabled = enabled;
        return button;
    }

    private async Task<Animal?> ChooseAnimal(string initialQuery = "")
    {
        var db = database;
        var user = User;
        var dialog = PageDialog("Выбрать животное", "Введите инвентарный номер, ИНЖ или кличку.", 620, 540);
        var query = new TextBox
        {
            Tag = "ИНЖ, номер или кличка",
            MaxLength = 160,
            Text = initialQuery
        };
        AddField(dialog.Fields, "Поиск", query);
        var table = Ui.Table(("Номер", "Inventory", 90), ("Кличка", "DisplayName", 0), ("ИНЖ", "Inj", 145));
        table.Height = 290;
        table.Margin = new Thickness(0, 10, 0, 0);
        dialog.Fields.Children.Add(table);
        var count = Ui.Text("", 12, "Muted");
        dialog.Fields.Children.Add(count);
        int pending = 0;
        bool closed = false;
        dialog.Closed += (_, _) => closed = true;
        async Task Load()
        {
            var value = query.Text;
            var id = ++pending;
            try
            {
                var result = await Task.Run(() => db.SearchAnimals(user, value));
                if (closed || pending != id)
                    return;
                table.ItemsSource = result.Animals;
                count.Text = result.Count == 0 ? "Совпадений нет." : $"Найдено {result.Count:N0}. Показано {result.Animals.Count:N0}.";
                if (result.Animals.Count == 1)
                    table.SelectedIndex = 0;
            }
            catch (Exception error)
            {
                if (!closed && pending == id)
                    count.Text = error.Message;
            }
        }

        query.TextChanged += async (_, _) => await Load();
        Animal? selected = null;
        dialog.Save("Выбрать", () =>
        {
            selected = table.SelectedItem as Animal ?? throw new ArgumentException("Выберите строку животного.");
            return Task.CompletedTask;
        });
        dialog.Loaded += async (_, _) =>
        {
            query.Focus();
            await Load();
        };
        dialog.ShowDialog();
        return selected;
    }

    private async Task AuditLog()
    {
        var dialog = PageDialog("Действия сотрудников", "Кто и когда менял паспорта, пользователей и настройки.", 900, 640);
        var table = Ui.Table(("Время", "When", 145), ("Сотрудник", "Actor", 150), ("Действие", "Action", 150), ("Объект", "Target", 100), ("Подробности", "Detail", 0));
        table.Height = 400;
        dialog.Fields.Children.Add(table);
        var db = database;
        var user = User;
        int offset = 0;
        var next = Ui.Button("Следующие записи", (_, _) =>
        {
        });
        async Task Load()
        {
            var batch = await Task.Run(() => db.GetAudit(user, offset));
            table.ItemsSource = batch;
            next.IsEnabled = batch.Count == 100;
        }

        next.Click += async (_, _) => await dialog.Run(async () =>
        {
            offset += 100;
            await Load();
        });
        dialog.Fields.Children.Add(next);
        dialog.Loaded += async (_, _) => await dialog.Run(Load);
        dialog.ShowDialog();
    }

    private async Task<FrameworkElement> BuildStaff(string destination)
    {
        var shifts = destination == "Рабочие смены";
        var db = database;
        var user = User;
        var shift = preferences.Shift;
        var activity = await Task.Run(() => db.GetActivity(user, shifts ? shift : null));
        var actions = new List<Button>();
        if (shifts)
            actions.Add(Ui.Button("Выбрать смену", async (_, _) => await ShowProfile(), "clock-3", "PrimaryButton"));
        if (!shifts && FarmRules.ManageData(user.Role))
        {
            if (!demo)
                actions.Add(Ui.Button("Добавить сотрудника", async (_, _) => await AddAccount(), "plus", "PrimaryButton"));
            actions.Add(Ui.Button("Экспорт в Excel", async (_, _) => await ExportWorkbook(FarmDatabase.EmployeesExport), "download"));
        }

        var view = Page(destination, shifts ? $"{shift} · сотрудники, которые внесли записи сегодня." : "Учётные записи и активность сотрудников в журналах.", actions);
        var body = new StackPanel();
        view.Content.Children.Add(Scroll(body));
        if (shifts)
            body.Children.Add(await BuildShiftRoster(db, user, destination));
        if (!shifts && FarmRules.ManageData(user.Role))
        {
            var accounts = await Task.Run(() => db.GetAccounts(user));
            var panel = DashboardCard("Учётные записи", "users");
            var grid = Ui.Table(("Имя", "Name", 0), ("Логин", "Login", 145), ("Роль", "RoleLabel", 140), ("Статус", "StatusLabel", 138));
            grid.Height = Math.Min(260, 36 + 37 * accounts.Count);
            grid.ItemsSource = accounts;
            panel.Body.Children.Add(grid);
            var deactivate = Ui.Button("Деактивировать учётную запись", async (_, _) =>
            {
                if (grid.SelectedItem is Account selected)
                    await DeactivateStaffAccount(db, user, selected);
            });
            deactivate.HorizontalAlignment = HorizontalAlignment.Left;
            deactivate.Margin = new Thickness(0, 8, 0, 0);
            deactivate.IsEnabled = false;
            grid.SelectionChanged += (_, _) => deactivate.IsEnabled = grid.SelectedItem is Account { IsActive: true } account && !string.Equals(account.Login, user.Login, StringComparison.OrdinalIgnoreCase);
            panel.Body.Children.Add(deactivate);
            panel.Card.Margin = new Thickness(0, 0, 0, 10);
            body.Children.Add(panel.Card);
        }

        var caption = shifts ? "Записи за выбранную смену" : "Авторы записей";
        var log = DashboardCard(caption, "history");
        if (activity.Count == 0)
            log.Body.Children.Add(Ui.Text("В журналах пока нет записей по этой выборке.", 13, "Muted"));
        else
        {
            var rows = Ui.Table(("Сотрудник", "Name", 0), ("Записей", "Entries", 145), ("Последняя дата", "LatestLabel", 165));
            rows.Height = Math.Min(430, 35 + 37 * activity.Count);
            rows.ItemsSource = activity;
            log.Body.Children.Add(rows);
        }

        body.Children.Add(log.Card);
        return view.Root;
    }

    private async Task AddAccount()
    {
        var dialog = PageDialog("Новый сотрудник", "Сотрудник сможет войти под своим логином и сменить пароль в профиле.", 545, 520);
        var name = new TextBox
        {
            MaxLength = 100
        };
        var login = new TextBox
        {
            MaxLength = 32
        };
        var password = new PasswordBox
        {
            MaxLength = 256
        };
        var choices = Enum.GetValues<FarmRole>().Select(role => new Account("", "", role)).ToArray();
        var role = Ui.Choices(choices, choices[^1]);
        role.DisplayMemberPath = nameof(Account.RoleLabel);
        AddField(dialog.Fields, "Имя сотрудника", name);
        AddField(dialog.Fields, "Логин", login);
        AddField(dialog.Fields, "Роль", role);
        AddField(dialog.Fields, "Временный пароль", password);
        var db = database;
        var user = User;
        dialog.Save("Создать", () =>
        {
            var username = login.Text;
            var label = name.Text;
            var secret = password.Password;
            var selected = Ui.Selected<Account>(role).Role;
            return Task.Run(() => db.CreateAccount(user, username, label, selected, secret));
        });
        dialog.ShowDialog();
        if (dialog.Saved)
            await Navigate("Сотрудники");
    }

    private async Task DeactivateStaffAccount(FarmDatabase db, FarmSession user, Account account)
    {
        var dialog = PageDialog("Деактивировать учётную запись", $"{account.Name} · {account.Login} · {account.RoleLabel}", 550, 300);
        dialog.Fields.Children.Add(Ui.Text("Сотрудник потеряет доступ к этой базе. Его имя сохранится в ранее внесённых записях и журнале изменений.", 14, "Muted"));
        dialog.Save("Деактивировать", () => Task.Run(() => db.DeactivateAccount(user, account.Login)), isDefault: false);
        dialog.ShowDialog();
        if (dialog.Saved)
            await Navigate("Сотрудники");
    }

    private FrameworkElement BuildFeed(FeedSummary feed)
    {
        var view = Page("Кормление", "Движения склада и расчёт следующего заказа.", [Ui.Button("Поступление", async (_, _) => await RecordFeed("Поступление"), "plus", "PrimaryButton"), Ui.Button("Выдача", async (_, _) => await RecordFeed("Выдача"), "wheat"), Ui.Button("Excel", async (_, _) => await ExportWorkbook("Корм"), "download")]);
        var stack = new StackPanel();
        view.Content.Children.Add(Scroll(stack));
        var metrics = new UniformGrid
        {
            Columns = 4,
            Margin = new Thickness(-4, 0, -4, 3)
        };
        foreach (var (label, value) in new[]
        {
            ("На складе", $"{feed.OnHand:N0} кг"),
            ("Расход в сутки", $"{feed.Daily:N0} кг"),
            ("Запаса хватит", feed.Days is { } days ? $"{days:0.0} дн." : "—"),
            ("План заказа", $"{feed.Order:N0} кг")
        })
        {
            var tile = new StackPanel();
            tile.Children.Add(Ui.Text(label, 12, "Muted"));
            tile.Children.Add(Ui.Text(value, 24, bold: true));
            var card = Ui.Card(tile, padding: 12);
            card.Margin = new Thickness(4);
            metrics.Children.Add(card);
        }

        stack.Children.Add(metrics);
        var forecast = DashboardCard("Остатки и прогноз", "wheat");
        forecast.Card.Margin = new Thickness(0, 4, 0, 8);
        if (feed.Stock.Count == 0)
            forecast.Body.Children.Add(Ui.Text("Добавьте поступление корма, чтобы увидеть остатки.", 13, "Muted"));
        foreach (var item in feed.Stock)
            forecast.Body.Children.Add(Ui.Text($"{item.Feed} · {item.Quantity:0.##} кг"));
        forecast.Body.Children.Add(Ui.Text($"{feed.Heads:N0} голов · {feed.Milk:N0} кг удоя · поставка {feed.Plan.Lead} дн. · резерв {feed.Plan.Reserve} дн.", 13, "Muted"));
        var analyse = Ui.Button("Локальный анализ", async (_, _) => await AnalyzeFeed(feed), "sparkles");
        analyse.HorizontalAlignment = HorizontalAlignment.Left;
        analyse.Margin = new Thickness(0, 8, 0, 0);
        forecast.Body.Children.Add(analyse);
        stack.Children.Add(forecast.Card);
        var history = DashboardCard("Движения корма", "history");
        var grid = Ui.Table(("Дата", "DateLabel", 95), ("Операция", "Operation", 115), ("Корм", "Feed", 0), ("Кг", "Quantity", 75), ("Поставщик", "Supplier", 125), ("Сотрудник", "Staff", 120), ("Смена", "Shift", 90));
        grid.Height = 350;
        grid.ItemsSource = feed.History;
        history.Body.Children.Add(grid);
        stack.Children.Add(history.Card);
        return view.Root;
    }

    private async Task RecordFeed(string operation)
    {
        var dialog = PageDialog(operation + " корма", $"{User.Name} · {preferences.Shift}", 510, 570);
        var date = new DatePicker
        {
            SelectedDate = DateTime.Today
        };
        var feed = new TextBox();
        var quantity = new TextBox();
        var supplier = new TextBox();
        var notes = new TextBox();
        AddField(dialog.Fields, "Дата", date);
        AddField(dialog.Fields, "Вид корма", feed);
        AddField(dialog.Fields, "Количество, кг", quantity);
        AddField(dialog.Fields, "Поставщик или назначение", supplier);
        AddField(dialog.Fields, "Примечание", notes);
        var allow = new CheckBox
        {
            Content = "Подтверждаю выдачу сверх учётного остатка",
            Margin = new Thickness(0, 10, 0, 0)
        };
        if (operation == "Выдача")
            dialog.Fields.Children.Add(allow);
        var db = database;
        var user = User;
        var shift = preferences.Shift;
        dialog.Save("Сохранить", () =>
        {
            var when = date.SelectedDate ?? throw new ArgumentException("Выберите дату.");
            var entry = new FeedEntry(FarmRules.Iso(DateOnly.FromDateTime(when)), operation, feed.Text, NumberInput(quantity.Text, true)!.Value, supplier.Text.Trim(), user.Name, shift, notes.Text.Trim());
            var confirm = allow.IsChecked == true;
            return Task.Run(() => db.AddFeed(user, entry, shift, confirm));
        });
        dialog.ShowDialog();
        if (dialog.Saved)
            await Navigate("Кормление");
    }

    private FrameworkElement BuildIntelligence(DashboardData data)
    {
        var view = Page("BoviID Intelligence", "Проверки качества данных и локальный анализ корма.", [Ui.Button("Открыть кормление", async (_, _) => await Navigate("Кормление"), "wheat", "PrimaryButton")]);
        var stack = new StackPanel();
        view.Content.Children.Add(Scroll(stack));
        var checks = DashboardCard("Проверки данных", "triangle-alert");
        checks.Body.Children.Add(Ui.Text($"Неполные паспорта · {data.Total - data.Complete}\nНет записи удоя сегодня · {data.MissingMilk}\nОграничения по молоку · {data.MilkHolds}"));
        checks.Card.Margin = new Thickness(0, 0, 0, 9);
        stack.Children.Add(checks.Card);
        var report = DashboardCard("Результат анализа корма", "sparkles");
        report.Body.Children.Add(Ui.Text(lastAi.Length > 0 ? lastAi : "Запустите локальный анализ в разделе «Кормление».", 14, "Muted"));
        stack.Children.Add(report.Card);
        return view.Root;
    }

    private Task AnalyzeFeed(FeedSummary feed)
    {
        var dialog = PageDialog("Анализ корма", "Расчёт по текущей базе. При настроенной модели анализ выполняется локально.", 620, 530);
        var result = Ui.Text("Подготавливаем расчёт…");
        dialog.Fields.Children.Add(result);
        var db = database;
        var user = User;
        dialog.Loaded += async (_, _) => await dialog.Run(async () =>
        {
            var fallback = $"Поголовье · {feed.Heads:N0}. Учтённый удой · {feed.Milk:N0} кг. Остаток корма · {feed.OnHand:N0} кг. Расчётный расход · {feed.Daily:N0} кг/сутки. План заказа · {feed.Order:N0} кг.";
            var model = await Task.Run(() => db.ReadPreference(user, "ai_model"));
            var answer = await Ollama.Run(model, "Кратко объясни расчёт запаса корма, используя только числа в этих данных. Укажи, что нужно сверить с фактическими выдачами. " + fallback);
            lastAi = answer is null ? "Автономный расчёт.\n\n" + fallback : $"Локальная модель {model}.\n\n{answer}";
            result.Text = lastAi;
        });
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    private FrameworkElement BuildSettings()
    {
        var view = Page("Настройки", "Внешний вид, база данных и локальные параметры.");
        var stack = new StackPanel();
        view.Content.Children.Add(Scroll(stack));
        var appearance = DashboardCard("Внешний вид", "sun");
        var theme = Ui.Button(preferences.Dark ? "Светлая тема" : "Тёмная тема", (_, _) => ToggleTheme(), "moon");
        theme.HorizontalAlignment = HorizontalAlignment.Left;
        theme.Click += (_, _) => theme.Content = preferences.Dark ? "Светлая тема" : "Тёмная тема";
        appearance.Body.Children.Add(theme);
        var motion = new CheckBox
        {
            Content = "Уменьшить движение",
            IsChecked = preferences.ReduceMotion,
            Margin = new Thickness(0, 9, 0, 0)
        };
        motion.Click += (_, _) =>
        {
            preferences.ReduceMotion = motion.IsChecked == true;
            InterfaceMotion.SetReduced(this, preferences.ReduceMotion);
            if (preferences.ReduceMotion)
                Theme.Apply(preferences.Dark);
            SavePreferences();
        };
        appearance.Body.Children.Add(motion);
        stack.Children.Add(appearance.Card);
        var storage = DashboardCard("Папка базы данных", "settings");
        storage.Card.Margin = new Thickness(0, 8, 0, 0);
        storage.Body.Children.Add(Ui.Text(database.Folder, 13, "Muted"));
        if (FarmRules.ManageData(User.Role) && !demo)
        {
            var browse = Ui.Button("Открыть другую папку", async (_, _) => await SelectDatabase(), "settings");
            browse.HorizontalAlignment = HorizontalAlignment.Left;
            browse.Margin = new Thickness(0, 9, 0, 0);
            storage.Body.Children.Add(browse);
        }

        stack.Children.Add(storage.Card);
        if (FarmRules.ManageData(User.Role))
        {
            stack.Children.Add(BackupSettings());
            stack.Children.Add(OneDriveBackupSettings());
        }

        if (FarmRules.ManageFeed(User.Role))
        {
            var local = DashboardCard("Локальный ИИ и прогноз корма", "sparkles");
            local.Card.Margin = new Thickness(0, 8, 0, 0);
            var adjust = Ui.Button("Параметры расчёта и Ollama", async (_, _) => await ConfigureFeed(), "settings");
            adjust.HorizontalAlignment = HorizontalAlignment.Left;
            local.Body.Children.Add(adjust);
            stack.Children.Add(local.Card);
        }

        return view.Root;
    }

    private Task ConfigureFeed()
    {
        var dialog = PageDialog("Параметры расчёта", "Настройте нормы и укажите имя установленной модели Ollama.", 545, 620);
        var basis = new TextBox();
        var factor = new TextBox();
        var lead = new TextBox();
        var reserve = new TextBox();
        var model = new TextBox();
        AddField(dialog.Fields, "Норма, кг на голову в сутки", basis);
        AddField(dialog.Fields, "Добавка на кг удоя", factor);
        AddField(dialog.Fields, "Срок поставки, дни", lead);
        AddField(dialog.Fields, "Резерв, дни", reserve);
        AddField(dialog.Fields, "Имя модели Ollama", model);
        var db = database;
        var user = User;
        dialog.Loaded += async (_, _) => await dialog.Run(async () =>
        {
            var values = await Task.Run(() => (db.GetFeed(user).Plan, db.ReadPreference(user, "ai_model")));
            basis.Text = values.Item1.Base.ToString("0.##");
            factor.Text = values.Item1.MilkFactor.ToString("0.##");
            lead.Text = values.Item1.Lead.ToString();
            reserve.Text = values.Item1.Reserve.ToString();
            model.Text = values.Item2;
        });
        dialog.Save("Сохранить", () =>
        {
            var plan = new FeedPlan(NumberInput(basis.Text, true)!.Value, NumberInput(factor.Text, true)!.Value, IntInput(lead.Text), IntInput(reserve.Text));
            var selectedModel = model.Text;
            return Task.Run(() =>
            {
                db.SaveFeedPlan(user, plan);
                db.SaveOllamaModel(user, selectedModel);
            });
        });
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}

internal static class Ollama
{
    public static async Task<string?> Run(string model, string prompt)
    {
        if (string.IsNullOrWhiteSpace(model) || model.StartsWith('-') || model.Any(char.IsWhiteSpace))
            return null;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");
        var start = new ProcessStartInfo(File.Exists(installed) ? installed : "ollama.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add(model);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.WriteLineAsync(prompt.AsMemory(), timeout.Token);
                process.StandardInput.Close();
                await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
                return process.ExitCode == 0 && output.Result.Trim() is { Length: > 0 } text ? text : null;
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or OperationCanceledException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
