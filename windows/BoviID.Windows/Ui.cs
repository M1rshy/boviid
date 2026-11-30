using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace BoviID.Windows;

internal static class Theme
{
    private static readonly string[] Keys = ["Backdrop", "Surface", "Foreground", "Muted", "Line", "Primary", "OnPrimary", "Secondary", "OnSecondary", "Soft", "Accent", "OnAccent", "Success", "Warning", "Danger", "AccentTint", "WarningSurface"];
    private static readonly string[] Light = ["#F3F7FA", "#FFFFFF", "#192C36", "#526872", "#DCE4EA", "#176580", "#FFFFFF", "#BDE7FA", "#163C4C", "#EAF3F7", "#176580", "#FFFFFF", "#176345", "#79490A", "#A32B32", "#28738C", "#FFF4E3"];
    private static readonly string[] Dark = ["#161D23", "#222D35", "#EAF2F7", "#B2C2CD", "#354752", "#80CDE8", "#102E3B", "#284A5B", "#E2F5FF", "#2B414D", "#244F63", "#EAF2F7", "#88DDB5", "#F4C37B", "#FFA7AD", "#386781", "#382F24"];
    public static void Apply(bool dark)
    {
        var colors = dark ? Dark : Light;
        for (int index = 0; index < Keys.Length; index++)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[index]));
            brush.Freeze();
            Application.Current.Resources[Keys[index]] = brush;
        }
    }
}

internal static class Ui
{
    private static readonly Dictionary<string, ImageBrush> Icons = [];

    public static Typeface AppTypeface(FontWeight weight) => new(
        (FontFamily)Application.Current.FindResource("AppFont"), FontStyles.Normal, weight, FontStretches.Normal);

    public static DoubleAnimation Ease(double from, double to, int milliseconds) => new(from, to, TimeSpan.FromMilliseconds(milliseconds))
    {
        EasingFunction = new CubicEase
        {
            EasingMode = EasingMode.EaseOut
        },
        FillBehavior = FillBehavior.Stop
    };
    public static void FadeIn(FrameworkElement element, double from, int milliseconds) =>
        element.BeginAnimation(UIElement.OpacityProperty, Ease(from, 1, milliseconds), HandoffBehavior.SnapshotAndReplace);

    public static void RevealFill(FrameworkElement element)
    {
        var scale = new ScaleTransform();
        element.RenderTransformOrigin = new Point(0, .5);
        element.RenderTransform = scale;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Ease(.2, 1, 190));
    }

    public static TextBlock Text(string content, double size = 15, string? color = null, bool bold = false)
    {
        var block = new TextBlock
        {
            Text = content,
            FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap
        };
        if (color is not null)
            block.SetResourceReference(TextBlock.ForegroundProperty, color);
        return block;
    }

    public static Rectangle Icon(string name, string color = "Primary", double size = 20)
    {
        if (!Icons.TryGetValue(name, out var mask))
        {
            var path = name == "brand" ? "Assets/brand.png" : $"Icons/{name}.png";
            var bitmap = new BitmapImage(new Uri($"pack://application:,,,/BoviID;component/{path}"));
            bitmap.Freeze();
            mask = new ImageBrush(bitmap)
            {
                Stretch = Stretch.Uniform
            };
            mask.Freeze();
            Icons.Add(name, mask);
        }

        var shape = new Rectangle
        {
            Width = size,
            Height = size,
            OpacityMask = mask,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        shape.SetResourceReference(Shape.FillProperty, color);
        return shape;
    }

    public static Button Button(string text, RoutedEventHandler? click = null, string? icon = null, string? style = null, bool iconOnly = false)
    {
        var button = new Button
        {
            Content = text
        };
        if (style is not null)
            button.SetResourceReference(FrameworkElement.StyleProperty, style);
        if (icon is not null)
        {
            var tint = style switch
            {
                "PrimaryButton" => "OnPrimary",
                "SelectedButton" => "OnSecondary",
                _ => "Primary"
            };
            if (iconOnly)
                button.Content = Icon(icon, tint);
            else
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal
                };
                row.Children.Add(Icon(icon, tint));
                var label = Text(text);
                label.Margin = new Thickness(8, 0, 0, 0);
                label.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(label);
                button.Content = row;
            }
        }

        if (click is not null)
            button.Click += click;
        AutomationProperties.SetName(button, text);
        if (iconOnly)
            button.ToolTip = text;
        return button;
    }

    public static Border IconTile(string icon, string background, string color, int size = 30, int iconSize = 17)
    {
        var tile = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size > 34 ? 11 : 9),
            VerticalAlignment = VerticalAlignment.Center,
            Child = Icon(icon, color, iconSize)
        };
        tile.SetResourceReference(Border.BackgroundProperty, background);
        return tile;
    }

    public static Border Card(UIElement? child = null, bool accent = false, int padding = 16)
    {
        var border = new Border
        {
            Child = child,
            Padding = new Thickness(padding)
        };
        border.SetResourceReference(FrameworkElement.StyleProperty, accent ? "AccentCard" : "Card");
        return border;
    }

    public static ComboBox Choices<T>(IEnumerable<T> options, T initial)
    {
        var box = new ComboBox
        {
            ItemsSource = options.ToArray(),
            SelectedItem = initial,
            MinWidth = 110
        };
        if (box.SelectedIndex < 0 && box.Items.Count > 0)
            box.SelectedIndex = 0;
        return box;
    }

    public static T Selected<T>(ComboBox box) => box.SelectedItem is T selected ? selected : throw new ArgumentException("Выберите значение.");
    public static void Label(FrameworkElement control, string label) => AutomationProperties.SetName(control, label);
    public static DataGrid Table(params (string Label, string Binding, int Width)[] columns)
    {
        var grid = new MotionGrid
        {
            VerticalContentAlignment = VerticalAlignment.Center
        };
        grid.SetResourceReference(FrameworkElement.StyleProperty, typeof(DataGrid));
        foreach (var (title, property, width) in columns)
        {
            var binding = new Binding(property);
            var text = new Style(typeof(TextBlock));
            text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            if (property is "Quantity" or "Milk" or "Total" or "Average")
            {
                binding.StringFormat = "0.##";
                binding.ConverterCulture = CultureInfo.CurrentCulture;
            }

            grid.Columns.Add(new DataGridTextColumn { Header = title, Binding = binding, Width = width == 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width), MinWidth = width == 0 ? 130 : 60, ElementStyle = text });
        }

        return grid;
    }

    public static void Activate(DataGrid grid, Action<object> action)
    {
        grid.MouseDoubleClick += (sender, eventArgs) =>
        {
            if (ItemsControl.ContainerFromElement(grid, eventArgs.OriginalSource as DependencyObject) is DataGridRow row && row.Item is { } data)
                action(data);
        };
        grid.PreviewKeyDown += (_, eventArgs) =>
        {
            if (eventArgs.Key != Key.Enter || grid.SelectedItem is not { } data)
                return;
            eventArgs.Handled = true;
            action(data);
        };
    }

    public static BitmapImage LoadPhoto(string path, int width)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = width;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
