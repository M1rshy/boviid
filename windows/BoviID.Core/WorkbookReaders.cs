using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace BoviID.Core;

public sealed record ImportField(int Column, string Heading, string Value);
internal sealed record ImportCell(string Text, double? Serial = null, TimeSpan? Time = null);
internal sealed record SourceRow(string Sheet, int Line, string Category, Dictionary<string, string> Fields, string Details, string Issue, Dictionary<int, ImportCell> Cells, Dictionary<int, ImportCell> Headers, Dictionary<int, string> Keys, bool Date1904)
{
    internal string? TemplateDateFormat { get; init; }
    internal bool IsMapped { get; init; }
    public string Get(string key) => Fields.GetValueOrDefault(key, "");
    public string Reference => string.Join(" / ", new[] { "number", "inj", "animal_ref", "code" }.Select(Get).Where(x => x.Length > 0));
    public bool CanLinkAnimal => Category is not ("" or "registry" or "bulls" or "feed");
    public IReadOnlyList<ImportField> FormFields => Headers.Keys.Union(Cells.Keys).Order().Select(column => new ImportField(column, Heading(column), Cells.GetValueOrDefault(column)?.Text ?? "")).ToArray();

    private string Heading(int column) => Headers.GetValueOrDefault(column)?.Text ?? $"Столбец {column}";
}

public sealed class WorkbookImport
{
    internal WorkbookImport(string name, IReadOnlyList<SourceRow> rows) => (Name, Rows) = (name, rows);
    public string Name { get; }
    internal IReadOnlyList<SourceRow> Rows { get; }

    internal SourceRow Find(ImportIssue issue) => Rows.FirstOrDefault(row => row.Sheet == issue.Sheet && row.Line == issue.Line) ?? throw new ArgumentException("Строка отсутствует в открытой книге.");
    public IReadOnlyList<ImportField> ReviewFields(ImportIssue issue) => Find(issue).FormFields;
    public bool CanLinkAnimal(ImportIssue issue) => Find(issue).CanLinkAnimal;
}

