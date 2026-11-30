using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public enum MilkReminderState { Planned, Due, Overdue, Recorded, RecordedLate, LegacyRecord }

public sealed record MilkScheduleRule(long Id, string Shift, TimeOnly Deadline, DateTime StartsAt, DateTime? EndsAt)
{
    public string DeadlineLabel => Deadline.ToString("HH:mm", CultureInfo.InvariantCulture);
    public string StartsLabel => StartsAt.ToString("dd.MM.yyyy");
    internal DateTime DueOn(DateOnly date) => date.ToDateTime(Deadline);
    internal bool Covers(DateTime due) => due >= StartsAt && (EndsAt is null || due < EndsAt);
}

public sealed record MilkReminder(long ScheduleId, string Shift, DateTime DueAt, MilkReminderState State,
    int Records, DateTime? RecordedAt)
{
    public bool NeedsEntry => State is MilkReminderState.Due or MilkReminderState.Overdue;
    public string DueLabel => DueAt.ToString("dd.MM.yyyy HH:mm");
    public string RecordedLabel => RecordedAt?.ToString("dd.MM.yyyy HH:mm") ?? "—";
    public string StateLabel => State switch
    {
        MilkReminderState.Planned => "Запланировано",
        MilkReminderState.Due => "Пора внести данные",
        MilkReminderState.Overdue => "Просрочено",
        MilkReminderState.Recorded => "Внесено вовремя",
        MilkReminderState.RecordedLate => "Внесено позже",
        _ => "Есть записи, время ввода неизвестно"
    };
}

public sealed record MilkSchedule(IReadOnlyList<MilkScheduleRule> Rules, IReadOnlyList<MilkReminder> Occurrences);

public sealed partial class FarmDatabase
{
    private const string ClockFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff";

    public MilkSchedule GetMilkSchedule(FarmSession session, DateTime? localClock = null)
    {
        var now = localClock ?? DateTime.Now;
        var first = DateOnly.FromDateTime(now.AddDays(-6));
        var last = DateOnly.FromDateTime(now.AddDays(1));
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        Require(db, tx, session, role => FarmRules.RecordKind(role, "Удой"));
        var rules = ReadScheduleRules(db, tx, first);
        return new(rules.Where(rule => rule.EndsAt is null).OrderBy(rule => rule.Deadline).ToArray(),
            ReadMilkReminders(db, tx, rules, first, last, now));
    }

    public void SaveMilkSchedule(FarmSession session, string shift, TimeOnly? deadline, DateTime? localClock = null)
    {
        CheckShift(shift);
        if (deadline is { } time && time.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("Укажите время до минуты.");

        var now = localClock ?? DateTime.Now;
        var day = DateOnly.FromDateTime(now);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        var rules = ReadScheduleRules(db, tx, day).Where(rule => rule.Shift == shift).ToArray();
        var active = rules.SingleOrDefault(rule => rule.EndsAt is null);
        if (deadline == active?.Deadline)
            return;

        if (active is not null)
            Exec(db, tx, "UPDATE wpf_milk_schedule SET ends_local=$now WHERE id=$id",
                ("$now", LocalStamp(now)), ("$id", active.Id));

        if (deadline is { } requested)
        {
            // Сохраняем уже наступивший срок. Новое время заменяет его со следующего дня.
            var alreadyDue = rules.Any(rule => rule.DueOn(day) < now && rule.Covers(rule.DueOn(day)));
            var minute = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));
            var start = alreadyDue || requested < TimeOnly.FromDateTime(minute) ? now.Date.AddDays(1) : minute;
            Exec(db, tx, "INSERT INTO wpf_milk_schedule(shift,deadline,starts_local) VALUES($shift,$deadline,$start)",
                ("$shift", shift), ("$deadline", requested.ToString("HH:mm", CultureInfo.InvariantCulture)),
                ("$start", LocalStamp(start)));
        }

