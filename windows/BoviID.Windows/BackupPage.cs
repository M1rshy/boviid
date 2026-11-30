using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BoviID.Core;
using Microsoft.Win32;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private Border BackupSettings()
    {
        var card = DashboardCard("Резервные копии", "history");
        card.Card.Margin = new Thickness(0, 8, 0, 0);
        card.Body.Children.Add(Ui.Text("Сохраните базу и фотографии паспортов в ZIP. Восстановление создаст отдельную папку для проверки.", 13, "Muted"));
        var buttons = new WrapPanel
        {
            Margin = new Thickness(0, 8, 0, 0)
        };
        buttons.Children.Add(Ui.Button("Создать резервную копию", (_, _) => SaveBackup(), "download", "PrimaryButton"));
        var restore = Ui.Button("Восстановить из ZIP", (_, _) => RestoreBackup(), "file-up");
        restore.Margin = new Thickness(7, 0, 0, 0);
        buttons.Children.Add(restore);
        card.Body.Children.Add(buttons);
        return card.Card;
    }

    private Border OneDriveBackupSettings()
    {
        var card = DashboardCard("Резервные копии OneDrive", "history");
        card.Card.Margin = new Thickness(0, 8, 0, 0);
        card.Body.Children.Add(Ui.Text("BoviID сохраняет ZIP с базой и фотографиями в выбранную папку. Статус отправки в облако показывает OneDrive в Проводнике.", 13, "Muted"));
        var folderLabel = Ui.Text("", 13, bold: true);
        folderLabel.Margin = new Thickness(0, 8, 0, 0);
        var dateLabel = Ui.Text("", 13, "Muted");
        card.Body.Children.Add(folderLabel);
        card.Body.Children.Add(dateLabel);
        var db = database;
        var user = User;
        var current = preferences.OneDriveBackups.GetValueOrDefault(db.Folder);
        var controls = new WrapPanel
        {
            Margin = new Thickness(0, 8, 0, 0)
        };
        var choose = Ui.Button("Выбрать папку OneDrive", icon: "settings");
        var save = Ui.Button("Сохранить копию в папку", icon: "download", style: "PrimaryButton");
        var restore = Ui.Button("Восстановить из папки", (_, _) =>
        {
            if (current is not null)
                RestoreBackup(current.Folder);
        }, "file-up");
        var open = Ui.Button("Открыть папку", (_, _) => OpenFolder(), "chevron-right");
        choose.Click += (_, _) => ChooseFolder();
        save.Click += (_, _) => SaveCopy();
        foreach (var button in new[]
        {
            choose,
            save,
            restore,
            open
        })
        {
            button.Margin = new Thickness(0, 0, 7, 6);
            controls.Children.Add(button);
        }

        card.Body.Children.Add(controls);
        Refresh();
        return card.Card;
        void Refresh()
        {
            folderLabel.Text = current is null ? "Папка OneDrive не выбрана." : current.Folder;
            dateLabel.Text = current?.LastSaved is { } last ? $"Последнее сохранение в папку: {last.LocalDateTime:dd.MM.yyyy HH:mm:ss}" : "Последнее сохранение в папку: —";
            save.IsEnabled = restore.IsEnabled = open.IsEnabled = current is not null;
        }

        void ChooseFolder()
        {
            var picker = new OpenFolderDialog
            {
                Title = "Выберите папку резервных копий внутри OneDrive",
                InitialDirectory = current is not null && Directory.Exists(current.Folder) ? current.Folder : OneDriveRoots().FirstOrDefault() ?? ""
            };
            if (picker.ShowDialog(this) != true)
                return;
            var folder = Path.GetFullPath(picker.FolderName);
            if (FarmDatabase.IsWithinFolder(folder, db.Folder))
            {
                MessageBox.Show(this, "Выберите отдельную папку для архивов вне папки рабочей базы.", "Резервные копии OneDrive");
                return;
            }

            if (current is not null && string.Equals(current.Folder, folder, StringComparison.OrdinalIgnoreCase))
                return;
            UpdateSettings(new(folder));
        }

        void SaveCopy()
        {
            if (current is not { } selected)
                return;
            var dialog = PageDialog("Резервная копия OneDrive", selected.Folder, 610, 385);
            var status = Ui.Text("Готовим ZIP с базой и фотографиями…", 14, "Muted");
            dialog.Fields.Children.Add(status);
            dialog.Loaded += async (_, _) =>
            {
                if (!await dialog.Run(async () =>
                {
                    var saved = await Task.Run(() => db.SaveBackupToSyncFolder(user, selected.Folder));
                    UpdateSettings(selected with { LastSaved = DateTimeOffset.Now });
                    status.Text = $"ZIP сохранён в папку OneDrive. Статус синхронизации можно проверить в Проводнике.\n\n{Path.GetFileName(saved.Path)}\n{BackupSummary(saved.Info)}";
                }))
                    status.Text = "Копия в папку OneDrive не сохранена.";
            };
            dialog.ShowDialog();
        }

        void OpenFolder()
        {
            if (current is null)
                return;
            try
            {
                if (!Directory.Exists(current.Folder))
                    throw new DirectoryNotFoundException("Папка недоступна. Выберите её заново.");
                using var process = Process.Start(new ProcessStartInfo(current.Folder) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Резервные копии OneDrive");
            }
        }

        void UpdateSettings(OneDriveSettings settings)
        {
            current = settings;
            preferences.OneDriveBackups[db.Folder] = settings;
            SavePreferences();
            Refresh();
        }
    }

    private static IEnumerable<string> OneDriveRoots() => new[]
    {
        "OneDrive",
        "OneDriveConsumer",
        "OneDriveCommercial"
    }.Select(Environment.GetEnvironmentVariable).OfType<string>().Where(Directory.Exists);
    private void SaveBackup()
    {
        var picker = new SaveFileDialog
        {
            Title = "Сохранить резервную копию BoviID",
            Filter = "Резервная копия (*.zip)|*.zip",
            FileName = $"BoviID-{DateTime.Today:yyyy-MM-dd}.zip",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (picker.ShowDialog(this) != true)
            return;
        var db = database;
        var user = User;
        var path = picker.FileName;
        var dialog = PageDialog("Создание резервной копии", Path.GetFileName(path), 575, 360);
        var result = Ui.Text("Копируем базу и фотографии…", 14, "Muted");
        dialog.Fields.Children.Add(result);
        dialog.Loaded += async (_, _) => await dialog.Run(async () =>
        {
            var backup = await Task.Run(() => db.CreateBackup(user, path));
            result.Text = "Резервная копия сохранена.\n\n" + BackupSummary(backup);
        });
        dialog.ShowDialog();
    }

    private void RestoreBackup(string? syncFolder = null)
    {
        if (syncFolder is not null && !Directory.Exists(syncFolder))
        {
            MessageBox.Show(this, "Папка OneDrive недоступна. Выберите её заново или скачайте ZIP через OneDrive.", "Восстановление из OneDrive");
            return;
        }

        var picker = new OpenFileDialog
        {
            Title = "Открыть резервную копию BoviID",
            Filter = "Резервная копия (*.zip)|*.zip",
            CheckFileExists = true,
            InitialDirectory = syncFolder ?? ""
        };
        if (picker.ShowDialog(this) != true)
            return;
        var destination = new OpenFolderDialog
        {
            Title = "Куда поместить новую папку с восстановленной базой",
            InitialDirectory = syncFolder is null ? "" : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        if (destination.ShowDialog(this) != true)
            return;
        var db = database;
        var user = User;
        var path = picker.FileName;
        var parent = destination.FolderName;
        if (syncFolder is not null && OneDriveRoots().Append(syncFolder).Any(root => FarmDatabase.IsWithinFolder(parent, root)))
        {
            MessageBox.Show(this, "Выберите локальную папку вне OneDrive для восстановления базы.", "Восстановление из OneDrive");
            return;
        }

        var dialog = PageDialog("Восстановление резервной копии", Path.GetFileName(path), 620, 420);
        var result = Ui.Text(syncFolder is null ? "Проверяем архив и восстанавливаем отдельную копию…" : "Открываем ZIP из папки OneDrive, проверяем архив и восстанавливаем отдельную копию…", 14, "Muted");
        dialog.Fields.Children.Add(result);
        RestoredBackup? restored = null;
        Button? open = null;
        open = Ui.Button("Открыть копию в новом окне", (_, _) =>
        {
            if (restored is null)
                return;
            try
            {
                var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Не найден путь к приложению.");
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(App).Assembly.Location);
                start.ArgumentList.Add("--data");
                start.ArgumentList.Add(restored.Folder);
                using var process = Process.Start(start);
            }
            catch (Exception error)
            {
                MessageBox.Show(dialog, error.Message, "Открытие копии", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }, "id-card", "PrimaryButton");
        open.IsEnabled = false;
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 13, 0, 0);
        dialog.Fields.Children.Add(open);
        dialog.Loaded += async (_, _) =>
        {
            if (!await dialog.Run(async () =>
            {
                restored = await Task.Run(() => db.RestoreBackup(user, path, parent));
                result.Text = "Копия проверена и восстановлена.\n\n" + BackupSummary(restored.Info) + "\n\n" + restored.Folder;
                open.IsEnabled = true;
            }))
                result.Text = syncFolder is null ? "Копию не удалось восстановить." : "Копию не удалось восстановить. Если ZIP доступен только в облаке, дождитесь загрузки файла в OneDrive и повторите попытку.";
        };
        dialog.ShowDialog();
    }

    private static string BackupSummary(BackupInfo info) => $"Паспортов: {info.Animals:N0} · Фотографий: {info.Photos:N0}" + (info.MissingPhotos > 0 ? $"\nНедоступных фотографий: {info.MissingPhotos:N0}." : "");
}
