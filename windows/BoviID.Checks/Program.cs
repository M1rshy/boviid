using System.Diagnostics;
using System.IO.Compression;
using BoviID.Core;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using Microsoft.Data.Sqlite;

var demo = args.ElementAtOrDefault(0) ?? Path.Combine(AppContext.BaseDirectory, "Demo.xlsx");
var real = args.ElementAtOrDefault(1);
var legacy = args.ElementAtOrDefault(2);
var sandbox = args.ElementAtOrDefault(3) ?? Path.Combine(Path.GetTempPath(), "BoviID-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
var db = Fresh("isolated");
Check(db.NeedsFirstAccount(), "first launch requires a profile");
var manager = db.Bootstrap("manager", "Проверка руководителя", "test.manager!23");
Throws<InvalidOperationException>(() => db.Bootstrap("other", "Другой профиль", "test.password!23"));
Throws<UnauthorizedAccessException>(() => db.Authenticate("manager", "wrong"));
db.CreateAccount(manager, "operator", "Проверка оператора", FarmRole.Operator, "test.operator!23");
db.CreateAccount(manager, "vet", "Проверка ветврача", FarmRole.Veterinarian, "test.vet!23");
db.CreateAccount(manager, "zoo", "Проверка зоотехника", FarmRole.Zootechnician, "test.zoo!23");
var op = db.Authenticate("OPERATOR", "test.operator!23");
var vet = db.Authenticate("vet", "test.vet!23");
var zoo = db.Authenticate("zoo", "test.zoo!23");
Check(db.GetAccounts(manager).Count == 4, "all four roles available");
Throws<UnauthorizedAccessException>(() => db.GetAccounts(op));
Throws<UnauthorizedAccessException>(() => db.OpenWorkbook(op, demo));
Throws<UnauthorizedAccessException>(() => db.SaveAnimal(op, new Animal(Inj: "A"), "Дневная"));
var example = db.OpenWorkbook(manager, demo);
var preview = db.Import(manager, example);
Check(preview.Added > 0 && preview.Review == 0 && db.SearchAnimals(manager).Count == 0, "preview is read-only and example is clean");
var imported = db.Import(manager, example, true);
Check(imported.Added == preview.Added && db.Import(manager, example).Added == 0, "import is repeatable without adding records twice");
var animal = db.SearchAnimals(manager).Animals.First();
var today = DateOnly.FromDateTime(DateTime.Today);
db.AddEvent(zoo, animal.Key, new("Отёл", today), "Дневная");
db.AddEvent(op, animal.Key, new("Удой", today, Milk: 32.7), "Дневная");
Throws<UnauthorizedAccessException>(() => db.AddEvent(op, animal.Key, new("Лечение", today), "Дневная"));
db.AddEvent(vet, animal.Key, new("Лечение", today, Medicine: "Учебный препарат", Hold: 2, Diagnosis: "Учебная запись"), "Дневная");
db.AddEvent(zoo, animal.Key, new("Перемещение", today, Destination: "Дойные"), "Дневная");
Check(db.GetAnimal(manager, animal.Key) is { Milk: 32.7, Group: "Дойные" }, "animal identity and latest milk are preserved across updates");
Check(!db.Events(op, animal.Key).Any(e => e.Kind == "Лечение") && db.Events(vet, animal.Key).Any(e => e.Diagnosis == "Учебная запись"), "event permissions apply in the data layer");
Check(db.GetLactations(op, animal.Key).Any(x => x.Start == FarmRules.Iso(today) && x.Total == 32.7), "control milk is linked to the latest calving");
var themed = db.Dashboard(manager, "Дневная", 14, today);
Check(themed.Total > 0 && themed.Active > 0 && themed.MilkHolds > 0 && themed.Milk.Any(p => p.Day == today && p.Value == 32.7), "overview reconciles actual records");
Check(db.MilkTrend(manager, 14).SequenceEqual(themed.Milk) && db.MilkTrend(manager, 7).Count == 7 && db.MilkTrend(manager, 30).Count == 30, "period changes use the same milk data and respect the selected range");
db.AddFeed(zoo, new(FarmRules.Iso(today), "Поступление", "Учебный корм", 200, "", "", "", ""), "Дневная");
Throws<InvalidOperationException>(() => db.AddFeed(zoo, new(FarmRules.Iso(today), "Выдача", "Учебный корм", 201, "", "", "", ""), "Дневная"));
Check(db.GetFeed(manager).Stock.Any(x => x.Feed == "Учебный корм" && x.Quantity == 200), "feed receipts and stock agree");
var savedTemplate = new ExportTemplate("Проверка", "Реестр", 2, 4, [new("inj", "B", "ИНЖ"), new("number", "A", "Инв. №"), new("breed", "C", "Порода")]);
db.SaveTemplate(manager, savedTemplate);
Check(db.Templates(manager, "Реестр").Any(x => x.Name == savedTemplate.Name), "export template is persisted");
var export = Path.Combine(sandbox, "book.xlsx");
db.Export(manager, export, "Вся книга");
var exportPreview = db.Import(manager, db.OpenWorkbook(manager, export));
Check(exportPreview.Sheets.Count == 10 && exportPreview.Sheets.Any(sheet => sheet.Name == "Реестр"), "Excel export opens and contains all categories");
Check(db.GetAudit(manager).Count >= 8, "actions are audited");
Console.WriteLine($"Example: {imported.Added} rows imported; four roles, denied operations, dashboard, feed, audit and XLSX export passed.");
// Old Windows databases already have accounts, but no status column.
using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DatabasePath }.ToString()))
{
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "ALTER TABLE wpf_users DROP COLUMN active";
    command.ExecuteNonQuery();
    db.Initialize();
    Check(db.GetAccounts(manager).All(account => account.IsActive), "existing accounts retain their status after migration");
}

