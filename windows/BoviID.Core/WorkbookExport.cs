using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed record TemplateColumn([property: JsonPropertyName("field")] string Field, [property: JsonPropertyName("col")] string Column, [property: JsonPropertyName("head")] string Header);
public sealed record ExportTemplate(string Name, string Category, int HeaderRow, int DataRow, IReadOnlyList<TemplateColumn> Columns);
public sealed record ExportSheet(string Name, ExportTemplate Template);
public sealed record ExportLayout(string Name, string Category, string FileName, IReadOnlyList<ExportSheet> Sheets)
{
    public override string ToString() => Name;
}

public sealed partial class FarmDatabase
{
    public const string HerdWorkbook = "Вся книга";
    public const string EmployeesExport = "Сотрудники";
    private static readonly Dictionary<string, string> StandardColumns = new()
    {
        ["Реестр"] = "number:Инв. №|inj:ИНЖ|name:Кличка|sex:Пол|breed:Порода|birth:Дата рождения|mother:Мать|father:Отец|origin:Происхождение|group:Группа|status:Статус|notes:Примечание",
        ["Удой"] = "date:Дата|number:Инв. №|milk:Удой, кг|fat:Жир, %|protein:Белок, %|staff:Сотрудник|shift:Смена",
        ["Осеменение"] = "date:Дата|number:Инв. №|kind:Событие|details:Описание|staff:Сотрудник|shift:Смена",
        ["Отёлы"] = "date:Дата отёла|number:Инв. № коровы|kind:Событие|details:Описание|staff:Сотрудник|shift:Смена",
        ["Воспроизводство"] = "date:Дата|number:Инв. №|kind:Событие|details:Описание|staff:Сотрудник|shift:Смена",
        ["Здоровье"] = "date:Дата|number:Инв. №|kind:Мероприятие|diagnosis:Диагноз|medicine:Препарат / метод|milk_hold_days:Ожидание по молоку, дней|staff:Ветеринар|shift:Смена|details:Назначение / заключение",
        ["Перемещения"] = "date:Дата|number:Инв. №|kind:Событие|details:Описание|staff:Сотрудник|shift:Смена",
        ["Корм"] = "date:Дата|transaction:Операция|feed:Корм|quantity_kg:Количество, кг|supplier:Поставщик|staff:Сотрудник|shift:Смена|notes:Примечание",
        ["История"] = "date:Дата|time:Время|number:Инв. №|animal:Животное|kind:Событие|details:Описание|staff:Сотрудник|shift:Смена",
        ["Быки"] = "code:Код|name:Кличка|breed:Порода|supplier:Поставщик|country:Страна",
        [EmployeesExport] = "name:ФИО|role:Роль|status:Статус учётной записи"
    };
    public static IReadOnlyList<string> ExportCategories => StandardColumns.Keys.ToArray();

    private static IEnumerable<string> Sections(string category) => category == HerdWorkbook ? ExportCategories.Where(item => item != EmployeesExport) : [category];
    public ExportTemplate StandardTemplate(string category)
    {
        if (!StandardColumns.TryGetValue(category, out var fields))
            throw new ArgumentException("Выберите раздел экспорта.");
        return new($"Стандарт · {category}", category, 1, 2, fields.Split('|').Select((field, index) =>
        {
            var data = field.Split(':', 2);
            return new TemplateColumn(data[0], ColumnName(index + 1), data[1]);
        }).ToArray());
    }

    public IReadOnlyList<ExportTemplate> Templates(FarmSession session, string category)
    {
        Require(session, role => FarmRules.ManageData(role) || category == "Корм" && FarmRules.ManageFeed(role));
        var defaultTemplate = StandardTemplate(category);
        using var db = Connect();
        return [defaultTemplate, .. ReadTemplates(db, null, category)];
    }

