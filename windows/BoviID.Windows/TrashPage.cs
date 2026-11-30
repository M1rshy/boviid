using System.Windows;
using System.Windows.Controls;
using BoviID.Core;

namespace BoviID.Windows;

internal sealed partial class MainWindow
{
    private async Task MovePassportToTrash(FarmDatabase db, FarmSession user, Animal animal, Func<TrashedPassport, Task>? afterTrash)
    {
        var dialog = PageDialog("Переместить паспорт в корзину?", PassportLabel(animal), 655, 550);
        dialog.Fields.Children.Add(Ui.Text("Паспорт исчезнет из реестра и текущего поголовья. Фотография и связанные записи сохранятся. Паспорт можно восстановить из корзины.", 14, "Muted"));
        var summary = Ui.Text("Загружаем связанные записи…", 13, "Muted");
        summary.Margin = new Thickness(0, 13, 0, 0);
        dialog.Fields.Children.Add(summary);
        TrashedPassport? moved = null;
        dialog.Loaded += async (_, _) =>
        {
            if (!await dialog.Run(async () =>
            {
                var preview = await Task.Run(() => db.PreviewPassportTrash(user, animal.Key));
                var count = preview.EventCounts.Sum(x => x.Count);
                summary.Text = count == 0 ? "В журналах нет связанных записей." : $"Записей в журналах: {count:N0}\n" + string.Join(" · ", preview.EventCounts.Select(x => $"{x.Kind} — {x.Count:N0}"));
                if (preview.RecentEvents.Count > 0)
                {
                    var heading = Ui.Text("Последние связанные записи", 14, bold: true);
                    heading.Margin = new Thickness(0, 13, 0, 4);
                    dialog.Fields.Children.Add(heading);
                    foreach (var entry in preview.RecentEvents)
                    {
                        var fields = new[]
                        {
                            entry.DateLabel,
                            entry.Kind,
                            entry.Staff,
                            entry.Details
                        }.Where(s => !string.IsNullOrWhiteSpace(s));
                        var line = string.Join(" · ", fields);
                        var label = Ui.Text(line.Length > 180 ? line[..177] + "…" : line, 13, "Muted");
                        label.Margin = new Thickness(0, 1, 0, 3);
                        dialog.Fields.Children.Add(label);
                    }
                }

                if (preview.PedigreeMatches > 0)
                {
                    var pedigree = Ui.Text($"Совпадений по ИНЖ или номеру в полях «Мать» и «Отец» других паспортов: {preview.PedigreeMatches:N0}.", 13, "Muted");
                    pedigree.Margin = new Thickness(0, 10, 0, 0);
                    dialog.Fields.Children.Add(pedigree);
                }
            }))
            {
                summary.Text = "Связанные записи загрузить не удалось.";
                return;
            }

            dialog.Save("Переместить в корзину", async () => moved = await Task.Run(() => db.TrashPassport(user, animal.Key)), isDefault: false);
        };
        dialog.ShowDialog();
        if (moved is not null)
            await (afterTrash?.Invoke(moved) ?? Navigate("Цифровые паспорта", undoTrash: moved));
    }

    private static Border PassportUndoNotice(FarmDatabase db, FarmSession user, TrashedPassport item, Func<Task> refresh)
    {
        var row = new DockPanel
        {
            LastChildFill = true
        };
        var label = Ui.Text($"Паспорт «{item.Passport.DisplayName}» перемещён в корзину.", 13, "OnAccent", true);
        label.VerticalAlignment = VerticalAlignment.Center;
        var undo = Ui.Button("Отменить");
        undo.Margin = new Thickness(10, 0, 0, 0);
        undo.Click += async (_, _) =>
        {
            undo.IsEnabled = false;
            try
            {
                await Task.Run(() => db.RestorePassport(user, item));
                undo.Visibility = Visibility.Collapsed;
                label.Text = $"Паспорт «{item.Passport.DisplayName}» восстановлен.";
                await refresh();
            }
            catch (Exception error)
            {
                label.Text = error.Message;
                undo.IsEnabled = true;
            }
        };
        DockPanel.SetDock(undo, Dock.Right);
        row.Children.Add(undo);
        row.Children.Add(label);
        var card = Ui.Card(row, accent: true, padding: 9);
        card.Margin = new Thickness(0, 0, 0, 9);
        return card;
    }

    private async Task<FrameworkElement> BuildTrash(int offset)
    {
        var db = database;
        var user = User;
        var data = await Task.Run(() => db.GetTrashedPassports(user, offset));
        if (offset > 0 && offset >= data.Count)
        {
            offset = Math.Max(0, data.Count - 1) / 100 * 100;
            data = await Task.Run(() => db.GetTrashedPassports(user, offset));
        }

        var view = Page("Корзина", "Восстановленные паспорта возвращаются в реестр со своими фотографиями и записями.", [Ui.Button("К паспортам", async (_, _) => await Navigate("Цифровые паспорта"), "id-card")]);
        if (data.Count == 0)
        {
            var message = Ui.Text("В корзине пока нет паспортов.", 14, "Muted");
            var empty = Ui.Card(message);
            empty.VerticalAlignment = VerticalAlignment.Top;
            view.Content.Children.Add(empty);
            return view.Root;
        }

        var panel = new DockPanel();
        view.Content.Children.Add(panel);
        var table = Ui.Table(("Паспорт", "Passport.DisplayName", 0), ("Инв. №", "Passport.Inventory", 91), ("ИНЖ", "Passport.Inj", 139), ("В корзине с", "TrashedAtLabel", 138), ("Переместил", "TrashedBy", 132), ("Записей", "EventCount", 84));
        Ui.Label(table, "Паспорта в корзине");
        table.ItemsSource = data.Passports;
        var status = Ui.Text($"{offset + 1:N0}–{offset + data.Passports.Count:N0} из {data.Count:N0}", 12, "Muted");
        var restore = Ui.Button("Восстановить", style: "PrimaryButton");
        restore.IsEnabled = false;
        table.SelectionChanged += (_, _) => restore.IsEnabled = table.SelectedItem is TrashedPassport;
        restore.Click += async (_, _) =>
        {
            if (table.SelectedItem is not TrashedPassport item)
                return;
            table.IsEnabled = restore.IsEnabled = false;
            try
            {
                await Task.Run(() => db.RestorePassport(user, item));
                if (table.IsLoaded)
                    await Navigate("Корзина", preserveOffset: offset);
            }
            catch (Exception error)
            {
                status.Text = error.Message;
                table.IsEnabled = restore.IsEnabled = true;
            }
        };
        var pager = Pager(status, PagedButton("Назад", offset > 0, () => Navigate("Корзина", preserveOffset: Math.Max(0, offset - 100))), PagedButton("Далее", offset + data.Passports.Count < data.Count, () => Navigate("Корзина", preserveOffset: offset + 100)), restore);
        DockPanel.SetDock(pager, Dock.Bottom);
        panel.Children.Add(pager);
        panel.Children.Add(Ui.Card(table, padding: 6));
        return view.Root;
    }

    private static string PassportLabel(Animal animal) => string.Join(" · ", new[] { animal.DisplayName, animal.Inventory.Length > 0 ? $"Инв. № {animal.Inventory}" : "", animal.Inj.Length > 0 ? $"ИНЖ {animal.Inj}" : "" }.Where(s => s.Length > 0));
}
