using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed partial class FarmDatabase
{
    public string SaveAnimal(FarmSession session, Animal animal, string shift)
    {
        Require(session, FarmRules.EditPassport);
        CheckShift(shift);
        var inventory = FarmRules.Identity(animal.Inventory);
        var inj = FarmRules.Identity(animal.Inj);
        if (inventory.Length == 0 && inj.Length == 0)
            throw new ArgumentException("Введите ИНЖ или инвентарный номер.");
        if (animal.Birth.Length > 0 && (!DateOnly.TryParseExact(animal.Birth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth) || birth > DateOnly.FromDateTime(DateTime.Today)))
            throw new ArgumentException("Укажите корректную дату рождения.");
        if (!FarmRules.Statuses.Contains(animal.Status))
            throw new ArgumentException("Выберите статус животного.");
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.EditPassport);
        var old = animal.Key.Length == 0 ? null : GetAnimal(db, tx, animal.Key) ?? throw new InvalidOperationException("Животное больше не найдено в реестре.");
        var key = old?.Key ?? $"id:{Guid.NewGuid():N}";
        var candidates = Read(db, tx, "SELECT number,inventory_number,inj FROM animals WHERE number<>$key AND (coalesce(inj,'')<>'' OR coalesce(inventory_number,'')<>'')", row => (Inventory: FarmRules.Identity(Text(row, 1)), Inj: FarmRules.Identity(Text(row, 2))), ("$key", key));
        if (inj.Length > 0 && candidates.Any(x => x.Inj == inj) && FarmRules.Identity(old?.Inj) != inj)
            throw new ArgumentException("Этот ИНЖ уже используется в другом паспорте.");
        if (inventory.Length > 0 && (inj.Length == 0 || candidates.Any(x => x.Inventory == inventory && x.Inj.Length == 0)) && candidates.Any(x => x.Inventory == inventory) && FarmRules.Identity(old?.Inventory) != inventory)
            throw new ArgumentException("Инвентарный номер уже занят. Проверьте связь по ИНЖ.");
        var saved = animal with
        {
            Key = key,
            Inventory = animal.Inventory.Trim(),
            Inj = animal.Inj.Trim(),
            Name = animal.Name.Trim(),
            Group = string.IsNullOrWhiteSpace(animal.Group) ? "Не указана" : animal.Group.Trim()
        };
        Upsert(db, tx, saved);
        var now = DateTime.Now;
        if (old is not null && old.Group != saved.Group)
            InsertEvent(db, tx, key, "Перемещение", now.ToString("yyyy-MM-dd"), now.ToString("HH:mm:ss"), session.Name, shift, $"{old.Group} → {saved.Group}");
        if (old is not null && old.Status != saved.Status)
            InsertEvent(db, tx, key, "Статус", now.ToString("yyyy-MM-dd"), now.ToString("HH:mm:ss"), session.Name, shift, $"{old.Status} → {saved.Status}");
        var fields = old is null ? "" : string.Join(", ", new (string Label, string Before, string After)[] { ("ИНЖ", old.Inj, saved.Inj), ("инвентарный номер", old.Inventory, saved.Inventory), ("кличка", old.Name, saved.Name), ("пол", old.Sex, saved.Sex), ("порода", old.Breed, saved.Breed), ("дата рождения", old.Birth, saved.Birth), ("мать", old.Mother, saved.Mother), ("отец", old.Father, saved.Father), ("происхождение", old.Origin, saved.Origin), ("группа", old.Group, saved.Group), ("статус", old.Status, saved.Status), ("примечание", old.Notes, saved.Notes), ("фото", old.Photo, saved.Photo) }.Where(x => x.Before != x.After).Select(x => x.Label));
        if (old is null || fields.Length > 0)
            Audit(db, tx, session, old is null ? "Паспорт создан" : "Паспорт обновлён", saved.Inventory.Length > 0 ? saved.Inventory : saved.Inj, fields);
        tx.Commit();
        return key;
    }

    internal static void Upsert(SqliteConnection db, SqliteTransaction tx, Animal animal) => Exec(db, tx, """
        INSERT INTO animals(number,inventory_number,inj,name,sex,breed,birth,mother,father,origin,grp,status,notes,photo)
        VALUES($key,$number,$inj,$name,$sex,$breed,$birth,$mother,$father,$origin,$group,$status,$notes,$photo)
        ON CONFLICT(number) DO UPDATE SET inventory_number=excluded.inventory_number,inj=excluded.inj,name=excluded.name,
            sex=excluded.sex,breed=excluded.breed,birth=excluded.birth,mother=excluded.mother,father=excluded.father,
            origin=excluded.origin,grp=excluded.grp,status=excluded.status,notes=excluded.notes,photo=excluded.photo
        """, ("$key", animal.Key), ("$number", animal.Inventory), ("$inj", animal.Inj), ("$name", animal.Name), ("$sex", animal.Sex), ("$breed", animal.Breed), ("$birth", animal.Birth), ("$mother", animal.Mother), ("$father", animal.Father), ("$origin", animal.Origin), ("$group", animal.Group), ("$status", animal.Status), ("$notes", animal.Notes), ("$photo", animal.Photo));
    public void AddEvent(FarmSession session, string key, EventDraft draft, string shift)
    {
        Require(session, role => FarmRules.RecordKind(role, draft.Kind));
        CheckShift(shift);
        if (draft.Kind == "Удой" && (draft.Milk is not double kg || !double.IsFinite(kg) || kg < 0))
            throw new ArgumentException("Укажите удой в килограммах, от нуля.");
        if (draft.Hold is < 0 or > 3650)
            throw new ArgumentException("Ожидание по молоку должно быть от 0 до 3650 дней.");
        if (draft.Kind == "Перемещение" && string.IsNullOrWhiteSpace(draft.Destination))
            throw new ArgumentException("Укажите группу назначения.");
        if (draft.Kind == "Статус" && !FarmRules.Statuses.Contains(draft.Destination))
            throw new ArgumentException("Выберите новый статус.");
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, role => FarmRules.RecordKind(role, draft.Kind));
        var animal = GetAnimal(db, tx, key) ?? throw new InvalidOperationException("Животное не найдено.");
        var date = FarmRules.Iso(draft.Date);
        if (animal.Birth.Length > 0 && string.CompareOrdinal(date, animal.Birth) < 0)
            throw new ArgumentException("Событие произошло раньше даты рождения.");
        var details = draft.Details.Trim();
        var time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (draft.Kind is "Перемещение" or "Статус")
        {
            if (draft.Date > DateOnly.FromDateTime(DateTime.Today))
                throw new ArgumentException("Для изменения группы или статуса выберите сегодняшнюю или прошедшую дату.");
            int later = Scalar(db, tx, "SELECT count(*) FROM events WHERE number=$key AND kind=$kind AND dt>$date", ("$key", key), ("$kind", draft.Kind), ("$date", date));
            if (later != 0)
                throw new ArgumentException("В паспорте уже есть более позднее изменение этого типа.");
            var previous = draft.Kind == "Перемещение" ? animal.Group : animal.Status;
            var column = draft.Kind == "Перемещение" ? "grp" : "status";
            details = $"{previous} → {draft.Destination.Trim()}" + (details.Length == 0 ? "" : $" · {details}");
            Exec(db, tx, $"UPDATE animals SET {column}=$value WHERE number=$key", ("$value", draft.Destination.Trim()), ("$key", key));
        }

        InsertEvent(db, tx, key, draft.Kind, date, time, session.Name, shift, details, draft.Milk, draft.Fat, draft.Protein, draft.Medicine.Trim(), draft.Hold, draft.Diagnosis.Trim());
        if (draft.Kind == "Удой")
            UpdateMilk(db, tx, key);
        Audit(db, tx, session, "Событие добавлено", animal.Inventory.Length > 0 ? animal.Inventory : animal.Inj, $"{draft.Kind} · {date}");
        tx.Commit();
    }

    internal static void InsertEvent(SqliteConnection db, SqliteTransaction tx, string key, string kind, string date, string time, string actor, string shift, string details, double? milk = null, double? fat = null, double? protein = null, string medicine = "", int hold = 0, string diagnosis = "")
    {
        Exec(db, tx, """
            INSERT INTO events(number,kind,dt,tm,staff,shift,details,milk,fat,protein,medicine,hold,diagnosis,recorded_local)
            VALUES($key,$kind,$date,$time,$staff,$shift,$details,$milk,$fat,$protein,$medicine,$hold,$diagnosis,$recorded)
            """, ("$key", key), ("$kind", kind), ("$date", date), ("$time", time), ("$staff", actor),
            ("$shift", shift), ("$details", details), ("$milk", milk), ("$fat", fat), ("$protein", protein),
            ("$medicine", medicine), ("$hold", hold), ("$diagnosis", diagnosis),
            ("$recorded", kind == "Удой" ? LocalStamp(DateTime.Now) : null));
        if (kind == "Лечение" && hold > 0)
        {
            var until = FarmRules.Iso(DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(hold));
            Exec(db, tx, "UPDATE animals SET hold_until=$until WHERE number=$key AND coalesce(hold_until,'')<$until", ("$key", key), ("$until", until));
        }
    }

    internal static void UpdateMilk(SqliteConnection db, SqliteTransaction tx, string key) => Exec(db, tx, """
            UPDATE animals SET milk=(SELECT milk FROM events WHERE number=$key AND kind='Удой' AND milk IS NOT NULL
            ORDER BY dt DESC,tm DESC,id DESC LIMIT 1) WHERE number=$key
            """, ("$key", key));
    internal static void CheckShift(string shift)
    {
        if (!FarmRules.Shifts.Contains(shift))
            throw new ArgumentException("Выберите рабочую смену.");
    }
}
