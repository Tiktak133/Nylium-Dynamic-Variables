using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DNVViewer.Core;
using DNVViewer.Model;

namespace DNVViewer.Views;

/// <summary>
/// Kreator warunków — odpowiednik .Where() bez pisania: pole, sposób porównania, wartość; warunki łączone w grupy
/// („wszystkie” = i, „co najmniej jeden” = lub, NIE odwraca grupę). Pod spodem podgląd tego samego jako kod C#.
/// Wspólny dla odebranych ramek i drzewa pliku — różnią się tylko listą pól.
/// </summary>
internal sealed class QueryBuilder : Border
{
    private static readonly string[] GroupModes = ["wszystkie warunki (I)", "co najmniej jeden warunek (LUB)"];

    private readonly IReadOnlyList<QueryField> _fields;
    private readonly string _subject;
    private readonly string _listName;
    private readonly string _var;
    private QueryNode _root = QueryNode.Group();

    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Ui.Fg2, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly SelectableTextBlock _preview = new() { TextWrapping = TextWrapping.Wrap, Classes = { "mono" }, FontSize = 12 };
    private readonly List<(QueryNode Node, QueryField Field, TextBlock Label, TextBox?[] Inputs)> _checks = [];
    private readonly DispatcherTimer _debounce;

    /// <summary> Warunki się zmieniły (pola tekstowe z opóźnieniem, reszta od razu) </summary>
    public event Action? Changed;
    public event Action? CloseRequested;

    /// <summary> Podpowiedzi ścieżek dla pola „Klucz ramki…” (np. klucze z ostatnich ramek) </summary>
    public Func<IReadOnlyList<string>>? KeySuggestions { get; set; }