Throws<UnauthorizedAccessException>(() => db.DeactivateAccount(op, "vet"));
Throws<InvalidOperationException>(() => db.DeactivateAccount(manager, "MANAGER"));
db.DeactivateAccount(manager, "VET");
Throws<UnauthorizedAccessException>(() => db.Authenticate("vet", "test.vet!23"));
Throws<UnauthorizedAccessException>(() => db.Events(vet));
Throws<UnauthorizedAccessException>(() => db.AddEvent(vet, animal.Key, new("Лечение", today), "Дневная"));
Throws<InvalidOperationException>(() => db.DeactivateAccount(manager, "vet"));
Check(db.Events(manager, animal.Key).Any(item => item.Staff == vet.Name && item.Kind == "Лечение") && db.GetAudit(manager).Count(item => item.Action == "Сотрудник деактивирован") == 1, "deactivation blocks active sessions and retains event authorship");
var staffCategory = FarmDatabase.EmployeesExport;
Throws<UnauthorizedAccessException>(() => db.ExportLayouts(zoo, staffCategory));
var staffDefault = db.ExportLayouts(manager, staffCategory).Single();
var staffPath = Path.Combine(sandbox, staffDefault.FileName);
Throws<UnauthorizedAccessException>(() => db.Export(op, staffPath, staffDefault));
Check(!File.Exists(staffPath), "unauthorized employee export creates no file");
db.Export(manager, staffPath, staffDefault);
var staffRows = ReadSheet(staffPath, "Сотрудники");
Check(staffRows[0].SequenceEqual(new[] { "ФИО", "Роль", "Статус учётной записи" }) && staffRows.Length == 5 && staffRows.Any(row => row.SequenceEqual(new[] { "Проверка ветврача", "Ветврач", "Деактивирована" })) && staffRows.Any(row => row.SequenceEqual(new[] { "Проверка оператора", "Оператор", "Активна" })), "employee export uses stored names, localized roles and account statuses");
var staffSheet = staffDefault.Sheets.Single();
var staffLayout = staffDefault with
{
    Name = "Кадровый отчёт",
    FileName = "Список команды",
    Sheets = [new("Команда фермы", staffSheet.Template with { HeaderRow = 2, DataRow = 4, Columns = [new("name", "B", "Имя и фамилия"), new("role", "D", "Должность"), new("status", "E", "Доступ")] })]
};
Throws<UnauthorizedAccessException>(() => db.SaveExportLayout(zoo, staffLayout));
Throws<ArgumentException>(() => FarmDatabase.NormalizeExportLayout(staffLayout with { FileName = @"..\Список" }));
Throws<ArgumentException>(() => FarmDatabase.NormalizeExportLayout(staffLayout with { Sheets = [staffSheet with { Name = "Данные/2026" }] }));
db.SaveExportLayout(manager, staffLayout);
var loadedLayout = db.ExportLayouts(manager, staffCategory).Single(layout => layout.Name == staffLayout.Name);
Check(loadedLayout.FileName == "Список команды.xlsx" && loadedLayout.Sheets.Single().Name == "Команда фермы", "custom file and sheet names persist");
var customStaffPath = Path.Combine(sandbox, loadedLayout.FileName);
db.Export(manager, customStaffPath, loadedLayout);
var customStaffRows = ReadSheet(customStaffPath, "Команда фермы");
Check(customStaffRows[0].SequenceEqual(new[] { "Имя и фамилия", "Должность", "Доступ" }) && customStaffRows[1].Length == 3, "export applies the saved column titles and contains only the allowed employee fields");
var herdLayout = db.ExportLayouts(manager, FarmDatabase.HerdWorkbook).Single();
Check(herdLayout.Sheets.Count == 10 && herdLayout.Sheets.All(sheet => sheet.Template.Category != staffCategory), "herd export remains separate from accounts");
var duplicate = herdLayout.Sheets.Select((sheet, index) => index == 1 ? sheet with { Name = herdLayout.Sheets[0].Name.ToUpperInvariant() } : sheet).ToArray();
Throws<ArgumentException>(() => FarmDatabase.NormalizeExportLayout(herdLayout with { Sheets = duplicate }));
Throws<ArgumentException>(() => db.Export(zoo, Path.Combine(sandbox, "disallowed.xlsx"), staffLayout with { Category = "Корм" }));
var herdSheets = herdLayout.Sheets.Select((sheet, index) => index == 0 ? sheet with { Name = "Реестр фермы", Template = sheet.Template with { Columns = [new("number", "A", "Бирка")] } } : sheet).ToArray();
db.SaveExportLayout(manager, herdLayout with { Name = "Полная выгрузка", FileName = "Хозяйство", Sheets = herdSheets });
var savedHerd = db.ExportLayouts(manager, FarmDatabase.HerdWorkbook).Single(layout => layout.Name == "Полная выгрузка");
var customHerdPath = Path.Combine(sandbox, savedHerd.FileName);
db.Export(manager, customHerdPath, savedHerd);
Check(ReadSheet(customHerdPath, "Реестр фермы")[0].Single() == "Бирка" && ReadSheet(customHerdPath, "Удой")[0][0] == "Дата", "whole-workbook templates keep independent sheet and header names");
Check(db.ExportLayouts(manager, "Реестр").Any(layout => layout.Name == savedTemplate.Name && layout.Sheets[0].Template.HeaderRow == 2), "legacy export templates are offered in the new UI");
Console.WriteLine("Export: employee fields and roles, account migration, saved names, whole-workbook presets, and legacy presets passed.");
static string[][] ReadSheet(string path, string title)
{
    using var package = SpreadsheetDocument.Open(path, false);
    var problem = new OpenXmlValidator().Validate(package).FirstOrDefault();
    Check(problem is null, $"valid XLSX export: {problem?.Description}");
    var book = package.WorkbookPart!;
    var tab = book.Workbook!.Sheets!.Elements<Sheet>().Single(sheet => sheet.Name?.Value == title);
    return ((WorksheetPart)book.GetPartById(tab.Id!.Value!)).Worksheet!.GetFirstChild<SheetData>()!.Elements<Row>().Select(row => row.Elements<Cell>().Select(cell => cell.InnerText).ToArray()).ToArray();
}

