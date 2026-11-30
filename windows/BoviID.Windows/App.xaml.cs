using System.IO;
using System.Text.Json;
using System.Windows;

namespace BoviID.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var demo = e.Args.Contains("--demo");
        var index = Array.IndexOf(e.Args, "--data");
        var folder = index >= 0 && index + 1 < e.Args.Length ? e.Args[index + 1] : null;
        try
        {
            var preferences = Preferences.Load(demo, folder);
            Theme.Apply(preferences.Dark);
            MainWindow = new MainWindow(preferences, demo);
            MainWindow.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Запуск BoviID", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}

internal sealed class Preferences
{
    public string Folder { get; set; } = "";
    public bool Dark { get; set; }
    public bool ReduceMotion { get; set; }
    public string Shift { get; set; } = "Дневная";
    public string Login { get; set; } = "";
    public Dictionary<string, OneDriveSettings> OneDriveBackups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private string? file;
    public static Preferences Load(bool demo, string? overrideFolder)
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var path = Path.Combine(roaming, "BoviID", "windows.json");
        if (demo)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var baseFolder = overrideFolder is null ? Path.Combine(local, "BoviID") : Path.GetFullPath(overrideFolder);
            return new Preferences
            {
                Folder = Path.Combine(baseFolder, "demo-v1")
            };
        }

        var settings = Read<Preferences>(path) ?? new Preferences();
        settings.OneDriveBackups = new(settings.OneDriveBackups ?? [], StringComparer.OrdinalIgnoreCase);
        var legacy = Read<Dictionary<string, string>>(Path.Combine(roaming, "YakorHerd", "config.json"));
        settings.Folder = Path.GetFullPath(overrideFolder ?? (string.IsNullOrWhiteSpace(settings.Folder) ? legacy?.GetValueOrDefault("folder") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Якорь · Данные") : settings.Folder));
        settings.file = overrideFolder is null ? path : null;
        return settings;
    }

    private static T? Read<T>(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default;
        }
        catch (JsonException)
        {
            return default;
        }
        catch (IOException)
        {
            return default;
        }
    }

    public void Save()
    {
        if (file is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var pending = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(this));
            File.Move(pending, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending))
                File.Delete(pending);
        }
    }
}

internal sealed record OneDriveSettings(string Folder, DateTimeOffset? LastSaved = null);
