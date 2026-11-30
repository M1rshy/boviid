using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed partial class FarmDatabase
{
    public IReadOnlyList<LactationMilk> GetLactations(FarmSession session, string key)
    {
        Require(session, role => role != FarmRole.Veterinarian);
        using var db = Connect();
        return Read(db, null, """
            WITH milk AS (
                SELECT m.dt,m.milk,(SELECT c.id FROM events c WHERE c.number=m.number AND c.kind='Отёл' AND c.dt<=m.dt
                    ORDER BY c.dt DESC,c.tm DESC,c.id DESC LIMIT 1) calving
                FROM events m WHERE m.number=$key AND m.kind='Удой' AND m.milk IS NOT NULL
            )
            SELECT c.dt,max(m.dt),count(*),sum(m.milk),avg(m.milk) FROM milk m
            LEFT JOIN events c ON c.id=m.calving GROUP BY m.calving,c.dt ORDER BY c.dt DESC
            """, r => new LactationMilk(Text(r, 0), Text(r, 1), r.GetInt32(2), r.GetDouble(3), r.GetDouble(4)), ("$key", key));
    }

    public DashboardData Dashboard(FarmSession session, string shift, int days = 14, DateOnly? today = null)
    {
        Require(session);
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        var now = today ?? DateOnly.FromDateTime(DateTime.Today);
        var date = FarmRules.Iso(now);
        var counts = Read(db, tx, $"""
            SELECT count(*),coalesce(sum(status IN ('В стаде','У ветеринара')),0),coalesce(sum(CASE WHEN {Complete} THEN 1 ELSE 0 END),0)
            FROM animals WHERE trashed_utc IS NULL
            """, row => (Total: row.GetInt32(0), Active: row.GetInt32(1), Complete: row.GetInt32(2))).Single();
        var points = ReadMilkTrend(db, tx, days, now);
        var missing = Scalar(db, tx, """
            SELECT count(*) FROM animals a WHERE a.trashed_utc IS NULL AND a.status='В стаде' AND a.grp IN ('Дойные','Раздой','Дойная 1','Дойная 2')
            AND NOT EXISTS(SELECT 1 FROM events e WHERE e.number=a.number AND e.kind='Удой' AND e.dt=$today)
            """, ("$today", date));
        var holds = Scalar(db, tx, "SELECT count(*) FROM animals WHERE trashed_utc IS NULL AND hold_until>=$today", ("$today", date));
        return new(counts.Total, counts.Active, counts.Complete, missing, holds, GetGroups(db, tx), points, Calendar(db, tx, session.Role, date, 5), Events(db, tx, session.Role, null, null, 0, 5, date), ActivityRows(db, tx, date, shift));
    }

    public IReadOnlyList<MilkPoint> MilkTrend(FarmSession session, int days)
    {
        Require(session);
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        return ReadMilkTrend(db, tx, days, DateOnly.FromDateTime(DateTime.Today));
    }

    private static MilkPoint[] ReadMilkTrend(SqliteConnection db, SqliteTransaction tx, int days, DateOnly now)
    {
        var date = FarmRules.Iso(now);
        var recorded = Read(db, tx, "SELECT max(dt) FROM events WHERE kind='Удой' AND milk IS NOT NULL AND dt<=$end", row => Text(row, 0), ("$end", date)).Single();
        var anchor = DateOnly.TryParseExact(recorded, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : now;
        days = Math.Clamp(days, 7, 30);
        var start = anchor.AddDays(1 - days);
        var milk = Read(db, tx, """
            SELECT dt,sum(milk) FROM events WHERE kind='Удой' AND milk IS NOT NULL AND dt BETWEEN $start AND $end GROUP BY dt
            """, row => (Date: Text(row, 0), Kg: row.GetDouble(1)), ("$start", FarmRules.Iso(start)), ("$end", FarmRules.Iso(anchor))).ToDictionary(x => x.Date, x => x.Kg);
        return Enumerable.Range(0, days).Select(index => start.AddDays(index)).Select(d => new MilkPoint(d, milk.TryGetValue(FarmRules.Iso(d), out var kg) ? kg : null)).ToArray();
    }

    public IReadOnlyList<CalendarItem> Calendar(FarmSession session)
    {
        Require(session);
        using var db = Connect();
        return Calendar(db, null, session.Role, FarmRules.Iso(DateOnly.FromDateTime(DateTime.Today)), 250);
    }

    private static List<CalendarItem> Calendar(SqliteConnection db, SqliteTransaction? tx, FarmRole role, string today, int limit) => Read(db, tx, """
            SELECT date,kind,label,number FROM (
                SELECT e.dt date,e.kind kind,coalesce(nullif(a.name,''),a.inventory_number,a.inj) label,a.number number
                FROM events e JOIN animals a ON a.number=e.number
                WHERE a.trashed_utc IS NULL AND e.dt >= $today AND ((e.kind='Вакцинация' AND $health=1) OR (e.kind='УЗИ' AND $planning=1))
                UNION ALL SELECT hold_until,'Ограничение по молоку',coalesce(nullif(name,''),inventory_number,inj),number
                FROM animals WHERE trashed_utc IS NULL AND hold_until >= $today
            ) ORDER BY date,label LIMIT $limit
            """, row => new CalendarItem(Text(row, 0), Text(row, 1), Text(row, 2), Text(row, 3)), ("$today", today), ("$limit", limit), ("$health", role == FarmRole.Operator ? 0 : 1), ("$planning", role == FarmRole.Operator ? 0 : 1));
    public IReadOnlyList<Activity> GetActivity(FarmSession session, string? shift = null)
    {
        Require(session);
        using var db = Connect();
        return ActivityRows(db, null, shift is null ? null : FarmRules.Iso(DateOnly.FromDateTime(DateTime.Today)), shift);
    }

    private static List<Activity> ActivityRows(SqliteConnection db, SqliteTransaction? tx, string? date, string? shift) => Read(db, tx, """
            SELECT staff,count(*),max(dt) FROM (
                SELECT trim(staff) staff,dt,shift FROM events UNION ALL SELECT trim(staff),dt,shift FROM feed
            ) WHERE staff<>'' AND ($date IS NULL OR dt=$date) AND ($shift IS NULL OR shift=$shift)
            GROUP BY staff ORDER BY count(*) DESC,staff
            """, row => new Activity(Text(row, 0), row.GetInt32(1), Text(row, 2)), ("$date", date), ("$shift", shift));
    internal static string Setting(SqliteConnection db, SqliteTransaction? tx, string key, string fallback = "") => Read(db, tx, "SELECT v FROM settings WHERE k=$key", row => Text(row, 0), ("$key", key)).FirstOrDefault() ?? fallback;
    public string ReadPreference(FarmSession session, string key, string fallback = "")
    {
        Require(session);
        using var db = Connect();
        return Setting(db, null, key, fallback);
    }

    private static void WriteSetting(SqliteConnection db, SqliteTransaction tx, string key, string value) => Exec(db, tx, "INSERT INTO settings(k,v) VALUES($key,$value) ON CONFLICT(k) DO UPDATE SET v=excluded.v", ("$key", key), ("$value", value));
    public void SaveOllamaModel(FarmSession session, string? model)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageFeed);
        WriteSetting(db, tx, "ai_model", model?.Trim() ?? "");
        tx.Commit();
    }

    private static FeedPlan ReadPlan(SqliteConnection db, SqliteTransaction? tx)
    {
        static double Parse(string value, double fallback) => double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var actual) && double.IsFinite(actual) && actual >= 0 ? actual : fallback;
        return new(Parse(Setting(db, tx, "kg_head"), 25), Parse(Setting(db, tx, "kg_milk"), .3), (int)Math.Clamp(Parse(Setting(db, tx, "lead"), 14), 0, 365), (int)Math.Clamp(Parse(Setting(db, tx, "reserve"), 10), 0, 365));
    }

    public void SaveFeedPlan(FarmSession session, FeedPlan plan)
    {
        Require(session, FarmRules.ManageFeed);
        if (!double.IsFinite(plan.Base) || !double.IsFinite(plan.MilkFactor) || plan.Base < 0 || plan.MilkFactor < 0 || plan.Lead is < 0 or > 365 || plan.Reserve is < 0 or > 365)
            throw new ArgumentException("Укажите допустимые нормы и число дней от 0 до 365.");
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageFeed);
        WriteSetting(db, tx, "kg_head", plan.Base.ToString(CultureInfo.InvariantCulture));
        WriteSetting(db, tx, "kg_milk", plan.MilkFactor.ToString(CultureInfo.InvariantCulture));
        WriteSetting(db, tx, "lead", plan.Lead.ToString(CultureInfo.InvariantCulture));
        WriteSetting(db, tx, "reserve", plan.Reserve.ToString(CultureInfo.InvariantCulture));
        Audit(db, tx, session, "Параметры изменены", "Прогноз корма");
        tx.Commit();
    }

    public FeedSummary GetFeed(FarmSession session)
    {
        Require(session, FarmRules.ManageFeed);
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        var plan = ReadPlan(db, tx);
        var stock = Read(db, tx, "SELECT feed,sum(CASE WHEN op='Поступление' THEN kg ELSE -kg END) FROM feed GROUP BY feed ORDER BY feed", r => new FeedBalance(Text(r, 0), Number(r, 1) ?? 0));
        var log = Read(db, tx, "SELECT dt,op,feed,kg,supplier,staff,shift,notes FROM feed ORDER BY dt DESC,id DESC LIMIT 300", r => new FeedEntry(Text(r, 0), Text(r, 1), Text(r, 2), Number(r, 3) ?? 0, Text(r, 4), Text(r, 5), Text(r, 6), Text(r, 7)));
        var (heads, milk) = Read(db, tx, "SELECT count(*),coalesce(sum(milk),0) FROM animals WHERE trashed_utc IS NULL AND status IN ('В стаде','У ветеринара')", r => (r.GetInt32(0), r.GetDouble(1))).Single();
        var historical = Read(db, tx, "SELECT coalesce(sum(kg),0) FROM feed WHERE op='Выдача' AND dt >= $start AND dt <= $end", r => r.GetDouble(0), ("$start", DateTime.Today.AddDays(-29).ToString("yyyy-MM-dd")), ("$end", DateTime.Today.ToString("yyyy-MM-dd"))).Single() / 30;
        var daily = heads * plan.Base + milk * plan.MilkFactor;
        if (historical > 0)
            daily = daily * .55 + historical * .45;
        var total = stock.Sum(x => x.Quantity);
        return new(stock, log, plan, heads, milk, total, daily, daily > 0 ? Math.Max(0, total / daily) : null, Math.Max(0, daily * (plan.Lead + plan.Reserve) - total));
    }

    public void AddFeed(FarmSession session, FeedEntry entry, string shift, bool allowNegative = false)
    {
        Require(session, FarmRules.ManageFeed);
        CheckShift(shift);
        if (entry.Operation is not ("Поступление" or "Выдача") || string.IsNullOrWhiteSpace(entry.Feed) || entry.Quantity <= 0 || !double.IsFinite(entry.Quantity))
            throw new ArgumentException("Укажите вид корма и положительное количество в килограммах.");
        if (!DateOnly.TryParseExact(entry.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Укажите дату операции.");
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageFeed);
        var feed = entry.Feed.Trim();
        if (!allowNegative && entry.Operation == "Выдача")
        {
            var balance = Read(db, tx, "SELECT coalesce(sum(CASE WHEN op='Поступление' THEN kg ELSE -kg END),0) FROM feed WHERE feed=$feed", r => r.GetDouble(0), ("$feed", feed)).Single();
            if (entry.Quantity > balance)
                throw new InvalidOperationException($"В журнале осталось {balance:0.##} кг. Для этой операции подтвердите выдачу сверх остатка.");
        }

        InsertFeed(db, tx, entry with { Feed = feed, Staff = session.Name, Shift = shift });
        Audit(db, tx, session, entry.Operation + " корма", feed, $"{entry.Quantity:0.##} кг");
        tx.Commit();
    }

    internal static void InsertFeed(SqliteConnection db, SqliteTransaction tx, FeedEntry entry) => Exec(db, tx, "INSERT INTO feed(dt,op,feed,kg,supplier,staff,shift,notes) VALUES($date,$op,$feed,$kg,$supplier,$staff,$shift,$notes)", ("$date", entry.Date), ("$op", entry.Operation), ("$feed", entry.Feed), ("$kg", entry.Quantity), ("$supplier", entry.Supplier), ("$staff", entry.Staff), ("$shift", entry.Shift), ("$notes", entry.Notes));
}
