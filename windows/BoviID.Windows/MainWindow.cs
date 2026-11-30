using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BoviID.Core;
using Microsoft.Win32;

namespace BoviID.Windows;

internal sealed partial class MainWindow : Window
{
    private const double SidebarWidth = 254;
    private const double SidebarBreakpoint = 1060;
    private const int PageTransitionDuration = 185;
    private static readonly (string Section, string Caption, string Icon, Func<FarmRole, bool>? Allowed)[] Destinations = [("Хозяйство", "Обзор хозяйства", "layout-dashboard", null), ("Хозяйство", "Животные", "list", null), ("Хозяйство", "Цифровые паспорта", "id-card", null), ("Хозяйство", "Группы животных", "layers", null), ("Хозяйство", "Здоровье", "heart-pulse", role => role != FarmRole.Operator), ("Хозяйство", "Кормление", "wheat", FarmRules.ManageFeed), ("Хозяйство", "Дойки", "droplet", role => role != FarmRole.Veterinarian), ("Хозяйство", "Воспроизводство", "activity", role => role != FarmRole.Operator), ("Команда", "Сотрудники", "users", null), ("Команда", "Рабочие смены", "clock-3", null), ("Команда", "Расписание", "calendar-days", null), ("Управление", "Аналитика", "chart-no-axes-combined", null), ("Управление", "BoviID Intelligence", "sparkles", FarmRules.ManageFeed), ("Управление", "Импорт и шаблоны", "file-up", FarmRules.ManageData), ("Управление", "Журнал изменений", "history", null), ("Управление", "Корзина", "history", FarmRules.ManageData), ("Управление", "Настройки", "settings", null)];
    private readonly Preferences preferences;
    private readonly bool demo;
    private readonly Border shell = new();
    private readonly Grid windowContent = new();
    private Image? previousTheme;
    private readonly Grid page = new() { ClipToBounds = true };
    private Border? currentPage;
    private Border? stagedPage;
    private Border? outgoingPage;
    private readonly TextBlock footer = Ui.Text("", 12, "Muted");
    private readonly TextBox search = new();
    private readonly Dictionary<string, Button> navigation = [];
    private readonly Stopwatch started = Stopwatch.StartNew();
    private FarmDatabase database;
    private FarmSession? session;
    private Border? sidebar;
    private Border? navigationIndicator;
    private Button? navigationTarget;
    private Grid? workspace;
    private Button? themeButton;
    private string route = "Обзор хозяйства";
    private int pageGeneration;
    private int dashboardDays = 14;
    private int milkingDays = 14;
    private bool? navigationExpanded;
    private string lastAi = "";
    private bool firstDashboard;
    private FarmSession User => session ?? throw new InvalidOperationException("Сначала войдите в BoviID.");
    private bool Animate => InterfaceMotion.Allows(this);

    public MainWindow(Preferences preferences, bool demo)
    {
        this.preferences = preferences;
        this.demo = demo;
        InterfaceMotion.SetReduced(this, preferences.ReduceMotion);
        SetResourceReference(StyleProperty, typeof(Window));
        database = new FarmDatabase(preferences.Folder);
        Title = demo ? "BoviID · Якорь — учебная база" : "BoviID · Якорь";
        Width = Math.Min(1370, Math.Max(550, SystemParameters.WorkArea.Width - 20));
        Height = Math.Min(890, Math.Max(440, SystemParameters.WorkArea.Height - 26));
        MinWidth = Math.Min(710, Width);
        MinHeight = Math.Min(540, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        shell.SetResourceReference(Border.BackgroundProperty, "Backdrop");
        windowContent.Children.Add(shell);
        Content = windowContent;
        shell.Child = Gate("Загружаем BoviID", "Открываем локальную базу хозяйства.");
        ContentRendered += OnFirstRender;
        SizeChanged += (_, _) => ResizeNavigation();
        InitializeReminderService();
        PreviewKeyDown += (_, e) =>
        {
            if (session is not null && (e.Key is Key.K or Key.F) && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                search.Focus();
                search.SelectAll();
            }
        };
        page.PreviewKeyDown += (_, e) =>
        {
            if (!page.IsHitTestVisible && e.Key != Key.Tab)
                e.Handled = true;
        };
        search.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            await Navigate("Животные", query: search.Text);
        };
    }

