using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BoviID.Core;

public enum FarmRole
{
    Manager,
    Zootechnician,
    Veterinarian,
    Operator
}

public static class FarmRules
{
    public static readonly string[] Statuses = ["В стаде", "У ветеринара", "Продана", "Мертва", "Выбыла", "Выбракована"];
    public static readonly string[] Groups = ["Дойные", "Раздой", "Сухостой", "Родильное отделение", "Тёлки", "Карантин", "Телята", "Бычки", "Нетели"];
    public static readonly string[] Shifts = ["Дневная", "Ночная", "Смена 1", "Смена 2", "Смена 3"];
    public static readonly string[] EventKinds = ["Удой", "Осеменение", "Отёл", "УЗИ", "Лечение", "Вакцинация", "Ветеринарный осмотр", "Перемещение", "Статус", "Примечание"];
    public static readonly string[] HealthKinds = ["Лечение", "Вакцинация", "Ветеринарный осмотр", "УЗИ"];
    public static readonly string[] BreedingKinds = ["Осеменение", "Отёл", "УЗИ"];
    public static string RoleName(FarmRole role) => role switch
    {
        FarmRole.Manager => "Руководитель",
        FarmRole.Zootechnician => "Зоотехник",
        FarmRole.Veterinarian => "Ветврач",
        _ => "Оператор"
    };
    public static bool EditPassport(FarmRole role) => role is FarmRole.Manager or FarmRole.Zootechnician;
    public static bool ManageData(FarmRole role) => role == FarmRole.Manager;
    public static bool ManageFeed(FarmRole role) => role is FarmRole.Manager or FarmRole.Zootechnician;
    public static bool RecordKind(FarmRole role, string kind) => role switch
    {
        FarmRole.Manager => EventKinds.Contains(kind),
        FarmRole.Zootechnician => BreedingKinds.Contains(kind) || kind is "Перемещение" or "Статус" or "Примечание",
        FarmRole.Veterinarian => HealthKinds.Contains(kind) || kind == "Примечание",
        _ => kind is "Удой" or "Примечание"
    };
    internal static string Key(string? value) => Regex.Replace((value ?? "").Trim().ToLowerInvariant().Replace('ё', 'е'), "[^a-zа-я0-9]", "");
    internal static string Identity(string? value)
    {
        var text = string.Concat((value ?? "").Normalize(NormalizationForm.FormKC).ToUpperInvariant().Where(c => !char.IsWhiteSpace(c)));
        return Regex.IsMatch(text, @"^[0-9]+\.0+$") ? text[..text.IndexOf('.')] : text;
    }

    public static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string DisplayDate(string date) => DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) : date;
}

public sealed class FarmSession
{
    internal FarmSession(FarmDatabase database, string login, string name, FarmRole role) => (Database, Login, Name, Role) = (database, login, name, role);
    internal FarmDatabase Database { get; }
    public string Login { get; }
    public string Name { get; }
    public FarmRole Role { get; }
}

public sealed record Account(string Login, string Name, FarmRole Role, bool IsActive = true)
{
    public string RoleLabel => FarmRules.RoleName(Role);
    public string StatusLabel => IsActive ? "Активна" : "Деактивирована";
}

public sealed record Animal(string Key = "", string Inventory = "", string Inj = "", string Name = "", string Sex = "", string Breed = "", string Birth = "", string Mother = "", string Father = "", string Origin = "", string Group = "", string Status = "В стаде", string Notes = "", string Photo = "", double? Milk = null, string HoldUntil = "", bool Complete = false)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? (Inventory.Length > 0 ? $"Животное № {Inventory}" : Inj) : Name;
    public string Completeness => Complete ? "Заполнен" : "Неполный";
    public string BirthLabel => FarmRules.DisplayDate(Birth);
}

public sealed record AnimalPage(IReadOnlyList<Animal> Animals, int Count);
public sealed record PassportLinkCount(string Kind, int Count);
public sealed record PassportTrashPreview(Animal Passport, IReadOnlyList<PassportLinkCount> EventCounts, IReadOnlyList<AnimalEvent> RecentEvents, int PedigreeMatches);
public sealed record TrashedPassport(Animal Passport, DateTimeOffset TrashedAt, string TrashedBy, int EventCount)
{
    public string TrashedAtLabel => TrashedAt.LocalDateTime.ToString("dd.MM.yyyy HH:mm");
}

public sealed record PassportTrashPage(IReadOnlyList<TrashedPassport> Passports, int Count);
public sealed record AnimalEvent(long Id, string Number, string Animal, string Kind, string Date, string Time, string Staff, string Shift, string Details, double? Milk, double? Fat, double? Protein, string Medicine, int Hold, string Diagnosis, bool PassportAvailable = true)
{
    public string DateLabel => FarmRules.DisplayDate(Date);
}

public sealed record EventDraft(string Kind, DateOnly Date, string Details = "", double? Milk = null, double? Fat = null, double? Protein = null, string Medicine = "", int Hold = 0, string Diagnosis = "", string Destination = "");
public sealed record HerdGroup(string Name, int Total, int Active);
public sealed record MilkPoint(DateOnly Day, double? Value);
public sealed record LactationMilk(string Start, string Last, int Records, double Total, double Average)
{
    public string StartLabel => Start.Length == 0 ? "Без записи об отёле" : FarmRules.DisplayDate(Start);
    public string LastLabel => FarmRules.DisplayDate(Last);
}

public sealed record CalendarItem(string Date, string Kind, string Animal, string Key)
{
    public string DateLabel => FarmRules.DisplayDate(Date);
}

public sealed record Activity(string Name, int Entries, string Latest)
{
    public string LatestLabel => FarmRules.DisplayDate(Latest);
}

public sealed record DashboardData(int Total, int Active, int Complete, int MissingMilk, int MilkHolds, IReadOnlyList<HerdGroup> Groups, IReadOnlyList<MilkPoint> Milk, IReadOnlyList<CalendarItem> Upcoming, IReadOnlyList<AnimalEvent> Events, IReadOnlyList<Activity> Staff);
public sealed record FeedEntry(string Date, string Operation, string Feed, double Quantity, string Supplier, string Staff, string Shift, string Notes)
{
    public string DateLabel => FarmRules.DisplayDate(Date);
}

public sealed record FeedBalance(string Feed, double Quantity);
public sealed record AuditEntry(string When, string Actor, string Action, string Target, string Detail);
public sealed record FeedPlan(double Base = 25, double MilkFactor = .3, int Lead = 14, int Reserve = 10);
public sealed record FeedSummary(IReadOnlyList<FeedBalance> Stock, IReadOnlyList<FeedEntry> History, FeedPlan Plan, int Heads, double Milk, double OnHand, double Daily, double? Days, double Order);