var titledPath = Path.Combine(sandbox, "title-before-headings.xlsx");
using (var document = SpreadsheetDocument.Create(titledPath, SpreadsheetDocumentType.Workbook))
{
    var book = document.AddWorkbookPart();
    var page = book.AddNewPart<WorksheetPart>();
    Row RowOf(params string[] values) => new(values.Select(value => new Cell(new InlineString(new Text(value))) { DataType = CellValues.InlineString }));
    page.Worksheet = new Worksheet(new SheetData(RowOf("Отчёт по контрольным дойкам"), RowOf("Подразделение", "Учебная ферма"), RowOf("Дата", "Инв. №", "Удой, кг"), RowOf("2025-03-15", animal.Inventory, "26,4"), RowOf("Итого", "", "26,4")));
    book.Workbook = new Workbook(new Sheets(new Sheet { Name = "Лист1", SheetId = 1, Id = book.GetIdOfPart(page) }));
    book.Workbook.Save();
}

var titledBook = db.OpenWorkbook(manager, titledPath);
var titledPreview = db.Import(manager, titledBook);
Check(titledPreview.Added == 1 && titledPreview.Review == 0, "the reader locates headings after a title and skips the totals row");
Check(db.Import(manager, titledBook, true).Added == 1 && db.Import(manager, titledBook).Added == 0, "a titled workbook can be applied without duplicates");
using (File.Open(titledPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
    Check(db.Import(manager, db.OpenWorkbook(manager, titledPath)).Existing == 1, "Excel can keep the workbook open for editing during preview");
var brokenPath = Path.Combine(sandbox, "not-a-workbook.xlsx");
File.WriteAllText(brokenPath, "not an Excel file");
Throws<InvalidDataException>(() => db.OpenWorkbook(manager, brokenPath));
var templateDb = Fresh("templates");
var templateManager = templateDb.Bootstrap("manager", "Проверка шаблонов", "test.template!23");
var templateRows = new Dictionary<string, string[]>
{
    ["Реестр"] = ["0004", "KZ-0004", "Учебная"],
    ["Осеменения"] = ["2025-03-14", "0004", "KZ-0004", "B-004"],
    ["Отёлы"] = ["2025-03-15", "0004", "KZ-0004"],
    ["Контрольные дойки"] = ["15.03.2025", "0004", "KZ-0004", "06:30", "26,7"],
    ["Ветжурнал"] = ["2025-03-15", "0004", "KZ-0004", "Учебная отметка", "", "0"],
    ["Ветмероприятия"] = ["2025-03-16", "0004", "KZ-0004", "Ветеринарный осмотр"],
    ["Перемещения"] = ["2025-03-16", "0004", "KZ-0004", "Сухостой", "Дойная 1"],
    ["Выбытие"] = ["2025-03-17", "0004", "KZ-0004", "Продажа"],
    ["Быки"] = ["B-004", "Учебный"],
    ["Корм"] = ["2025-03-15", "Поступление", "Сено", "250,5"],
    ["История"] = ["2025-03-14", "09:30", "0004", "KZ-0004", "Примечание"]
};
foreach (var selection in FarmDatabase.ImportTemplateNames)
{
    var path = Path.Combine(sandbox, $"template-{selection}.xlsx");
    FarmDatabase.SaveImportTemplate(path, selection);
    Throws<InvalidDataException>(() => templateDb.OpenWorkbook(templateManager, path));
    using (var document = SpreadsheetDocument.Open(path, true))
    {
        var validation = new OpenXmlValidator().Validate(document).FirstOrDefault();
        Check(validation is null, $"valid XLSX template: {validation?.Description}");
        var book = document.WorkbookPart!;
        var tabs = book.Workbook!.Sheets!.Elements<Sheet>().ToArray();
        var all = selection == FarmDatabase.AllImportTemplates;
        Check(tabs.Count(tab => tab.Name?.Value == "Описание") == 1 && tabs.Length == (all ? templateRows.Count + 1 : 2), "selected template sheets and guide are present");
        if (!all)
            continue;
        foreach (var tab in tabs.Where(tab => tab.Name?.Value != "Описание"))
        {
            var part = (WorksheetPart)book.GetPartById(tab.Id!.Value!);
            var data = part.Worksheet!.GetFirstChild<SheetData>()!;
            Check(data.Elements<Row>().Count() == 1, "examples stay off the data sheets");
            var row = new Row
            {
                RowIndex = 2
            };
            foreach (var value in templateRows[tab.Name!.Value!])
                row.Append(new Cell(new InlineString(new Text(value))) { DataType = CellValues.InlineString });
            data.Append(row);
            part.Worksheet.Save();
        }
    }

    var filled = templateDb.OpenWorkbook(templateManager, path);
    var filledPreview = templateDb.Import(templateManager, filled);
    Check(filledPreview.Added == templateRows.Count && filledPreview.Review == 0, "all filled template rows are recognized");
    var applied = templateDb.Import(templateManager, filled, true);
    Check(applied.Added == templateRows.Count && templateDb.Import(templateManager, filled).Added == 0, "all template rows import without duplicates");
    var match = templateDb.SearchAnimals(templateManager).Animals.Single();
    Check(match.Inventory == "0004" && match.Milk == 26.7 && templateDb.GetFeed(templateManager).Stock.Any(x => x.Quantity == 250.5), "template import preserves leading zeros and decimal values");
}

Console.WriteLine("Import: title rows, totals, Excel sharing, malformed documents, all 11 templates and repeat import passed.");
var reviewPath = Path.Combine(sandbox, "review.xlsx");
using (var document = SpreadsheetDocument.Create(reviewPath, SpreadsheetDocumentType.Workbook))
{
    var book = document.AddWorkbookPart();
    var page = book.AddNewPart<WorksheetPart>();
    Row RowOf(params string[] values) => new(values.Select(value => new Cell(new InlineString(new Text(value))) { DataType = CellValues.InlineString }));
    page.Worksheet = new Worksheet(new SheetData(RowOf("Дата", "Инв. №", "Удой, кг"), RowOf("2025-03-15", "42", "32"), RowOf("вчера", "42", "31")));
    book.Workbook = new Workbook(new Sheets(new Sheet { Name = "Удой", SheetId = 1, Id = book.GetIdOfPart(page) }));
    book.Workbook.Save();
}

var a = db.SaveAnimal(manager, new Animal(Inventory: "42", Inj: "QA-A", Name: "Первая", Birth: "2023-01-01"), "Дневная");
var b = db.SaveAnimal(manager, new Animal(Inventory: "42", Inj: "QA-B", Name: "Вторая", Birth: "2023-02-01"), "Дневная");
var reviewWorkbook = db.OpenWorkbook(manager, reviewPath);
var review = db.Import(manager, reviewWorkbook);
Check(review.Review == 2 && reviewWorkbook.CanLinkAnimal(review.Issues[0]) && reviewWorkbook.ReviewFields(review.Issues[1]).Any(f => f.Value == "вчера"), "review retains original cells and ambiguous records");
var firstIssue = review.Issues[0];
var secondIssue = review.Issues[1];
Throws<UnauthorizedAccessException>(() => db.ResolveImportIssue(op, reviewWorkbook, firstIssue, new Dictionary<int, string>(), b));
Throws<ArgumentException>(() => db.ResolveImportIssue(manager, reviewWorkbook, firstIssue, new Dictionary<int, string>()));
var dateColumn = reviewWorkbook.ReviewFields(secondIssue).Single(f => f.Heading == "Дата").Column;
Throws<ArgumentException>(() => db.ResolveImportIssue(manager, reviewWorkbook, secondIssue, new Dictionary<int, string> { { dateColumn, "01.01.2021" } }, a));
Check(db.ResolveImportIssue(manager, reviewWorkbook, firstIssue, new Dictionary<int, string>(), b).Added && db.Events(manager, b).Single().Milk == 32 && db.Events(manager, a).Count == 0 && db.Import(manager, reviewWorkbook).Review == 1, "one confirmed row goes to the explicitly chosen passport");
Check(db.ResolveImportIssue(manager, reviewWorkbook, secondIssue, new Dictionary<int, string> { { dateColumn, "16.03.2025" } }, a).Added && db.Events(manager, a).Single().Date == "2025-03-16", "invalid date can be corrected in the app");
var reviewedAgain = db.Import(manager, reviewWorkbook);
Check(reviewedAgain.Review == 0 && reviewedAgain.Added == 0 && reviewedAgain.Existing == 2 && db.GetAudit(manager).Count(x => x.Action == "Строка импорта проверена") == 2, "review survives reopening and creates one audit entry per correction");
Check(!db.ResolveImportIssue(manager, reviewWorkbook, firstIssue, new Dictionary<int, string>(), a).Added && db.Events(manager, a).Count == 1, "confirming a reviewed source row again does not change its destination");
Console.WriteLine("Import review: explicit matching, editing a date, authorization, individual commit, audit and repeat import passed.");
var photo = Path.Combine(sandbox, "original.png");
File.WriteAllBytes(photo, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lTcAAAAASUVORK5CYII="));
db.SaveAnimal(manager, db.GetAnimal(manager, a)! with { Photo = photo }, "Дневная");
db.SaveAnimal(manager, db.GetAnimal(manager, b)! with { Photo = Path.GetRelativePath(db.Folder, photo) }, "Дневная");
db.SaveAnimal(manager, db.GetAnimal(manager, animal.Key)! with { Photo = "photos/missing.png" }, "Дневная");
var backup = Path.Combine(sandbox, "backup.zip");
using var wal = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DatabasePath }.ToString());
wal.Open();
using (var pragma = wal.CreateCommand())
{
    pragma.CommandText = "PRAGMA journal_mode=WAL";
    pragma.ExecuteScalar();
}

db.AddEvent(op, a, new("Удой", today, Milk: 27), "Дневная");
Throws<UnauthorizedAccessException>(() => db.CreateBackup(op, backup));
var info = db.CreateBackup(manager, backup);
Check(info.Photos == 1 && info.MissingPhotos == 1 && info.Animals == db.SearchAnimals(manager).Count, "backup includes referenced photo once and reports missing files");
Throws<UnauthorizedAccessException>(() => db.RestoreBackup(op, backup, sandbox));
var restored = db.RestoreBackup(manager, backup, sandbox);
var restoredAgain = db.RestoreBackup(manager, backup, sandbox);
Check(restored.Folder != restoredAgain.Folder && restored.Folder != db.Folder, "restore always creates a new folder");
var restoredDb = new FarmDatabase(restored.Folder);
var restoredManager = restoredDb.Authenticate("manager", "test.manager!23");
var picture = restoredDb.GetAnimal(restoredManager, a)!.Photo;
Check(!Path.IsPathRooted(picture) && File.ReadAllBytes(Path.Combine(restored.Folder, picture)).SequenceEqual(File.ReadAllBytes(photo)) && restoredDb.GetAnimal(restoredManager, b)!.Photo == picture && restoredDb.GetAnimal(restoredManager, animal.Key)!.Photo == "", "photos remain portable after restore");
Check(restoredDb.Events(restoredManager, a).Any(item => item.Milk == 27) && restoredDb.Import(restoredManager, restoredDb.OpenWorkbook(restoredManager, reviewPath)).Existing == 2, "restored database contains committed WAL changes and reviewed rows");
Check(db.GetAnimal(manager, a)!.Photo == photo && db.GetAnimal(manager, animal.Key)!.Photo == "photos/missing.png", "source database is untouched by backup and restore");
var damaged = Path.Combine(sandbox, "damaged.zip");
File.Copy(backup, damaged);
using (var archive = ZipFile.Open(damaged, ZipArchiveMode.Update))
{
    using var stream = archive.GetEntry(picture)!.Open();
    var originalByte = stream.ReadByte();
    stream.Position = 0;
    stream.WriteByte((byte)(originalByte ^ 1));
}

var foldersBefore = Directory.GetDirectories(sandbox).Length;
Throws<InvalidDataException>(() => db.RestoreBackup(manager, damaged, sandbox));
Check(Directory.GetDirectories(sandbox).Length == foldersBefore, "corrupt archive never leaves a usable restore folder");
Console.WriteLine("Backup: online WAL snapshot, role checks, portable photo, separate restore and damaged archive checks passed.");
var syncFolder = Path.Combine(sandbox, "sync-folder");
Directory.CreateDirectory(syncFolder);
Throws<UnauthorizedAccessException>(() => db.SaveBackupToSyncFolder(op, syncFolder));
Throws<DirectoryNotFoundException>(() => db.SaveBackupToSyncFolder(manager, Path.Combine(syncFolder, "unavailable")));
Throws<ArgumentException>(() => db.SaveBackupToSyncFolder(manager, db.Folder));
var synced = db.SaveBackupToSyncFolder(manager, syncFolder);
var nextSync = db.SaveBackupToSyncFolder(manager, syncFolder);
Check(synced.Path != nextSync.Path && Directory.GetFileSystemEntries(syncFolder).Length == 2 && Directory.GetFiles(syncFolder, "*.zip").Length == 2, "sync folder receives only completed, distinct archives");
var restoredSync = db.RestoreBackup(manager, synced.Path, sandbox);
var syncDb = new FarmDatabase(restoredSync.Folder);
var restoredUser = syncDb.Authenticate("manager", "test.manager!23");
var syncPhoto = Path.Combine(restoredSync.Folder, syncDb.GetAnimal(restoredUser, a)!.Photo);
Check(synced.Info.Photos == 1 && File.ReadAllBytes(syncPhoto).SequenceEqual(File.ReadAllBytes(photo)) && syncDb.Events(restoredUser, a).Any(item => item.Milk == 27), "sync-folder backup restores actual database records and photos");
Console.WriteLine("OneDrive folder: role checks, unavailable and database directories, complete archives, and temporary-test restore passed.");
var trashedDb = Fresh("passport-trash");
var trashManager = trashedDb.Bootstrap("manager", "Руководитель корзины", "test.manager!23");
trashedDb.CreateAccount(trashManager, "zoo", "Зоотехник корзины", FarmRole.Zootechnician, "test.zoo!23");
var trashZoo = trashedDb.Authenticate("zoo", "test.zoo!23");
var trashExample = trashedDb.OpenWorkbook(trashManager, demo);
trashedDb.Import(trashManager, trashExample, true);
var passport = trashedDb.SearchAnimals(trashManager).Animals.First();
trashedDb.SaveAnimal(trashManager, passport with { Photo = photo }, "Дневная");
var kin = trashedDb.SaveAnimal(trashManager, new(Inj: "QA-CHILD", Mother: passport.Inj.Length > 0 ? passport.Inj : passport.Inventory), "Дневная");
trashedDb.AddEvent(trashZoo, passport.Key, new("Примечание", today, "История сохранена"), "Дневная");
trashedDb.AddEvent(trashManager, passport.Key, new("Вакцинация", today.AddDays(2)), "Дневная");
var trashPreview = trashedDb.PreviewPassportTrash(trashManager, passport.Key);
Check(trashPreview.EventCounts.Any(x => x.Kind == "Примечание") && trashPreview.RecentEvents.Any(x => x.Staff == trashZoo.Name) && trashPreview.PedigreeMatches >= 1, "preview includes related events, authors and pedigree matches");
Throws<UnauthorizedAccessException>(() => trashedDb.GetTrashedPassports(trashZoo));
Throws<UnauthorizedAccessException>(() => trashedDb.TrashPassport(trashZoo, passport.Key));
var herdBeforeTrash = trashedDb.Dashboard(trashManager, "Дневная");
var firstTrash = trashedDb.TrashPassport(trashManager, passport.Key);
var trashItems = trashedDb.GetTrashedPassports(trashManager);
Check(trashItems.Count == 1 && trashItems.Passports.Single() == firstTrash && trashedDb.GetAnimal(trashManager, passport.Key) is null, "trash preserves the original record and hides it from the working register");
Check(trashedDb.SearchAnimals(trashManager).Count == herdBeforeTrash.Total - 1 && trashedDb.Dashboard(trashManager, "Дневная").Total == herdBeforeTrash.Total - 1 && trashedDb.Calendar(trashManager).All(item => item.Key != passport.Key) && trashedDb.GetAnimal(trashManager, kin) is not null, "register, herd totals and upcoming calendar exclude the trashed passport");
Check(trashedDb.Events(trashManager, passport.Key).Any(item => item.Staff == trashZoo.Name && !item.PassportAvailable) && trashedDb.Import(trashManager, trashExample).Issues.Any(item => item.Reason.Contains("корзине")), "history keeps authorship and import flags the reserved identity");
Throws<InvalidOperationException>(() => trashedDb.AddEvent(trashManager, passport.Key, new("Примечание", today), "Дневная"));
Throws<InvalidOperationException>(() => trashedDb.SaveAnimal(trashManager, passport, "Дневная"));
Throws<UnauthorizedAccessException>(() => trashedDb.RestorePassport(trashZoo, firstTrash));
trashedDb.RestorePassport(trashManager, trashItems.Passports.Single());
Check(trashedDb.GetAnimal(trashManager, passport.Key)!.Photo == photo && trashedDb.Events(trashManager, passport.Key).All(item => item.PassportAvailable), "undo restores the original photo and links");
var secondTrash = trashedDb.TrashPassport(trashManager, passport.Key);
Throws<InvalidOperationException>(() => trashedDb.RestorePassport(trashManager, firstTrash));
var trashBackup = Path.Combine(sandbox, "trash-backup.zip");
trashedDb.CreateBackup(trashManager, trashBackup);
var trashCopy = new FarmDatabase(trashedDb.RestoreBackup(trashManager, trashBackup, sandbox).Folder);
var trashCopyUser = trashCopy.Authenticate("manager", "test.manager!23");
var copiedTrash = trashCopy.GetTrashedPassports(trashCopyUser).Passports.Single();
trashCopy.RestorePassport(trashCopyUser, copiedTrash);
Check(File.ReadAllBytes(Path.Combine(trashCopy.Folder, trashCopy.GetAnimal(trashCopyUser, passport.Key)!.Photo)).SequenceEqual(File.ReadAllBytes(photo)), "backup and restore retain recoverable passports and their portable photos");
trashedDb.RestorePassport(trashManager, secondTrash);
Check(trashedDb.GetAudit(trashManager).Count(item => item.Action == "Паспорт восстановлен") == 2 && trashedDb.GetTrashedPassports(trashManager).Count == 0, "restoration is audited and removes the item from trash");
Console.WriteLine("Passport trash: preview, permissions, historical links, import, stale undo, restore and backup passed.");
var scheduleDb = Fresh("milk-schedule");
var scheduler = scheduleDb.Bootstrap("manager", "Руководитель расписания", "test.manager!23");
scheduleDb.CreateAccount(scheduler, "operator", "Оператор расписания", FarmRole.Operator, "test.operator!23");
var operatorSession = scheduleDb.Authenticate("operator", "test.operator!23");
var initialClock = new DateTime(2025, 4, 7, 7, 0, 0);
var dueTime = initialClock.AddHours(1);
Throws<UnauthorizedAccessException>(() => scheduleDb.SaveMilkSchedule(operatorSession, "Дневная", new TimeOnly(8, 0), initialClock));
scheduleDb.SaveMilkSchedule(scheduler, "Дневная", new TimeOnly(8, 0), initialClock);
MilkReminder At(DateTime time) => scheduleDb.GetMilkSchedule(scheduler, time).Occurrences.Single(row => row.DueAt == dueTime);
Check(At(dueTime.AddMinutes(-1)).State == MilkReminderState.Planned &&
    At(dueTime).State == MilkReminderState.Due &&
    At(dueTime.AddMinutes(1)).State == MilkReminderState.Overdue, "schedule respects the Windows clock and the due minute");
Check(scheduleDb.ClaimMilkNotices(operatorSession, dueTime.AddSeconds(-1)).Count == 0, "no early alert");
Check(scheduleDb.ClaimMilkNotices(operatorSession, dueTime).Single().DueAt == dueTime &&
    scheduleDb.ClaimMilkNotices(operatorSession, dueTime.AddMinutes(3)).Count == 0 &&
    scheduleDb.ClaimMilkNotices(scheduler, dueTime.AddMinutes(3)).Count == 1, "alerts persist once a day per authorized user");
scheduleDb.SaveMilkSchedule(scheduler, "Дневная", new TimeOnly(9, 0), dueTime.AddMinutes(30));
var revised = scheduleDb.GetMilkSchedule(scheduler, dueTime.AddMinutes(31));
Check(revised.Rules.Single().Deadline == new TimeOnly(9, 0) &&
    revised.Occurrences.Count(row => row.DueAt.Date == initialClock.Date) == 1 &&
    revised.Occurrences.Any(row => row.DueAt == initialClock.Date.AddDays(1).AddHours(9)), "editing preserves elapsed deadlines");
var animalForSchedule = scheduleDb.SaveAnimal(scheduler, new Animal(Inj: "QA-SCHEDULE-1"), "Дневная");
scheduleDb.AddEvent(operatorSession, animalForSchedule, new("Удой", DateOnly.FromDateTime(initialClock), Milk: 12), "Дневная");
Check(At(dueTime.AddMinutes(31)).State == MilkReminderState.RecordedLate && At(dueTime.AddMinutes(31)).RecordedAt is not null,
    "recording older milk later retains the planned date and the actual entry date");
var currentDate = DateTime.Today;
scheduleDb.SaveMilkSchedule(scheduler, "Ночная", new TimeOnly(23, 59), currentDate.AddDays(-1));
scheduleDb.AddEvent(operatorSession, animalForSchedule, new("Удой", DateOnly.FromDateTime(currentDate), Milk: 15), "Ночная");
var currentNight = scheduleDb.GetMilkSchedule(scheduler, DateTime.Now).Occurrences
    .Single(row => row.Shift == "Ночная" && row.DueAt.Date == currentDate);
Check(currentNight.State == MilkReminderState.Recorded && currentNight.Records == 1, "an entry closes the matching date and shift");
using (var oldEntry = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = scheduleDb.DatabasePath }.ToString()))
{
    oldEntry.Open();
    using var update = oldEntry.CreateCommand();
    update.CommandText = "UPDATE events SET recorded_local=NULL WHERE shift='Ночная' AND kind='Удой'";
    update.ExecuteNonQuery();
}
Check(scheduleDb.GetMilkSchedule(scheduler, DateTime.Now).Occurrences.Any(row =>
    row.Shift == "Ночная" && row.DueAt.Date == currentDate && row.State == MilkReminderState.LegacyRecord),
    "existing entries keep their data and do not claim an unknown entry time");
