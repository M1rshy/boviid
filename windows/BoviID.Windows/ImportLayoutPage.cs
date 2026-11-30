using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BoviID.Core;
using Microsoft.Win32;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private async Task ManageImportLayouts()
    {
        var db = database;
        var user = User;
        var dialog = PageDialog("Шаблоны импорта Excel", "Сохранённые настройки можно применять к другим книгам.", 760, 510);
        var table = Ui.Table(("Шаблон", "Name", 0), ("Лист Excel", "Sheet", 160), ("С начала строки", "DataRow", 130));
        table.Height = 225;
        var status = Ui.Text("", 13, "Muted");
        dialog.Fields.Children.Add(table);
        dialog.Fields.Children.Add(status);
        var edit = dialog.AddAction("Редактировать");
        var copy = dialog.AddAction("Копировать");
        var delete = dialog.AddAction("Удалить");
        var apply = dialog.AddAction("Применить к книге", style: "PrimaryButton");
        var create = dialog.AddAction("Новый шаблон");
        create.Click += async (_, _) => await Edit(null);
        edit.Click += async (_, _) => await Edit(table.SelectedItem as ImportLayout);
        copy.Click += async (_, _) =>
        {
            if (table.SelectedItem is ImportLayout layout)
                await Edit(layout with { Id = 0, Name = (layout.Name.Length > 90 ? layout.Name[..90] : layout.Name) + " — копия" });
        };
        delete.Click += async (_, _) =>
        {
            if (table.SelectedItem is not ImportLayout layout ||
                MessageBox.Show(dialog, $"Удалить шаблон «{layout.Name}»?", "Шаблоны", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            await dialog.Run(() => Task.Run(() => db.DeleteImportLayout(user, layout)));
            await Reload();
        };
        string? importPath = null;
        ImportLayout? importLayout = null;
        apply.Click += async (_, _) =>
        {
            if (table.SelectedItem is not ImportLayout layout || ChooseExcel(dialog) is not { } path)
                return;
            IReadOnlyList<string> sheets = [];
            if (!await dialog.Run(async () => sheets = await Task.Run(() => db.ListImportSheets(user, path))))
                return;
            if (sheets.Count == 0)
            {
                status.Text = "В книге нет листов.";
                return;
            }

            var selection = layout.Sheet;
            var match = sheets.FirstOrDefault(sheet => string.Equals(sheet, selection, StringComparison.OrdinalIgnoreCase));
            var picker = new FormDialog(dialog, "Выберите лист", Path.GetFileName(path), 500, 290, Animate);
            var sheetChoice = Ui.Choices(sheets, match ?? sheets[0]);
            AddField(picker.Fields, "Лист для этого импорта", sheetChoice);
            picker.Save("Открыть предпросмотр", () =>
            {
                selection = Ui.Selected<string>(sheetChoice);
                return Task.CompletedTask;
            });
            picker.ShowDialog();
            if (!picker.Saved)
                return;
            importPath = path;
            importLayout = layout with { Sheet = selection };
            dialog.Close();
        };
        table.SelectionChanged += (_, _) => UpdateActions();
        dialog.Loaded += async (_, _) => await Reload();
        UpdateActions();
        dialog.ShowDialog();
        if (importPath is not null)
            await ImportWorkbook(importPath, importLayout);

        async Task Edit(ImportLayout? draft)
        {
            var saved = EditImportLayout(dialog, db, user, draft);
            if (saved is { } id)
                await Reload(id);
        }
        async Task Reload(long id = 0)
        {
            await dialog.Run(async () =>
            {
                var items = await Task.Run(() => db.GetImportLayouts(user));
                table.ItemsSource = items;
                table.SelectedItem = items.FirstOrDefault(item => item.Id == id);
                status.Text = items.Count == 0 ? "Создайте первый шаблон и выберите пример Excel." : $"Шаблонов: {items.Count}";
                UpdateActions();
            });
        }
        void UpdateActions() => edit.IsEnabled = copy.IsEnabled = delete.IsEnabled = apply.IsEnabled = table.SelectedItem is ImportLayout;
    }

    private long? EditImportLayout(Window owner, FarmDatabase db, FarmSession user, ImportLayout? original)
    {
        var dialog = new FormDialog(owner, original is { Id: > 0 } ? "Редактирование шаблона" : "Новый шаблон",
            "Укажите формат книги и сопоставьте поля со столбцами.", 810, 750, Animate);
        var draft = original ?? new ImportLayout(0, "", "registry", "", 1, 2, "", "", new Dictionary<int, string>());
        var name = new TextBox { Text = draft.Name, MaxLength = 100 };
        var types = FarmDatabase.ImportCategories;
        var category = Ui.Choices(types, types.Single(item => item.Key == draft.Category));
        category.DisplayMemberPath = nameof(ImportCategory.Name);
        var sheet = Ui.Choices(draft.Sheet.Length > 0 ? new[] { draft.Sheet } : [], draft.Sheet);
        var header = new TextBox { Text = draft.HeaderRow.ToString(CultureInfo.InvariantCulture), MaxLength = 7 };
        var start = new TextBox { Text = draft.DataRow.ToString(CultureInfo.InvariantCulture), MaxLength = 7 };
        var skip = new TextBox { Text = draft.SkippedRows, Tag = "Например, 7, 13–18", MaxLength = 1000 };
        var formats = FarmDatabase.ImportDateFormats.Select(value => new ImportColumnField(value, value.Length == 0 ? "Автоматически" : value)).ToArray();
        var format = Ui.Choices(formats, formats.Single(item => item.Key == draft.DateFormat));
        format.DisplayMemberPath = nameof(ImportColumnField.Label);
        var mapping = new StackPanel();
        var fileLabel = Ui.Text("Пример Excel не выбран.", 13, "Muted");
        var previewLabel = Ui.Text("", 13, "Muted");
        var fields = new Dictionary<int, ComboBox>();
        var visible = new Dictionary<int, ImportSheetColumn>();
        var proposed = draft.Columns.ToDictionary();
        var loadedKey = draft.Category;
        string? path = null;
        long? saved = null;

        AddField(dialog.Fields, "Название шаблона", name);
        AddField(dialog.Fields, "Раздел базы", category);
        var tools = new WrapPanel { Margin = new Thickness(0, 9, 0, 4) };
        tools.Children.Add(Ui.Button("Выбрать пример Excel", async (_, _) =>
        {
            if (ChooseExcel(dialog) is not { } file)
                return;
            await dialog.Run(async () =>
            {
                var sheets = await Task.Run(() => db.ListImportSheets(user, file));
                if (sheets.Count == 0)
                    throw new InvalidDataException("В книге нет листов.");
                var old = sheet.SelectedItem as string;
                path = file;
                fileLabel.Text = Path.GetFileName(file);
                sheet.ItemsSource = sheets;
                sheet.SelectedItem = sheets.FirstOrDefault(item => item == old) ?? sheets[0];
                await ReadColumns();
            });
        }, "file-up"));
        tools.Children.Add(Ui.Button("Показать столбцы", async (_, _) => await dialog.Run(ReadColumns), "list"));
        dialog.Fields.Children.Add(tools);
        dialog.Fields.Children.Add(fileLabel);
        AddField(dialog.Fields, "Лист Excel", sheet);

        var positions = new Grid();
        positions.ColumnDefinitions.Add(new ColumnDefinition());
        positions.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        var right = new StackPanel();
        AddField(left, "Строка заголовков", header);
        AddField(right, "Первая строка данных", start);
        positions.Children.Add(left);
        Grid.SetColumn(right, 1);
        positions.Children.Add(right);
        dialog.Fields.Children.Add(positions);
        AddField(dialog.Fields, "Пропустить строки", skip);
        AddField(dialog.Fields, "Формат даты в текстовых ячейках", format);
        var heading = Ui.Text("Соответствие столбцов", 17, bold: true);
        heading.Margin = new Thickness(0, 14, 0, 6);
        dialog.Fields.Children.Add(heading);
        dialog.Fields.Children.Add(Ui.Text("Столбец со значением «Пропустить» не попадёт в базу.", 13, "Muted"));
        dialog.Fields.Children.Add(mapping);
        var manual = new TextBox { Tag = "Например, AC", MaxLength = 3, Width = 115, Margin = new Thickness(0, 0, 7, 0) };
        Ui.Label(manual, "Буквы столбца");
        var manualTools = new WrapPanel { Margin = new Thickness(0, 9, 0, 4) };
        manualTools.Children.Add(manual);
        manualTools.Children.Add(Ui.Button("Добавить столбец", async (_, _) => await dialog.Run(() =>
        {
            var address = manual.Text.Trim().ToUpperInvariant();
            if (address.Length is < 1 or > 3 || address.Any(ch => ch is < 'A' or > 'Z'))
                throw new ArgumentException("Введите буквы столбца от A до XFD.");
            var index = address.Aggregate(0, (sum, letter) => sum * 26 + letter - 'A' + 1);
            if (index > 16_384)
                throw new ArgumentException("Введите буквы столбца от A до XFD.");
            Collect();
            visible.TryAdd(index, new(index, address, "", "", ""));
            DrawColumns(false);
            manual.Clear();
            return Task.CompletedTask;
        }), "plus"));
        dialog.Fields.Children.Add(manualTools);
        dialog.Fields.Children.Add(previewLabel);
        dialog.AddAction("Проверить пример", async (_, _) => await dialog.Run(async () =>
        {
            if (path is null)
                throw new InvalidOperationException("Сначала выберите пример Excel.");
            var layout = ReadForm();
            var file = path;
            var result = await Task.Run(() => db.Import(user, db.OpenWorkbook(user, file, layout)));
            var issues = result.Issues.Take(4).Select(item => $"Строка {item.Line} · {item.Reason}");
            previewLabel.Text = $"Новые: {result.Added} · Повторы: {result.Existing} · На проверку: {result.Review}\n" +
                string.Join("\n", issues);
        }));
        dialog.Save("Сохранить шаблон", async () =>
        {
            var layout = ReadForm();
            if (path is { } selectedFile)
                await Task.Run(() => db.OpenWorkbook(user, selectedFile, layout));
            saved = await Task.Run(() => db.SaveImportLayout(user, layout));
        });
        category.SelectionChanged += (_, _) =>
        {
            Collect();
            loadedKey = Ui.Selected<ImportCategory>(category).Key;
            DrawColumns(false);
        };
        foreach (var index in proposed.Keys)
            visible.Add(index, new(index, Address(index), "", "", ""));
        DrawColumns(false);
        dialog.ShowDialog();
        return saved;

        void Collect() => proposed = fields.Where(pair => pair.Value.SelectedItem is ImportColumnField { Key.Length: > 0 })
            .ToDictionary(pair => pair.Key, pair => Ui.Selected<ImportColumnField>(pair.Value).Key);
        (int Header, int Start) ReadLines()
        {
            if (!int.TryParse(header.Text, out var first) || !int.TryParse(start.Text, out var data))
                throw new ArgumentException("Введите номера строк заголовков и начала данных.");
            return (first, data);
        }
        ImportLayout ReadForm()
        {
            Collect();
            var (first, data) = ReadLines();
            return new(draft.Id, name.Text, loadedKey, sheet.SelectedItem as string ?? "", first, data,
                skip.Text, Ui.Selected<ImportColumnField>(format).Key, proposed.ToDictionary());
        }
        async Task ReadColumns()
        {
            if (path is not { } file)
                throw new InvalidOperationException("Сначала выберите пример Excel.");
            var (first, data) = ReadLines();
            var selected = Ui.Selected<string>(sheet);
            var columns = await Task.Run(() => db.DescribeImportSheet(user, file, selected, first, data));
            Collect();
            visible.Clear();
            foreach (var column in columns)
                visible.Add(column.Column, column);
            foreach (var index in proposed.Keys)
                visible.TryAdd(index, new(index, Address(index), "", "", ""));
            DrawColumns(original is null && proposed.Count == 0);
            previewLabel.Text = $"Столбцов для сопоставления: {visible.Count}";
        }
        void DrawColumns(bool suggest)
        {
            fields.Clear();
            mapping.Children.Clear();
            var options = new[] { new ImportColumnField("", "Пропустить столбец") }
                .Concat(types.Single(item => item.Key == loadedKey).Fields).ToArray();
            var occupied = proposed.Values.ToHashSet();
            foreach (var column in visible.Values.OrderBy(item => item.Column))
            {
                var key = proposed.GetValueOrDefault(column.Column, "");
                if (suggest && column.SuggestedField.Length > 0 && options.Any(item => item.Key == column.SuggestedField) &&
                    occupied.Add(column.SuggestedField))
                    key = column.SuggestedField;
                var choice = Ui.Choices(options, options.FirstOrDefault(item => item.Key == key) ?? options[0]);
                choice.DisplayMemberPath = nameof(ImportColumnField.Label);
                var caption = column.Heading.Length > 0 ? $"{column.Address} · {column.Heading}" : column.Address;
                AddField(mapping, caption, choice);
                if (column.Example.Length > 0)
                {
                    var sample = column.Example.Length > 90 ? column.Example[..90] + "…" : column.Example;
                    mapping.Children.Add(Ui.Text($"Пример: {sample}", 12, "Muted"));
                }
                fields.Add(column.Column, choice);
            }
        }
    }

    private static string Address(int number)
    {
        var result = "";
        for (; number > 0; number /= 26)
        {
            number--;
            result = (char)('A' + number % 26) + result;
        }
        return result;
    }

    private static string? ChooseExcel(Window owner)
    {
        var picker = new OpenFileDialog { Title = "Выберите книгу Excel", Filter = "Книга Excel (*.xlsx)|*.xlsx", CheckFileExists = true };
        return picker.ShowDialog(owner) == true ? picker.FileName : null;
    }
}
