using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BoviID.Core;
using Microsoft.Win32;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private async Task ExportWorkbook(string category)
    {
        var db = database;
        var user = User;
        IReadOnlyList<ExportLayout> layouts;
        try
        {
            layouts = await Task.Run(() => db.ExportLayouts(user, category));
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Экспорт Excel", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var dialog = PageDialog("Экспорт в Excel", category, 680, 700);
        var source = Ui.Choices(layouts, layouts[0]);
        source.DisplayMemberPath = nameof(ExportLayout.Name);
        var fileName = new TextBox
        {
            MaxLength = 240
        };
        AddField(dialog.Fields, "Шаблон экспорта", source);
        AddField(dialog.Fields, "Имя файла", fileName);
        var categories = layouts[0].Sheets.Select(sheet => sheet.Template.Category).ToArray();
        var sheetChoice = Ui.Choices(categories, categories[0]);
        if (categories.Length > 1)
            AddField(dialog.Fields, "Какой лист настроить", sheetChoice);
        var controls = new StackPanel();
        dialog.Fields.Children.Add(controls);
        var status = Ui.Text("", 13, "Muted");
        status.Margin = new Thickness(0, 12, 0, 0);
        dialog.Fields.Children.Add(status);
        var sheets = new Dictionary<string, SheetDraft>();
        var sheetPanels = new Dictionary<string, StackPanel>();
        var titles = categories.ToDictionary(section => section, section => db.StandardTemplate(section).Columns.ToDictionary(column => column.Field, column => column.Header));
        string suggestedName = "";
        StackPanel BuildSheet(string section, SheetDraft draft)
        {
            var panel = new StackPanel();
            AddField(panel, "Название листа", draft.Name);
            var captions = Ui.Text("Заголовки столбцов", 14, bold: true);
            captions.Margin = new Thickness(0, 13, 0, 3);
            panel.Children.Add(captions);
            var columns = new Grid();
            columns.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new() { Width = new GridLength(76) });
            columns.ColumnDefinitions.Add(new() { Width = new GridLength(3, GridUnitType.Star) });
            AddRow(Ui.Text("Поле", 12, "Muted"), Ui.Text("Колонка", 12, "Muted"), Ui.Text("Заголовок в Excel", 12, "Muted"));
            foreach (var column in draft.Columns)
            {
                var label = titles[section].GetValueOrDefault(column.Field, column.Field);
                Ui.Label(column.Position, $"Колонка Excel, {label}");
                Ui.Label(column.Header, $"Заголовок, {label}");
                var caption = Ui.Text(label, 13);
                caption.VerticalAlignment = VerticalAlignment.Center;
                AddRow(caption, column.Position, column.Header);
            }

            panel.Children.Add(columns);
            var placement = new StackPanel();
            AddField(placement, "Строка заголовка", draft.HeaderRow);
            AddField(placement, "Первая строка данных", draft.DataRow);
            panel.Children.Add(new Expander { Header = Ui.Text("Расположение строк", 13), Content = placement, Margin = new Thickness(0, 12, 0, 0) });
            return panel;
            void AddRow(params FrameworkElement[] cells)
            {
                var row = columns.RowDefinitions.Count;
                columns.RowDefinitions.Add(new() { Height = GridLength.Auto });
                for (int i = 0; i < cells.Length; i++)
                {
                    cells[i].Margin = new Thickness(0, 3, i == cells.Length - 1 ? 0 : 8, 3);
                    Grid.SetRow(cells[i], row);
                    Grid.SetColumn(cells[i], i);
                    columns.Children.Add(cells[i]);
                }
            }
        }

        void ShowSheet()
        {
            controls.Children.Clear();
            controls.Children.Add(sheetPanels[Ui.Selected<string>(sheetChoice)]);
        }

        void Load(ExportLayout layout)
        {
            controls.Children.Clear();
            fileName.Text = layout.FileName;
            suggestedName = layout == layouts[0] ? $"Мой шаблон · {category}" : layout.Name;
            sheets = layout.Sheets.ToDictionary(sheet => sheet.Template.Category, sheet => new SheetDraft(sheet));
            sheetPanels = sheets.ToDictionary(sheet => sheet.Key, sheet => BuildSheet(sheet.Key, sheet.Value));
            status.Text = "";
            ShowSheet();
        }

        ExportLayout CurrentLayout(string name) => FarmDatabase.NormalizeExportLayout(new(name, category, fileName.Text, categories.Select(section => sheets[section].Read()).ToArray()));
        Load(layouts[0]);
        sheetChoice.SelectionChanged += (_, _) => ShowSheet();
        source.SelectionChanged += (_, _) => Load(Ui.Selected<ExportLayout>(source));
        if (FarmRules.ManageData(user.Role))
            dialog.AddAction("Сохранить шаблон…", (_, _) =>
            {
                var save = new FormDialog(dialog, "Сохранить шаблон экспорта", category, 500, 320, Animate);
                var name = new TextBox
                {
                    Text = suggestedName,
                    MaxLength = 100
                };
                AddField(save.Fields, "Имя шаблона", name);
                var note = Ui.Text("Существующий шаблон с таким именем будет обновлён.", 13, "Muted");
                note.Margin = new Thickness(0, 8, 0, 0);
                save.Fields.Children.Add(note);
                save.Save("Сохранить", async () =>
                {
                    var draft = CurrentLayout(name.Text);
                    await Task.Run(() => db.SaveExportLayout(user, draft));
                    suggestedName = draft.Name;
                    status.Text = $"Шаблон «{draft.Name}» сохранён.";
                });
                save.ShowDialog();
            });
        var export = dialog.AddAction("Выгрузить Excel", async (_, _) =>
        {
            status.Text = "";
            await dialog.Run(async () =>
            {
                var layout = CurrentLayout("");
                var picker = new SaveFileDialog
                {
                    Title = "Сохранить Excel-файл",
                    Filter = "Книга Excel (*.xlsx)|*.xlsx",
                    FileName = layout.FileName,
                    DefaultExt = ".xlsx",
                    AddExtension = true
                };
                if (picker.ShowDialog(dialog) != true)
                    return;
                status.Text = "Формируем книгу…";
                var path = picker.FileName;
                await Task.Run(() => db.Export(user, path, layout));
                status.Text = $"Сохранено · {Path.GetFileName(path)}";
            });
            if (status.Text == "Формируем книгу…")
                status.Text = "";
        }, style: "PrimaryButton");
        export.IsDefault = true;
        dialog.ShowDialog();
    }

    private sealed class SheetDraft(ExportSheet source)
    {
        public TextBox Name { get; } = new()
        {
            Text = source.Name
        };
        public TextBox HeaderRow { get; } = new()
        {
            Text = source.Template.HeaderRow.ToString(CultureInfo.InvariantCulture)
        };
        public TextBox DataRow { get; } = new()
        {
            Text = source.Template.DataRow.ToString(CultureInfo.InvariantCulture)
        };
        public ColumnDraft[] Columns { get; } = source.Template.Columns.Select(column => new ColumnDraft(column)).ToArray();

        public ExportSheet Read() => new(Name.Text, source.Template with { HeaderRow = IntInput(HeaderRow.Text), DataRow = IntInput(DataRow.Text), Columns = Columns.Select(column => new TemplateColumn(column.Field, column.Position.Text.Trim().ToUpperInvariant(), column.Header.Text.Trim())).ToArray() });
    }

    private sealed class ColumnDraft(TemplateColumn source)
    {
        public string Field => source.Field;
        public TextBox Position { get; } = new()
        {
            Text = source.Column,
            MaxLength = 3
        };
        public TextBox Header { get; } = new()
        {
            Text = source.Header
        };
    }
}
