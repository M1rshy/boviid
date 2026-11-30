using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BoviID.Core;

public sealed record BackupInfo(DateTimeOffset Created, int Animals, int Photos, int MissingPhotos);
public sealed record RestoredBackup(string Folder, BackupInfo Info);
public sealed record SavedBackup(string Path, BackupInfo Info);
public sealed partial class FarmDatabase
{
    private const string BackupDb = "yakor-herd.sqlite3";
    private const string BackupManifest = "boviid-backup.json";
    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".bmp",
        ".gif",
        ".tif",
        ".tiff",
        ".webp",
        ".ico"
    };
    private sealed record BackupFile(string Name, long Length, string Sha256);
    private sealed record BackupIndex(int Version, BackupInfo Info, List<BackupFile> Files);
    public SavedBackup SaveBackupToSyncFolder(FarmSession session, string folder)
    {
        Require(session, FarmRules.ManageData);
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException("Папка синхронизации недоступна. Выберите её заново в настройках.");
        if (IsWithinFolder(folder, Folder))
            throw new ArgumentException("Выберите отдельную папку для архивов вне папки рабочей базы.");
        // Take the SQLite snapshot and assemble the archive outside the synced folder.
        using var stage = new BackupStaging(Path.GetTempPath());
        var archive = Path.Combine(stage.Folder, "backup.zip");
        var info = CreateBackup(session, archive);
        var name = $"BoviID-{info.Created:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var target = Path.Combine(folder, name + ".zip");
        var temporary = Path.Combine(folder, "." + name + ".tmp");
        bool created = false;
        try
        {
            using (var input = File.OpenRead(archive))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            // Готовое имя ZIP появится в папке синхронизации после записи всех данных.
            File.Move(temporary, target);
            created = false;
            return new(target, info);
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    public static bool IsWithinFolder(string candidate, string root)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public BackupInfo CreateBackup(FarmSession session, string path)
    {
        Require(session, FarmRules.ManageData);
        path = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Укажите файл ZIP для резервной копии.");
        var parent = Path.GetDirectoryName(path)!;
        using var stage = new BackupStaging(parent);
        var sqlite = Path.Combine(stage.Folder, BackupDb);
        using (var source = Connect())
        using (var snapshot = BackupConnection(sqlite, SqliteOpenMode.ReadWriteCreate))
            source.BackupDatabase(snapshot);
        var pictures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var photoRewrites = new List<(string Key, string Path)>();
        int missing = 0;
        int animals;
        using (var snapshot = BackupConnection(sqlite, SqliteOpenMode.ReadWrite))
        using (var tx = snapshot.BeginTransaction())
        {
            animals = Scalar(snapshot, tx, "SELECT count(*) FROM animals");
            var refs = Read(snapshot, tx, "SELECT number,photo FROM animals WHERE trim(coalesce(photo,''))<>''", r => (Key: Text(r, 0), Source: Text(r, 1)));
            foreach (var (key, photo) in refs)
            {
                string? source;
                try
                {
                    source = Path.GetFullPath(photo, Folder);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    source = null;
                }

                if (source is null || !PhotoExtensions.Contains(Path.GetExtension(source)) || !File.Exists(source))
                {
                    missing++;
                    photoRewrites.Add((key, ""));
                    continue;
                }

                if (!pictures.TryGetValue(source, out var entry))
                {
                    entry = $"photos/{Guid.NewGuid():N}{Path.GetExtension(source).ToLowerInvariant()}";
                    var destination = Path.Combine(stage.Folder, entry);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(source, destination);
                    pictures.Add(source, entry);
                }

                photoRewrites.Add((key, entry));
            }

            foreach (var (key, photo) in photoRewrites)
                Exec(snapshot, tx, "UPDATE animals SET photo=$photo WHERE number=$key", ("$photo", photo), ("$key", key));
            tx.Commit();
            CheckBackupDb(snapshot, animals, pictures.Values.ToHashSet(StringComparer.Ordinal));
            // Keep the verified snapshot self-contained even if the source is using WAL.
            Exec(snapshot, null, "PRAGMA journal_mode=DELETE");
        }

        var info = new BackupInfo(DateTimeOffset.Now, animals, pictures.Count, missing);
        var temporary = Path.Combine(stage.Folder, "archive.zip");
        using (var file = File.Create(temporary))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            var entries = new List<BackupFile>();
            foreach (var name in pictures.Values.Prepend(BackupDb))
            {
                using var input = File.OpenRead(Path.Combine(stage.Folder, name));
                var digest = Convert.ToHexString(SHA256.HashData(input));
                input.Position = 0;
                using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                input.CopyTo(output);
                entries.Add(new(name, input.Length, digest));
            }

            using var manifest = archive.CreateEntry(BackupManifest).Open();
            JsonSerializer.Serialize(manifest, new BackupIndex(1, info, entries));
        }

        File.Move(temporary, path, overwrite: true);
        return info;
    }

    public RestoredBackup RestoreBackup(FarmSession session, string archivePath, string parentFolder)
    {
        Require(session, FarmRules.ManageData);
        parentFolder = Path.GetFullPath(parentFolder);
        using var archive = ZipFile.OpenRead(archivePath);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
            if (!entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("В архиве есть повторяющиеся имена.");
        if (!entries.Remove(BackupManifest, out var manifest) || manifest.Length > 4_194_304)
            throw new InvalidDataException("Отсутствует корректное описание резервной копии BoviID.");
        BackupIndex? index;
        try
        {
            using var stream = manifest.Open();
            index = JsonSerializer.Deserialize<BackupIndex>(stream);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Описание резервной копии повреждено.", error);
        }

        if (index is not { Version: 1, Info: { }, Files: { } } || index.Info.Animals < 0 || index.Info.Photos < 0 || index.Info.MissingPhotos < 0 || index.Files.Count != entries.Count || index.Files.Count != index.Info.Photos + 1 || !index.Files.Any(file => file?.Name == BackupDb))
            throw new InvalidDataException("Неизвестный формат или неполный архив BoviID.");
        using var stage = new BackupStaging(parentFolder);
        var photos = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in index.Files)
        {
            if (file is null || string.IsNullOrEmpty(file.Name) || (file.Name != BackupDb && !IsPhotoEntry(file.Name)) || !entries.Remove(file.Name, out var entry) || entry.Length != file.Length)
                throw new InvalidDataException("Состав резервной копии не совпадает с её описанием.");
            if (file.Name != BackupDb)
                photos.Add(file.Name);
            var path = Path.Combine(stage.Folder, file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var input = entry.Open())
            using (var output = new FileStream(path, FileMode.CreateNew))
                input.CopyTo(output);
            using var extracted = File.OpenRead(path);
            if (extracted.Length != file.Length || !string.Equals(Convert.ToHexString(SHA256.HashData(extracted)), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Контрольная сумма файла не совпадает. Архив повреждён.");
        }

        using (var db = BackupConnection(Path.Combine(stage.Folder, BackupDb), SqliteOpenMode.ReadOnly))
            CheckBackupDb(db, index.Info.Animals, photos);
        var folder = Path.Combine(parentFolder, $"BoviID-copy-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.Move(stage.Folder, folder);
        return new(folder, index.Info);
    }

    private static SqliteConnection BackupConnection(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void CheckBackupDb(SqliteConnection db, int animals, HashSet<string> photos)
    {
        var required = Read(db, null, "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('animals','events','settings','feed','wpf_users')", r => Text(r, 0));
        if (required.Count != 5 || Scalar(db, null, "SELECT count(*) FROM animals") != animals || !Read(db, null, "PRAGMA quick_check", r => Text(r, 0)).SequenceEqual(new[] { "ok" }))
            throw new InvalidDataException("База в архиве неполная или повреждена.");
        var linked = Read(db, null, "SELECT DISTINCT photo FROM animals WHERE trim(coalesce(photo,''))<>''", r => Text(r, 0));
        if (!photos.SetEquals(linked))
            throw new InvalidDataException("Фотографии в архиве не совпадают со ссылками в паспортах.");
    }

    private static bool IsPhotoEntry(string name)
    {
        var extension = Path.GetExtension(name);
        return name.Length == 7 + 32 + extension.Length && name.StartsWith("photos/", StringComparison.Ordinal) && PhotoExtensions.Contains(extension) && Guid.TryParseExact(name[7..^extension.Length], "N", out _);
    }

    private sealed class BackupStaging : IDisposable
    {
        public BackupStaging(string parent)
        {
            Folder = Path.Combine(parent, $".boviid-{Guid.NewGuid():N}.tmp");
            Directory.CreateDirectory(Folder);
        }

        public string Folder { get; }

        public void Dispose()
        {
            if (!Directory.Exists(Folder))
                return;
            if (File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(Folder);
            else
                Directory.Delete(Folder, recursive: true);
        }
    }
}