internal static partial class WorkbookReader
{
    private const int HeaderSearchRows = 30;
    private static readonly Dictionary<string, string[]> FieldLabels = new()
    {
        ["number"] = ["Инв. №", "Инв. № коровы", "Инвентарный номер", "Animal ID"],
        ["inj"] = ["ИНЖ", "Индивидуальный номер животного"],
        ["animal_ref"] = ["Животное", "Номер животного"],
        ["name"] = ["Кличка"],
        ["sex"] = ["Пол"],
        ["breed"] = ["Порода"],
        ["birth"] = ["Дата рождения"],
        ["mother"] = ["Мать"],
        ["father"] = ["Отец"],
        ["origin"] = ["Происхождение"],
        ["origin_number"] = ["Номер страны происхождения"],
        ["arrival"] = ["Дата поступления"],
        ["group"] = ["Группа"],
        ["status"] = ["Статус"],
        ["notes"] = ["Примечание"],
        ["date"] = ["Дата", "Дата отёла", "Test date"],
        ["time"] = ["Время"],
        ["staff"] = ["Сотрудник", "Ветврач", "Ветеринар", "Техник"],
        ["shift"] = ["Смена"],
        ["milk"] = ["Удой, кг", "Milk (kg)"],
        ["fat"] = ["Жир, %", "Fat (%)"],
        ["protein"] = ["Белок, %", "Protein (%)"],
        ["diagnosis"] = ["Диагноз"],
        ["medicine"] = ["Препарат", "Препарат / метод"],
        ["hold"] = ["Ожидание по молоку, дн.", "Ожидание по молоку, дней"],
        ["kind"] = ["Мероприятие", "Событие", "Тип записи"],
        ["details"] = ["Описание", "Назначение / заключение"],
        ["disposal"] = ["Вид выбытия"],
        ["code"] = ["Код"],
        ["supplier"] = ["Поставщик"],
        ["country"] = ["Страна"],
        ["quantity"] = ["Количество, кг"],
        ["operation"] = ["Операция"],
        ["feed"] = ["Корм"]
    };
    private static readonly Dictionary<string, string> FieldsByLabel = FieldLabels.SelectMany(item => item.Value.Select(label => (Label: FarmRules.Key(label), Field: item.Key))).ToDictionary(item => item.Label, item => item.Field);
    private static readonly Dictionary<string, string> Sheets = new Dictionary<string, string>
    {
        ["Реестр"] = "registry",
        ["Осеменения"] = "breeding",
        ["Осеменение"] = "breeding",
        ["Отёлы"] = "calving",
        ["Отёл"] = "calving",
        ["Контрольные дойки"] = "milk",
        ["Удой"] = "milk",
        ["Ветжурнал"] = "treatment",
        ["Ветмероприятия"] = "vet",
        ["Здоровье"] = "health",
        ["Перемещения"] = "transfer",
        ["Выбытие"] = "disposal",
        ["Быки"] = "bulls",
        ["Корм"] = "feed",
        ["Воспроизводство"] = "history",
        ["История"] = "history"
    }.ToDictionary(item => FarmRules.Key(item.Key), item => item.Value);
    private static readonly HashSet<string> EventFields = ["number", "inj", "animal_ref", "date", "time", "staff", "shift", "kind", "milk", "fat", "protein"];
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "d.M.yyyy", "d.M.yy", "d/M/yyyy", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss"];
    public static WorkbookImport Read(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = OpenPackage(file);
        var book = document.WorkbookPart ?? throw new InvalidDataException("В файле отсутствует книга Excel.");
        var shared = book.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(item => item.InnerText).ToArray() ?? [];
        var styles = book.WorkbookStylesPart?.Stylesheet;
        var formats = styles?.CellFormats?.Elements<CellFormat>().Select(x => x.NumberFormatId?.Value ?? 0).ToArray() ?? [];
        var custom = styles?.NumberingFormats?.Elements<NumberingFormat>().Where(f => f.NumberFormatId != null).ToDictionary(f => f.NumberFormatId!.Value, f => f.FormatCode?.Value ?? "") ?? [];
        var workbook = book.Workbook ?? throw new InvalidDataException("В файле отсутствует книга Excel.");
        var date1904 = workbook.WorkbookProperties?.Date1904?.Value ?? false;
        var rows = new List<SourceRow>();
        bool foundHeadings = false;
        foreach (var sheet in workbook.Sheets?.Elements<Sheet>() ?? [])
        {
            var name = sheet.Name?.Value ?? "Лист";
            var label = FarmRules.Key(name);
            if (label is "описание" or "инструкция" || sheet.Id?.Value is not string id || book.GetPartById(id) is not WorksheetPart part)
                continue;
            var source = part.Worksheet?.GetFirstChild<SheetData>()?.Elements<Row>();
            if (source is null)
                continue;
            using var data = ReadRows(source, shared, formats, custom, date1904).GetEnumerator();
            var leading = new List<(int Line, Dictionary<int, ImportCell> Cells)>();
            int headerIndex = -1;
            int fallbackIndex = 0;
            int fallbackScore = -1;
            var namedCategory = Sheets.GetValueOrDefault(label);
            while (leading.Count < HeaderSearchRows && data.MoveNext())
            {
                var cells = data.Current.Cells;
                leading.Add(data.Current);
                var fields = HeaderKeys(cells).Values.ToHashSet();
                var category = namedCategory ?? Guess(fields, cells.Values.Select(x => FarmRules.Key(x.Text)).ToHashSet());
                if (IsHeader(category, fields))
                {
                    headerIndex = leading.Count - 1;
                    foundHeadings = true;
                    break;
                }

                if (fields.Count > fallbackScore)
                {
                    fallbackIndex = leading.Count - 1;
                    fallbackScore = fields.Count;
                }
            }

            if (leading.Count == 0)
                continue;
            var selected = headerIndex >= 0 ? headerIndex : fallbackIndex;
            var headers = leading[selected].Cells;
            var keys = HeaderKeys(headers);
            if (label == "история" && keys.ContainsValue("number"))
                foreach (var key in keys.Where(item => item.Value == "animal_ref").Select(item => item.Key).ToArray())
                    keys.Remove(key);
            var sheetCategory = namedCategory ?? Guess(keys.Values.ToHashSet(), headers.Values.Select(x => FarmRules.Key(x.Text)).ToHashSet());
            foreach (var row in leading.Skip(selected + 1))
                AddRow(row);
            while (data.MoveNext())
                AddRow(data.Current);
            void AddRow((int Line, Dictionary<int, ImportCell> Cells) row)
            {
                if (keys.Count > 0 && keys.All(item => row.Cells.TryGetValue(item.Key, out var cell) && FarmRules.Key(cell.Text) == FarmRules.Key(headers[item.Key].Text)))
                    return;
                if (sheetCategory is not ("registry" or "bulls" or "") && IsTotalsRow(row.Cells, keys))
                    return;
                rows.Add(Normalize(name, row.Line, sheetCategory, row.Cells, headers, keys, date1904));
            }
        }

        if (rows.Count == 0)
            throw new InvalidDataException(foundHeadings ? "В книге только заголовки. Заполните хотя бы одну строку на листе данных и сохраните Excel-файл." : "В книге нет таблицы для импорта. Скачайте шаблон BoviID и перенесите данные в его колонки.");
        return new WorkbookImport(Path.GetFileName(path), rows);
    }

