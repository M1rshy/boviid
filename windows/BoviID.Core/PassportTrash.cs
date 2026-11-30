using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed partial class FarmDatabase
{
    public PassportTrashPreview PreviewPassportTrash(FarmSession session, string key)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        Require(db, tx, session, FarmRules.ManageData);
        var passport = GetAnimal(db, tx, key) ?? throw new InvalidOperationException("Паспорт отсутствует в реестре или уже в корзине.");
        var counts = Read(db, tx, """
            SELECT coalesce(nullif(kind,''),'Без категории') label,count(*)
            FROM events WHERE number=$key GROUP BY label ORDER BY count(*) DESC,label
            """, row => new PassportLinkCount(Text(row, 0), row.GetInt32(1)), ("$key", key));
        var matches = Scalar(db, tx, """
            SELECT count(*) FROM animals
            WHERE number<>$key AND (
                ($inj<>'' AND $inj IN (animal_identity(mother),animal_identity(father))) OR
                ($inventory<>'' AND $inventory IN (animal_identity(mother),animal_identity(father))))
            """, ("$key", key), ("$inj", FarmRules.Identity(passport.Inj)), ("$inventory", FarmRules.Identity(passport.Inventory)));
        return new(passport, counts, Events(db, tx, session.Role, key, null, 0, 5), matches);
    }

    public PassportTrashPage GetTrashedPassports(FarmSession session, int offset = 0)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction(deferred: true);
        Require(db, tx, session, FarmRules.ManageData);
        var count = Scalar(db, tx, "SELECT count(*) FROM animals WHERE trashed_utc IS NOT NULL");
        var passports = Read(db, tx, $"""
            SELECT {AnimalColumns},({Complete}),trashed_utc,trashed_by,
                (SELECT count(*) FROM events WHERE events.number=animals.number)
            FROM animals WHERE trashed_utc IS NOT NULL
            ORDER BY trashed_utc DESC,number LIMIT 100 OFFSET $offset
            """, ReadTrashedPassport, ("$offset", Math.Max(0, offset)));
        return new(passports, count);
    }

    public TrashedPassport TrashPassport(FarmSession session, string key)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        var animal = GetAnimal(db, tx, key) ?? throw new InvalidOperationException("Паспорт отсутствует в реестре или уже в корзине.");
        var when = DateTimeOffset.UtcNow;
        var events = Scalar(db, tx, "SELECT count(*) FROM events WHERE number=$key", ("$key", key));
        Exec(db, tx, "UPDATE animals SET trashed_utc=$when,trashed_by=$actor WHERE number=$key", ("$when", when.ToString("O", CultureInfo.InvariantCulture)), ("$actor", session.Name), ("$key", key));
        Audit(db, tx, session, "Паспорт перемещён в корзину", PassportAuditTarget(animal), $"Связанных событий: {events}");
        tx.Commit();
        return new(animal, when, session.Name, events);
    }

    public void RestorePassport(FarmSession session, TrashedPassport item)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        var key = item.Passport.Key;
        // Время переноса привязывает «Отменить» к конкретной операции с паспортом.
        var when = item.TrashedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        using var command = Command(db, tx, """
            UPDATE animals SET trashed_utc=NULL,trashed_by=NULL WHERE number=$key AND trashed_utc=$when
            """, ("$key", key), ("$when", when));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Запись в корзине изменилась. Обновите список паспортов.");
        var animal = GetAnimal(db, tx, key)!;
        Audit(db, tx, session, "Паспорт восстановлен", PassportAuditTarget(animal));
        tx.Commit();
    }

    private static TrashedPassport ReadTrashedPassport(SqliteDataReader row) => new(ReadAnimal(row), DateTimeOffset.ParseExact(Text(row, 17), "O", CultureInfo.InvariantCulture), Text(row, 18), row.GetInt32(19));
    private static string PassportAuditTarget(Animal animal) => animal.Inventory.Length > 0 ? animal.Inventory : animal.Inj;
}