scheduleDb.SaveMilkSchedule(scheduler, "Дневная", null, initialClock.Date.AddDays(1).AddHours(10));
Check(scheduleDb.GetMilkSchedule(scheduler, initialClock.Date.AddDays(1).AddHours(11)).Rules.All(rule => rule.Shift != "Дневная"),
    "disabling does not discard history and removes the recurring rule");
Console.WriteLine("Milk schedule: access, planned/due/overdue, deduplication, revisions, late and legacy entries passed.");

var mappingDb = Fresh("custom-import");
var mappingManager = mappingDb.Bootstrap("director", "Руководитель импорта", "test.director!23");
mappingDb.CreateAccount(mappingManager, "operator", "Настройки оператора", FarmRole.Operator, "test.operator!23");
var mappingOperator = mappingDb.Authenticate("operator", "test.operator!23");
var mappedKey = mappingDb.SaveAnimal(mappingManager, new Animal(Inventory: "001", Inj: "CHECK-EXCEL-1"), "Дневная");
var mappedFile = Path.Combine(sandbox, "custom-layout.xlsx");
using (var package = SpreadsheetDocument.Create(mappedFile, SpreadsheetDocumentType.Workbook))
{
    var book = package.AddWorkbookPart();
    var page = book.AddNewPart<WorksheetPart>();
    Row Input(params string[] items) => new(items.Select(text => new Cell(new InlineString(new Text(text))) { DataType = CellValues.InlineString }));
    page.Worksheet = new Worksheet(new SheetData(
        Input("Учебный файл"),
        Input("Пропуск", "Количество", "Номер в системе", "Когда"),
        Input("Внутреннее примечание", "13,5", "001", "04/15/2025"),
        Input("Повтор", "13,5", "001", "04/15/2025"),
        Input("Строка исключена", "20", "001", "04/16/2025"),
        Input("Ошибка даты", "19", "001", "04/35/2025"),
        Input("Нет данных", "", "001", "04/17/2025")));
    book.Workbook = new Workbook(new Sheets(new Sheet { Id = book.GetIdOfPart(page), SheetId = 1, Name = "Данные цеха" }));
}
var layout = new ImportLayout(0, "Учебная схема", "milk", "Данные цеха", 2, 3, "5", "MM/dd/yyyy",
    new Dictionary<int, string> { [2] = "milk", [3] = "number", [4] = "date" });