    /// <summary> Miejsce na dodatkowe przyciski gospodarza (np. „Zapisz jako filtr widoku”) </summary>
    public StackPanel Actions { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

    /// <param name="subject">„ramki”, „elementy” — w zdaniu „Pokaż …, które spełniają”</param>
    /// <param name="listName">nazwa listy w podglądzie C# (np. ramki)</param>
    /// <param name="var">nazwa zmiennej w lambdzie (np. f)</param>
    public QueryBuilder(IReadOnlyList<QueryField> fields, string subject, string listName, string var)
    {
        _fields = fields;
        _subject = subject;
        _listName = listName;
        _var = var;
        Background = Ui.Surface;
        BorderBrush = Ui.Window;
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(14, 10, 14, 12);

        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Input, (_, _) => Flush());

        var title = new TextBlock { Text = "Warunki", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var close = Kit.IconBtn(Kit.Icons.Close, "Zamknij kreator (warunki zostają)", () => CloseRequested?.Invoke());
        var clear = Kit.Btn("Wyczyść", () => { _root = QueryNode.Group(); Rebuild(); Raise(); }, "sm quiet");
        var right = Kit.Row(6, Actions, clear, close);
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(right, Dock.Right);
        head.Children.Add(right);
        head.Children.Add(Kit.Row(12, title, _summary));

        var copy = Kit.IconBtn(Kit.Icons.Copy, "Kopiuj podgląd C#", () => _ = Kit.CopyAsync(this, _preview.Text ?? ""));
        var previewRow = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        previewRow.Children.Add(copy);
        var csLabel = Kit.T("C#", "secondary small");
        csLabel.Margin = new Thickness(0, 0, 10, 0);
        csLabel.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(csLabel, Dock.Left);
        previewRow.Children.Add(csLabel);
        previewRow.Children.Add(_preview);
        var previewHost = new Border { Child = previewRow, Background = Ui.Window, CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6, 4, 6), Margin = new Thickness(0, 10, 0, 0) };
        ToolTip.SetTip(previewHost, "To samo zapisane jak w C#, żeby było jasne, co dokładnie sprawdza filtr. Tekst porównywany bez rozróżniania wielkości liter.");

        var scroll = new ScrollViewer { Content = _body, MaxHeight = 300, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Child = new StackPanel { Children = { head, scroll, previewHost } };
        Rebuild();
    }

    public QueryNode Root
    {
        get => _root;
        set
        {
            _root = value ?? QueryNode.Group();
            if (!_root.IsGroup)
                _root = new QueryNode { IsGroup = true, Children = [_root] };
            Rebuild();
        }
    }

    /// <summary> Liczba kompletnych warunków (do etykiety przycisku) </summary>
    public int ActiveCount => Analyze().Active;

    public void AddCondition(QueryNode condition)
    {
        _root.Children.Add(condition);
        Rebuild();
        Raise();
    }

    // ── Zmiany ────────────────────────────────────────────────────────────────────────

    private void Raise()
    {
        _debounce.Stop();
        RefreshStatus();
        Changed?.Invoke();
    }

    private void RaiseLater()
    {
        RefreshStatus();
        _debounce.Stop();
        _debounce.Start();
    }

    private void Flush()
    {
        _debounce.Stop();
        Changed?.Invoke();
    }

    private CompiledQuery<object> Analyze() => Query.Compile<object>(_root, _fields, (_, _) => _ => true);

    private void RefreshStatus()
    {
        var a = Analyze();
        var parts = new List<string>();
        if (a.Active == 0 && a.Incomplete == 0 && a.Errors.Count == 0)
            parts.Add("brak — pokazuję wszystko");
        else
        {
            parts.Add(a.Active == 0 ? "żaden warunek nie działa" : Query.Describe(a.Active) + " " + Ui.Plural(a.Active, "działa", "działają", "działa"));
            if (a.Incomplete > 0)
                parts.Add($"{a.Incomplete} {Ui.Plural(a.Incomplete, "niedokończony", "niedokończone", "niedokończonych")} (pomijam)");
            if (a.Errors.Count > 0)
                parts.Add($"{a.Errors.Count} z błędem (pomijam)");
        }
        _summary.Text = string.Join(" · ", parts);
        _preview.Text = Query.Preview(_root, _fields, _listName, _var);

        foreach (var (node, field, label, inputs) in _checks)
        {
            string? problem = Query.Validate(node, field);
            bool error = !string.IsNullOrEmpty(problem);
            label.Text = error ? problem : "";
            label.IsVisible = error;
            foreach (var input in inputs)
                if (input != null)
                    input.Classes.Set("error", error);
        }
    }

    // ── Budowanie interfejsu z drzewa warunków ────────────────────────────────────────

    private void Rebuild()
    {
        _checks.Clear();
        _body.Children.Clear();
        _body.Children.Add(BuildGroup(_root, null));
        RefreshStatus();
    }

    private Control BuildGroup(QueryNode group, QueryNode? parent)
    {
        var panel = new StackPanel { Spacing = 6 };

        var mode = new ComboBox { ItemsSource = GroupModes, SelectedIndex = group.Any ? 1 : 0, MinWidth = 250 };
        mode.SelectionChanged += (_, _) =>
        {
            bool any = mode.SelectedIndex == 1;
            if (group.Any == any) return;
            group.Any = any;
            Raise();
        };
        var not = new ToggleButton { Content = "NIE", IsChecked = group.Not, Classes = { "chip" } };
        ToolTip.SetTip(not, "Odwróć: pokaż to, co tej grupy NIE spełnia");
        not.Click += (_, _) => { group.Not = not.IsChecked == true; Raise(); };

        var header = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Orientation = Orientation.Horizontal };
        if (parent == null)
        {
            header.Children.Add(Kit.T($"Pokaż {_subject}, które spełniają"));
            header.Children.Add(mode);
            header.Children.Add(not);
        }
        else
        {
            header.Children.Add(Kit.T("Grupa:", "secondary"));
            header.Children.Add(mode);
            header.Children.Add(not);
            header.Children.Add(Kit.IconBtn(Kit.Icons.Close, "Usuń grupę", () => { parent.Children.Remove(group); Rebuild(); Raise(); }));
        }
        panel.Children.Add(header);

        if (group.Children.Count == 0 && parent == null)
            panel.Children.Add(Kit.T("Nie ma jeszcze warunków. Dodaj pierwszy: wybierz pole, sposób porównania i wpisz wartość — bez żadnej składni.", "secondary small"));

        foreach (var child in group.Children)
            panel.Children.Add(child.IsGroup ? Nested(BuildGroup(child, group)) : BuildCondition(child, group));

        var addCondition = new Button { Content = "+ Warunek", Classes = { "sm", "quiet" } };
        addCondition.Click += (_, _) =>
        {
            group.Children.Add(NewCondition());
            Rebuild();
            Raise();
        };
        var buttons = Kit.Row(6, addCondition);
        if (parent == null || Depth(group) < 3)
        {
            var addGroup = new Button { Content = "+ Grupa warunków", Classes = { "sm", "quiet" } };
            ToolTip.SetTip(addGroup, "Grupa łączy kilka warunków inaczej niż reszta, np. (kanał = A LUB kanał = B) I rozmiar > 8 kb");
            addGroup.Click += (_, _) =>
            {
                var g = QueryNode.Group(any: !group.Any);
                g.Children.Add(NewCondition());
                group.Children.Add(g);
                Rebuild();
                Raise();
            };
            buttons.Children.Add(addGroup);
        }
        panel.Children.Add(buttons);
        return panel;
    }