    private static List<ExportTemplate> ReadTemplates(SqliteConnection db, SqliteTransaction? tx, string category) => Read(db, tx, "SELECT name,cat,header_row,data_row,mapping FROM templates WHERE cat=$cat AND name NOT LIKE 'Стандарт · %' ORDER BY name", row => new ExportTemplate(Text(row, 0), Text(row, 1), row.GetInt32(2), row.GetInt32(3), JsonSerializer.Deserialize<TemplateColumn[]>(Text(row, 4)) ?? []), ("$cat", category));
    public void SaveTemplate(FarmSession session, ExportTemplate template)
    {
        Require(session, FarmRules.ManageData);
        if (string.IsNullOrWhiteSpace(template.Name) || template.Name.StartsWith("Стандарт · "))
            throw new ArgumentException("Введите название своего шаблона.");
        if (!StandardColumns.ContainsKey(template.Category))
            throw new ArgumentException("Выберите раздел экспорта.");
        ValidateTemplate(template);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        Exec(db, tx, """
            INSERT INTO templates(name,cat,header_row,data_row,mapping) VALUES($name,$cat,$head,$data,$map)
            ON CONFLICT(name,cat) DO UPDATE SET header_row=excluded.header_row,data_row=excluded.data_row,mapping=excluded.mapping
            """, ("$name", template.Name.Trim()), ("$cat", template.Category), ("$head", template.HeaderRow), ("$data", template.DataRow), ("$map", JsonSerializer.Serialize(template.Columns)));
        Audit(db, tx, session, "Шаблон сохранён", template.Name, template.Category);
        tx.Commit();
    }

    public void Export(FarmSession session, string path, string category, ExportTemplate? custom = null)
    {
        Require(session, role => FarmRules.ManageData(role) || category == "Корм" && FarmRules.ManageFeed(role));
        if (custom is not null && category != custom.Category)
            throw new ArgumentException("Шаблон относится к другому разделу.");
        var sheets = Sections(category).Select(tab => new ExportSheet(tab, custom ?? StandardTemplate(tab))).ToArray();
        WriteExcel(path, sheets);
    }

    public IReadOnlyList<ExportLayout> ExportLayouts(FarmSession session, string category)
    {
        Require(session, role => FarmRules.ManageData(role) || category == "Корм" && FarmRules.ManageFeed(role));
        var name = $"Стандарт · {category}";
        var fileName = category == HerdWorkbook ? "Паспорт стада.xlsx" : category + ".xlsx";
        var standard = new ExportLayout(name, category, fileName, Sections(category).Select(tab => new ExportSheet(tab, StandardTemplate(tab))).ToArray());
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        var saved = Read(db, tx, "SELECT layout FROM wpf_export_layouts WHERE category=$cat ORDER BY name", row => JsonSerializer.Deserialize<ExportLayout>(Text(row, 0))!, ("$cat", category));
        if (category != HerdWorkbook)
        {
            var old = ReadTemplates(db, tx, category);
            saved.AddRange(old.Select(template => new ExportLayout(template.Name, category, fileName, [new(category, template)])));
        }

        return [standard, .. saved.DistinctBy(layout => layout.Name).OrderBy(layout => layout.Name)];
    }

    public void SaveExportLayout(FarmSession session, ExportLayout layout)
    {
        Require(session, FarmRules.ManageData);
        layout = NormalizeExportLayout(layout);
        if (layout.Name.Length is 0 or > 100 || layout.Name.StartsWith("Стандарт · ", StringComparison.Ordinal))
            throw new ArgumentException("Укажите собственное имя шаблона длиной от 1 до 100 символов.");
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        Exec(db, tx, """
            INSERT INTO wpf_export_layouts(category,name,layout) VALUES($category,$name,$layout)
            ON CONFLICT(category,name) DO UPDATE SET layout=excluded.layout
            """, ("$category", layout.Category), ("$name", layout.Name), ("$layout", JsonSerializer.Serialize(layout)));
        Audit(db, tx, session, "Шаблон сохранён", layout.Name, layout.Category);
        tx.Commit();
    }

