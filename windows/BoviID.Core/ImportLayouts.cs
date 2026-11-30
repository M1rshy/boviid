using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace BoviID.Core;

public sealed record ImportLayout(long Id, string Name, string Category, string Sheet, int HeaderRow, int DataRow,
    string SkippedRows, string DateFormat, IReadOnlyDictionary<int, string> Columns);
public sealed record ImportCategory(string Key, string Name, IReadOnlyList<ImportColumnField> Fields);
public sealed record ImportColumnField(string Key, string Label);
public sealed record ImportSheetColumn(int Column, string Address, string Heading, string Example, string SuggestedField);

public sealed partial class FarmDatabase
{
    public static IReadOnlyList<ImportCategory> ImportCategories => WorkbookReader.ImportCategories;
    public static IReadOnlyList<string> ImportDateFormats { get; } = Array.AsReadOnly(new[]
    {
        "", "dd.MM.yyyy", "d.M.yyyy", "dd/MM/yyyy", "MM/dd/yyyy", "yyyy-MM-dd", "yyyy/MM/dd", "dd-MM-yyyy"
    });

    public IReadOnlyList<ImportLayout> GetImportLayouts(FarmSession session)
    {
        using var db = Connect();
        Require(db, null, session, FarmRules.ManageData);
        return Read(db, null, "SELECT id,name,layout FROM wpf_import_templates ORDER BY name",
            row => (JsonSerializer.Deserialize<ImportLayout>(Text(row, 2)) ?? throw new InvalidDataException("Повреждён шаблон импорта."))
                with { Id = row.GetInt64(0), Name = Text(row, 1) });
    }

    public long SaveImportLayout(FarmSession session, ImportLayout draft)
    {
        var layout = ValidateImportLayout(draft);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM wpf_import_templates WHERE fold_text(name)=$name AND id<>$id)",
            ("$name", layout.Name.ToLowerInvariant()), ("$id", layout.Id)) != 0)
            throw new ArgumentException("Шаблон с таким названием уже существует.");
        var payload = JsonSerializer.Serialize(layout);
        long id = layout.Id;
        if (id == 0)
        {
            using var insert = Command(db, tx, "INSERT INTO wpf_import_templates(name,layout) VALUES($name,$layout) RETURNING id",
                ("$name", layout.Name), ("$layout", payload));
            id = (long)insert.ExecuteScalar()!;
        }
        else
        {
            using var update = Command(db, tx, "UPDATE wpf_import_templates SET name=$name,layout=$layout WHERE id=$id",
                ("$name", layout.Name), ("$layout", payload), ("$id", id));
            if (update.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Шаблон уже удалён. Обновите список.");
        }
        Audit(db, tx, session, "Шаблон импорта сохранён", layout.Name, layout.Sheet);
        tx.Commit();
        return id;
    }

    public void DeleteImportLayout(FarmSession session, ImportLayout layout)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        using var command = Command(db, tx, "DELETE FROM wpf_import_templates WHERE id=$id", ("$id", layout.Id));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Шаблон уже удалён.");
        Audit(db, tx, session, "Шаблон импорта удалён", layout.Name);
        tx.Commit();
    }

    public IReadOnlyList<string> ListImportSheets(FarmSession session, string path)
    {
        Require(session, FarmRules.ManageData);
        return WorkbookReader.ListSheets(path);
    }

    public IReadOnlyList<ImportSheetColumn> DescribeImportSheet(FarmSession session, string path, string sheet, int header, int start)
    {
        Require(session, FarmRules.ManageData);
        ValidateImportRows(header, start);
        return WorkbookReader.DescribeSheet(path, sheet, header, start);
    }

    public WorkbookImport OpenWorkbook(FarmSession session, string path, ImportLayout layout)
    {
        Require(session, FarmRules.ManageData);
        return WorkbookReader.ReadMapped(path, ValidateImportLayout(layout));
    }

    private static void ValidateImportRows(int header, int start)
    {
        if (header is < 1 or >= 1_048_576 || start <= header || start > 1_048_576)
            throw new ArgumentException("Строка начала данных должна идти после строки заголовков. Допустимы строки 1–1 048 576.");
    }

    private static ImportLayout ValidateImportLayout(ImportLayout input)
    {
        var name = input.Name.Trim();
        var sheet = input.Sheet.Trim();
        if (name.Length is < 1 or > 100)
            throw new ArgumentException("Введите название шаблона длиной до 100 символов.");
        if (sheet.Length is < 1 or > 31)
            throw new ArgumentException("Выберите лист Excel.");
        ValidateImportRows(input.HeaderRow, input.DataRow);
        _ = WorkbookReader.SkipRanges(input.SkippedRows);
        var category = ImportCategories.SingleOrDefault(item => item.Key == input.Category)
            ?? throw new ArgumentException("Выберите, какие данные импортировать.");
        var mapping = input.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (mapping.Any(pair => pair.Key is < 1 or > 16_384 || !category.Fields.Any(field => field.Key == pair.Value)))
            throw new ArgumentException("В шаблоне есть недопустимый столбец или поле.");
        var fields = mapping.Values.ToHashSet();
        if (fields.Count != mapping.Count)
            throw new ArgumentException("Сопоставьте каждое поле только с одним столбцом.");
        if (!WorkbookReader.HasRequiredFields(input.Category, fields))
            throw new ArgumentException(input.Category switch
            {
                "registry" => "Сопоставьте ИНЖ или инвентарный номер.",
                "milk" => "Сопоставьте идентификатор животного, дату и удой.",
                "feed" => "Сопоставьте дату, операцию, корм и количество.",
                "bulls" => "Сопоставьте код быка.",
                _ => "Сопоставьте идентификатор животного и дату."
            });
        if (!ImportDateFormats.Contains(input.DateFormat))
            throw new ArgumentException("Выберите поддерживаемый формат даты.");
        return input with { Name = name, Sheet = sheet, Columns = mapping };
    }
}