Throws<UnauthorizedAccessException>(() => mappingDb.SaveImportLayout(mappingOperator, layout));
Throws<ArgumentException>(() => mappingDb.SaveImportLayout(mappingManager, layout with { DataRow = 2 }));
Throws<ArgumentException>(() => mappingDb.SaveImportLayout(mappingManager, layout with { SkippedRows = "8–3" }));
var layoutId = mappingDb.SaveImportLayout(mappingManager, layout);
var reopened = new FarmDatabase(mappingDb.Folder);
reopened.Initialize();
var reopenedUser = reopened.Authenticate("director", "test.director!23");
var storedLayout = reopened.GetImportLayouts(reopenedUser).Single();
Check(storedLayout.Id == layoutId && storedLayout.Columns[4] == "date" && storedLayout.DateFormat == "MM/dd/yyyy",
    "mapping survives rebuilding the database connection");
Throws<ArgumentException>(() => reopened.SaveImportLayout(reopenedUser, layout with { Name = "УЧЕБНАЯ СХЕМА" }));
Throws<InvalidDataException>(() => reopened.OpenWorkbook(reopenedUser, mappedFile, storedLayout with { Sheet = "Не существует" }));
Throws<InvalidDataException>(() => reopened.OpenWorkbook(reopenedUser, mappedFile, storedLayout with { HeaderRow = 30, DataRow = 31 }));
Check(reopened.ListImportSheets(reopenedUser, mappedFile).Single() == "Данные цеха" &&
    reopened.DescribeImportSheet(reopenedUser, mappedFile, "Данные цеха", 2, 3).Single(column => column.Column == 2).Example == "13,5",
    "sheet and column samples use physical Excel rows");
