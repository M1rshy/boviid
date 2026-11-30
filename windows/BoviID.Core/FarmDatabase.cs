using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed partial class FarmDatabase
{
    private const string Complete = """
        trim(coalesce(inventory_number,''))<>'' AND trim(coalesce(inj,''))<>'' AND
        trim(coalesce(breed,''))<>'' AND trim(coalesce(birth,''))<>'' AND
        coalesce(grp,'') NOT IN ('','Не указана') AND trim(coalesce(status,''))<>''
        """;
    private const string AnimalColumns = "number,inventory_number,inj,name,sex,breed,birth,mother,father,origin,grp,status,notes,photo,milk,hold_until";
    private const string EventColumns = """
        e.id,e.number,coalesce(nullif(a.name,''),nullif(a.inventory_number,''),a.inj,e.number),
        e.kind,e.dt,e.tm,e.staff,e.shift,e.details,e.milk,e.fat,e.protein,e.medicine,e.hold,e.diagnosis,
        a.number IS NOT NULL AND a.trashed_utc IS NULL
        """;
    private const string HealthFilter = "'Лечение','Вакцинация','Ветеринарный осмотр','УЗИ'";
    private const string BreedingFilter = "'Осеменение','Отёл','УЗИ'";
    private readonly string connectionString;
    public FarmDatabase(string folder)
    {
        Folder = Path.GetFullPath(folder);
        DatabasePath = Path.Combine(Folder, "yakor-herd.sqlite3");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            DefaultTimeout = 6
        }.ToString();
    }

    public string Folder { get; }
    public string DatabasePath { get; }

    public void Initialize()
    {
        Directory.CreateDirectory(Folder);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Exec(db, tx, """
            CREATE TABLE IF NOT EXISTS animals(number TEXT PRIMARY KEY,inj TEXT,name TEXT,sex TEXT,breed TEXT,birth TEXT,mother TEXT,father TEXT,origin TEXT,grp TEXT,status TEXT DEFAULT 'В стаде',notes TEXT,photo TEXT,milk REAL DEFAULT 0,hold_until TEXT,inventory_number TEXT);
            CREATE TABLE IF NOT EXISTS events(id INTEGER PRIMARY KEY,number TEXT,kind TEXT,dt TEXT,tm TEXT,staff TEXT,shift TEXT,details TEXT,milk REAL,fat REAL,protein REAL,medicine TEXT,hold INTEGER DEFAULT 0,diagnosis TEXT DEFAULT '');
            CREATE TABLE IF NOT EXISTS feed(id INTEGER PRIMARY KEY,dt TEXT,op TEXT,feed TEXT,kg REAL,supplier TEXT,staff TEXT,shift TEXT,notes TEXT);
            CREATE TABLE IF NOT EXISTS templates(id INTEGER PRIMARY KEY,name TEXT,cat TEXT,header_row INTEGER,data_row INTEGER,mapping TEXT,UNIQUE(name,cat));
            CREATE TABLE IF NOT EXISTS wpf_export_layouts(category TEXT NOT NULL,name TEXT NOT NULL,layout TEXT NOT NULL,PRIMARY KEY(category,name));
            CREATE TABLE IF NOT EXISTS wpf_import_templates(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE UNIQUE,layout TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS settings(k TEXT PRIMARY KEY,v TEXT);
            CREATE TABLE IF NOT EXISTS bulls(code TEXT PRIMARY KEY,name TEXT,breed TEXT,supplier TEXT,country TEXT);
            CREATE TABLE IF NOT EXISTS imported_rows(fingerprint TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS wpf_import_reviews(sheet TEXT NOT NULL,line INTEGER NOT NULL,source_hash TEXT NOT NULL,PRIMARY KEY(sheet,line,source_hash));
            CREATE TABLE IF NOT EXISTS wpf_users(login TEXT PRIMARY KEY COLLATE NOCASE,name TEXT NOT NULL,role INTEGER NOT NULL,salt BLOB NOT NULL,hash BLOB NOT NULL,active INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS wpf_audit(id INTEGER PRIMARY KEY,utc TEXT NOT NULL,login TEXT NOT NULL,actor TEXT NOT NULL,action TEXT NOT NULL,target TEXT NOT NULL,detail TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS wpf_milk_schedule(id INTEGER PRIMARY KEY,shift TEXT NOT NULL,deadline TEXT NOT NULL,starts_local TEXT NOT NULL,ends_local TEXT);
            CREATE UNIQUE INDEX IF NOT EXISTS wpf_milk_schedule_active ON wpf_milk_schedule(shift) WHERE ends_local IS NULL;
            CREATE TABLE IF NOT EXISTS wpf_milk_notices(schedule_id INTEGER NOT NULL,day TEXT NOT NULL,login TEXT NOT NULL COLLATE NOCASE,PRIMARY KEY(schedule_id,day,login));
            CREATE TABLE IF NOT EXISTS wpf_shift_assignments(day TEXT NOT NULL,shift TEXT NOT NULL,login TEXT NOT NULL COLLATE NOCASE,starts TEXT NOT NULL,ends TEXT NOT NULL,PRIMARY KEY(day,shift,login));
            CREATE INDEX IF NOT EXISTS events_animal_kind_date ON events(number,kind,dt,tm);
            CREATE INDEX IF NOT EXISTS wpf_events_kind_date ON events(kind,dt);
            """);
        if (!HasColumn(db, tx, "events", "diagnosis"))
            Exec(db, tx, "ALTER TABLE events ADD COLUMN diagnosis TEXT DEFAULT ''");
        if (!HasColumn(db, tx, "events", "recorded_local"))
            Exec(db, tx, "ALTER TABLE events ADD COLUMN recorded_local TEXT");
        if (!HasColumn(db, tx, "wpf_users", "active"))
            Exec(db, tx, "ALTER TABLE wpf_users ADD COLUMN active INTEGER NOT NULL DEFAULT 1");
        if (!HasColumn(db, tx, "animals", "trashed_utc"))
            Exec(db, tx, "ALTER TABLE animals ADD COLUMN trashed_utc TEXT");
        if (!HasColumn(db, tx, "animals", "trashed_by"))
            Exec(db, tx, "ALTER TABLE animals ADD COLUMN trashed_by TEXT");
        if (!HasColumn(db, tx, "animals", "inventory_number"))
        {
            Exec(db, tx, "ALTER TABLE animals ADD COLUMN inventory_number TEXT; UPDATE animals SET inventory_number=number;");
            if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM events WHERE COALESCE(tm,'')='' LIMIT 1)") != 0)
                Exec(db, tx, "INSERT OR IGNORE INTO settings VALUES('legacy_import_history','1')");
        }

        Exec(db, tx, "CREATE INDEX IF NOT EXISTS wpf_animals_inventory ON animals(inventory_number)");
        Exec(db, tx, "CREATE INDEX IF NOT EXISTS wpf_passport_trash ON animals(trashed_utc DESC,number) WHERE trashed_utc IS NOT NULL");
        tx.Commit();
    }

    private static bool HasColumn(SqliteConnection db, SqliteTransaction tx, string table, string field) => Read(db, tx, $"PRAGMA table_info({table})", r => Text(r, 1)).Contains(field);
    internal SqliteConnection Connect()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            db.CreateFunction("fold_text", (string? value) => (value ?? "").ToLowerInvariant(), isDeterministic: true);
            db.CreateFunction<string?, string>("animal_identity", FarmRules.Identity, isDeterministic: true);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object? Value)[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (key, value) in args)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    internal static void Exec(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args);
        command.ExecuteNonQuery();
    }

    internal static int Scalar(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    internal static List<T> Read<T>(SqliteConnection db, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> read, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args);
        using var rows = command.ExecuteReader();
        var result = new List<T>();
        while (rows.Read())
            result.Add(read(rows));
        return result;
    }

    internal static string Text(SqliteDataReader row, int col) => row.IsDBNull(col) ? "" : row.GetString(col);
    private static double? Number(SqliteDataReader row, int col) => row.IsDBNull(col) ? null : row.GetDouble(col);
    private static Animal ReadAnimal(SqliteDataReader row) => new(Text(row, 0), Text(row, 1), Text(row, 2), Text(row, 3), Text(row, 4), Text(row, 5), Text(row, 6), Text(row, 7), Text(row, 8), Text(row, 9), Text(row, 10), Text(row, 11), Text(row, 12), Text(row, 13), Number(row, 14), Text(row, 15), row.GetInt32(16) != 0);
    private static AnimalEvent ReadEvent(SqliteDataReader row) => new(row.GetInt64(0), Text(row, 1), Text(row, 2), Text(row, 3), Text(row, 4), Text(row, 5), Text(row, 6), Text(row, 7), Text(row, 8), Number(row, 9), Number(row, 10), Number(row, 11), Text(row, 12), row.IsDBNull(13) ? 0 : row.GetInt32(13), Text(row, 14), row.GetBoolean(15));
    public AnimalPage SearchAnimals(FarmSession session, string search = "", string? group = null, string? status = null, bool incomplete = false, int offset = 0)
    {
        Require(session);
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        var where = """
            WHERE trashed_utc IS NULL
            AND ($query='' OR instr(fold_text(inventory_number),$query)>0 OR instr(fold_text(inj),$query)>0 OR instr(fold_text(name),$query)>0)
            AND ($group IS NULL OR coalesce(nullif(grp,''),'Не указана')=$group) AND ($status IS NULL OR status=$status)
            """;
        if (incomplete)
            where += $" AND NOT ({Complete})";
        (string, object?)[] args = [("$query", search.Trim().ToLowerInvariant()), ("$group", group), ("$status", status)];
        var count = Scalar(db, tx, $"SELECT count(*) FROM animals {where}", args);
        var values = Read(db, tx, $"""
            SELECT {AnimalColumns},({Complete}) FROM animals {where}
            ORDER BY CAST(inventory_number AS INTEGER),inventory_number,name,number LIMIT 100 OFFSET $offset
            """, ReadAnimal, [.. args, ("$offset", Math.Max(offset, 0))]);
        return new(values, count);
    }

    public Animal? GetAnimal(FarmSession session, string key)
    {
        Require(session);
        using var db = Connect();
        return GetAnimal(db, null, key);
    }

    private static Animal? GetAnimal(SqliteConnection db, SqliteTransaction? tx, string key) => Read(db, tx, $"SELECT {AnimalColumns},({Complete}) FROM animals WHERE number=$key AND trashed_utc IS NULL", ReadAnimal, ("$key", key)).SingleOrDefault();
    public IReadOnlyList<AnimalEvent> Events(FarmSession session, string? key = null, string? category = null, int offset = 0, int limit = 100)
    {
        Require(session);
        using var db = Connect();
        return Events(db, null, session.Role, key, category, offset, limit);
    }

    private static List<AnimalEvent> Events(SqliteConnection db, SqliteTransaction? tx, FarmRole role, string? key, string? category, int offset, int limit, string? end = null)
    {
        var categoryFilter = category switch
        {
            "Здоровье" => $"AND e.kind IN ({HealthFilter})",
            "Воспроизводство" => $"AND e.kind IN ({BreedingFilter})",
            null or "Все" => "",
            _ => "AND e.kind=$category"
        };
        var permissionFilter = role switch
        {
            FarmRole.Operator => "AND e.kind IN ('Удой','Перемещение','Статус','Примечание')",
            FarmRole.Veterinarian => $"AND e.kind IN ({HealthFilter},'Примечание','Статус','Перемещение')",
            _ => ""
        };
        return Read(db, tx, $"""
            SELECT {EventColumns} FROM events e LEFT JOIN animals a ON a.number=e.number
            WHERE ($key IS NULL OR e.number=$key) AND ($end IS NULL OR e.dt <= $end) {categoryFilter} {permissionFilter}
            ORDER BY e.dt DESC,e.tm DESC,e.id DESC LIMIT $limit OFFSET $offset
            """, ReadEvent, ("$key", key), ("$end", end), ("$category", category), ("$limit", Math.Clamp(limit, 1, 500)), ("$offset", Math.Max(0, offset)));
    }

    public IReadOnlyList<HerdGroup> GetGroups(FarmSession session)
    {
        Require(session);
        using var db = Connect();
        return GetGroups(db, null);
    }

    private static List<HerdGroup> GetGroups(SqliteConnection db, SqliteTransaction? tx) => Read(db, tx, """
        SELECT coalesce(nullif(grp,''),'Не указана') label,COUNT(*) total,
        SUM(CASE WHEN status IN ('В стаде','У ветеринара') THEN 1 ELSE 0 END) active
        FROM animals WHERE trashed_utc IS NULL GROUP BY label ORDER BY active DESC,total DESC,label
        """, r => new HerdGroup(Text(r, 0), r.GetInt32(1), r.GetInt32(2)));
    internal static void Audit(SqliteConnection db, SqliteTransaction tx, FarmSession actor, string action, string target, string detail = "") => Exec(db, tx, "INSERT INTO wpf_audit(utc,login,actor,action,target,detail) VALUES($utc,$login,$actor,$action,$target,$detail)", ("$utc", DateTimeOffset.UtcNow.ToString("O")), ("$login", actor.Login), ("$actor", actor.Name), ("$action", action), ("$target", target), ("$detail", detail));
    public IReadOnlyList<AuditEntry> GetAudit(FarmSession session, int offset = 0)
    {
        Require(session, FarmRules.ManageData);
        using var db = Connect();
        return Read(db, null, "SELECT utc,actor,action,target,detail FROM wpf_audit ORDER BY id DESC LIMIT 100 OFFSET $offset", row => new AuditEntry(DateTimeOffset.Parse(Text(row, 0)).LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss"), Text(row, 1), Text(row, 2), Text(row, 3), Text(row, 4)), ("$offset", Math.Max(offset, 0)));
    }

    internal void Require(FarmSession session, Func<FarmRole, bool>? permission = null)
    {
        using var db = Connect();
        Require(db, null, session, permission);
    }

    private void Require(SqliteConnection db, SqliteTransaction? tx, FarmSession session, Func<FarmRole, bool>? permission = null)
    {
        if (!ReferenceEquals(session.Database, this) || (permission != null && !permission(session.Role)))
            throw new UnauthorizedAccessException("Эта операция недоступна для вашей роли.");

        // Проверяем статус в базе, чтобы деактивация действовала и для открытых сеансов.
        if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM wpf_users WHERE login=$login AND active=1)", ("$login", session.Login)) == 0)
            throw new UnauthorizedAccessException("Учётная запись деактивирована. Обратитесь к руководителю.");
    }
}
