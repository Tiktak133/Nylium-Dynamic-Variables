using Avalonia;
using Avalonia.Controls;

using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using DNVViewer.Core;

namespace DNVViewer.Views;

/// <summary> Drobne fabryki kontrolek — widoki budujemy w kodzie, bez bindowań, żeby nic nie spowalniało list </summary>
internal static class Kit
{
    public static class Icons
    {
        public const string File = "M4 1.75h5l3 3v9.5H4z M9 1.75v3h3";
        public const string Lock = "M3.5 7h9v7h-9z M5.5 7V5a2.5 2.5 0 0 1 5 0v2";
        public const string Inbox = "M2 9.5h3.5l1 1.5h3l1-1.5H14 M3.5 3h9L14 9.5V13H2V9.5z";
        public const string Frame = "M2.5 2.5h11v11h-11z M5 6h6 M5 8.5h6 M5 11h3.5";
        public const string Search = "M7 2.75a4.25 4.25 0 1 0 0.001 0z M10.25 10.25 13.5 13.5";
        public const string Plus = "M8 3v10 M3 8h10";
        public const string Undo = "M5.5 3.5 2.5 6.5l3 3 M2.5 6.5h7a3.5 3.5 0 0 1 0 7H7";
        public const string Compare = "M2.5 5h9.5L9.5 2.5 M13.5 11H4l2.5 2.5";
        public const string Export = "M8 2.5v8 M5 5.5l3-3 3 3 M3 10.5v3h10v-3";
        public const string Close = "M3.5 3.5l9 9 M12.5 3.5l-9 9";
        public const string ChevronDown = "M3.5 6 8 10.5 12.5 6";
        public const string Filter = "M2.5 3.5h11l-4.25 5v4l-2.5 1.25V8.5z";
        public const string Pause = "M5 3v10 M11 3v10";
        public const string ArrowDown = "M8 3v9 M4 8.5l4 4 4-4";
        public const string Home = "M2.5 7.5 8 3l5.5 4.5V13h-11z";
        public const string Copy = "M5.5 5.5h8v8h-8z M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2";
        public const string Folder = "M1.75 4.25h4.5l1.5 1.5h6.5v7.5H1.75z";
        public const string Clipboard = "M3.5 3h9v11h-9z M6 3V2h4v1";
        public const string Tree = "M1.75 1.75h5.5v4h-5.5z M9 7h5.25v3H9z M9 12h5.25v3H9z M4.5 5.75V13.5H9 M4.5 8.5H9";
        public const string Warning = "M8 2 14.5 13.5h-13z M8 6.5v3.5 M8 11.75v0.5";
        public const string Check = "M3 8.5l3.25 3.25L13 5";
    }

    public static Control Icon(string data, double size = 14, IBrush? brush = null, double thickness = 1.5) => new Avalonia.Controls.Shapes.Path
    {
        Data = Geometry.Parse(data),
        Stroke = brush ?? Ui.Fg2,
        StrokeThickness = thickness,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock T(string text, string? classes = null, double? size = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (classes != null) t.Classes.AddRange(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (size != null) t.FontSize = size.Value;
        return t;
    }

    public static TextBlock Line(string text, string? classes = null)
    {
        var t = T(text, classes);
        t.TextWrapping = TextWrapping.NoWrap;
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        return t;
    }

    public static SelectableTextBlock Sel(string text, string? classes = null)
    {
        var t = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (classes != null) t.Classes.AddRange(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return t;
    }

    public static Button Btn(string text, Action onClick, string? classes = null, string? icon = null, string? tip = null)
    {
        object content = text;
        if (icon != null)
            content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(icon, 14, Ui.Fg), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } };
        var b = new Button { Content = content };
        if (classes != null) b.Classes.AddRange(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (tip != null) ToolTip.SetTip(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static Button IconBtn(string icon, string tip, Action onClick)
    {
        var b = new Button { Content = Icon(icon, 14, Ui.Fg2), Classes = { "icon" } };
        ToolTip.SetTip(b, tip);
        Avalonia.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static StackPanel Row(double spacing, params Control[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    public static WrapPanel Wrap(params Control[] items)
    {
        var p = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    public static StackPanel Col(double spacing, params Control[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Vertical, Spacing = spacing };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    public static Border Code(string text)
    {
        var b = new Border { Child = Sel(text, "mono") };
        b.Classes.Add("code");
        return b;
    }

    public static Grid Defs(IEnumerable<(string Key, string Value, string? Classes)> rows, double keyWidth = 132)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{keyWidth},*"), RowSpacing = 6, ColumnSpacing = 12 };
        int r = 0;
        foreach (var (k, v, cls) in rows)
        {
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var key = T(k, "secondary");
            key.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(key, r);
            var val = Sel(v, cls);
            Grid.SetRow(val, r);
            Grid.SetColumn(val, 1);
            g.Children.Add(key);
            g.Children.Add(val);
            r++;
        }
        return g;
    }

    public static StackPanel Section(string title, params Control[] content)
    {
        var p = Col(8, T(title, "section"));
        foreach (var c in content) p.Children.Add(c);
        return p;
    }

    public static Border Banner(IBrush tint, IBrush border, Control content) => new()
    {
        Background = tint,
        BorderBrush = border,
        BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(12, 8),
        Child = content,
    };

    public static Border Dot(IBrush brush, double size = 8) => new()
    {
        Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = brush, VerticalAlignment = VerticalAlignment.Center,
    };

    public static async Task CopyAsync(Visual anchor, string text)
    {
        var clipboard = TopLevel.GetTopLevel(anchor)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync(text);
    }

    public static async Task<string?> PasteTextAsync(Visual anchor)
    {
        var clipboard = TopLevel.GetTopLevel(anchor)?.Clipboard;
        return clipboard == null ? null : await clipboard.TryGetTextAsync();
    }

    public static MenuItem Item(string header, Action run, string? gesture = null, bool enabled = true)
    {
        var m = new MenuItem { Header = header, IsEnabled = enabled };
        if (gesture != null)
            m.InputGesture = Avalonia.Input.KeyGesture.Parse(gesture);
        m.Click += (_, _) => run();
        return m;
    }
}