    private static SpreadsheetDocument OpenPackage(Stream file)
    {
        try
        {
            return SpreadsheetDocument.Open(file, false);
        }
        catch (Exception error) when (error is OpenXmlPackageException or InvalidDataException or FileFormatException)
        {
            throw new InvalidDataException("Не удалось открыть книгу Excel. Откройте её в Excel, сохраните как .xlsx и повторите импорт.", error);
        }
    }

    private static Dictionary<int, string> HeaderKeys(Dictionary<int, ImportCell> cells) => cells.Select(item => (Column: item.Key, Field: FieldsByLabel.GetValueOrDefault(FarmRules.Key(item.Value.Text)))).Where(item => item.Field is not null).ToDictionary(item => item.Column, item => item.Field!);
    private static bool IsHeader(string category, HashSet<string> fields)
    {
        var identity = fields.Overlaps(["number", "inj", "animal_ref"]);
        return category switch
        {
            "registry" => fields.Overlaps(["number", "inj"]),
            "bulls" => fields.Contains("code"),
            "feed" => fields.IsSupersetOf(["date", "operation", "feed", "quantity"]),
            "milk" => identity && fields.IsSupersetOf(["date", "milk"]),
            "" => false,
            _ => identity && fields.Contains("date")
        };
    }

    private static bool IsTotalsRow(Dictionary<int, ImportCell> cells, Dictionary<int, string> keys)
    {
        var first = cells.First();
        return (FarmRules.Key(first.Value.Text) is "итого" or "всего" or "общийитог") && !keys.Any(item => item.Key != first.Key && item.Value is ("number" or "inj" or "animal_ref") && cells.ContainsKey(item.Key));
    }

    private static IEnumerable<(int Line, Dictionary<int, ImportCell> Cells)> ReadRows(IEnumerable<Row> source, string[] shared, uint[] formats, Dictionary<uint, string> custom, bool date1904)
    {
        int ordinal = 0;
        foreach (var row in source)
        {
            ordinal++;
            var cells = new Dictionary<int, ImportCell>();
            int previous = 0;
            foreach (var cell in row.Elements<Cell>())
            {
                var index = Column(cell.CellReference?.Value);
                previous = index > 0 ? index : previous + 1;
                var value = GetText(cell, shared, formats, custom, date1904);
                if (value.Text.Length > 0)
                    cells.Add(previous, value);
            }

            if (cells.Count > 0)
                yield return (row.RowIndex is { } line ? (int)line.Value : ordinal, cells);
        }
    }

    internal static SourceRow Correct(SourceRow source, IReadOnlyDictionary<int, string> changes, bool chosenAnimal)
    {
        var allowed = source.Headers.Keys.Union(source.Cells.Keys).ToHashSet();
        var cells = new Dictionary<int, ImportCell>(source.Cells);
        foreach (var (column, text) in changes)
        {
            if (!allowed.Contains(column))
                throw new ArgumentException("Столбец отсутствует в исходном листе.");
            var value = text.Trim();
            if (value.Length == 0)
                cells.Remove(column);
            else if (cells.GetValueOrDefault(column)?.Text != value)
                cells[column] = new(value);
        }

        return Normalize(source.Sheet, source.Line, source.Category, cells, source.Headers, source.Keys,
            source.Date1904, chosenAnimal, source.TemplateDateFormat, source.IsMapped);
    }