    private int Depth(QueryNode target)
    {
        int Find(QueryNode n, int d)
        {
            if (ReferenceEquals(n, target)) return d;
            foreach (var c in n.Children)
            {
                int r = Find(c, d + 1);
                if (r >= 0) return r;
            }
            return -1;
        }
        return Find(_root, 0);
    }

    private static Control Nested(Control content) => new Border
    {
        BorderBrush = Ui.Divider,
        BorderThickness = new Thickness(2, 0, 0, 0),
        Padding = new Thickness(12, 4, 0, 4),
        Margin = new Thickness(4, 0, 0, 0),
        Child = content,
    };

    private QueryNode NewCondition()
    {
        var f = _fields[0];
        var c = QueryNode.Condition(f.Id, Query.OpsFor(f.Kind)[0].Id);
        if (f.Kind == FieldKind.Choice && f.Choices is { Length: > 0 } choices)
            c.Value = choices[0];
        return c;
    }

    private Control BuildCondition(QueryNode c, QueryNode parent)
    {
        var field = _fields.FirstOrDefault(f => f.Id == c.Field) ?? _fields[0];
        if (c.Field != field.Id) c.Field = field.Id;
        var ops = Query.OpsFor(field.Kind);
        if (!ops.Any(o => o.Id == c.Op)) c.Op = ops[0].Id;

        var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Orientation = Orientation.Horizontal };

        var fieldBox = new ComboBox { ItemsSource = _fields.Select(f => f.Label).ToList(), SelectedIndex = IndexOf(field), Width = 190 };
        Avalonia.Automation.AutomationProperties.SetName(fieldBox, "Pole");
        fieldBox.SelectionChanged += (_, _) =>
        {
            if (fieldBox.SelectedIndex < 0) return;
            var nf = _fields[fieldBox.SelectedIndex];
            if (nf.Id == c.Field) return;
            var oldKind = field.Kind;
            c.Field = nf.Id;
            var nops = Query.OpsFor(nf.Kind);
            if (!nops.Any(o => o.Id == c.Op)) c.Op = nops[0].Id;
            if (nf.Kind != oldKind || nf.Kind == FieldKind.Choice)
            {
                c.Value = nf.Kind == FieldKind.Choice && nf.Choices is { Length: > 0 } ch ? ch[0] : "";
                c.Value2 = "";
            }
            Rebuild();
            Raise();
        };
        row.Children.Add(fieldBox);

        TextBox? pathBox = null;
        if (field.Kind == FieldKind.Key)
        {
            pathBox = new TextBox { Text = c.Path, PlaceholderText = "ścieżka, np. control/com", Width = 200, Classes = { "mono" } };
            Avalonia.Automation.AutomationProperties.SetName(pathBox, "Ścieżka klucza");
            ToolTip.SetTip(pathBox, "Ścieżka klucza w ramce (bez main/). Wystarczy jej koniec: „com” znajdzie też control/com.");
            pathBox.TextChanged += (_, _) => { c.Path = pathBox.Text ?? ""; RaiseLater(); };
            pathBox.KeyDown += OnEnter;
            if (KeySuggestions != null)
            {
                var pick = new Button { Content = Kit.Icon(Kit.Icons.ChevronDown, 10, Ui.Fg2), Classes = { "tabx" }, Margin = new Thickness(0, 0, 2, 0) };
                ToolTip.SetTip(pick, "Klucze z odebranych ramek");
                pick.Click += (_, _) => ShowKeyMenu(pick, pathBox);
                pathBox.InnerRightContent = pick;
            }
            row.Children.Add(pathBox);
        }