var mappedBook = reopened.OpenWorkbook(reopenedUser, mappedFile, storedLayout);
var mappedPreview = reopened.Import(reopenedUser, mappedBook);
Check(mappedPreview.Added == 1 && mappedPreview.Existing == 1 && mappedPreview.Review == 2 &&
    reopened.Events(reopenedUser, mappedKey).Count == 0, "mapped preview is read-only and validates dates, missing values, excluded rows and duplicates");
reopened.Import(reopenedUser, mappedBook, apply: true);
var mappedEvent = reopened.Events(reopenedUser, mappedKey).Single();
Check(mappedEvent.Milk == 13.5 && mappedEvent.Date == "2025-04-15" && mappedEvent.Details.Length == 0 &&
    reopened.Import(reopenedUser, mappedBook).Added == 0, "import maps dates and ignores unmapped columns without duplicating rows");
var invalidDay = mappedPreview.Issues.Single(issue => issue.Line == 6);
Check(reopened.ResolveImportIssue(reopenedUser, mappedBook, invalidDay, new Dictionary<int, string> { [4] = "04/18/2025" }).Added,
    "row correction uses the template date format");
var copyId = reopened.SaveImportLayout(reopenedUser, storedLayout with { Id = 0, Name = "Копия учебной схемы" });
reopened.SaveImportLayout(reopenedUser, storedLayout with { Name = "Обновлённая схема" });
reopened.DeleteImportLayout(reopenedUser, reopened.GetImportLayouts(reopenedUser).Single(item => item.Id == copyId));
Check(reopened.GetImportLayouts(reopenedUser).Single().Name == "Обновлённая схема" &&
    reopened.Events(reopenedUser, mappedKey).Count == 2, "editing, copying and deleting a template preserves animal data");