    private static SourceRow Normalize(string sheet, int line, string category, Dictionary<int, ImportCell> cells, Dictionary<int, ImportCell> headers, Dictionary<int, string> keys, bool date1904, bool chosenAnimal = false, string? templateDateFormat = null, bool isMapped = false)
    {
        var fields = new Dictionary<string, string>();
        var notes = new List<string>();
        var issue = category.Length == 0 ? "Лист не распознан. Проверьте заголовки в Excel." : "";
        foreach (var (column, cell) in cells.OrderBy(entry => entry.Key))
        {
            var key = keys.GetValueOrDefault(column, "");
            if (chosenAnimal && key is ("number" or "inj" or "animal_ref"))
                continue;
            var header = headers.GetValueOrDefault(column)?.Text ?? $"Столбец {column}";
            var value = cell.Text;
            if (key is "date" or "birth" || isMapped && key == "arrival")
            {
                value = templateDateFormat is null or "" ? Date(value, cell.Serial, date1904) :
                    ParseMappedDate(cell, date1904, templateDateFormat);
                if (value.Length == 0)
                    issue = $"Неверная дата в поле «{header}»";
            }
            else if (key == "time" && cell.Time is { } time)
                value = time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            if (key.Length > 0)
            {
                if (fields.TryGetValue(key, out var first) && first != value)
                    issue = $"Разные значения в столбцах для поля «{FieldLabels[key][0]}»";
                fields[key] = value;
            }

            if (!EventFields.Contains(key) && (!isMapped || key is "notes" or "details" or "disposal"))
                notes.Add(isMapped ? $"{FieldLabels[key][0]}: {value}" : $"{header}: {cell.Text}");
        }

        return new SourceRow(sheet, line, category, fields, string.Join(" · ", notes), issue, cells, headers, keys, date1904)
        {
            TemplateDateFormat = templateDateFormat,
            IsMapped = isMapped
        };
    }

    private static string Guess(HashSet<string> fields, HashSet<string> labels)
    {
        if (fields.Contains("code") && fields.Contains("breed"))
            return "bulls";
        if (fields.Contains("feed") && fields.Contains("quantity"))
            return "feed";
        if (fields.Contains("inj") && fields.Contains("number") && (fields.Contains("status") || fields.Contains("breed")))
            return "registry";
        if (fields.Contains("milk"))
            return "milk";
        if (fields.Contains("diagnosis") || fields.Contains("medicine"))
            return "health";
        if (labels.Contains("видвыбытия"))
            return "disposal";
        if (labels.Contains("откуда") && labels.Contains("куда"))
            return "transfer";
        if (labels.Contains("датаотела"))
            return "calving";
        if (labels.Contains("бык"))
            return "breeding";
        return fields.Contains("kind") ? "history" : "";
    }

    internal static int Column(string? reference)
    {
        int value = 0;
        if (reference is null)
            return value;
        foreach (var c in reference)
        {
            if (c is < 'A' or > 'Z')
                break;
            value = checked(value * 26 + c - 'A' + 1);
        }

        return value;
    }

    internal static string Date(string value, double? serial = null, bool date1904 = false)
    {
        if (DateTime.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date))
            return date.ToString("yyyy-MM-dd");
        return serial is { } number && ExcelDate(number, date1904) is { } converted ? converted.ToString("yyyy-MM-dd") : "";
    }

    private static DateTime? ExcelDate(double serial, bool date1904)
    {
        if (!double.IsFinite(serial) || serial < 1 || serial > 2_900_000)
            return null;
        try
        {
            return DateTime.FromOADate(date1904 ? serial + 1462 : serial < 60 ? serial + 1 : serial);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static ImportCell GetText(Cell cell, string[] shared, uint[] formats, Dictionary<uint, string> custom, bool date1904)
    {
        var text = (cell.CellValue?.Text ?? "").Trim();
        var type = cell.DataType?.Value;
        if (type == CellValues.SharedString)
            return new(int.TryParse(text, out var index) && index >= 0 && index < shared.Length ? shared[index].Trim() : "");
        if (type == CellValues.InlineString)
            return new(cell.InlineString?.InnerText.Trim() ?? "");
        if (type == CellValues.Boolean)
            return new(text == "1" ? "True" : "False");
        if (type == CellValues.Error)
            return new(text);
        if (type != null && type != CellValues.Number)
            return new(text);
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num))
            return new(text);
        var styleIndex = cell.StyleIndex?.Value ?? 0;
        var code = styleIndex < formats.Length ? formats[styleIndex] : 0;
        var format = custom.GetValueOrDefault(code, "").ToLowerInvariant();
        var hasDate = code is >= 14 and <= 17 or 22 or >= 27 and <= 36 or >= 50 and <= 58 || format.Contains('y') || format.Contains('d');
        var hasTime = code is >= 18 and <= 21 or >= 45 and <= 47 || format.Contains('h') && format.Contains('s');
        if (hasDate && ExcelDate(num, date1904) is { } date)
            return new(date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), num, date.TimeOfDay);
        if (hasTime && !hasDate && num is >= 0 and < 1)
        {
            var time = TimeSpan.FromSeconds(Math.Round(num * 86400));
            return new(time.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture), num, time);
        }

        return new(num.ToString("G", CultureInfo.InvariantCulture), num);
    }
}
