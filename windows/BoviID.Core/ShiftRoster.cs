using System.Globalization;

namespace BoviID.Core;

public sealed record ShiftAssignment(DateOnly Day, string Shift, string Login, string Employee, TimeOnly Starts, TimeOnly Ends)
{
    public string DayLabel => Day.ToString("dd.MM.yyyy");
    public string Hours => $"{Starts:HH:mm}–{Ends:HH:mm}" + (Ends <= Starts ? " (+1 день)" : "");
    public bool Covers(DateTime moment)
    {
        var start = Day.ToDateTime(Starts);
        var end = Day.ToDateTime(Ends);
        return moment >= start && moment < (Ends <= Starts ? end.AddDays(1) : end);
    }
}

public sealed partial class FarmDatabase
{
    public IReadOnlyList<ShiftAssignment> GetShiftAssignments(FarmSession session, DateOnly first, DateOnly last)
    {
        if (first > last || last.DayNumber - first.DayNumber > 31)
            throw new ArgumentException("Выберите период до 32 дней.");
        using var db = Connect();
        Require(db, null, session);
        return Read(db, null, """
            SELECT w.day,w.shift,w.login,u.name,w.starts,w.ends
            FROM wpf_shift_assignments w JOIN wpf_users u ON u.login=w.login AND u.active=1
            WHERE w.day BETWEEN $first AND $last ORDER BY w.day,w.starts,u.name
            """, row => new ShiftAssignment(DateOnly.ParseExact(Text(row, 0), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Text(row, 1), Text(row, 2), Text(row, 3), ParseShiftTime(Text(row, 4)), ParseShiftTime(Text(row, 5))),
            ("$first", FarmRules.Iso(first)), ("$last", FarmRules.Iso(last)));
    }

    public void SaveShiftAssignment(FarmSession session, DateOnly day, string shift, string login, TimeOnly start, TimeOnly end)
    {
        CheckShift(shift);
        if (start == end || start.Ticks % TimeSpan.TicksPerMinute != 0 || end.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("Укажите разное время начала и окончания с точностью до минуты.");
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM wpf_users WHERE login=$login AND active=1)", ("$login", login)) == 0)
            throw new ArgumentException("Выберите действующую учётную запись.");
        var window = new ShiftAssignment(day, shift, login, "", start, end);
        var starts = day.ToDateTime(start);
        var nearby = Read(db, tx, """
            SELECT day,shift,starts,ends FROM wpf_shift_assignments WHERE login=$login
            AND day BETWEEN $first AND $last AND (day<>$day OR shift<>$shift)
            """, row => new ShiftAssignment(DateOnly.ParseExact(Text(row, 0), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Text(row, 1), login, "", ParseShiftTime(Text(row, 2)), ParseShiftTime(Text(row, 3))),
            ("$login", login), ("$day", FarmRules.Iso(day)), ("$shift", shift),
            ("$first", FarmRules.Iso(day.AddDays(-1))), ("$last", FarmRules.Iso(day.AddDays(1))));
        if (nearby.Any(item => item.Covers(starts) || window.Covers(item.Day.ToDateTime(item.Starts))))
            throw new ArgumentException("У сотрудника уже есть назначение в это время.");
        Exec(db, tx, """
            INSERT INTO wpf_shift_assignments(day,shift,login,starts,ends) VALUES($day,$shift,$login,$start,$end)
            ON CONFLICT(day,shift,login) DO UPDATE SET starts=excluded.starts,ends=excluded.ends
            """, ("$day", FarmRules.Iso(day)), ("$shift", shift), ("$login", login),
            ("$start", start.ToString("HH:mm", CultureInfo.InvariantCulture)), ("$end", end.ToString("HH:mm", CultureInfo.InvariantCulture)));
        Audit(db, tx, session, "Назначение смены сохранено", login, $"{day:dd.MM.yyyy} · {shift} · {start:HH:mm}–{end:HH:mm}");
        tx.Commit();
    }

    public void RemoveShiftAssignment(FarmSession session, ShiftAssignment item)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        using var command = Command(db, tx, """
            DELETE FROM wpf_shift_assignments WHERE day=$day AND shift=$shift AND login=$login AND starts=$start AND ends=$end
            """, ("$day", FarmRules.Iso(item.Day)), ("$shift", item.Shift), ("$login", item.Login),
            ("$start", item.Starts.ToString("HH:mm", CultureInfo.InvariantCulture)),
            ("$end", item.Ends.ToString("HH:mm", CultureInfo.InvariantCulture)));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Назначение уже изменилось. Обновите список смен.");
        Audit(db, tx, session, "Назначение смены снято", item.Login, $"{item.DayLabel} · {item.Shift}");
        tx.Commit();
    }

    private static TimeOnly ParseShiftTime(string value) => TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture);
}
