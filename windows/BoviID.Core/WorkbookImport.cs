using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed record ImportSheet(string Name, int Added, int Existing, int Review);
public sealed record ImportIssue(string Sheet, int Line, string Reference, string Reason);
public sealed record ImportReviewResult(bool Added, string Message);
public sealed class ImportReport
{
    private readonly Dictionary<string, ImportSheet> sheets = new();
    private readonly List<ImportIssue> issues = [];
    public IReadOnlyList<ImportSheet> Sheets => sheets.Values.ToArray();
    public IReadOnlyList<ImportIssue> Issues => issues;
    public int Added => sheets.Values.Sum(s => s.Added);
    public int Existing => sheets.Values.Sum(s => s.Existing);
    public int Review => sheets.Values.Sum(s => s.Review);
    public bool LegacyHistory { get; internal init; }

    public void MarkReviewed(ImportIssue issue)
    {
        if (!issues.Remove(issue))
            return;
        var sheet = sheets[issue.Sheet];
        sheets[issue.Sheet] = sheet with
        {
            Review = sheet.Review - 1,
            Existing = sheet.Existing + 1
        };
    }

    internal void Count(SourceRow row, bool added, string? reason = null)
    {
        var sheet = sheets.GetValueOrDefault(row.Sheet, new(row.Sheet, 0, 0, 0));
        if (reason is not null)
            issues.Add(new(row.Sheet, row.Line, row.Reference, reason));
        sheets[row.Sheet] = reason is not null ? sheet with
        {
            Review = sheet.Review + 1
        }

        : added ? sheet with
        {
            Added = sheet.Added + 1
        }

        : sheet with
        {
            Existing = sheet.Existing + 1
        };
    }

    public void ExportIssues(string path)
    {
        static string Csv(string value)
        {
            if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') || value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@'))
                value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        using var file = new StreamWriter(path, false, new UTF8Encoding(true));
        file.WriteLine("Лист;Строка Excel;Идентификаторы;Причина");
        foreach (var issue in issues)
            file.WriteLine($"{Csv(issue.Sheet)};{issue.Line};{Csv(issue.Reference)};{Csv(issue.Reason)}");
    }
}

public sealed partial class FarmDatabase
{
    private static readonly Dictionary<string, string> StatusAliases = new()
    {
        ["встаде"] = "В стаде",
        ["активна"] = "В стаде",
        ["активен"] = "В стаде",
        ["продана"] = "Продана",
        ["продан"] = "Продана",
        ["продажа"] = "Продана",
        ["пала"] = "Мертва",
        ["пало"] = "Мертва",
        ["пал"] = "Мертва",
        ["падеж"] = "Мертва",
        ["мертва"] = "Мертва",
        ["погибла"] = "Мертва",
        ["погиб"] = "Мертва",
        ["гибель"] = "Мертва",
        ["убой"] = "Выбыла",
        ["выбыла"] = "Выбыла",
        ["выбыл"] = "Выбыла",
        ["выбракована"] = "Выбракована",
        ["выбракован"] = "Выбракована",
        ["уветеринара"] = "У ветеринара"
    };
    private static readonly Dictionary<string, string> GroupAliases = new()
    {
        ["дойное1"] = "Дойная 1",
        ["дойн1"] = "Дойная 1",
        ["дойнаягр1"] = "Дойная 1",
        ["дойное2"] = "Дойная 2",
        ["дойнаягр2"] = "Дойная 2",
        ["сухостойные"] = "Сухостой",
        ["телки36мес"] = "Тёлки 3–6 мес.",
        ["телки612мес"] = "Тёлки 6–12 мес."
    };
    private static readonly JsonSerializerOptions FingerprintJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public WorkbookImport OpenWorkbook(FarmSession session, string path)
    {
        Require(session, FarmRules.ManageData);
        try
        {
            return WorkbookReader.Read(path);
        }
        catch (IOException error)
        {
            throw new IOException("Не удалось прочитать файл. Проверьте, что он доступен, дождитесь окончания сохранения в Excel и повторите попытку.", error);
        }
        catch (System.Xml.XmlException error)
        {
            throw new InvalidDataException("Не удалось прочитать листы Excel. Откройте книгу в Excel и сохраните её заново как .xlsx.", error);
        }
    }