        Audit(db, tx, session, deadline is null ? "Напоминание отключено" : "Время напоминания сохранено",
            shift, deadline?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "");
        tx.Commit();
    }

    public IReadOnlyList<MilkReminder> ClaimMilkNotices(FarmSession session, DateTime? localClock = null)
    {
        var now = localClock ?? DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        using var db = Connect();
        if (ReadUnsent().Count == 0)
            return [];

        using var tx = db.BeginTransaction();
        var confirmed = ReadUnsent(tx);
        foreach (var reminder in confirmed)
            Exec(db, tx, "INSERT OR IGNORE INTO wpf_milk_notices(schedule_id,day,login) VALUES($id,$day,$login)",
                ("$id", reminder.ScheduleId), ("$day", FarmRules.Iso(today)), ("$login", session.Login));
        tx.Commit();
        return confirmed;

        List<MilkReminder> ReadUnsent(SqliteTransaction? transaction = null)
        {
            Require(db, transaction, session, role => FarmRules.RecordKind(role, "Удой"));
            var active = ReadScheduleRules(db, transaction, today).Where(rule => rule.EndsAt is null).ToArray();
            var sent = Read(db, transaction, "SELECT schedule_id FROM wpf_milk_notices WHERE day=$day AND login=$login",
                row => row.GetInt64(0), ("$day", FarmRules.Iso(today)), ("$login", session.Login)).ToHashSet();
            return ReadMilkReminders(db, transaction, active, today, today, now)
                .Where(reminder => reminder.NeedsEntry && !sent.Contains(reminder.ScheduleId)).ToList();
        }
    }

    private static IReadOnlyList<MilkScheduleRule> ReadScheduleRules(SqliteConnection db, SqliteTransaction? tx, DateOnly first) =>
        Read(db, tx, """
            SELECT id,shift,deadline,starts_local,ends_local
            FROM wpf_milk_schedule WHERE ends_local IS NULL OR ends_local >= $first
            """, row => new MilkScheduleRule(row.GetInt64(0), Text(row, 1),
                TimeOnly.ParseExact(Text(row, 2), "HH:mm", CultureInfo.InvariantCulture),
                ParseLocalStamp(Text(row, 3))!.Value, ParseLocalStamp(Text(row, 4))),
            ("$first", LocalStamp(first.ToDateTime(TimeOnly.MinValue))));

    private static IReadOnlyList<MilkReminder> ReadMilkReminders(SqliteConnection db, SqliteTransaction? tx,
        IReadOnlyList<MilkScheduleRule> rules, DateOnly first, DateOnly last, DateTime now)
    {
        if (rules.Count == 0)
            return [];

        // Дата события определяет сменное задание, фактическое время ввода определяет опоздание.
        var entries = Read(db, tx, """
            SELECT dt,shift,count(*),min(nullif(recorded_local,''))
            FROM events WHERE kind='Удой' AND milk IS NOT NULL AND dt BETWEEN $first AND $last
            GROUP BY dt,shift
            """, row => (Day: Text(row, 0), Shift: Text(row, 1), Count: row.GetInt32(2), At: ParseLocalStamp(Text(row, 3))),
            ("$first", FarmRules.Iso(first)), ("$last", FarmRules.Iso(last)))
            .ToDictionary(entry => (entry.Day, entry.Shift));

        var rows = new List<MilkReminder>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            foreach (var rule in rules)
            {
                var due = rule.DueOn(day);
                if (!rule.Covers(due))
                    continue;
                var entry = entries.GetValueOrDefault((FarmRules.Iso(day), rule.Shift));
                var deadline = due.AddMinutes(1);
                var state = entry.At is { } recorded
                    ? recorded < deadline ? MilkReminderState.Recorded : MilkReminderState.RecordedLate
                    : entry.Count > 0 ? MilkReminderState.LegacyRecord
                    : now < due ? MilkReminderState.Planned
                    : now < deadline ? MilkReminderState.Due : MilkReminderState.Overdue;
                rows.Add(new(rule.Id, rule.Shift, due, state, entry.Count, entry.At));
            }
        }

        return rows.OrderBy(row => row.DueAt.Date < now.Date ? 1 : 0)
            .ThenBy(row => row.DueAt.Date < now.Date ? -row.DueAt.Ticks : row.DueAt.Ticks)
            .ThenBy(row => row.Shift, StringComparer.Ordinal).ToArray();
    }

    private static string LocalStamp(DateTime value) => value.ToString(ClockFormat, CultureInfo.InvariantCulture);
    private static DateTime? ParseLocalStamp(string value) =>
        DateTime.TryParseExact(value, ClockFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
}