internal static partial class WorkbookReader
{
    private static readonly (string Key, string Name, string Fields)[] MappingFields =
    [
        ("registry", "Реестр животных", "number inj name sex breed birth mother father origin origin_number arrival group status notes"),
        ("milk", "Контрольные дойки", "number inj animal_ref date time shift staff milk fat protein details"),
        ("breeding", "Осеменения", "number inj animal_ref date time shift staff details"),
        ("calving", "Отёлы", "number inj animal_ref date time shift staff details"),
        ("treatment", "Лечение", "number inj animal_ref date time shift staff diagnosis medicine hold details"),
        ("vet", "Ветеринарные мероприятия", "number inj animal_ref date time shift staff kind diagnosis medicine hold details"),
        ("health", "Здоровье", "number inj animal_ref date time shift staff kind diagnosis medicine hold details"),
        ("transfer", "Перемещения", "number inj animal_ref date time shift staff details"),
        ("disposal", "Выбытие", "number inj animal_ref date time shift staff disposal details"),
        ("history", "История событий", "number inj animal_ref date time shift staff kind milk fat protein diagnosis medicine hold details"),
        ("bulls", "Быки", "code name breed supplier country"),
        ("feed", "Корм", "date operation feed quantity supplier staff shift notes")
    ];

    private static readonly Lazy<IReadOnlyList<ImportCategory>> Categories = new(BuildCategories);
    internal static IReadOnlyList<ImportCategory> ImportCategories => Categories.Value;

    private static IReadOnlyList<ImportCategory> BuildCategories() =>
        MappingFields.Select(item => new ImportCategory(item.Key, item.Name,
            item.Fields.Split(' ').Select(key => new ImportColumnField(key, FieldLabels[key][0])).ToArray())).ToArray();

    internal static bool HasRequiredFields(string category, HashSet<string> fields) => IsHeader(category, fields);

    internal static IReadOnlyList<string> ListSheets(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = OpenPackage(stream);
        return document.WorkbookPart?.Workbook?.Sheets?.Elements<Sheet>().Where(sheet => sheet.Name?.Value is not null)
            .Select(sheet => sheet.Name?.Value ?? "").ToArray() ?? [];
    }

    internal static IReadOnlyList<ImportSheetColumn> DescribeSheet(string path, string sheet, int header, int start) =>
        ReadSelectedSheet(path, sheet, (source, _) =>
        {
            var sample = source.Where(row => row.Line == header || row.Line >= start).Take(26).ToArray();
            var headings = sample.FirstOrDefault(row => row.Line == header).Cells ?? [];
            var data = sample.Where(row => row.Line >= start).ToArray();
            var columns = headings.Keys.Concat(data.SelectMany(row => row.Cells.Keys)).Distinct().Order();
            return columns.Select(column =>
            {
                var heading = headings.GetValueOrDefault(column)?.Text ?? "";
                var example = data.Select(row => row.Cells.GetValueOrDefault(column)?.Text).FirstOrDefault(value => value is not null) ?? "";
                return new ImportSheetColumn(column, ColumnAddress(column), heading, example,
                    FieldsByLabel.GetValueOrDefault(FarmRules.Key(heading), ""));
            }).ToArray();
        });