    public ImportReport Import(FarmSession session, WorkbookImport workbook, bool apply = false)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: !apply);
        Require(db, tx, session, FarmRules.ManageData);
        // Общий план импорта нужен и предпросмотру, и реальной записи, чтобы подсчёты совпадали.
        var registry = ImportRegistry(db, tx);
        var bulls = ImportBulls(db, tx);
        var seen = Read(db, tx, "SELECT fingerprint FROM imported_rows", r => Text(r, 0)).ToHashSet();
        var reviewed = Read(db, tx, "SELECT sheet,line,source_hash FROM wpf_import_reviews", r => (Sheet: Text(r, 0), Line: r.GetInt32(1), Hash: Text(r, 2))).ToLookup(entry => (entry.Sheet, entry.Line), entry => entry.Hash);
        var legacy = Setting(db, tx, "legacy_import_history") == "1";
        var report = new ImportReport
        {
            LegacyHistory = legacy
        };
        var affectedMilk = new HashSet<string>();
        using var fingerprint = Command(db, tx, "INSERT INTO imported_rows(fingerprint) VALUES($key)", ("$key", ""));
        foreach (var row in workbook.Rows.OrderBy(x => x.Category != "registry"))
        {
            var address = (row.Sheet, row.Line);
            if (reviewed.Contains(address) && reviewed[address].Contains(ReviewHash(row)))
            {
                report.Count(row, false);
                continue;
            }

            if (row.Issue.Length > 0)
            {
                report.Count(row, false, row.Issue);
                continue;
            }

            var (action, reason) = Plan(row, registry, bulls);
            if (reason is not null)
            {
                report.Count(row, false, reason);
                continue;
            }

            if (action is null)
            {
                report.Count(row, false);
                continue;
            }

            var digest = Fingerprint(row, action.Type == "event" ? action.Key : "");
            if (!seen.Add(digest))
            {
                report.Count(row, false);
                continue;
            }

            report.Count(row, true);
            if (!apply)
                continue;
            if (WriteImportAction(db, tx, row, action))
                affectedMilk.Add(action.Key);
            fingerprint.Parameters["$key"].Value = digest;
            fingerprint.ExecuteNonQuery();
        }

        if (apply)
        {
            foreach (var key in affectedMilk)
                UpdateMilk(db, tx, key);
            Audit(db, tx, session, "Импорт Excel", workbook.Name, $"Добавлено {report.Added}, на проверку {report.Review}, уже есть {report.Existing}");
            tx.Commit();
        }
        else
            tx.Rollback();
        return report;
    }

    public ImportReviewResult ResolveImportIssue(FarmSession session, WorkbookImport workbook, ImportIssue issue, IReadOnlyDictionary<int, string> changes, string? animalKey = null)
    {
        Require(session, FarmRules.ManageData);
        var source = workbook.Find(issue);
        var sourceHash = ReviewHash(source);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        if (Scalar(db, tx, "SELECT count(*) FROM wpf_import_reviews WHERE sheet=$sheet AND line=$line AND source_hash=$hash", ("$sheet", source.Sheet), ("$line", source.Line), ("$hash", sourceHash)) != 0)
            return new(false, "Эта исходная строка уже разобрана.");
        Animal? selected = null;
        if (animalKey is not null)
        {
            if (!source.CanLinkAnimal)
                throw new ArgumentException("Для этого листа исправьте исходные поля.");
            selected = GetAnimal(db, tx, animalKey) ?? throw new ArgumentException("Выбранный паспорт отсутствует.");
        }

        var row = WorkbookReader.Correct(source, changes, selected is not null);
        if (row.Issue.Length > 0)
            throw new ArgumentException(row.Issue);
        var (action, error) = Plan(row, ImportRegistry(db, tx), ImportBulls(db, tx), selected);
        if (error is not null)
            throw new ArgumentException(error);
        bool added = false;
        if (action is not null)
        {
            var digest = Fingerprint(row, action.Type == "event" ? action.Key : "");
            if (Scalar(db, tx, "SELECT count(*) FROM imported_rows WHERE fingerprint=$hash", ("$hash", digest)) == 0)
            {
                if (WriteImportAction(db, tx, row, action))
                    UpdateMilk(db, tx, action.Key);
                Exec(db, tx, "INSERT INTO imported_rows(fingerprint) VALUES($hash)", ("$hash", digest));
                added = true;
            }
        }

        Exec(db, tx, "INSERT INTO wpf_import_reviews(sheet,line,source_hash) VALUES($sheet,$line,$hash)", ("$sheet", source.Sheet), ("$line", source.Line), ("$hash", sourceHash));
        var differences = source.FormFields.Where(field => changes.TryGetValue(field.Column, out var input) && input.Trim() != field.Value).Select(field => $"{field.Heading}: {field.Value} → {changes[field.Column].Trim()}");
        var outcome = added ? "Строка добавлена" : "Запись уже есть";
        var link = selected is null ? "" : $"; паспорт {selected.DisplayName}, инв. № {selected.Inventory}, ИНЖ {selected.Inj}";
        Audit(db, tx, session, "Строка импорта проверена", $"{workbook.Name} · {source.Sheet}:{source.Line}", $"{outcome}{link}. {string.Join("; ", differences)}".TrimEnd());
        tx.Commit();
        return new(added, outcome + ".");
    }

    private static AnimalIndex ImportRegistry(SqliteConnection db, SqliteTransaction tx) => new(Read(db, tx, "SELECT number,inventory_number,inj,birth,trashed_utc IS NOT NULL FROM animals", row => new AnimalIdentity(Text(row, 0), FarmRules.Identity(Text(row, 1)), FarmRules.Identity(Text(row, 2)), WorkbookReader.Date(Text(row, 3)), row.GetBoolean(4))));
    private static HashSet<string> ImportBulls(SqliteConnection db, SqliteTransaction tx) => Read(db, tx, "SELECT code FROM bulls", row => Text(row, 0)).ToHashSet();
    private static string ReviewHash(SourceRow row)
    {
        var canonical = row.IsMapped
            ? JsonSerializer.Serialize(new { row.Category, row.TemplateDateFormat, Mapping = row.Keys.OrderBy(item => item.Key), row.FormFields }, FingerprintJson)
            : JsonSerializer.Serialize(row.FormFields, FingerprintJson);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static bool WriteImportAction(SqliteConnection db, SqliteTransaction tx, SourceRow row, ImportAction action)
    {
        switch (action.Type)
        {
            case "animal":
                WriteRegistryRow(db, tx, row, action.Key);
                return false;
            case "bull":
                Exec(db, tx, "INSERT INTO bulls(code,name,breed,supplier,country) VALUES($code,$name,$breed,$supplier,$country)", ("$code", action.Key), ("$name", row.Get("name")), ("$breed", row.Get("breed")), ("$supplier", row.Get("supplier")), ("$country", row.Get("country")));
                return false;
            case "feed":
                InsertFeed(db, tx, new(row.Get("date"), action.Kind, row.Get("feed"), action.Value!.Value, row.Get("supplier"), row.Get("staff"), row.Get("shift"), row.Get("notes")));
                return false;
            default:
                InsertEvent(db, tx, action.Key, action.Kind, row.Get("date"), row.Get("time"), row.Get("staff"), row.Get("shift"), row.Details, action.Value, Decimal(row.Get("fat")), Decimal(row.Get("protein")), row.Get("medicine"), action.Hold, row.Get("diagnosis"));
                return action.Kind == "Удой" && action.Value is not null;
        }
    }

    private static string Fingerprint(SourceRow row, string key)
    {
        // Match the legacy application's canonical JSON so the same workload can be re-imported across versions.
        static string Quote(string text) => JsonSerializer.Serialize(text, FingerprintJson);
        var facts = row.Fields.Where(pair => key.Length == 0 || pair.Key is not ("inj" or "number" or "animal_ref")).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{Quote(pair.Key)}: {Quote(pair.Value)}");
        var canonical = $"[{Quote(row.Category)}, {Quote(key)}, {{{string.Join(", ", facts)}}}, {Quote(row.Details)}]";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static double? Decimal(string value) => double.TryParse(value.Replace(" ", "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
    private static void WriteRegistryRow(SqliteConnection db, SqliteTransaction tx, SourceRow row, string key)
    {
        var source = row.Get("group");
        var group = GroupAliases.GetValueOrDefault(FarmRules.Key(source), source);
        var notes = new List<string>
        {
            row.Get("notes")
        };
        if (source.Length > 0 && source != group)
            notes.Add("Группа в источнике: " + source);
        if (row.Get("origin_number").Length > 0)
            notes.Add("Номер страны происхождения: " + row.Get("origin_number"));
        if (row.Get("arrival").Length > 0)
            notes.Add("Дата поступления: " + row.Get("arrival"));
        var status = row.Get("status");
        Upsert(db, tx, new Animal(key, row.Get("number"), row.Get("inj"), row.Get("name"), row.Get("sex"), row.Get("breed"), row.Get("birth"), row.Get("mother"), row.Get("father"), row.Get("origin"), group.Length > 0 ? group : "Не указана", status.Length == 0 ? "В стаде" : StatusAliases.GetValueOrDefault(FarmRules.Key(status), status), string.Join(" · ", notes.Where(x => x.Length > 0))));
    }

    private static (ImportAction? Action, string? Error) Plan(SourceRow row, AnimalIndex animals, HashSet<string> bulls, Animal? selected = null)
    {
        if (row.Category == "registry")
            return animals.AddOrRecognize(row);
        if (row.Category == "bulls")
        {
            var code = FarmRules.Identity(row.Get("code"));
            if (code.Length == 0)
                return (null, "Не указан код быка");
            return (bulls.Add(code) ? new("bull", code) : null, null);
        }

        if (row.Get("date").Length == 0)
            return (null, "Укажите дату в строке");
        if (row.Category == "feed")
        {
            var quantity = Decimal(row.Get("quantity"));
            var operation = FarmRules.Key(row.Get("operation")) switch
            {
                "поступление" => "Поступление",
                "выдача" => "Выдача",
                _ => ""
            };
            return quantity is > 0 && operation.Length > 0 && row.Get("feed").Length > 0 ? (new("feed", "", operation, quantity), null) : (null, "Укажите корм, операцию и положительное количество");
        }

        var (animal, error) = selected is null ? animals.Resolve(row) : (new AnimalIdentity(selected.Key, selected.Inventory, selected.Inj, WorkbookReader.Date(selected.Birth)), null);
        if (animal is null)
            return (null, error);
        if (animal.Birth.Length > 0 && string.CompareOrdinal(animal.Birth, row.Get("date")) > 0)
            return (null, "Дата события раньше даты рождения выбранного животного.");
        var milk = Decimal(row.Get("milk"));
        if (row.Category == "milk" && (milk == null || milk < 0))
            return (null, "Удой должен быть числом от нуля");
        var hold = row.Get("hold").Length == 0 ? 0 : Decimal(row.Get("hold"));
        if (hold is not double wait || wait < 0 || wait > 3650 || Math.Floor(wait) != wait)
            return (null, "Неверное число дней ожидания по молоку");
        var kind = row.Category switch
        {
            "breeding" => "Осеменение",
            "calving" => "Отёл",
            "milk" => "Удой",
            "treatment" => "Лечение",
            "transfer" => "Перемещение",
            "disposal" => "Статус",
            "health" or "vet" => HealthKind(row.Get("kind"), row.Get("diagnosis")),
            _ => row.Get("kind") is { Length: > 0 } eventKind ? eventKind : "Примечание"
        };
        return (new("event", animal.Key, kind, milk, (int)wait), null);
    }

    private static string HealthKind(string text, string diagnosis)
    {
        var key = FarmRules.Key(text);
        if (diagnosis.Length > 0 || key.StartsWith("лечен"))
            return "Лечение";
        if (key.StartsWith("вакцина") || key.StartsWith("привив"))
            return "Вакцинация";
        return key.Contains("узи") ? "УЗИ" : "Ветеринарный осмотр";
    }

    private sealed record ImportAction(string Type, string Key, string Kind = "", double? Value = null, int Hold = 0);
    private sealed record AnimalIdentity(string Key, string Inventory, string Inj, string Birth, bool InTrash = false);
    private sealed class AnimalIndex
    {
        private readonly HashSet<string> keys = [];
        private readonly Dictionary<string, List<AnimalIdentity>> inventory = [];
        private readonly Dictionary<string, List<AnimalIdentity>> injuries = [];
        public AnimalIndex(IEnumerable<AnimalIdentity> existing)
        {
            foreach (var item in existing)
                Add(item);
        }

        private void Add(AnimalIdentity animal)
        {
            keys.Add(animal.Key);
            Append(inventory, animal.Inventory, animal);
            Append(injuries, animal.Inj, animal);
        }

        private static void Append(Dictionary<string, List<AnimalIdentity>> index, string id, AnimalIdentity animal)
        {
            if (id.Length == 0)
                return;
            if (!index.TryGetValue(id, out var same))
                index[id] = same = [];
            same.Add(animal);
        }

        public (ImportAction?, string?) AddOrRecognize(SourceRow row)
        {
            var number = FarmRules.Identity(row.Get("number"));
            var inj = FarmRules.Identity(row.Get("inj"));
            if (number.Length == 0 && inj.Length == 0)
                return (null, "Нет ИНЖ и инвентарного номера");
            var birth = row.Get("birth");
            if (inj.Length > 0 && injuries.TryGetValue(inj, out var candidates))
            {
                if (candidates.Count != 1)
                    return (null, "ИНЖ уже указан у нескольких животных");
                var existing = candidates[0];
                if (existing.InTrash)
                    return (null, "Паспорт находится в корзине. Восстановите его для импорта.");
                if (number.Length > 0 && existing.Inventory.Length > 0 && existing.Inventory != number)
                    return (null, "Этот ИНЖ уже связан с другим инвентарным номером");
                if (birth.Length > 0 && existing.Birth.Length > 0 && existing.Birth != birth)
                    return (null, "У животного с этим ИНЖ другая дата рождения");
                return (null, null);
            }

            var same = inventory.GetValueOrDefault(number) ?? [];
            if (same.Any(item => item.InTrash && (inj.Length == 0 || item.Inj.Length == 0)))
                return (null, "Паспорт с этим номером находится в корзине. Проверьте связь перед импортом.");
            if (inj.Length == 0 && same.Count > 0)
                return same.Count == 1 && birth.Length > 0 && same[0].Birth == birth ? (null, null) : (null, "Номер уже занят, а ИНЖ не указан");
            if (inj.Length > 0 && same.Any(item => item.Inj.Length == 0))
                return (null, "Этот номер уже есть у животного без ИНЖ. Проверьте связь");
            var suggested = inj.Length > 0 ? $"inj:{inj}" : $"inv:{number}";
            var key = suggested;
            int suffix = 2;
            while (keys.Contains(key))
                key = $"{suggested}:{suffix++}";
            Add(new(key, number, inj, birth));
            return (new("animal", key), null);
        }

        public (AnimalIdentity?, string?) Resolve(SourceRow row)
        {
            var number = FarmRules.Identity(row.Get("number"));
            var inj = FarmRules.Identity(row.Get("inj"));
            var reference = FarmRules.Identity(row.Get("animal_ref"));
            List<AnimalIdentity> candidates;
            if (inj.Length > 0)
            {
                candidates = injuries.GetValueOrDefault(inj) ?? [];
                if (number.Length > 0 && candidates.Count > 0)
                {
                    candidates = candidates.Where(item => item.Inventory == number).ToList();
                    if (candidates.Count == 0)
                        return (null, "ИНЖ и инвентарный номер указывают на разные записи");
                }
            }
            else if (number.Length > 0)
                candidates = inventory.GetValueOrDefault(number) ?? [];
            else
                candidates = [.. (injuries.GetValueOrDefault(reference) ?? []).Union(inventory.GetValueOrDefault(reference) ?? [])];
            if (candidates.Count == 0)
                return (null, (number.Length > 0 || inj.Length > 0 || reference.Length > 0) ? "Животное отсутствует в реестре" : "Нет идентификатора животного");
            var possible = candidates.Where(item => item.Birth.Length == 0 || string.CompareOrdinal(item.Birth, row.Get("date")) <= 0).ToArray();
            return possible.Length switch
            {
                0 => (null, "Дата события раньше даты рождения"),
                1 when possible[0].InTrash => (null, "Паспорт находится в корзине. Восстановите его для импорта."),
                1 => (possible[0], null),
                _ => (null, "Номер соответствует нескольким животным. Укажите ИНЖ")
            };
        }
    }
}
