using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace BoviID.Core;

public sealed partial class FarmDatabase
{
    public const string AllImportTemplates = "Книга со всеми журналами";
    private sealed record ImportTemplate(string Name, string[] Headings, string Required, string[] Example);
    private static readonly ImportTemplate[] ImportTemplates = [new("Реестр", ["Инв. №", "ИНЖ", "Кличка", "Пол", "Порода", "Дата рождения", "Мать", "Отец", "Группа", "Статус", "Примечание"], "Инв. № или ИНЖ", ["0001", "KZ-0001", "Зорька", "Самка", "Голштинская", "2023-04-12", "", "", "Дойная 1", "В стаде", ""]), new("Осеменения", ["Дата", "Инв. №", "ИНЖ", "Бык", "Сотрудник", "Смена", "Примечание"], "Дата и Инв. № или ИНЖ", ["2025-03-14", "0001", "KZ-0001", "B-001", "", "Дневная", ""]), new("Отёлы", ["Дата отёла", "Инв. № коровы", "ИНЖ", "Описание", "Сотрудник", "Смена"], "Дата отёла и Инв. № коровы или ИНЖ", ["2025-03-14", "0001", "KZ-0001", "Один телёнок", "", "Дневная"]), new("Контрольные дойки", ["Дата", "Инв. №", "ИНЖ", "Время", "Удой, кг", "Жир, %", "Белок, %", "Сотрудник", "Смена"], "Дата, Инв. № или ИНЖ, удой от 0 кг", ["2025-03-15", "0001", "KZ-0001", "06:30", "27,4", "3,8", "3,2", "", "Дневная"]), new("Ветжурнал", ["Дата", "Инв. №", "ИНЖ", "Диагноз", "Препарат", "Ожидание по молоку, дн.", "Ветврач", "Примечание"], "Дата и Инв. № или ИНЖ", ["2025-03-15", "0001", "KZ-0001", "", "", "0", "", "Контрольный осмотр"]), new("Ветмероприятия", ["Дата", "Инв. №", "ИНЖ", "Мероприятие", "Назначение / заключение", "Ветврач", "Смена"], "Дата и Инв. № или ИНЖ", ["2025-03-15", "0001", "KZ-0001", "Ветеринарный осмотр", "Плановый осмотр", "", "Дневная"]), new("Перемещения", ["Дата", "Инв. №", "ИНЖ", "Откуда", "Куда", "Сотрудник", "Смена", "Примечание"], "Дата и Инв. № или ИНЖ", ["2025-03-15", "0001", "KZ-0001", "Сухостой", "Дойная 1", "", "Дневная", ""]), new("Выбытие", ["Дата", "Инв. №", "ИНЖ", "Вид выбытия", "Сотрудник", "Примечание"], "Дата и Инв. № или ИНЖ", ["2025-03-15", "0001", "KZ-0001", "Продажа", "", ""]), new("Быки", ["Код", "Кличка", "Порода", "Поставщик", "Страна"], "Код", ["B-001", "Буран", "Голштинская", "", "Казахстан"]), new("Корм", ["Дата", "Операция", "Корм", "Количество, кг", "Поставщик", "Сотрудник", "Смена", "Примечание"], "Дата, операция «Поступление» или «Выдача», корм и количество больше 0", ["2025-03-15", "Поступление", "Сено", "250,5", "", "", "Дневная", ""]), new("История", ["Дата", "Время", "Инв. №", "ИНЖ", "Событие", "Описание", "Сотрудник", "Смена"], "Дата и Инв. № или ИНЖ", ["2025-03-15", "15:30", "0001", "KZ-0001", "Примечание", "Контрольная запись", "", "Дневная"])];
    public static IReadOnlyList<string> ImportTemplateNames { get; } = Array.AsReadOnly(new[] { AllImportTemplates }.Concat(ImportTemplates.Select(template => template.Name)).ToArray());

    public static void SaveImportTemplate(string path, string selection)
    {
        var templates = selection == AllImportTemplates ? ImportTemplates : ImportTemplates.Where(template => template.Name == selection).ToArray();
        if (templates.Length == 0)
            throw new ArgumentException("Выберите шаблон импорта.");
        var target = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".boviid-{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var document = SpreadsheetDocument.Create(temporary, SpreadsheetDocumentType.Workbook))
            {
                var workbook = document.AddWorkbookPart();
                var styles = workbook.AddNewPart<WorkbookStylesPart>();
                styles.Stylesheet = new Stylesheet(new Fonts(new Font(), new Font(new Bold())), new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })), new Borders(new Border()), new CellStyleFormats(new CellFormat()), new CellFormats(new CellFormat(), new CellFormat { NumberFormatId = 49, ApplyNumberFormat = true }, new CellFormat { FontId = 1, ApplyFont = true }));
                styles.Stylesheet.Save();
                var sheets = new Sheets();
                workbook.Workbook = new Workbook(sheets);
                foreach (var template in templates)
                    WriteTab(template.Name, [template.Headings], template.Headings.Select(HeadingColumn).ToArray());
                List<string[]> instructions = [["Как заполнить шаблон"], ["Заполняйте листы данных со строки 2. Сохраните названия листов и заголовки столбцов."], ["Даты: ДД.ММ.ГГГГ или ГГГГ-ММ-ДД. Время: ЧЧ:ММ. Дробные числа можно писать через запятую или точку."], ["Для журнала используйте ИНЖ или инвентарный номер из паспорта. Если одинаковых номеров несколько, заполните ИНЖ."], ["Если животных ещё нет в BoviID, заполните «Реестр» в общей книге или загрузите реестр первым."], ["Лист", "Обязательные поля", "Пример заполнения"]];
                instructions.AddRange(templates.Select(template => new[] { template.Name, template.Required, string.Join(" · ", template.Headings.Zip(template.Example).Where(item => item.Second.Length > 0).Select(item => $"{item.First}: {item.Second}")) }));
                WriteTab("Описание", instructions, [new Column { Min = 1, Max = 1, Width = 33, CustomWidth = true }, new Column { Min = 2, Max = 2, Width = 55, CustomWidth = true }, new Column { Min = 3, Max = 3, Width = 105, CustomWidth = true }]);
                workbook.Workbook.Save();
                void WriteTab(string name, IEnumerable<string[]> rows, IReadOnlyList<Column> columns)
                {
                    var part = workbook.AddNewPart<WorksheetPart>();
                    sheets.Append(new Sheet { Name = name, SheetId = (uint)sheets.ChildElements.Count + 1, Id = workbook.GetIdOfPart(part) });
                    var data = new SheetData();
                    uint rowNumber = 0;
                    foreach (var values in rows)
                    {
                        var row = new Row
                        {
                            RowIndex = ++rowNumber
                        };
                        for (int i = 0; i < values.Length; i++)
                        {
                            var cell = ExcelCell(ColumnName(i + 1) + rowNumber, values[i]);
                            if (rowNumber == 1 || name == "Описание" && rowNumber == 6)
                                cell.StyleIndex = 2;
                            row.Append(cell);
                        }

                        data.Append(row);
                    }

                    part.Worksheet = new Worksheet(new Columns(columns), data);
                    part.Worksheet.Save();
                }
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static Column HeadingColumn(string heading, int index)
    {
        var column = new Column
        {
            Min = (uint)index + 1,
            Max = (uint)index + 1,
            Width = Math.Clamp(heading.Length + 4, 16, 34),
            CustomWidth = true
        };
        if (heading is "Инв. №" or "Инв. № коровы" or "ИНЖ" or "Код" or "Бык" or "Мать" or "Отец")
            column.Style = 1;
        return column;
    }
}