    internal static WorkbookImport ReadMapped(string path, ImportLayout layout) => ReadSelectedSheet(path, layout.Sheet, (source, system1904) =>
    {
        var ranges = SkipRanges(layout.SkippedRows);
        var keys = layout.Columns.ToDictionary();
        var rows = new List<SourceRow>();
        var headers = layout.Columns.Keys.ToDictionary(column => column, column => new ImportCell(ColumnAddress(column)));
        var foundHeader = false;
        foreach (var (line, cells) in source)
        {
            if (line == layout.HeaderRow)
            {
                foundHeader = true;
                foreach (var column in layout.Columns.Keys)
                    if (cells.TryGetValue(column, out var header))
                        headers[column] = header;
            }
            if (line < layout.DataRow || ranges.Any(range => line >= range.First && line <= range.Last))
                continue;

            var mapped = cells.Where(pair => layout.Columns.ContainsKey(pair.Key)).ToDictionary();
            if (mapped.Count == 0)
                continue;
            if (layout.Category is not ("registry" or "bulls") && IsTotalsRow(mapped, keys))
                continue;
            rows.Add(Normalize(layout.Sheet, line, layout.Category, mapped, headers, keys,
                system1904, templateDateFormat: layout.DateFormat, isMapped: true));
        }
        if (!foundHeader)
            throw new InvalidDataException($"На листе «{layout.Sheet}» строка заголовков {layout.HeaderRow} пуста или отсутствует.");
        if (rows.Count == 0)
            throw new InvalidDataException($"На листе «{layout.Sheet}» нет строк с данными в выбранных столбцах. Проверьте начало данных и исключения.");
        return new WorkbookImport(Path.GetFileName(path), rows);
    });

    private static T ReadSelectedSheet<T>(string path, string name,
        Func<IEnumerable<(int Line, Dictionary<int, ImportCell> Cells)>, bool, T> read)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = OpenPackage(stream);
        var book = document.WorkbookPart ?? throw new InvalidDataException("В файле отсутствует книга Excel.");
        var workbook = book.Workbook ?? throw new InvalidDataException("В файле отсутствует книга Excel.");
        var sheet = workbook.Sheets?.Elements<Sheet>()
            .FirstOrDefault(item => string.Equals(item.Name?.Value, name, StringComparison.OrdinalIgnoreCase));
        if (sheet?.Id?.Value is not { } id || book.GetPartById(id) is not WorksheetPart part)
            throw new InvalidDataException($"Лист «{name}» отсутствует в книге. Выберите лист при применении шаблона.");
        var shared = book.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(item => item.InnerText).ToArray() ?? [];
        var styles = book.WorkbookStylesPart?.Stylesheet;
        var formats = styles?.CellFormats?.Elements<CellFormat>().Select(item => item.NumberFormatId?.Value ?? 0).ToArray() ?? [];
        var custom = styles?.NumberingFormats?.Elements<NumberingFormat>().Where(item => item.NumberFormatId != null)
            .ToDictionary(item => item.NumberFormatId!.Value, item => item.FormatCode?.Value ?? "") ?? [];
        var date1904 = workbook.WorkbookProperties?.Date1904?.Value ?? false;
        var source = part.Worksheet?.GetFirstChild<SheetData>()?.Elements<Row>() ?? [];
        return read(ReadRows(source, shared, formats, custom, date1904), date1904);
    }

    internal static IReadOnlyList<(int First, int Last)> SkipRanges(string value)
    {
        if (value.Length > 1000)
            throw new ArgumentException("Список строк для пропуска слишком длинный.");
        var result = new List<(int First, int Last)>();
        foreach (var chunk in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(chunk, @"\A(?<first>[0-9]{1,7})(?:\s*[-–]\s*(?<last>[0-9]{1,7}))?\z");
            if (!match.Success || !int.TryParse(match.Groups["first"].Value, out var first))
                throw new ArgumentException("Укажите номера или диапазоны строк через запятую, например 5, 9–12.");
            var last = match.Groups["last"].Success ? int.Parse(match.Groups["last"].Value, CultureInfo.InvariantCulture) : first;
            if (first < 1 || last < first || last > 1_048_576)
                throw new ArgumentException("Проверьте диапазоны строк для пропуска.");
            result.Add((first, last));
        }
        return result;
    }

    private static string ColumnAddress(int number)
    {
        var text = "";
        while (number > 0)
        {
            number--;
            text = (char)('A' + number % 26) + text;
            number /= 26;
        }
        return text;
    }

    private static string ParseMappedDate(ImportCell cell, bool date1904, string format) =>
        cell.Serial is { } serial ? Date(cell.Text, serial, date1904) :
        DateTime.TryParseExact(cell.Text, format, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
}
