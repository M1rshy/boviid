using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BoviID.Core;
using Microsoft.Win32;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private static readonly (string, string, int)[] AnimalColumns = [("Инв. №", "Inventory", 94), ("Кличка", "DisplayName", 0), ("ИНЖ", "Inj", 146), ("Порода", "Breed", 125), ("Группа", "Group", 142), ("Статус", "Status", 115), ("Удой, кг", "Milk", 90)];
    private static readonly (string, string, int)[] EventColumns = [("Дата", "DateLabel", 104), ("Событие", "Kind", 146), ("Животное", "Animal", 140), ("Сотрудник", "Staff", 130), ("Смена", "Shift", 84), ("Удой, кг", "Milk", 85), ("Описание", "Details", 0)];
    private sealed record RegistryPosition(string Query, string? Group, string? Status = null, bool Incomplete = false, int Offset = 0, string? Selected = null);
    private async Task<FrameworkElement> BuildRegistry(string destination, RegistryPosition position, int generation, TrashedPassport? undoTrash)
    {
        var db = database;
        var user = User;
        var groupNames = await Task.Run(() => db.GetGroups(user));
        var passports = destination == "Цифровые паспорта";
        const string anyGroup = "Все группы", anyStatus = "Все статусы";
        var offset = position.Offset;
        var layout = new DockPanel();
        var filters = new DockPanel
        {
            LastChildFill = true
        };
        var options = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var groups = new[]
        {
            anyGroup
        }.Concat(groupNames.Select(x => x.Name));
        if (position.Group is { } formerGroup)
            groups = groups.Append(formerGroup).Distinct();
        var group = Ui.Choices(groups, position.Group ?? anyGroup);
        var status = Ui.Choices(new[] { anyStatus }.Concat(FarmRules.Statuses), position.Status ?? anyStatus);
        Ui.Label(group, "Группа");
        Ui.Label(status, "Статус");
        foreach (var control in new[]
        {
            group,
            status
        })
        {
            control.Margin = new Thickness(6, 0, 0, 0);
            options.Children.Add(control);
        }

        var incomplete = new CheckBox
        {
            Content = "Только неполные",
            IsChecked = position.Incomplete,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0)
        };
        if (passports)
            options.Children.Add(incomplete);
        DockPanel.SetDock(options, Dock.Right);
        filters.Children.Add(options);
        var filter = new TextBox
        {
            Text = position.Query,
            Tag = "ИНЖ, номер или кличка",
            MinWidth = 120,
            MaxLength = 160
        };
        Ui.Label(filter, "Поиск по реестру");
        filters.Children.Add(filter);
        var tools = Ui.Card(filters, padding: 9);
        tools.Margin = new Thickness(0, 0, 0, 9);
        DockPanel.SetDock(tools, Dock.Top);
        layout.Children.Add(tools);
        var table = Ui.Table(passports ? [.. AnimalColumns, ("Паспорт", "Completeness", 114)] : AnimalColumns);
        Ui.Label(table, "Реестр животных");
        RegistryPosition Snapshot(string? key) => new(filter.Text, Ui.Selected<string>(group), Ui.Selected<string>(status), incomplete.IsChecked == true, offset, key);
        Task OpenSelected(Animal animal)
        {
            var snapshot = Snapshot(animal.Key);
            return OpenPassport(animal.Key, () => Navigate(destination, registryPosition: snapshot), item => Navigate(destination, registryPosition: snapshot with { Selected = null }, undoTrash: item));
        }

        var actions = new List<Button>();
        if (FarmRules.EditPassport(user.Role))
            actions.Add(Ui.Button("Добавить животное", async (_, _) =>
            {
                var snapshot = Snapshot(null);
                await EditAnimal(returnToSource: () => Navigate(destination, registryPosition: snapshot));
            }, "plus", "PrimaryButton"));
        if (passports && FarmRules.ManageData(user.Role))
            actions.Add(Ui.Button("Корзина", async (_, _) => await Navigate("Корзина"), "history"));
        var view = Page(position.Group is { } title && title != anyGroup ? title : destination, "Поиск по ИНЖ, инвентарному номеру или кличке.", actions);
        view.Content.Children.Add(layout);
        var message = Ui.Text("", 12, "Muted");
        var previous = Ui.Button("Назад", (_, _) =>
        {
        });
        var next = Ui.Button("Далее", (_, _) =>
        {
        });
        var open = Ui.Button("Открыть паспорт", async (_, _) =>
        {
            if (table.SelectedItem is Animal selected)
                await OpenSelected(selected);
        }, "id-card", "PrimaryButton");
        open.IsEnabled = false;
        table.SelectionChanged += (_, _) => open.IsEnabled = table.SelectedItem is Animal;
        Ui.Activate(table, item => _ = OpenSelected((Animal)item));
        var paging = Pager(message, previous, next, open);
        DockPanel.SetDock(paging, Dock.Bottom);
        layout.Children.Add(paging);
        layout.Children.Add(Ui.Card(table, padding: 6));
        int request = 0;
        async Task Load(bool reset = false, string? restoreSelection = null)
        {
            if (reset)
                offset = 0;
            var query = filter.Text;
            var g = Ui.Selected<string>(group);
            var s = Ui.Selected<string>(status);
            var onlyIncomplete = incomplete.IsChecked == true;
            var skip = offset;
            var latest = ++request;
            previous.IsEnabled = next.IsEnabled = false;
            try
            {
                var result = await Task.Run(() => db.SearchAnimals(user, query, g == anyGroup ? null : g, s == anyStatus ? null : s, onlyIncomplete, skip));
                if (skip > 0 && skip >= result.Count)
                {
                    skip = Math.Max(0, result.Count - 1) / 100 * 100;
                    result = await Task.Run(() => db.SearchAnimals(user, query, g == anyGroup ? null : g, s == anyStatus ? null : s, onlyIncomplete, skip));
                }

                if (latest != request || generation != pageGeneration)
                    return;
                offset = skip;
                table.ItemsSource = result.Animals;
                if (restoreSelection is not null && result.Animals.FirstOrDefault(item => item.Key == restoreSelection) is { } selected)
                {
                    table.SelectedItem = selected;
                    if (table.IsLoaded)
                        table.ScrollIntoView(selected);
                    else
                        table.Loaded += (_, _) => table.ScrollIntoView(selected);
                }

                var found = result.Count;
                message.Text = found == 0 ? "Животные не найдены." : $"{skip + 1:N0}–{skip + result.Animals.Count:N0} из {found:N0}";
                previous.IsEnabled = skip > 0;
                next.IsEnabled = skip + 100 < found;
            }
            catch (Exception error)
            {
                if (latest == request && generation == pageGeneration)
                    message.Text = error.Message;
            }
        }

        var debounce = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(135)
        };
        debounce.Tick += async (_, _) =>
        {
            debounce.Stop();
            await Load(true);
        };
        filter.TextChanged += (_, _) =>
        {
            debounce.Stop();
            debounce.Start();
        };
        view.Root.Unloaded += (_, _) => debounce.Stop();
        group.SelectionChanged += async (_, _) => await Load(true);
        status.SelectionChanged += async (_, _) => await Load(true);
        incomplete.Checked += async (_, _) => await Load(true);
        incomplete.Unchecked += async (_, _) => await Load(true);
        previous.Click += async (_, _) =>
        {
            offset = Math.Max(0, offset - 100);
            await Load();
        };
        next.Click += async (_, _) =>
        {
            offset += 100;
            await Load();
        };
        if (undoTrash is not null)
        {
            var notice = PassportUndoNotice(db, user, undoTrash, () => Load(restoreSelection: undoTrash.Passport.Key));
            DockPanel.SetDock(notice, Dock.Top);
            layout.Children.Insert(0, notice);
        }

        await Load(restoreSelection: position.Selected);
        return view.Root;
    }

    private async Task OpenPassport(string key, Func<Task>? returnToSource = null, Func<TrashedPassport, Task>? afterTrash = null)
    {
        if (string.IsNullOrEmpty(key) || session is null)
            return;
        var generation = BeginPageLoad("Цифровой паспорт");
        var db = database;
        var user = User;
        var source = route;
        Button Back() => Ui.Button("Назад", async (_, _) => await (returnToSource?.Invoke() ?? Navigate(source)), "arrow-left", "QuietButton");
        try
        {
            var animal = await Task.Run(() => db.GetAnimal(user, key));
            if (generation != pageGeneration)
                return;
            if (animal is null)
                throw new InvalidOperationException("Животное не найдено.");
            var actions = new List<Button>
            {
                Back(),
                Ui.Button("Добавить событие", async (_, _) => await AddEvent(animal, returnToSource: returnToSource, afterTrash: afterTrash), "plus", "PrimaryButton")
            };
            if (FarmRules.EditPassport(user.Role))
                actions.Add(Ui.Button("Редактировать", async (_, _) => await EditAnimal(animal, returnToSource, afterTrash), "settings"));
            if (FarmRules.ManageData(user.Role))
                actions.Add(Ui.Button("В корзину", async (_, _) => await MovePassportToTrash(db, user, animal, afterTrash)));
            var view = Page(animal.DisplayName, $"Цифровой паспорт · {animal.Completeness}", actions);
            var stack = new StackPanel();
            view.Content.Children.Add(Scroll(stack));
            var details = new Grid();
            details.ColumnDefinitions.Add(new ColumnDefinition());
            details.ColumnDefinitions.Add(new ColumnDefinition());
            var primary = new StackPanel
            {
                Margin = new Thickness(0, 0, 10, 0)
            };
            var secondary = new StackPanel
            {
                Margin = new Thickness(8, 0, 0, 0)
            };
            details.Children.Add(primary);
            Grid.SetColumn(secondary, 1);
            details.Children.Add(secondary);
            foreach (var (label, value) in new[]
            {
                ("Инвентарный номер", animal.Inventory),
                ("ИНЖ", animal.Inj),
                ("Пол", animal.Sex),
                ("Порода", animal.Breed),
                ("Дата рождения", animal.BirthLabel),
                ("Группа", animal.Group),
                ("Статус", animal.Status)
            })
                Detail(primary, label, value);
            foreach (var (label, value) in new[]
            {
                ("Мать", animal.Mother),
                ("Отец", animal.Father),
                ("Происхождение", animal.Origin),
                ("Последний удой", animal.Milk is { } kg ? $"{kg:0.##} кг" : ""),
                ("Ограничение по молоку до", FarmRules.DisplayDate(animal.HoldUntil)),
                ("Примечание", animal.Notes)
            })
                Detail(secondary, label, value);
            if (!string.IsNullOrWhiteSpace(animal.Photo))
            {
                try
                {
                    var path = Path.IsPathRooted(animal.Photo) ? animal.Photo : Path.Combine(db.Folder, animal.Photo);
                    if (File.Exists(path))
                    {
                        var image = new Image
                        {
                            Source = Ui.LoadPhoto(path, 360),
                            MaxHeight = 115,
                            Stretch = Stretch.Uniform,
                            HorizontalAlignment = HorizontalAlignment.Left
                        };
                        Ui.Label(image, "Фото животного");
                        secondary.Children.Insert(0, image);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
                {
                }
            }

            stack.Children.Add(Ui.Card(details));
            if (user.Role != FarmRole.Veterinarian)
            {
                var lactation = DashboardCard("Контрольные удои по лактациям", "droplet");
                lactation.Card.Margin = new Thickness(0, 10, 0, 0);
                stack.Children.Add(lactation.Card);
                var values = await Task.Run(() => db.GetLactations(user, key));
                if (generation != pageGeneration)
                    return;
                if (values.Count == 0)
                    lactation.Body.Children.Add(Ui.Text("В паспорте пока нет контрольных удоев.", 13, "Muted"));
                else
                {
                    var lactationTable = Ui.Table(("Дата начала по отёлу", "StartLabel", 0), ("Последний удой", "LastLabel", 130), ("Записей", "Records", 78), ("Всего, кг", "Total", 100), ("В среднем, кг", "Average", 120));
                    lactationTable.ItemsSource = values;
                    lactationTable.Height = Math.Min(155, 35 + 37 * values.Count);
                    lactation.Body.Children.Add(lactationTable);
                }
            }

            var log = new StackPanel();
            var history = DashboardCard("История животного", "history");
            history.Card.Margin = new Thickness(0, 10, 0, 0);
            history.Body.Children.Add(log);
            stack.Children.Add(history.Card);
            var categories = new List<string>
            {
                "Все",
                "Перемещение",
                "Статус"
            };
            if (user.Role != FarmRole.Veterinarian)
                categories.Add("Удой");
            if (user.Role != FarmRole.Operator)
                categories.AddRange(["Здоровье", "Воспроизводство"]);
            var category = Ui.Choices(categories, "Все");
            category.HorizontalAlignment = HorizontalAlignment.Left;
            log.Children.Add(category);
            var table = MakeEventTable();
            table.Height = 295;
            table.Margin = new Thickness(0, 8, 0, 0);
            log.Children.Add(table);
            var hint = Ui.Text("Загрузка…", 12, "Muted");
            var previous = Ui.Button("Назад", (_, _) =>
            {
            });
            var next = Ui.Button("Далее", (_, _) =>
            {
            });
            log.Children.Add(Pager(hint, previous, next));
            int offset = 0, request = 0;
            async Task Load()
            {
                var id = ++request;
                var start = offset;
                var selected = Ui.Selected<string>(category);
                previous.IsEnabled = next.IsEnabled = false;
                try
                {
                    var rows = await Task.Run(() => db.Events(user, key, selected, start, 101));
                    if (generation != pageGeneration || id != request)
                        return;
                    table.ItemsSource = rows.Take(100).ToArray();
                    hint.Text = rows.Count == 0 ? "В этом разделе записей пока нет." : $"Строки {start + 1}–{start + Math.Min(100, rows.Count)}";
                    previous.IsEnabled = start > 0;
                    next.IsEnabled = rows.Count > 100;
                }
                catch (Exception error)
                {
                    if (id == request && generation == pageGeneration)
                        hint.Text = error.Message;
                }
            }

            Ui.Activate(table, item => ShowEvent((AnimalEvent)item));
            category.SelectionChanged += async (_, _) =>
            {
                offset = 0;
                await Load();
            };
            previous.Click += async (_, _) =>
            {
                offset = Math.Max(0, offset - 100);
                await Load();
            };
            next.Click += async (_, _) =>
            {
                offset += 100;
                await Load();
            };
            await Load();
            await ShowPage(view.Root, generation);
        }
        catch (Exception error)
        {
            if (generation == pageGeneration)
                await ShowPage(Page("Цифровой паспорт", error.Message, [Back()]).Root, generation, motion: false);
        }
    }

    private async Task EditAnimal(Animal? animal = null, Func<Task>? returnToSource = null, Func<TrashedPassport, Task>? afterTrash = null)
    {
        var source = animal ?? new Animal(Group: FarmRules.Groups[0]);
        var db = database;
        var user = User;
        var dialog = PageDialog(animal is null ? "Новый паспорт" : "Редактирование паспорта", "Укажите ИНЖ или инвентарный номер.", 560, 700);
        var inventory = new TextBox
        {
            Text = source.Inventory,
            MaxLength = 100
        };
        var inj = new TextBox
        {
            Text = source.Inj,
            MaxLength = 100
        };
        var name = new TextBox
        {
            Text = source.Name,
            MaxLength = 100
        };
        var sex = Ui.Choices(new[] { "", "Самка", "Самец" }.Append(source.Sex).Distinct(), source.Sex);
        var breed = new TextBox
        {
            Text = source.Breed
        };
        var birth = new DatePicker
        {
            SelectedDate = ParseDate(source.Birth)
        };
        var mother = new TextBox
        {
            Text = source.Mother
        };
        var father = new TextBox
        {
            Text = source.Father
        };
        var origin = new TextBox
        {
            Text = source.Origin
        };
        var group = new TextBox
        {
            Text = source.Group
        };
        var status = Ui.Choices(FarmRules.Statuses.Append(source.Status).Distinct(), source.Status);
        var notes = new TextBox
        {
            Text = source.Notes,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 56
        };
        foreach (var (label, field) in new (string, FrameworkElement)[]
        {
            ("Инвентарный номер", inventory),
            ("ИНЖ", inj),
            ("Кличка", name),
            ("Пол", sex),
            ("Порода", breed),
            ("Дата рождения", birth),
            ("Мать", mother),
            ("Отец", father),
            ("Происхождение", origin),
            ("Группа", group),
            ("Статус", status),
            ("Примечание", notes)
        })
            AddField(dialog.Fields, label, field);
        string photo = source.Photo;
        string? newPhoto = null;
        var photoLabel = Ui.Text(photo.Length > 0 ? Path.GetFileName(photo) : "Фото не выбрано", 12, "Muted");
        dialog.Fields.Children.Add(photoLabel);
        dialog.AddAction("Выбрать фото", (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Filter = "Изображения (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
                CheckFileExists = true
            };
            if (picker.ShowDialog(dialog) != true)
                return;
            newPhoto = picker.FileName;
            photoLabel.Text = Path.GetFileName(newPhoto);
        });
        var savedKey = "";
        dialog.Save("Сохранить", async () =>
        {
            var draft = source with
            {
                Inventory = inventory.Text,
                Inj = inj.Text,
                Name = name.Text,
                Sex = Ui.Selected<string>(sex),
                Breed = breed.Text.Trim(),
                Birth = birth.SelectedDate is { } value ? FarmRules.Iso(DateOnly.FromDateTime(value)) : "",
                Mother = mother.Text.Trim(),
                Father = father.Text.Trim(),
                Origin = origin.Text.Trim(),
                Group = group.Text,
                Status = Ui.Selected<string>(status),
                Notes = notes.Text.Trim()
            };
            var image = newPhoto;
            var shift = preferences.Shift;
            savedKey = await Task.Run(() =>
            {
                string? copy = null;
                try
                {
                    if (image is not null)
                    {
                        if (new FileInfo(image).Length > 20_000_000)
                            throw new ArgumentException("Выберите изображение размером до 20 МБ.");
                        var directory = Path.Combine(db.Folder, "photos");
                        Directory.CreateDirectory(directory);
                        copy = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(image));
                        File.Copy(image, copy);
                        draft = draft with
                        {
                            Photo = copy
                        };
                    }

                    return db.SaveAnimal(user, draft, shift);
                }
                catch
                {
                    if (copy is not null && File.Exists(copy))
                        File.Delete(copy);
                    throw;
                }
            });
        });
        dialog.ShowDialog();
        if (dialog.Saved)
            await OpenPassport(savedKey, returnToSource, afterTrash);
    }

    private async Task AddEvent(Animal animal, string? defaultKind = null, Func<Task>? returnToSource = null, Func<TrashedPassport, Task>? afterTrash = null)
    {
        var db = database;
        var user = User;
        var kinds = FarmRules.EventKinds.Where(value => FarmRules.RecordKind(user.Role, value)).ToArray();
        if (kinds.Length == 0)
            return;
        var dialog = PageDialog("Новое событие", $"{animal.DisplayName} · {user.Name} · {preferences.Shift}", 560, 650);
        var kind = Ui.Choices(kinds, defaultKind ?? kinds[0]);
        var date = new DatePicker
        {
            SelectedDate = DateTime.Today
        };
        AddField(dialog.Fields, "Событие", kind);
        AddField(dialog.Fields, "Дата события", date);
        var variable = new StackPanel();
        dialog.Fields.Children.Add(variable);
        var milk = new TextBox();
        var fat = new TextBox();
        var protein = new TextBox();
        var medicine = new TextBox();
        var hold = new TextBox
        {
            Text = "0"
        };
        var diagnosis = new TextBox();
        var destination = new TextBox();
        var status = Ui.Choices(FarmRules.Statuses, animal.Status);
        var lactation = new TextBox();
        var calf = new TextBox();
        var sire = new TextBox();
        var details = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 85
        };
        AddField(dialog.Fields, "Описание или назначение", details);
        void Update()
        {
            variable.Children.Clear();
            switch (Ui.Selected<string>(kind))
            {
                case "Удой":
                    AddField(variable, "Удой, кг", milk);
                    AddField(variable, "Жир, %", fat);
                    AddField(variable, "Белок, %", protein);
                    break;
                case "Лечение":
                    AddField(variable, "Диагноз", diagnosis);
                    AddField(variable, "Препарат", medicine);
                    AddField(variable, "Ожидание по молоку, дней", hold);
                    break;
                case "Вакцинация":
                    AddField(variable, "Препарат", medicine);
                    break;
                case "Осеменение":
                    AddField(variable, "Код или кличка быка", sire);
                    break;
                case "Отёл":
                    AddField(variable, "Номер лактации", lactation);
                    AddField(variable, "Инвентарный номер телёнка", calf);
                    break;
                case "Перемещение":
                    AddField(variable, "Группа назначения", destination);
                    break;
                case "Статус":
                    AddField(variable, "Новый статус", status);
                    break;
            }
        }

        kind.SelectionChanged += (_, _) => Update();
        Update();
        dialog.Save("Сохранить", () =>
        {
            var eventKind = Ui.Selected<string>(kind);
            var when = DateOnly.FromDateTime(date.SelectedDate ?? throw new ArgumentException("Выберите дату события."));
            var extra = eventKind switch
            {
                "Осеменение" when !string.IsNullOrWhiteSpace(sire.Text) => $"Бык: {sire.Text.Trim()}",
                "Отёл" => string.Join(" · ", new[] { (Label: "№ лактации", Value: lactation.Text.Trim()), (Label: "Инв. № телёнка", Value: calf.Text.Trim()) }.Where(field => field.Value.Length > 0).Select(field => $"{field.Label}: {field.Value}")),
                _ => ""
            };
            var draft = new EventDraft(eventKind, when, string.Join(" · ", new[] { extra, details.Text.Trim() }.Where(value => value.Length > 0)), eventKind == "Удой" ? NumberInput(milk.Text, true) : null, eventKind == "Удой" ? NumberInput(fat.Text) : null, eventKind == "Удой" ? NumberInput(protein.Text) : null, eventKind is "Лечение" or "Вакцинация" ? medicine.Text : "", eventKind == "Лечение" ? IntInput(hold.Text) : 0, eventKind == "Лечение" ? diagnosis.Text : "", eventKind == "Статус" ? Ui.Selected<string>(status) : destination.Text);
            var shift = preferences.Shift;
            return Task.Run(() => db.AddEvent(user, animal.Key, draft, shift));
        });
        dialog.ShowDialog();
        if (dialog.Saved)
        {
            _ = RefreshReminders();
            await OpenPassport(animal.Key, returnToSource, afterTrash);
        }
    }

    private static DateTime? ParseDate(string value) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    private static int IntInput(string value) => int.TryParse(value, out var number) ? number : throw new ArgumentException("Введите целое число.");
    private static double? NumberInput(string value, bool required = false)
    {
        if (!required && string.IsNullOrWhiteSpace(value))
            return null;
        return double.TryParse(value.Replace(" ", "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : throw new ArgumentException("Введите корректное число.");
    }

    private static void Detail(Panel panel, string label, string value)
    {
        var caption = Ui.Text(label, 12, "Muted");
        caption.Margin = new Thickness(0, 7, 0, 2);
        panel.Children.Add(caption);
        panel.Children.Add(Ui.Text(string.IsNullOrWhiteSpace(value) ? "—" : value, 15, bold: true));
    }

    private static DockPanel Pager(TextBlock caption, params Button[] buttons)
    {
        var pager = new DockPanel
        {
            Margin = new Thickness(0, 8, 0, 0)
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(6, 0, 0, 0);
            actions.Children.Add(button);
        }

        DockPanel.SetDock(actions, Dock.Right);
        pager.Children.Add(actions);
        caption.VerticalAlignment = VerticalAlignment.Center;
        pager.Children.Add(caption);
        return pager;
    }

    private static DataGrid MakeEventTable() => Ui.Table(EventColumns);
    private void ShowEvent(AnimalEvent entry)
    {
        var dialog = PageDialog(entry.Kind, $"{entry.DateLabel} {entry.Time} · {entry.Animal}");
        Detail(dialog.Fields, "Запись внёс", string.Join(" · ", new[] { entry.Staff, entry.Shift }.Where(x => x.Length > 0)));
        if (entry.Milk is { } milk)
            Detail(dialog.Fields, "Удой", $"{milk:0.##} кг");
        if (entry.Fat is { } fat)
            Detail(dialog.Fields, "Жир", $"{fat:0.##}%");
        if (entry.Protein is { } protein)
            Detail(dialog.Fields, "Белок", $"{protein:0.##}%");
        if (entry.Diagnosis.Length > 0)
            Detail(dialog.Fields, "Диагноз", entry.Diagnosis);
        if (entry.Medicine.Length > 0)
            Detail(dialog.Fields, "Препарат", entry.Medicine);
        if (entry.Hold > 0)
            Detail(dialog.Fields, "Ожидание по молоку", $"{entry.Hold} дн.");
        Detail(dialog.Fields, "Описание", entry.Details);
        dialog.ShowDialog();
    }

    private FrameworkElement BuildGroups(IReadOnlyList<HerdGroup> groups)
    {
        var view = Page("Группы животных", "Выберите группу, чтобы открыть её реестр.");
        var tiles = new WrapPanel();
        view.Content.Children.Add(Scroll(tiles));
        if (groups.Count == 0)
            tiles.Children.Add(Ui.Card(Ui.Text("В реестре пока нет животных.", 14, "Muted")));
        foreach (var item in groups)
        {
            var body = new StackPanel();
            var open = Ui.Button(item.Name, async (_, _) => await Navigate("Животные", group: item.Name), "layers", "QuietButton");
            open.HorizontalContentAlignment = HorizontalAlignment.Left;
            body.Children.Add(open);
            body.Children.Add(Ui.Text($"Всего {item.Total:N0} · активных {item.Active:N0}", 13, "Muted"));
            var card = Ui.Card(body);
            card.Width = 220;
            card.Margin = new Thickness(3, 3, 5, 5);
            tiles.Children.Add(card);
        }

        return view.Root;
    }
}