Console.WriteLine("Custom import: persistence, permissions, selection, mapping, row exclusions, typed dates, duplicate detection, preview and correction passed.");

var rosterDay = new DateOnly(2025, 4, 6);
Throws<UnauthorizedAccessException>(() => mappingDb.SaveShiftAssignment(mappingOperator, rosterDay, "Ночная", "operator", new(22, 0), new(6, 0)));
mappingDb.SaveShiftAssignment(mappingManager, rosterDay, "Ночная", "operator", new(22, 0), new(6, 0));
Throws<ArgumentException>(() => mappingDb.SaveShiftAssignment(mappingManager, rosterDay.AddDays(1), "Дневная", "operator", new(5, 0), new(9, 0)));
var assigned = mappingDb.GetShiftAssignments(mappingOperator, rosterDay, rosterDay.AddDays(1)).Single();
Check(assigned.Covers(rosterDay.AddDays(1).ToDateTime(new(3, 0))) &&
    !assigned.Covers(rosterDay.AddDays(1).ToDateTime(new(6, 0))), "overnight shifts include the following date until the ending time");
mappingDb.SaveShiftAssignment(mappingManager, rosterDay, "Ночная", "operator", new(21, 0), new(6, 0));
Throws<InvalidOperationException>(() => mappingDb.RemoveShiftAssignment(mappingManager, assigned));
mappingDb.RemoveShiftAssignment(mappingManager, mappingDb.GetShiftAssignments(mappingManager, rosterDay, rosterDay).Single());
Check(mappingDb.GetShiftAssignments(mappingManager, rosterDay, rosterDay).Count == 0, "shift assignment can be edited and removed");
using (var integrity = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = reopened.DatabasePath }.ToString()))
{
    integrity.Open();
    using var query = integrity.CreateCommand();
    query.CommandText = "PRAGMA integrity_check";
    Check((string?)query.ExecuteScalar() == "ok", "SQLite integrity after import, review and management operations");
}
Console.WriteLine("Shift roster: access, overnight hours, overlap checks, stale edit and SQLite integrity passed.");