    private async void OnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstRender;
        DisplayTiming("window");
        await OpenDatabase();
    }

    private async Task OpenDatabase()
    {
        StopReminders();
        session = null;
        pageGeneration++;
        ResetPages();
        shell.Child = Gate("Загружаем BoviID", "Открываем локальную базу хозяйства.");
        try
        {
            var selectedDatabase = database;
            await Task.Run(selectedDatabase.Initialize);
            if (demo)
            {
                session = await Task.Run(() =>
                {
                    var user = selectedDatabase.NeedsFirstAccount() ? selectedDatabase.Bootstrap("demo", "Учебный профиль", "BoviID.demo.2026") : selectedDatabase.Authenticate("demo", "BoviID.demo.2026");
                    var workbook = Path.Combine(AppContext.BaseDirectory, "Demo.xlsx");
                    if (selectedDatabase.SearchAnimals(user).Count == 0 && File.Exists(workbook))
                        selectedDatabase.Import(user, selectedDatabase.OpenWorkbook(user, workbook), true);
                    return user;
                });
                ShowShell();
            }
            else
                ShowLogin(await Task.Run(selectedDatabase.NeedsFirstAccount));
        }
        catch (Exception error)
        {
            var card = Gate("Не удалось открыть базу", error.Message);
            var content = (StackPanel)((Border)card.Child).Child;
            var choose = Ui.Button("Выбрать папку базы", async (_, _) => await SelectDatabase(), "settings", "PrimaryButton");
            choose.Margin = new Thickness(0, 18, 0, 0);
            content.Children.Add(choose);
            shell.Child = card;
        }
    }

    private void DisplayTiming(string milestone)
    {
        if (Environment.GetEnvironmentVariable("BOVIID_TIMING_FILE") is { Length: > 0 } file)
        {
            try
            {
                File.AppendAllText(file, $"{milestone} {started.ElapsedMilliseconds} ms\n");
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private Border Gate(string title, string description)
    {
        var panel = new StackPanel();
        var brand = new Border
        {
            Width = 45,
            Height = 45,
            CornerRadius = new CornerRadius(13),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Ui.Icon("brand", "OnPrimary", 28)
        };
        brand.SetResourceReference(Border.BackgroundProperty, "Primary");
        panel.Children.Add(brand);
        var heading = Ui.Text(title, 28, bold: true);
        heading.Margin = new Thickness(0, 17, 0, 6);
        panel.Children.Add(heading);
        panel.Children.Add(Ui.Text(description, 14, "Muted"));
        var card = Ui.Card(panel, padding: 28);
        card.Width = 468;
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        return new Border
        {
            Child = card
        };
    }

    private void ShowLogin(bool first)
    {
        var gate = Gate(first ? "Первый запуск BoviID" : "Вход в BoviID", first ? "Создайте профиль руководителя. Из него можно добавить сотрудников и назначить роли." : "Войдите под своим профилем, чтобы работать с паспортами и журналами.");
        var content = (StackPanel)((Border)gate.Child).Child;
        var login = new TextBox
        {
            Text = preferences.Login,
            MaxLength = 32
        };
        var name = new TextBox
        {
            MaxLength = 100
        };
        var password = new PasswordBox
        {
            MaxLength = 256
        };
        if (first)
            AddField(content, "Имя сотрудника", name);
        AddField(content, "Логин", login);
        AddField(content, "Пароль", password);
        var error = Ui.Text("", 13, "Danger");
        error.Margin = new Thickness(0, 10, 0, 0);
        content.Children.Add(error);
        Button? submit = null;
        submit = Ui.Button(first ? "Создать профиль" : "Войти", async (_, _) =>
        {
            var currentDb = database;
            var (username, displayName, secret) = (login.Text, name.Text, password.Password);
            submit!.IsEnabled = false;
            error.Text = "";
            try
            {
                session = await Task.Run(() => first ? currentDb.Bootstrap(username, displayName, secret) : currentDb.Authenticate(username, secret));
                password.Clear();
                preferences.Login = session.Login;
                SavePreferences();
                ShowShell();
            }
            catch (Exception ex)
            {
                error.Text = ex.Message;
            }
            finally
            {
                submit!.IsEnabled = true;
            }
        }, "user-round", "PrimaryButton");
        submit.IsDefault = true;
        submit.Margin = new Thickness(0, 17, 0, 9);
        content.Children.Add(submit);
        content.Children.Add(Ui.Button("Выбрать папку базы", async (_, _) =>
        {
            if (submit.IsEnabled)
                await SelectDatabase();
        }, "settings", "QuietButton"));
        shell.Child = gate;
        Dispatcher.BeginInvoke((Action)(() => (first ? name : login).Focus()), DispatcherPriority.Input);
    }

    private void ShowShell()
    {
        foreach (var retained in new FrameworkElement[]
        {
            search,
            footer,
            page
        })
            if (retained.Parent is Panel parent)
                parent.Children.Remove(retained);
        var root = new DockPanel
        {
            Margin = new Thickness(14, 12, 14, 8)
        };
        var header = BuildToolbar();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        footer.Margin = new Thickness(3, 7, 0, 0);
        footer.Text = $"{(demo ? "Учебная база" : "Локальная база")}  ·  {FarmRules.RoleName(User.Role)}  ·  {preferences.Shift}";
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        workspace = new Grid();
        workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SidebarWidth) });
        workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sidebar = BuildSidebar();
        sidebar.Width = SidebarWidth;
        sidebar.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumnSpan(sidebar, 2);
        Panel.SetZIndex(sidebar, 1);
        workspace.Children.Add(sidebar);
        Grid.SetColumn(page, 1);
        workspace.Children.Add(page);
        root.Children.Add(workspace);
        shell.Child = root;
        ResizeNavigation();
        _ = Navigate("Обзор хозяйства");
        StartReminders();
    }

    private Border BuildToolbar()
    {
        var bar = new Grid();
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var identity = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var menuToggle = Ui.Button("Навигация", (_, _) =>
        {
            navigationExpanded = sidebar?.Visibility != Visibility.Visible;
            ResizeNavigation();
            if (Animate && sidebar is { Visibility: Visibility.Visible } menu)
                InterfaceMotion.Enter(menu, 4, 165);
        }, "panel-left", "QuietButton", true);
        menuToggle.VerticalAlignment = VerticalAlignment.Center;
        identity.Children.Add(menuToggle);
        var mark = Ui.IconTile("brand", "Soft", "Primary", 37, 27);
        mark.Margin = new Thickness(7, 0, 8, 0);
        identity.Children.Add(mark);
        var name = Ui.Text("BoviID", 24, bold: true);
        name.VerticalAlignment = VerticalAlignment.Center;
        identity.Children.Add(name);
        bar.Children.Add(identity);
        var searchBox = new Grid
        {
            Margin = new Thickness(20, 0, 14, 0),
            MaxWidth = 650,
            VerticalAlignment = VerticalAlignment.Center
        };
        search.Text = "";
        search.ToolTip = "Поиск по ИНЖ, инвентарному номеру или кличке (Ctrl+K)";
        search.Tag = "Поиск по ИНЖ, номеру или кличке";
        search.MaxLength = 160;
        search.Padding = new Thickness(43, 6, 12, 6);
        Ui.Label(search, "Глобальный поиск");
        searchBox.Children.Add(search);
        var find = Ui.Button("Найти животное", async (_, _) => await Navigate("Животные", query: search.Text), "search", "QuietButton", true);
        find.HorizontalAlignment = HorizontalAlignment.Left;
        find.VerticalAlignment = VerticalAlignment.Center;
        find.MinHeight = 36;
        searchBox.Children.Add(find);
        Grid.SetColumn(searchBox, 1);
        bar.Children.Add(searchBox);
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tools.Children.Add(BuildNotificationsButton());
        themeButton = Ui.Button("Переключить тему", (_, _) => ToggleTheme(), preferences.Dark ? "sun" : "moon", "QuietButton", true);
        tools.Children.Add(themeButton);
        tools.Children.Add(Ui.Button("Настройки", async (_, _) => await Navigate("Настройки"), "settings", "QuietButton", true));
        var profile = Ui.Button(User.Name, async (_, _) => await ShowProfile(), "user-round", "QuietButton", true);
        profile.Content = Ui.IconTile("user-round", "Secondary", "OnSecondary", 33, 17);
        profile.Padding = new Thickness(5, 3, 3, 3);
        tools.Children.Add(profile);
        Grid.SetColumn(tools, 2);
        bar.Children.Add(tools);
        var result = Ui.Card(bar, padding: 9);
        result.Margin = new Thickness(0, 0, 0, 10);
        return result;
    }

    private Border BuildSidebar()
    {
        navigation.Clear();
        navigationTarget = null;
        var list = new StackPanel();
        foreach (var section in Destinations.Where(x => x.Allowed?.Invoke(User.Role) != false).GroupBy(x => x.Section))
        {
            var label = Ui.Text(section.Key, 12, "Muted", true);
            label.Margin = new Thickness(11, 11, 5, 6);
            list.Children.Add(label);
            foreach (var item in section)
            {
                var button = Ui.Button(item.Caption, async (_, _) => await Navigate(item.Caption), item.Icon, "NavigationButton");
                button.HorizontalContentAlignment = HorizontalAlignment.Left;
                button.Padding = new Thickness(11, 9, 7, 9);
                button.FontSize = 14;
                button.MinHeight = 40;
                button.Margin = new Thickness(0, 0, 0, 3);
                navigation.Add(item.Caption, button);
                list.Children.Add(button);
            }
        }

        var indicator = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            RenderTransform = new TranslateTransform()
        };
        indicator.SetResourceReference(Border.BackgroundProperty, "Secondary");
        indicator.SetResourceReference(Border.BorderBrushProperty, "Primary");
        navigationIndicator = indicator;
        var menu = new Grid { Children = { indicator, list } };
        list.Loaded += (_, _) => MoveNavigationIndicator(animate: false);
        list.SizeChanged += (_, _) => MoveNavigationIndicator(animate: false);
        list.IsVisibleChanged += (_, _) =>
        {
            if (list.IsVisible)
                _ = Dispatcher.InvokeAsync(() => MoveNavigationIndicator(animate: false), DispatcherPriority.Loaded);
        };

        var scroll = new ScrollViewer
        {
            Content = menu,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        var card = Ui.Card(InterfaceMotion.Smooth(scroll), padding: 8);
        card.Margin = new Thickness(0, 0, 10, 0);
        return card;
    }

    private void MoveNavigationIndicator(bool animate)
    {
        if (navigationTarget is not { IsLoaded: true, IsVisible: true, ActualHeight: > 0 } target ||
            navigationIndicator is not { Parent: Grid layer, RenderTransform: TranslateTransform offset } indicator)
            return;

        var from = offset.Y;
        var to = target.TranslatePoint(new Point(), layer).Y;
        var wasVisible = indicator.IsVisible;
        indicator.Height = target.ActualHeight;
        indicator.Visibility = Visibility.Visible;
        offset.Y = to;
        // Повторное нажатие начинает движение из положения, видимого в текущем кадре.
        var movement = animate && wasVisible && Animate && Math.Abs(from - to) > .5 ? Ui.Ease(from, to, 220) : null;
        offset.BeginAnimation(TranslateTransform.YProperty, movement, HandoffBehavior.SnapshotAndReplace);
    }

    private void ResizeNavigation()
    {
        if (workspace is null || sidebar is null)
            return;
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var open = navigationExpanded ?? width >= SidebarBreakpoint;
        sidebar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        // На узком окне меню открывается поверх страницы и не меняет ширину её содержимого.
        workspace.ColumnDefinitions[0].Width = new GridLength(open && width >= SidebarBreakpoint ? SidebarWidth : 0);
    }

    private void ToggleTheme()
    {
        if (previousTheme is { } existing)
            windowContent.Children.Remove(existing);
        previousTheme = null;
        Image? overlay = null;
        if (Animate && shell.ActualWidth > 0 && shell.ActualHeight > 0)
        {
            // Снимок предыдущей темы исчезает поверх новой. Кисти WPF остаются замороженными.
            var scale = Math.Min(1, 1600 / Math.Max(shell.ActualWidth, shell.ActualHeight));
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(shell.ActualWidth * scale),
                (int)Math.Ceiling(shell.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(shell);
            bitmap.Freeze();
            overlay = new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
        }
        preferences.Dark = !preferences.Dark;
        Theme.Apply(preferences.Dark);
        if (themeButton is not null)
            themeButton.Content = Ui.Icon(preferences.Dark ? "sun" : "moon");
        if (overlay is not null)
        {
            previousTheme = overlay;
            windowContent.Children.Add(overlay);
            var fade = Ui.Ease(1, 0, 180);
            fade.Completed += (_, _) =>
            {
                if (ReferenceEquals(previousTheme, overlay))
                    previousTheme = null;
                windowContent.Children.Remove(overlay);
            };
            overlay.BeginAnimation(OpacityProperty, fade);
        }
        SavePreferences();
    }

    private async Task SelectDatabase()
    {
        if (demo)
            return;
        var dialog = new OpenFolderDialog
        {
            Title = "Папка базы BoviID",
            InitialDirectory = Directory.Exists(database.Folder) ? database.Folder : ""
        };
        if (dialog.ShowDialog(this) != true || string.Equals(database.Folder, dialog.FolderName, StringComparison.OrdinalIgnoreCase))
            return;
        preferences.Folder = dialog.FolderName;
        database = new FarmDatabase(preferences.Folder);
        SavePreferences();
        await OpenDatabase();
    }

    private void SavePreferences()
    {
        try
        {
            preferences.Save();
        }
        catch (IOException ex)
        {
            footer.Text = $"Настройки не сохранены. {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            footer.Text = $"Настройки не сохранены. {ex.Message}";
        }
    }

    private async Task Navigate(string destination, string? query = null, string? group = null, int? preserveOffset = null, RegistryPosition? registryPosition = null, TrashedPassport? undoTrash = null)
    {
        if (session is null || !navigation.TryGetValue(destination, out var target))
            return;
        if (!ReferenceEquals(navigationTarget, target))
        {
            navigationTarget?.ClearValue(Control.ForegroundProperty);
            navigationTarget = target;
            target.SetResourceReference(Control.ForegroundProperty, "OnSecondary");
            MoveNavigationIndicator(animate: true);
        }
        if (ActualWidth < SidebarBreakpoint)
        {
            navigationExpanded = null;
            ResizeNavigation();
        }

        // Результат фоновой загрузки относится только к тому переходу, который его запустил.
        var generation = BeginPageLoad(destination);
        var databaseRef = database;
        var user = User;
        var shift = preferences.Shift;
        try
        {
            FrameworkElement content = destination switch
            {
                "Обзор хозяйства" or "Аналитика" => BuildDashboard(await Task.Run(() => databaseRef.Dashboard(user, shift, dashboardDays)), destination),
                "Животные" or "Цифровые паспорта" => await BuildRegistry(destination, registryPosition ?? new(query ?? "", group), generation, undoTrash),
                "Группы животных" => BuildGroups(await Task.Run(() => databaseRef.GetGroups(user))),
                "Здоровье" => await BuildEventPage(destination, "Здоровье", preserveOffset ?? 0),
                "Дойки" => await BuildEventPage(destination, "Удой", preserveOffset ?? 0),
                "Воспроизводство" => await BuildEventPage(destination, "Воспроизводство", preserveOffset ?? 0),
                "Журнал изменений" => await BuildEventPage(destination, null, preserveOffset ?? 0),
                "Корзина" => await BuildTrash(preserveOffset ?? 0),
                "Кормление" => BuildFeed(await Task.Run(() => databaseRef.GetFeed(user))),
                "Сотрудники" or "Рабочие смены" => await BuildStaff(destination),
                "Расписание" => await BuildCalendar(databaseRef, user),
                "BoviID Intelligence" => BuildIntelligence(await Task.Run(() => databaseRef.Dashboard(user, shift))),
                "Импорт и шаблоны" => BuildImports(),
                "Настройки" => BuildSettings(),
                _ => throw new InvalidOperationException("Раздел не найден.")
            };
            if (!await ShowPage(content, generation))
                return;
            route = destination;
            if (!firstDashboard && destination == "Обзор хозяйства")
            {
                firstDashboard = true;
                DisplayTiming("overview");
            }
        }
        catch (Exception error)
        {
            if (generation != pageGeneration)
                return;
            var retry = Ui.Button("Повторить", async (_, _) => await Navigate(destination, query, group, preserveOffset, registryPosition, undoTrash), "activity");
            if (await ShowPage(Page(destination, error.Message, [retry]).Root, generation, motion: false))
                route = destination;
        }
    }

    private int BeginPageLoad(string title)
    {
        if (stagedPage is not null)
        {
            page.Children.Remove(stagedPage);
            stagedPage = null;
        }
        if (currentPage is null)
        {
            currentPage = PageSurface(Page(title, "Загружаем данные…").Root);
            page.Children.Add(currentPage);
        }
        page.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(page, KeyboardNavigationMode.None);
        return ++pageGeneration;
    }

    private static Border PageSurface(FrameworkElement content)
    {
        var surface = new Border { Child = content };
        surface.SetResourceReference(Border.BackgroundProperty, "Backdrop");
        return surface;
    }

    private async Task<bool> ShowPage(FrameworkElement content, int generation, bool motion = true)
    {
        if (generation != pageGeneration)
            return false;

        var incoming = PageSurface(content);
        stagedPage = incoming;
        InterfaceMotion.SetReduced(incoming, true);
        // WPF измеряет и рисует новую страницу в рабочем размере за непрозрачной текущей страницей.
        page.Children.Insert(0, incoming);
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (generation != pageGeneration || !ReferenceEquals(stagedPage, incoming))
            return false;

        if (outgoingPage is not null)
            page.Children.Remove(outgoingPage);
        var previous = currentPage;
        currentPage = incoming;
        stagedPage = null;
        outgoingPage = null;
        incoming.ClearValue(InterfaceMotion.ReducedProperty);
        page.IsHitTestVisible = true;
        page.ClearValue(KeyboardNavigation.TabNavigationProperty);
        if (previous is null)
            return true;
        if (!motion || !Animate)
        {
            page.Children.Remove(previous);
            return true;
        }

        outgoingPage = previous;
        previous.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(previous, KeyboardNavigationMode.None);
        var fade = Ui.Ease(1, 0, PageTransitionDuration);
        fade.Completed += (_, _) =>
        {
            if (ReferenceEquals(outgoingPage, previous))
                outgoingPage = null;
            page.Children.Remove(previous);
        };
        previous.BeginAnimation(OpacityProperty, fade);
        return true;
    }

    private void ResetPages()
    {
        page.Children.Clear();
        currentPage = stagedPage = outgoingPage = null;
    }

    private static (DockPanel Root, Grid Content) Page(string title, string caption, IEnumerable<Button>? actions = null)
    {
        var root = new DockPanel
        {
            Margin = new Thickness(3, 2, 2, 0)
        };
        var header = new Grid
        {
            Margin = new Thickness(2, 0, 0, 13)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (actions is not null)
        {
            var buttons = new WrapPanel
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 418
            };
            foreach (var btn in actions)
            {
                btn.Margin = new Thickness(5, 3, 0, 3);
                buttons.Children.Add(btn);
            }

            Grid.SetColumn(buttons, 1);
            header.Children.Add(buttons);
            header.SizeChanged += (_, args) =>
            {
                bool narrow = args.NewSize.Width < 730;
                Grid.SetColumn(buttons, narrow ? 0 : 1);
                Grid.SetRow(buttons, narrow ? 1 : 0);
                buttons.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                buttons.MaxWidth = narrow ? Math.Max(0, args.NewSize.Width) : 418;
            };
        }

        var labels = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        labels.Children.Add(Ui.Text(title, 29, bold: true));
        var description = Ui.Text(caption, 13, "Muted");
        description.Margin = new Thickness(1, 4, 4, 0);
        labels.Children.Add(description);
        header.Children.Add(labels);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var body = new Grid();
        root.Children.Add(body);
        return (root, body);
    }

    private static ScrollViewer Scroll(UIElement content) => InterfaceMotion.Smooth(new ScrollViewer
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        PanningMode = PanningMode.VerticalOnly
    });
    private static void AddField(Panel panel, string title, FrameworkElement input)
    {
        var label = Ui.Text(title, 13, "Muted", true);
        label.Margin = new Thickness(0, 11, 0, 4);
        panel.Children.Add(label);
        Ui.Label(input, title);
        panel.Children.Add(input);
    }

    private async Task ShowProfile()
    {
        var profile = PageDialog("Профиль сотрудника", $"{User.Name} · {FarmRules.RoleName(User.Role)}");
        var shifts = Ui.Choices(FarmRules.Shifts, preferences.Shift);
        AddField(profile.Fields, "Рабочая смена", shifts);
        profile.AddAction("Изменить пароль", async (_, _) => await ChangePassword());
        if (!demo)
            profile.AddAction("Выйти", (_, _) =>
            {
                profile.Close();
                StopReminders();
                session = null;
                pageGeneration++;
                ResetPages();
                lastAi = "";
                ShowLogin(false);
            });
        profile.Save("Сохранить", () =>
        {
            preferences.Shift = Ui.Selected<string>(shifts);
            SavePreferences();
            footer.Text = $"{(demo ? "Учебная база" : "Локальная база")}  ·  {FarmRules.RoleName(User.Role)}  ·  {preferences.Shift}";
            return Task.CompletedTask;
        });
        profile.ShowDialog();
        if (profile.Saved && session is not null)
            await Navigate(route);
    }

    private Task ChangePassword()
    {
        if (demo)
        {
            MessageBox.Show(this, "В учебном профиле пароль фиксирован.", "Учебный режим");
            return Task.CompletedTask;
        }

        var dialog = PageDialog("Изменение пароля", "Новый пароль должен содержать минимум 8 символов.");
        var old = new PasswordBox
        {
            MaxLength = 256
        };
        var draft = new PasswordBox
        {
            MaxLength = 256
        };
        var confirmation = new PasswordBox
        {
            MaxLength = 256
        };
        AddField(dialog.Fields, "Текущий пароль", old);
        AddField(dialog.Fields, "Новый пароль", draft);
        AddField(dialog.Fields, "Повторите пароль", confirmation);
        var currentDb = database;
        var user = User;
        dialog.Save("Сохранить", () =>
        {
            var (before, after) = (old.Password, draft.Password);
            if (after != confirmation.Password)
                throw new ArgumentException("Новые пароли различаются.");
            return Task.Run(() => currentDb.ChangePassword(user, before, after));
        });
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task ShowNotifications()
    {
        var currentDb = database;
        var user = User;
        try
        {
            var shift = preferences.Shift;
            var (data, reminders) = await Task.Run(() => (
                currentDb.Dashboard(user, shift, 7),
                FarmRules.RecordKind(user.Role, "Удой") ? currentDb.GetMilkSchedule(user) : null));
            if (!ReferenceEquals(session, user))
                return;
            var dialog = PageDialog("Уведомления", "Сроки смен и проверки по данным хозяйства.");
            if (reminders is not null)
                AddMilkNotifications(dialog.Fields, reminders);
            dialog.Fields.Children.Add(Ui.Text(data.MissingMilk + data.MilkHolds == 0 ? "Активных предупреждений нет." : $"Без записи удоя сегодня · {data.MissingMilk}\nОграничения по молоку · {data.MilkHolds}", 15));
            dialog.AddAction("Открыть расписание", async (_, _) =>
            {
                dialog.Close();
                await Navigate("Расписание");
            });
            dialog.ShowDialog();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Уведомления", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private FormDialog PageDialog(string title, string description, int width = 550, int height = 475) => new(Window.GetWindow(Keyboard.FocusedElement as DependencyObject ?? this) ?? this, title, description, width, height, Animate);
}