    public void Export(FarmSession session, string path, ExportLayout layout)
    {
        Require(session, role => FarmRules.ManageData(role) || layout.Category == "Корм" && FarmRules.ManageFeed(role));
        if (!Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Сохраните книгу с расширением .xlsx.");
        WriteExcel(path, NormalizeExportLayout(layout).Sheets);
    }

    public static ExportLayout NormalizeExportLayout(ExportLayout layout)
    {
        if (layout.Category != HerdWorkbook && !StandardColumns.ContainsKey(layout.Category))
            throw new ArgumentException("Выберите раздел экспорта.");
        var sections = Sections(layout.Category).ToHashSet();
        if (sections.Count != layout.Sheets.Count || !sections.SetEquals(layout.Sheets.Select(sheet => sheet.Template.Category)))
            throw new ArgumentException("Листы шаблона не соответствуют выбранному разделу.");
        var file = layout.FileName.Trim();
        if (!file.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            file += ".xlsx";
        var stem = file[..^5];
        if (stem.Length == 0 || file.Length > 240 || stem.EndsWith('.') || stem.EndsWith(' ') || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || file.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0 || Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("Введите допустимое имя Excel-файла без пути к папке.");
        var sheets = layout.Sheets.Select(sheet => sheet with { Name = sheet.Name.Trim() }).ToArray();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            var title = sheet.Name;
            if (title.Length is 0 or > 31 || title.IndexOfAny(['/', '\\', '?', '*', ':', '[', ']']) >= 0 || title.Any(char.IsControl) || title.StartsWith('\'') || title.EndsWith('\'') || title.Equals("History", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Проверьте имя листа «{sheet.Template.Category}». Допустимо от 1 до 31 символа, без / \\ ? * : [ ] и апострофов по краям. Имя History зарезервировано.");
            if (!used.Add(title))
                throw new ArgumentException($"Название листа «{title}» повторяется.");
            ValidateTemplate(sheet.Template);
        }

        return layout with
        {
            Name = layout.Name.Trim(),
            FileName = file,
            Sheets = sheets
        };
    }

    private void WriteExcel(string path, IReadOnlyList<ExportSheet> layout)
    {
        var target = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".boviid-{Guid.NewGuid():N}.xlsx");
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        try
        {
            using (var document = SpreadsheetDocument.Create(temporary, SpreadsheetDocumentType.Workbook))
            {
                var workbook = document.AddWorkbookPart();
                workbook.Workbook = new Workbook(new Sheets());
                var sheets = workbook.Workbook.GetFirstChild<Sheets>()!;
                uint sheetId = 1;
                foreach (var (name, template) in layout)
                {
                    ValidateTemplate(template);
                    var worksheet = workbook.AddNewPart<WorksheetPart>();
                    sheets.Append(new Sheet { Id = workbook.GetIdOfPart(worksheet), SheetId = sheetId++, Name = name });
                    WriteSheet(worksheet, template, ReadExport(db, tx, template.Category));
                }

                workbook.Workbook.Save();
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void ValidateTemplate(ExportTemplate template)
    {
        if (template.HeaderRow < 1 || template.HeaderRow >= template.DataRow || template.DataRow > 1_048_576)
            throw new ArgumentException("Строка данных должна идти после заголовка и помещаться на листе Excel.");
        if (template.Columns.Count == 0 || template.Columns.Any(x => x.Column.Length is < 1 or > 3 || x.Column.Any(letter => letter is < 'A' or > 'Z') || WorkbookReader.Column(x.Column) > 16_384))
            throw new ArgumentException("Введите буквы существующих колонок, например A, B или AA.");
        if (template.Columns.Select(x => x.Column).Distinct().Count() != template.Columns.Count)
            throw new ArgumentException("У каждой колонки должна быть своя буква.");
    }

    private static void WriteSheet(WorksheetPart part, ExportTemplate template, List<Dictionary<string, object?>> rows)
    {
        if (rows.Count > 1_048_577 - template.DataRow)
            throw new InvalidOperationException("Данные выходят за размер листа Excel.");
        using var writer = OpenXmlWriter.Create(part);
        writer.WriteStartElement(new Worksheet());
        var columns = template.Columns.OrderBy(x => WorkbookReader.Column(x.Column)).ToArray();
        if (template.Category == EmployeesExport)
        {
            writer.WriteStartElement(new Columns());
            foreach (var column in columns)
            {
                var index = (uint)WorkbookReader.Column(column.Column);
                var longest = rows.Select(row => row.GetValueOrDefault(column.Field)?.ToString()?.Length ?? 0).DefaultIfEmpty(0).Max();
                writer.WriteElement(new Column { Min = index, Max = index, Width = Math.Clamp(Math.Max(column.Header.Length, longest) + 4, 15, 55), CustomWidth = true });
            }

            writer.WriteEndElement();
        }

        writer.WriteStartElement(new SheetData());
        writer.WriteStartElement(new Row { RowIndex = (uint)template.HeaderRow });
        foreach (var column in columns)
            writer.WriteElement(ExcelCell(column.Column + template.HeaderRow, column.Header));
        writer.WriteEndElement();
        for (int i = 0; i < rows.Count; i++)
        {
            var index = template.DataRow + i;
            writer.WriteStartElement(new Row { RowIndex = (uint)index });
            foreach (var column in columns)
                writer.WriteElement(ExcelCell(column.Column + index, rows[i].GetValueOrDefault(column.Field)));
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static Cell ExcelCell(string reference, object? value)
    {
        if (value is long or int or double or decimal)
            return new Cell
            {
                CellReference = reference,
                DataType = CellValues.Number,
                CellValue = new CellValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "")
            };
        return new Cell(new InlineString(new Text(value?.ToString() ?? "") { Space = SpaceProcessingModeValues.Preserve }))
        {
            CellReference = reference,
            DataType = CellValues.InlineString
        };
    }

    private static List<Dictionary<string, object?>> ReadExport(SqliteConnection db, SqliteTransaction tx, string category)
    {
        if (category == EmployeesExport)
            return ReadAccounts(db, tx).Select(account => new Dictionary<string, object?> { ["name"] = account.Name, ["role"] = account.RoleLabel, ["status"] = account.StatusLabel }).ToList();
        var sql = category switch
        {
            "Реестр" => "SELECT inventory_number number,inj,name,sex,breed,birth,mother,father,origin,grp 'group',status,notes FROM animals WHERE trashed_utc IS NULL ORDER BY inventory_number,number",
            "Корм" => "SELECT dt 'date',op 'transaction',feed,kg quantity_kg,supplier,staff,shift,notes FROM feed ORDER BY dt,id",
            "Быки" => "SELECT code,name,breed,supplier,country FROM bulls ORDER BY code",
            _ => """
                SELECT e.dt 'date',e.tm 'time',a.inventory_number number,a.name animal,e.kind,e.details,e.staff,e.shift,
                e.milk,e.fat,e.protein,e.medicine,e.hold milk_hold_days,e.diagnosis
                FROM events e LEFT JOIN animals a ON a.number=e.number
                """ + (category switch
            {
                "Удой" => " WHERE e.kind='Удой'",
                "Осеменение" => " WHERE e.kind='Осеменение'",
                "Отёлы" => " WHERE e.kind='Отёл'",
                "Здоровье" => $" WHERE e.kind IN ({HealthFilter})",
                "Воспроизводство" => $" WHERE e.kind IN ({BreedingFilter})",
                "Перемещения" => " WHERE e.kind='Перемещение'",
                _ => ""
            }) + " ORDER BY e.dt,e.tm,e.id"
        };
        return Read(db, tx, sql, row => Enumerable.Range(0, row.FieldCount).ToDictionary(row.GetName, i => row.IsDBNull(i) ? null : row.GetValue(i)));
    }

    private static string ColumnName(int index)
    {
        var name = "";
        while (index > 0)
        {
            index--;
            name = (char)('A' + index % 26) + name;
            index /= 26;
        }

        return name;
    }
}
