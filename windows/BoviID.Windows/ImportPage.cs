using System.IO;
using System.Windows;
using System.Windows.Controls;
using BoviID.Core;
using Microsoft.Win32;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private FrameworkElement BuildImports()
    {
        var view = Page("Импорт и шаблоны", "Перенос журналов Excel, проверка строк и выгрузка данных.", [Ui.Button("Загрузить Excel", async (_, _) => await ImportWorkbook(), "file-up", "PrimaryButton")]);
        var stack = new StackPanel();
        view.Content.Children.Add(Scroll(stack));
        var import = DashboardCard("Импорт книги хозяйства", "file-up");
        import.Body.Children.Add(Ui.Text("Реестр, осеменения, отёлы, контрольные дойки, ветжурнал, ветмероприятия, перемещения, выбытие и каталог быков.", 14));
        var paragraph = Ui.Text("Перед загрузкой BoviID покажет новые строки, повторы и записи, для которых нужно уточнить данные.", 13, "Muted");
        paragraph.Margin = new Thickness(0, 8, 0, 0);
        import.Body.Children.Add(paragraph);
        stack.Children.Add(import.Card);
        var templates = DashboardCard("Шаблоны импорта", "download");
        templates.Card.Margin = new Thickness(0, 8, 0, 0);
        var templateChoice = Ui.Choices(FarmDatabase.ImportTemplateNames, FarmDatabase.AllImportTemplates);
        templateChoice.Width = 350;
        templateChoice.HorizontalAlignment = HorizontalAlignment.Left;
        AddField(templates.Body, "Лист или книга", templateChoice);
        var templateHelp = Ui.Text("На листе «Описание» указаны обязательные поля, форматы и примеры заполнения.", 13, "Muted");
        templateHelp.Margin = new Thickness(0, 6, 0, 8);
        templates.Body.Children.Add(templateHelp);
        var download = Ui.Button("Скачать шаблон Excel", async (_, _) => await DownloadImportTemplate(Ui.Selected<string>(templateChoice)), "download");
        download.HorizontalAlignment = HorizontalAlignment.Left;
        templates.Body.Children.Add(download);
        stack.Children.Add(templates.Card);
        var custom = DashboardCard("Пользовательские схемы Excel", "settings");
        custom.Card.Margin = new Thickness(0, 8, 0, 0);
        custom.Body.Children.Add(Ui.Text("Выберите, из каких строк и столбцов своей книги переносить данные.", 13, "Muted"));
        var manage = Ui.Button("Управлять шаблонами", async (_, _) => await ManageImportLayouts(), "settings");
        manage.HorizontalAlignment = HorizontalAlignment.Left;
        manage.Margin = new Thickness(0, 8, 0, 0);
        custom.Body.Children.Add(manage);
        stack.Children.Add(custom.Card);
        var export = DashboardCard("Экспорт данных", "download");
        export.Card.Margin = new Thickness(0, 8, 0, 0);
        var category = Ui.Choices(new[] { FarmDatabase.HerdWorkbook }.Concat(FarmDatabase.ExportCategories), FarmDatabase.HerdWorkbook);
        category.Width = 210;
        category.HorizontalAlignment = HorizontalAlignment.Left;
        AddField(export.Body, "Раздел", category);
        var write = Ui.Button("Выгрузить Excel", async (_, _) => await ExportWorkbook(Ui.Selected<string>(category)), "download", "PrimaryButton");
        write.Margin = new Thickness(0, 8, 0, 0);
        write.HorizontalAlignment = HorizontalAlignment.Left;
        export.Body.Children.Add(write);
        stack.Children.Add(export.Card);
        return view.Root;
    }

    private Task DownloadImportTemplate(string selection)
    {
        var picker = new SaveFileDialog
        {
            Title = "Сохранить шаблон импорта",
            Filter = "Книга Excel (*.xlsx)|*.xlsx",
            AddExtension = true,
            FileName = selection == FarmDatabase.AllImportTemplates ? "BoviID — шаблоны импорта.xlsx" : $"BoviID — {selection}.xlsx"
        };
        if (picker.ShowDialog(this) != true)
            return Task.CompletedTask;
        var target = picker.FileName;
        var dialog = PageDialog("Шаблон импорта", Path.GetFileName(target), 530, 300);
        var status = Ui.Text("Сохраняем шаблон…", 14);
        dialog.Fields.Children.Add(status);
        dialog.Loaded += async (_, _) =>
        {
            if (await dialog.Run(() => Task.Run(() => FarmDatabase.SaveImportTemplate(target, selection))))
                status.Text = "Шаблон сохранён. Откройте лист «Описание» перед заполнением.";
            else
                status.Text = "Шаблон не сохранён.";
        };
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    private Task ImportWorkbook(string? selectedPath = null, ImportLayout? layout = null)
    {
        var picker = new OpenFileDialog
        {
            Title = "Выберите книгу хозяйства",
            Filter = "Книга Excel (*.xlsx)|*.xlsx",
            CheckFileExists = true
        };
        if (selectedPath is null && picker.ShowDialog(this) != true)
            return Task.CompletedTask;
        var db = database;
        var user = User;
        var path = selectedPath ?? picker.FileName;
        var dialog = PageDialog("Проверка перед импортом", Path.GetFileName(path), 972, 720);
        var status = Ui.Text("Читаем листы Excel…", 15, "Muted", true);
        dialog.Fields.Children.Add(status);
        var steps = new Grid
        {
            Margin = new Thickness(0, 8, 0, 4)
        };
        var stages = new List<(TextBlock Label, Border Bar)>();
        foreach (var caption in new[]
        {
            "Чтение файла",
            "Проверка строк",
            "Запись в базу"
        })
        {
            steps.ColumnDefinitions.Add(new ColumnDefinition());
            var step = new StackPanel
            {
                Margin = new Thickness(0, 0, 9, 0)
            };
            var label = Ui.Text(caption, 12, "Muted", true);
            var bar = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 3, 0, 0)
            };
            step.Children.Add(label);
            step.Children.Add(bar);
            Grid.SetColumn(step, stages.Count);
            steps.Children.Add(step);
            stages.Add((label, bar));
        }

        dialog.Fields.Children.Add(steps);
        var lastActive = -1;
        SetStage(0, 0);
        void SetStage(int active, int finished)
        {
            for (int i = 0; i < stages.Count; i++)
            {
                var (label, bar) = stages[i];
                var color = i == active ? "Primary" : i < finished ? "Success" : "Muted";
                label.SetResourceReference(TextBlock.ForegroundProperty, color);
                bar.SetResourceReference(Border.BackgroundProperty, color == "Muted" ? "Line" : color);
                if (i == active && i != lastActive && Animate && bar.IsLoaded)
                    Ui.RevealFill(bar);
            }

            lastActive = active;
        }

        var confirmed = new CheckBox
        {
            Content = "Проверил риск дублей исторических записей",
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0)
        };
        dialog.Fields.Children.Add(confirmed);
        var sheets = Ui.Table(("Лист", "Name", 0), ("Добавится", "Added", 105), ("Уже есть", "Existing", 100), ("На проверку", "Review", 110));
        sheets.Height = 232;
        sheets.Margin = new Thickness(0, 9, 0, 0);
        dialog.Fields.Children.Add(sheets);
        var issues = Ui.Table(("Лист", "Sheet", 130), ("Строка", "Line", 70), ("Идентификаторы", "Reference", 170), ("Причина", "Reason", 0));
        issues.Height = 196;
        issues.Margin = new Thickness(0, 9, 0, 0);
        dialog.Fields.Children.Add(issues);
        var firstIssue = Ui.Text("", 13, "Muted");
        dialog.Fields.Children.Add(firstIssue);
        WorkbookImport? workbook = null;
        ImportReport? report = null;
        bool applied = false;
        bool appliedChanges = false;
        int corrected = 0;
        var review = Ui.Button("Разобрать строку", icon: "list");
        review.HorizontalAlignment = HorizontalAlignment.Left;
        review.Margin = new Thickness(0, 5, 0, 0);
        review.IsEnabled = false;
        dialog.Fields.Children.Add(review);
        var csv = dialog.AddAction("Отчёт CSV", ExportIssues);
        var apply = dialog.AddAction("Импортировать", style: "PrimaryButton");
        apply.IsDefault = true;
        apply.Click += Apply;
        review.Click += async (_, _) => await ReviewSelected();
        confirmed.Checked += (_, _) => RefreshActions();
        confirmed.Unchecked += (_, _) => RefreshActions();
        issues.SelectionChanged += (_, _) =>
        {
            firstIssue.Text = issues.SelectedItem is ImportIssue item ? item.Reason : "";
            RefreshActions();
        };
        RefreshActions();
        void RefreshActions()
        {
            var canWrite = report is not null && (!report.LegacyHistory || confirmed.IsChecked == true);
            review.IsEnabled = canWrite && issues.SelectedItem is ImportIssue;
            apply.IsEnabled = canWrite && !applied && report!.Added > 0;
            csv.IsEnabled = report is { Review: > 0 };
        }

        void Show(ImportReport value, bool done)
        {
            status.Text = $"{(done ? "Добавлено" : "Готово к загрузке")} · {value.Added:N0}    Уже есть · {value.Existing:N0}    На проверку · {value.Review:N0}";
            if (corrected > 0)
                status.Text += $"    Разобрано · {corrected:N0}";
            if (!done && value.Added == 0 && value.Review > 0)
                status.Text += "\nВыберите строку в списке, чтобы уточнить данные.";
            if (!done && value.Added == 0 && value.Review == 0)
                status.Text += "\nВсе строки уже загружены.";
            if (value.LegacyHistory && (!done || value.Review > 0))
            {
                status.Text += "\nВ базе есть старая история без идентификаторов импорта. При повторной загрузке возможны дубли.";
                confirmed.Visibility = Visibility.Visible;
            }
            else
                confirmed.Visibility = Visibility.Collapsed;
            sheets.ItemsSource = value.Sheets;
            issues.ItemsSource = value.Issues.ToArray();
            if (issues.Items.Count > 0)
                issues.SelectedIndex = 0;
            RefreshActions();
        }

        async Task ReviewSelected()
        {
            if (workbook is null || report is null || issues.SelectedItem is not ImportIssue selected)
                return;
            if (report.LegacyHistory && confirmed.IsChecked != true)
            {
                firstIssue.Text = "Подтвердите, что проверили риск дублей исторических записей.";
                return;
            }

            var rowIndex = issues.SelectedIndex;
            var result = await ReviewImportRow(dialog, db, user, workbook, selected);
            if (result is null)
                return;
            if (result.Added)
                appliedChanges = true;
            corrected++;
            report.MarkReviewed(selected);
            Show(report, applied);
            if (issues.Items.Count > 0)
            {
                issues.SelectedIndex = Math.Min(rowIndex, issues.Items.Count - 1);
                issues.ScrollIntoView(issues.SelectedItem);
            }

            firstIssue.Text = result.Message + " " + firstIssue.Text;
        }

        Ui.Activate(issues, item =>
        {
            if (review.IsEnabled)
                _ = ReviewSelected();
        });
        dialog.Loaded += async (_, _) =>
        {
            var finished = 0;
            var ready = await dialog.Run(async () =>
            {
                var source = await Task.Run(() => layout is null ? db.OpenWorkbook(user, path) : db.OpenWorkbook(user, path, layout));
                finished = 1;
                status.Text = "Проверяем строки и ищем повторы…";
                SetStage(1, finished);
                report = await Task.Run(() => db.Import(user, source));
                workbook = source;
                finished = 2;
                Show(report, false);
            });
            SetStage(-1, finished);
            if (!ready)
                status.Text = finished == 0 ? "Не удалось прочитать Excel-файл." : "Не удалось проверить строки книги.";
        };
        dialog.ShowDialog();
        if (applied || appliedChanges)
            _ = Navigate("Обзор хозяйства");
        return Task.CompletedTask;
        async void ExportIssues(object sender, RoutedEventArgs args)
        {
            if (report is null || report.Review == 0)
                return;
            var target = new SaveFileDialog
            {
                Filter = "CSV (*.csv)|*.csv",
                FileName = "Строки на проверку.csv"
            };
            if (target.ShowDialog(dialog) == true)
            {
                var selected = report;
                var output = target.FileName;
                await dialog.Run(() => Task.Run(() => selected.ExportIssues(output)));
            }
        }

        async void Apply(object sender, RoutedEventArgs args)
        {
            if (applied)
                return;
            var summary = status.Text;
            var saved = await dialog.Run(async () =>
            {
                if (workbook is null || report is null)
                    throw new InvalidOperationException("Сначала проверьте книгу.");
                if (report.LegacyHistory && confirmed.IsChecked != true)
                    throw new InvalidOperationException("Подтвердите, что проверили риск дублей исторических записей.");
                if (report.Added == 0)
                    throw new InvalidOperationException("Новых строк для загрузки нет.");
                var source = workbook;
                status.Text = "Записываем проверенные строки в базу…";
                SetStage(2, 2);
                report = await Task.Run(() => db.Import(user, source, true));
                applied = true;
                Show(report, true);
            });
            SetStage(-1, saved ? 3 : 2);
            if (!saved)
                status.Text = summary;
        }
    }

    private Task<ImportReviewResult?> ReviewImportRow(Window owner, FarmDatabase db, FarmSession user, WorkbookImport workbook, ImportIssue issue)
    {
        var dialog = new FormDialog(owner, "Разбор строки Excel", $"{workbook.Name} · {issue.Sheet} · строка {issue.Line}", 760, 740, Animate);
        var heading = Ui.Text(issue.Reason, 14, "Warning", true);
        dialog.Fields.Children.Add(heading);
        Animal? selected = null;
        if (workbook.CanLinkAnimal(issue))
        {
            var selectedLabel = Ui.Text("Паспорт будет определён по введённым идентификаторам.", 13, "Muted");
            selectedLabel.Margin = new Thickness(0, 7, 0, 5);
            dialog.Fields.Children.Add(selectedLabel);
            var controls = new WrapPanel();
            var pick = Ui.Button("Выбрать паспорт", async (_, _) =>
            {
                var initial = issue.Reference.Split(" / ", StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (await ChooseAnimal(initial) is not { } animal)
                    return;
                selected = animal;
                selectedLabel.Text = $"Запись будет добавлена в паспорт «{animal.DisplayName}» · № {animal.Inventory} · ИНЖ {animal.Inj}.";
            }, "id-card");
            controls.Children.Add(pick);
            var clear = Ui.Button("Сбросить выбор", (_, _) =>
            {
                selected = null;
                selectedLabel.Text = "Паспорт будет определён по введённым идентификаторам.";
            }, style: "QuietButton");
            controls.Children.Add(clear);
            dialog.Fields.Children.Add(controls);
        }

        var guidance = Ui.Text("Слева значения из Excel, справа — значения для импорта. Подтверждение применит только эту строку.", 13, "Muted");
        guidance.Margin = new Thickness(0, 10, 0, 3);
        dialog.Fields.Children.Add(guidance);
        var fields = workbook.ReviewFields(issue);
        var editors = new Dictionary<int, TextBox>();
        foreach (var field in fields)
        {
            var pair = new Grid();
            pair.ColumnDefinitions.Add(new ColumnDefinition());
            pair.ColumnDefinitions.Add(new ColumnDefinition());
            var original = Ui.Text(field.Value.Length == 0 ? "—" : field.Value, 13, "Muted");
            original.Margin = new Thickness(0, 6, 10, 4);
            pair.Children.Add(original);
            var editor = new TextBox
            {
                Text = field.Value,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                MaxHeight = 110,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Ui.Label(editor, "Исправление: " + field.Heading);
            Grid.SetColumn(editor, 1);
            pair.Children.Add(editor);
            AddField(dialog.Fields, field.Heading, pair);
            editors.Add(field.Column, editor);
        }

        ImportReviewResult? result = null;
        dialog.Save("Подтвердить строку", async () =>
        {
            var changes = fields.Where(field => editors[field.Column].Text != field.Value).ToDictionary(field => field.Column, field => editors[field.Column].Text);
            var key = selected?.Key;
            result = await Task.Run(() => db.ResolveImportIssue(user, workbook, issue, changes, key));
        });
        dialog.ShowDialog();
        return Task.FromResult(result);
    }
}