        var opBox = new ComboBox { ItemsSource = ops.Select(o => o.Label).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(ops, o => o.Id == c.Op)), Width = 190 };
        Avalonia.Automation.AutomationProperties.SetName(opBox, "Porównanie");
        opBox.SelectionChanged += (_, _) =>
        {
            if (opBox.SelectedIndex < 0) return;
            string op = ops[opBox.SelectedIndex].Id;
            if (op == c.Op) return;
            bool relayout = Query.NeedsValue(op) != Query.NeedsValue(c.Op) || Query.NeedsSecondValue(op) != Query.NeedsSecondValue(c.Op);
            c.Op = op;
            if (relayout) Rebuild();
            Raise();
        };
        row.Children.Add(opBox);

        var inputs = new List<TextBox?> { pathBox };
        if (Query.NeedsValue(c.Op))
        {
            if (field.Kind == FieldKind.Choice && field.Choices != null)
            {
                var choice = new ComboBox { ItemsSource = field.Choices, SelectedIndex = Array.IndexOf(field.Choices, c.Value), MinWidth = 160 };
                Avalonia.Automation.AutomationProperties.SetName(choice, "Wartość");
                choice.SelectionChanged += (_, _) =>
                {
                    if (choice.SelectedIndex < 0) return;
                    c.Value = field.Choices[choice.SelectedIndex];
                    Raise();
                };
                row.Children.Add(choice);
            }
            else
            {
                var a = ValueBox(c.Value, field, v => c.Value = v);
                inputs.Add(a);
                row.Children.Add(a);
                if (Query.NeedsSecondValue(c.Op))
                {
                    row.Children.Add(Kit.T("i", "secondary"));
                    var b = ValueBox(c.Value2, field, v => c.Value2 = v);
                    inputs.Add(b);
                    row.Children.Add(b);
                }
            }
        }

        row.Children.Add(Kit.IconBtn(Kit.Icons.Close, "Usuń warunek", () => { parent.Children.Remove(c); Rebuild(); Raise(); }));

        var error = new TextBlock { FontSize = 12, Foreground = Ui.Orange, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        _checks.Add((c, field, error, inputs.ToArray()));
        return new StackPanel { Spacing = 2, Children = { row, error } };
    }

    private TextBox ValueBox(string text, QueryField field, Action<string> set)
    {
        var box = new TextBox { Text = text, PlaceholderText = field.Placeholder, Width = 200 };
        if (field.Kind is FieldKind.Value or FieldKind.Key or FieldKind.AnyValue)
            box.Classes.Add("mono");
        Avalonia.Automation.AutomationProperties.SetName(box, "Wartość");
        box.TextChanged += (_, _) => { set(box.Text ?? ""); RaiseLater(); };
        box.KeyDown += OnEnter;
        return box;
    }

    private void OnEnter(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Flush();
        e.Handled = true;
    }

    private int IndexOf(QueryField f)
    {
        for (int i = 0; i < _fields.Count; i++)
            if (_fields[i].Id == f.Id) return i;
        return 0;
    }

    private void ShowKeyMenu(Control anchor, TextBox target)
    {
        var all = KeySuggestions?.Invoke() ?? [];
        string typed = target.Text?.Trim() ?? "";
        var list = all.Where(p => typed.Length == 0 || p.Contains(typed, StringComparison.OrdinalIgnoreCase)).Take(40).ToList();
        if (list.Count == 0 && typed.Length > 0)
            list = all.Take(40).ToList();
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        if (list.Count == 0)
            flyout.Items.Add(new MenuItem { Header = "Brak odebranych ramek z kluczami", IsEnabled = false });
        foreach (string p in list)
        {
            string path = p;
            flyout.Items.Add(Kit.Item(path, () => { target.Text = path; target.CaretIndex = path.Length; Flush(); }));
        }
        flyout.ShowAt(anchor);
    }
}