if (real is not null)
{
    var farm = Fresh("farm-copy");
    var user = farm.Bootstrap("check", "Проверка файла", "isolated.check!23");
    var watch = Stopwatch.StartNew();
    var workbook = farm.OpenWorkbook(user, real);
    var report = farm.Import(user, workbook, true);
    var repeated = farm.Import(user, workbook);
    var total = farm.SearchAnimals(user).Count;
    var first = farm.SearchAnimals(user).Animals;
    var second = farm.SearchAnimals(user, offset: 100).Animals;
    Check(first.Count == 100 && second.Count == 100 && !first.Select(x => x.Key).Intersect(second.Select(x => x.Key)).Any(), "large register has stable server-side pages");
    Check(report.Sheets.Count == 9 && report.Added > 0 && repeated.Added == 0 && total > 100, "all nine sheets parsed, unambiguous rows imported and repeat import adds nothing");
    foreach (var sheet in report.Sheets)
        Console.WriteLine($"{sheet.Name}: {sheet.Added} added, {sheet.Existing} existing, {sheet.Review} review");
    Console.WriteLine($"Original workbook: {report.Added} added, {report.Review} review, {total} animals. Total read/import/preview: {watch.ElapsedMilliseconds} ms.");
}

if (legacy is not null)
{
    var folder = Path.Combine(sandbox, "legacy-copy");
    Directory.CreateDirectory(folder);
    var copy = new FarmDatabase(folder);
    File.Copy(legacy, copy.DatabasePath);
    var before = Counts(copy.DatabasePath);
    copy.Initialize();
    var user = copy.Bootstrap("check", "Проверка переноса", "isolated.check!23");
    var after = Counts(copy.DatabasePath);
    Check(before == after && after.Animals == copy.SearchAnimals(user).Count, "legacy SQLite copy keeps passport, event and feed counts");
    var duplicateCheck = copy.Import(user, copy.OpenWorkbook(user, real ?? demo));
    Check(duplicateCheck.Added == 0 || duplicateCheck.LegacyHistory, $"legacy database imported fingerprints mismatch for {duplicateCheck.Added} rows");
    Console.WriteLine($"Legacy SQLite: {after.Animals} animals, {after.Events} events, {after.Feed} feed rows preserved. Same workbook adds {duplicateCheck.Added} rows in preview.");
}

FarmDatabase Fresh(string folder)
{
    var database = new FarmDatabase(Path.Combine(sandbox, folder));
    database.Initialize();
    return database;
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Throws<T>(Action action)
    where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

static (long Animals, long Events, long Feed) Counts(string path)
{
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT (SELECT count(*) FROM animals),(SELECT count(*) FROM events),(SELECT count(*) FROM feed)";
    using var reader = command.ExecuteReader();
    reader.Read();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
}
