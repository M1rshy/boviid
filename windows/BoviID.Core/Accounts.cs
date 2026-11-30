using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed partial class FarmDatabase
{
    private const int PasswordIterations = 600_000;
    public bool NeedsFirstAccount()
    {
        using var db = Connect();
        return Scalar(db, null, "SELECT count(*) FROM wpf_users") == 0;
    }

    public FarmSession Bootstrap(string login, string name, string password)
    {
        var session = new FarmSession(this, login.Trim(), name.Trim(), FarmRole.Manager);
        var (salt, hash) = CreatePassword(session.Login, session.Name, password);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        if (Scalar(db, tx, "SELECT count(*) FROM wpf_users") != 0)
            throw new InvalidOperationException("Первый руководитель уже создан. Войдите в систему.");
        InsertAccount(db, tx, session.Login, session.Name, session.Role, salt, hash);
        Audit(db, tx, session, "Первый запуск", session.Login);
        tx.Commit();
        return session;
    }

    public FarmSession Authenticate(string login, string password)
    {
        using var db = Connect();
        using var command = Command(db, null, "SELECT login,name,role,salt,hash FROM wpf_users WHERE login=$login AND active=1", ("$login", login.Trim()));
        using var row = command.ExecuteReader();
        if (!row.Read() || !CryptographicOperations.FixedTimeEquals(PasswordHash(password, (byte[])row[3]), (byte[])row[4]))
            throw new UnauthorizedAccessException("Проверьте логин и пароль.");
        var role = (FarmRole)row.GetInt32(2);
        if (!Enum.IsDefined(role))
            throw new InvalidOperationException("У сотрудника указана неизвестная роль.");
        return new(this, Text(row, 0), Text(row, 1), role);
    }

    public IReadOnlyList<Account> GetAccounts(FarmSession session)
    {
        Require(session, FarmRules.ManageData);
        using var db = Connect();
        return ReadAccounts(db, null);
    }

    private static List<Account> ReadAccounts(SqliteConnection db, SqliteTransaction? tx) => Read(db, tx, "SELECT login,name,role,active FROM wpf_users ORDER BY name,login", row => new Account(Text(row, 0), Text(row, 1), (FarmRole)row.GetInt32(2), row.GetInt32(3) == 1));
    public void CreateAccount(FarmSession session, string login, string name, FarmRole role, string password)
    {
        Require(session, FarmRules.ManageData);
        login = login.Trim();
        name = name.Trim();
        if (!Enum.IsDefined(role))
            throw new ArgumentException("Выберите роль сотрудника.");
        var (salt, hash) = CreatePassword(login, name, password);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        if (Scalar(db, tx, "SELECT count(*) FROM wpf_users WHERE login=$login", ("$login", login)) > 0)
            throw new ArgumentException("Такой логин уже занят.");
        InsertAccount(db, tx, login, name, role, salt, hash);
        Audit(db, tx, session, "Добавлен сотрудник", login, FarmRules.RoleName(role));
        tx.Commit();
    }

    public void DeactivateAccount(FarmSession session, string login)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session, FarmRules.ManageData);
        login = login.Trim();
        if (string.Equals(login, session.Login, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Свою учётную запись деактивировать нельзя.");
        using var command = Command(db, tx, "UPDATE wpf_users SET active=0 WHERE login=$login AND active=1", ("$login", login));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Учётная запись уже деактивирована или отсутствует.");
        Audit(db, tx, session, "Сотрудник деактивирован", login);
        tx.Commit();
    }

    public void ChangePassword(FarmSession session, string previous, string password)
    {
        Require(session);
        var (salt, hash) = CreatePassword(session.Login, session.Name, password);
        using var db = Connect();
        using var tx = db.BeginTransaction();
        Require(db, tx, session);
        var stored = Read(db, tx, "SELECT salt,hash FROM wpf_users WHERE login=$login", row => ((byte[])row[0], (byte[])row[1]), ("$login", session.Login)).Single();
        if (!CryptographicOperations.FixedTimeEquals(PasswordHash(previous, stored.Item1), stored.Item2))
            throw new UnauthorizedAccessException("Текущий пароль указан неверно.");
        Exec(db, tx, "UPDATE wpf_users SET salt=$salt,hash=$hash WHERE login=$login", ("$salt", salt), ("$hash", hash), ("$login", session.Login));
        Audit(db, tx, session, "Пароль изменён", session.Login);
        tx.Commit();
    }

    private static (byte[] Salt, byte[] Hash) CreatePassword(string login, string name, string password)
    {
        if (!Regex.IsMatch(login, @"\A[A-Za-z0-9._-]{3,32}\z"))
            throw new ArgumentException("Логин должен содержать от 3 до 32 латинских букв, цифр, точек, подчёркиваний или дефисов.");
        if (name.Length is < 2 or > 100)
            throw new ArgumentException("Укажите имя сотрудника длиной от 2 до 100 символов.");
        if (password.Length is < 8 or > 256)
            throw new ArgumentException("Введите пароль длиной от 8 до 256 символов.");
        var salt = RandomNumberGenerator.GetBytes(24);
        return (salt, PasswordHash(password, salt));
    }

    private static byte[] PasswordHash(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);
    private static void InsertAccount(SqliteConnection db, SqliteTransaction tx, string login, string name, FarmRole role, byte[] salt, byte[] hash) => Exec(db, tx, "INSERT INTO wpf_users(login,name,role,salt,hash) VALUES($login,$name,$role,$salt,$hash)", ("$login", login), ("$name", name), ("$role", (int)role), ("$salt", salt), ("$hash", hash));
}
