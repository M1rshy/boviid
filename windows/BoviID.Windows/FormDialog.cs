using System.Windows;
using System.Windows.Controls;

namespace BoviID.Windows;

internal sealed class FormDialog : Window
{
    private readonly WrapPanel actions = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right
    };
    private readonly TextBlock error = Ui.Text("", 13, "Danger");
    private bool pending;
    public StackPanel Fields { get; } = new();
    public bool Saved { get; private set; }

    public FormDialog(Window owner, string title, string description, int width, int height, bool animate)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Owner = owner;
        InterfaceMotion.SetReduced(this, !animate);
        Title = title;
        Width = Math.Min(width, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(height, SystemParameters.WorkArea.Height - 34);
        MinWidth = Math.Min(420, Width);
        MinHeight = 250;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Closing += (_, e) => e.Cancel = pending;
        var root = new DockPanel
        {
            LastChildFill = true,
            Margin = new Thickness(13)
        };
        var heading = new StackPanel
        {
            Margin = new Thickness(1, 0, 1, 13)
        };
        heading.Children.Add(Ui.Text(title, 23, bold: true));
        if (!string.IsNullOrWhiteSpace(description))
            heading.Children.Add(Ui.Text(description, 13, "Muted"));
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var foot = new StackPanel();
        error.Margin = new Thickness(0, 6, 0, 2);
        foot.Children.Add(error);
        var close = Ui.Button("Закрыть", (_, _) => Close());
        close.IsCancel = true;
        AddButton(close);
        foot.Children.Add(actions);
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);
        var scroll = new ScrollViewer
        {
            Content = Fields,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly
        };
        root.Children.Add(InterfaceMotion.Smooth(scroll));
        Content = Ui.Card(root, padding: 9);
        if (animate)
            Loaded += (_, _) => InterfaceMotion.Enter(root, 3, 155);
    }

    public Button AddAction(string title, RoutedEventHandler? action = null, string? style = null)
    {
        var button = Ui.Button(title, action, style: style);
        AddButton(button);
        return button;
    }

    private void AddButton(Button button)
    {
        button.Margin = new Thickness(6, 5, 0, 0);
        actions.Children.Add(button);
    }

    public void Save(string text, Func<Task> action, bool isDefault = true)
    {
        var button = Ui.Button(text, async (_, _) =>
        {
            if (await Run(action))
            {
                Saved = true;
                DialogResult = true;
            }
        }, style: "PrimaryButton");
        button.IsDefault = isDefault;
        AddButton(button);
    }

    public async Task<bool> Run(Func<Task> action)
    {
        // Пока идёт операция, блокируем повторный запуск и закрытие окна.
        if (pending)
            return false;
        pending = true;
        error.Text = "";
        actions.IsEnabled = false;
        Fields.IsEnabled = false;
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            error.Text = ex.Message;
            return false;
        }
        finally
        {
            pending = false;
            actions.IsEnabled = true;
            Fields.IsEnabled = true;
        }
    }
}
