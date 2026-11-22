using AdvancedDNV;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DNVViewer.Controls;
using DNVViewer.Core;
using DNVViewer.Model;

namespace DNVViewer.Views;

/// <summary> Plik .dnv albo ramka: drzewo (wirtualizowane) + inspektor + pasek stanu </summary>
internal sealed class FileView : Grid, ITabView
{
    private enum Pane { Value, Bytes, File }
    private enum FormMode { None, AddValue, AddContainer, Rename }

    private readonly MainWindow _win;
    private readonly TabInfo _tab;
    private TreeDocument _doc;
    private FileDocument? File => _doc as FileDocument;

    private readonly TreeGrid _tree = new();
    private readonly QueryBuilder _builder = new(TreeQuery.Fields, "elementy", "elementy", "x") { IsVisible = false };
    private readonly Button _whereButton = new();
    private readonly WrapPanel _crumbs = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _search = new() { PlaceholderText = "Szukaj w kluczach i wartościach", Width = 280 };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _banners = new();
    private readonly ToggleButton _segValue = new() { Content = "Wartość", Classes = { "seg" } };
    private readonly ToggleButton _segBytes = new() { Content = "Bajty", Classes = { "seg" } };
    private readonly ToggleButton _segFile = new() { Content = "Plik i metadane", Classes = { "seg" } };
    private readonly StackPanel _inspector = new() { Spacing = 18, Margin = new Thickness(16, 14, 16, 24) };
    private readonly StackPanel _status = new() { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center };

    private Pane _pane = Pane.Value;
    private FormMode _form;
    private TreeNode? _formTarget;
    private DispatcherTimer? _searchDebounce;
    private bool _externalChangePending;

    // Dla testów interfejsu (zrzuty ekranu, pomiar rysowania)
    internal TreeGrid Tree => _tree;
    internal QueryBuilder Builder => _builder;
    internal TreeDocument Document => _doc;
    internal void ShowPane(int pane) => SetPane((Pane)pane);

    public FileView(MainWindow win, TreeDocument doc, TabInfo tab)
    {
        _win = win;
        _doc = doc;
        _tab = tab;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,26");

        // Pasek narzędzi
        var searchIcon = Kit.Icon(Kit.Icons.Search, 14, Ui.Fg2);
        searchIcon.Margin = new Thickness(0, 0, 6, 0);
        _search.InnerLeftContent = searchIcon;
        _search.InnerRightContent = new TextBlock { Text = "Ctrl+F", FontSize = 11, Foreground = Ui.Fg2, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(_search, "Szukaj w kluczach i wartościach");
        var toolbar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_actions, Dock.Right);
        DockPanel.SetDock(_whereButton, Dock.Right);
        DockPanel.SetDock(_search, Dock.Right);
        _search.Margin = new Thickness(8, 0, 6, 0);
        _whereButton.Margin = new Thickness(0, 0, 8, 0);
        ToolTip.SetTip(_whereButton, "Kreator warunków — jak .Where() w C#: np. typ = Int32 i wartość > 100 (Ctrl+Shift+F)");
        _whereButton.Click += (_, _) => ShowBuilder(!_builder.IsVisible);
        toolbar.Children.Add(_actions);
        toolbar.Children.Add(_whereButton);
        toolbar.Children.Add(_search);
        toolbar.Children.Add(_crumbs);
        var toolbarHost = new Border { Background = Ui.Surface, Padding = new Thickness(10, 7), Child = toolbar };
        Children.Add(toolbarHost);

        _builder.Changed += () => { UpdateWhereButton(); _ = RunSearchAsync(); };
        _builder.CloseRequested += () => ShowBuilder(false);
        Grid.SetRow(_builder, 1);
        Children.Add(_builder);
        UpdateWhereButton();

        Grid.SetRow(_banners, 2);
        Children.Add(_banners);

        // Drzewo | rozdzielacz | inspektor
        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,380") };
        split.ColumnDefinitions[2].MinWidth = 300;
        split.ColumnDefinitions[0].MinWidth = 360;
        split.Children.Add(_tree);
        var splitter = new GridSplitter { Background = Ui.Window, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        split.Children.Add(splitter);

        var segRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(10, 6, 10, 0), Children = { _segValue, _segBytes, _segFile } };
        var inspectorScroll = new ScrollViewer { Content = _inspector, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var inspectorDock = new DockPanel();
        var segHost = new Border { Child = segRow, BorderBrush = Ui.Window, BorderThickness = new Thickness(0, 0, 0, 1) };
        DockPanel.SetDock(segHost, Dock.Top);
        inspectorDock.Children.Add(segHost);
        inspectorDock.Children.Add(inspectorScroll);
        var inspectorHost = new Border { Background = Ui.Surface, Child = inspectorDock };
        Grid.SetColumn(inspectorHost, 2);
        split.Children.Add(inspectorHost);
        Grid.SetRow(split, 3);
        Children.Add(split);

        var statusHost = new Border { BorderBrush = Ui.Surface, BorderThickness = new Thickness(0, 1, 0, 0), Child = _status };
        Grid.SetRow(statusHost, 4);
        Children.Add(statusHost);

        _segValue.Click += (_, _) => SetPane(Pane.Value);
        _segBytes.Click += (_, _) => SetPane(Pane.Bytes);
        _segFile.Click += (_, _) => SetPane(Pane.File);

        _tree.SelectionChanged += _ => { CloseForm(); UpdateSelectionUi(); };
        _tree.ToggleRequested += Toggle;
        _tree.RowActivated += i =>
        {
            var n = _tree.SelectedNode;
            if (n == null) return;
            if (n.IsContainer && _doc.SearchRows == null) Toggle(n);
            else if (!n.IsContainer && _doc.IsEditable) StartEdit();
        };
        _tree.RowContextRequested += ShowContextMenu;
        _tree.KeyDown += OnTreeKey;
        _tree.LayoutKey = "drzewo";
        _tree.SortRequested += OnSortRequested;
        _tree.HeaderContextRequested += ShowHeaderMenu;
        _search.TextChanged += (_, _) => QueueSearch();
        _search.KeyDown += (_, e) => { if (e.Key == Key.Escape) { _search.Text = ""; _tree.Focus(); e.Handled = true; } };

        AttachDocument();
    }

    private void AttachDocument()
    {
        if (_tree.SortKey != null)
            _doc.SetSort(_tree.SortKey, _tree.SortDescending);
        _tree.Document = _doc;
        _doc.SizesComputed += () => { _tree.InvalidateVisual(); UpdateStatus(); if (_pane == Pane.File) BuildInspector(); };
        if (File is { } f)
        {
            f.Changed += () => { _tree.RowsChanged(); UpdateStatus(); _win.RefreshTabStrip(); };
            f.ExternalChange += () => { _externalChangePending = true; BuildBanners(); };
        }
        _segFile.Content = File != null ? "Plik i metadane" : "Ramka";
        BuildActions();
        BuildBanners();
        _tree.Select(Math.Min(1, _tree.RowCount - 1));
        UpdateSelectionUi();
        UpdateStatus();
    }

    // ── ITabView ──────────────────────────────────────────────────────────────────────

    public void Activated() => Dispatcher.UIThread.Post(() => _tree.Focus(), DispatcherPriority.Input);

    public bool HandleShortcut(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool inText = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;
        if (ctrl && e.Key == Key.S && File is { ReadOnly: false }) { _ = SaveAsync(); return true; }
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.F) { ShowBuilder(!_builder.IsVisible); return true; }
        if (ctrl && e.Key == Key.F) { _search.Focus(); _search.SelectAll(); return true; }
        if (ctrl && e.Key == Key.Z && !inText && File is { IsDirty: true }) { Undo(); return true; }
        return false;
    }

    public async Task<bool> CanCloseAsync()
    {
        if (File is not { IsDirty: true } f)
            return true;
        int choice = await Dialogs.ChooseAsync(_win, "Zapisać zmiany w " + f.Title + "?",
            $"{f.Journal.Count} {Ui.Plural(f.Journal.Count, "niezapisana zmiana", "niezapisane zmiany", "niezapisanych zmian")}. Bez zapisu przepadną.",
            "Zapisz", "Nie zapisuj", "Anuluj");
        if (choice == 0)
            return await SaveAsync();
        return choice == 1;
    }

    public void Closed()
    {
        if (File is { } f)
            f.Dispose();
    }

    // ── Pasek narzędzi, paski informacyjne, pasek stanu ───────────────────────────────

    private void BuildActions()
    {
        _actions.Children.Clear();
        if (_doc.IsEditable)
        {
            _actions.Children.Add(Kit.Btn("Dodaj wartość", () => OpenForm(FormMode.AddValue, _tree.SelectedNode ?? _doc.RootNode), "quiet", Kit.Icons.Plus, "Dodaj wartość (Ins)"));
            _actions.Children.Add(Kit.Btn("Cofnij", Undo, "quiet", Kit.Icons.Undo, "Cofnij ostatnią zmianę (Ctrl+Z)"));
        }
        if (File is { } f && System.IO.File.Exists(f.FilePath + ".bak"))
            _actions.Children.Add(Kit.Btn("Porównaj z .bak", () => _ = CompareWithAsync(f.FilePath + ".bak", "kopia .bak", "teraz"), "quiet", Kit.Icons.Compare));

        var export = Kit.Btn("Eksportuj", () => { }, "quiet", Kit.Icons.Export);
        export.Flyout = new MenuFlyout
        {
            Items =
            {
                Kit.Item("Kopiuj całość jako JSON", () => _ = Kit.CopyAsync(this, JsonExport.ToJson(_doc.Root))),
                Kit.Item("Zapisz jako JSON…", () => _ = SaveJsonAsync(_doc.Root)),
                Kit.Item("Kopiuj całość jako ramkę Base64", () => _ = Kit.CopyAsync(this, Convert.ToBase64String(_doc.Root.ExtractToFrame().SendToByte()))),
            },
        };
        if (File != null)
            ((MenuFlyout)export.Flyout).Items.Add(Kit.Item("Zapisz kopię jako .dnv…", () => _ = SaveCopyAsync()));
        _actions.Children.Add(export);

        if (File is { ReadOnly: false })
        {
            var save = Kit.Btn("Zapisz", () => _ = SaveAsync(), "primary", tip: "Zapisz (Ctrl+S)");
            _actions.Children.Add(save);
        }
    }

    private void BuildBanners()
    {
        _banners.Children.Clear();
        if (File is { ReadOnly: true } f)
        {
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            text.Inlines!.Add(new Avalonia.Controls.Documents.Run("Tylko do odczytu. ") { Foreground = Ui.Orange, FontWeight = FontWeight.SemiBold });
            text.Inlines.Add(new Avalonia.Controls.Documents.Run(f.ReadOnlyReason + " Przeglądanie, wyszukiwanie, kopiowanie i eksport działają normalnie."));
            var row = new DockPanel();
            var buttons = Kit.Row(8);
            if (f.ReadOnlyReason?.Contains("atrybut") == true)
                buttons.Children.Add(Kit.Btn("Zdejmij atrybut i otwórz ponownie", () => _ = RemoveReadOnlyAttributeAsync(f)));
            buttons.Children.Add(Kit.Btn("Zapisz kopię jako…", () => _ = SaveCopyAsync()));
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(Kit.Row(10, Kit.Icon(Kit.Icons.Lock, 16, Ui.Orange), text));
            _banners.Children.Add(Kit.Banner(Ui.B("#12FF7800"), Ui.B("#4DFF7800"), row));
        }
        if (_externalChangePending && File is { } file)
        {
            var row = new DockPanel();
            var buttons = Kit.Row(8,
                Kit.Btn("Wczytaj ponownie", () => _ = ReloadAsync()),
                Kit.Btn("Pokaż różnice", () => _ = CompareWithAsync(file.FilePath, "w programie", "na dysku", diskIsAfter: true)),
                Kit.Btn("Ignoruj", () => { file.AcknowledgeDiskVersion(); _externalChangePending = false; BuildBanners(); }, "quiet"));
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            string extra = file.IsDirty ? " Masz niezapisane zmiany — wczytanie ich nie zachowa." : "";
            row.Children.Add(Kit.Row(10, Kit.Icon(Kit.Icons.Warning, 16, Ui.Blue), Kit.T("Plik zmienił się na dysku (zapisał go inny program)." + extra)));
            _banners.Children.Add(Kit.Banner(Ui.B("#145AB7EF"), Ui.B("#4D5AB7EF"), row));
        }
    }

    private void UpdateStatus()
    {
        _status.Children.Clear();
        if (File is { } f)
        {
            _status.Children.Add(Kit.Row(6, Kit.Dot(f.ReadOnly ? Ui.Orange : Ui.Green, 7), Kit.Line(f.ReadOnly ? "Tylko do odczytu" : "Pełny dostęp")));
        }
        else
            _status.Children.Add(Kit.Line("Ramka · tylko do odczytu", "secondary small"));

        if (_doc.SizesReady)
            _status.Children.Add(Kit.Line($"{Ui.N(_doc.TotalValues)} {Ui.Plural(_doc.TotalValues, "wartość", "wartości", "wartości")} · {Ui.N(_doc.TotalContainers)} {Ui.Plural(_doc.TotalContainers, "kontener", "kontenery", "kontenerów")}", "secondary small"));
        if (File is { } file)
        {
            _status.Children.Add(Kit.Line("plik " + Ui.Size(file.FileSize), "secondary small"));
            _status.Children.Add(Kit.Line($"wczytano w {file.LoadTime.TotalMilliseconds:0} ms", "secondary small"));
        }
        else
            _status.Children.Add(Kit.Line("dane " + Ui.Size(_doc.TotalSize), "secondary small"));

        if (_doc.SearchRows != null)
            _status.Children.Add(Kit.Line($"{Ui.N(_doc.SearchMatches)} {Ui.Plural(_doc.SearchMatches, "trafienie", "trafienia", "trafień")}{(_doc.WhereActive ? " (z warunkami)" : "")}{(_doc.SearchTruncated ? " (pokazano pierwsze)" : "")}", "blue small"));
        if (_doc.SortKey != null)
            _status.Children.Add(Kit.Line("sortowanie: " + SortName(_doc.SortKey) + (_doc.SortDescending ? " ↓" : " ↑"), "secondary small"));

        if (File is { } fd)
        {
            if (fd.IsDirty)
            {
                var changes = new Button { Content = $"{fd.Journal.Count} {Ui.Plural(fd.Journal.Count, "niezapisana zmiana", "niezapisane zmiany", "niezapisanych zmian")} — pokaż", Classes = { "link" } };
                changes.Flyout = new Flyout { Content = BuildJournal(fd), Placement = PlacementMode.TopEdgeAlignedRight };
                _status.Children.Add(changes);
            }
            else if (fd.SavedAt is { } at)
                _status.Children.Add(Kit.Line("zapisano o " + at.ToString("HH:mm:ss"), "secondary small"));
            if (fd.Encrypted)
                _status.Children.Add(Kit.Line("AES-256 · " + LevelName(fd.Dnv.Meta.encryptionLevel), "secondary small"));
        }
    }

    private Control BuildJournal(FileDocument f)
    {
        var list = new StackPanel { Spacing = 2 };
        for (int i = f.Journal.Count - 1; i >= 0; i--)
        {
            var e = f.Journal[i];
            var item = new Grid { ColumnDefinitions = new ColumnDefinitions("78,*"), RowDefinitions = new RowDefinitions("Auto,Auto") };
            var kind = Kit.Line(e.KindText, e.Kind switch { ChangeKind.Removed => "orange", ChangeKind.Added => "blue", _ => "" });
            kind.FontWeight = FontWeight.SemiBold;
            item.Children.Add(kind);
            var path = Kit.Line(e.Path, "mono");
            Grid.SetColumn(path, 1);
            item.Children.Add(path);
            var detail = Kit.Line(e.Detail, "mono secondary");
            Grid.SetColumn(detail, 1);
            Grid.SetRow(detail, 1);
            item.Children.Add(detail);
            var button = new Button { Content = item, Classes = { "quiet" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            string p = e.Path;
            bool isValue = e.Kind != ChangeKind.Renamed;
            button.Click += (_, _) => RevealPath(p);
            list.Children.Add(button);
        }
        return Kit.Col(10,
            Kit.Row(8, Kit.T("Niezapisane zmiany", "h3"), Kit.T("najnowsze na górze", "secondary small")),
            new ScrollViewer { Content = list, MaxHeight = 360, Width = 520 },
            new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { Kit.Btn("Odrzuć wszystkie", DiscardAll, "quiet danger"), Kit.Btn("Cofnij ostatnią", Undo, "quiet"), Kit.Btn("Zapisz plik", () => _ = SaveAsync(), "primary") },
            });
    }

    private static string LevelName(int level) => level switch { 1 => "Fast", 2 => "Optimal", 3 => "Best", _ => level.ToString() };

    // ── Zaznaczenie, ścieżka, inspektor ──────────────────────────────────────────────

    private void UpdateSelectionUi()
    {
        var n = _tree.SelectedNode;
        _crumbs.Children.Clear();
        if (n != null)
        {
            var parts = n.PathParts();
            for (int i = 0; i < parts.Count; i++)
            {
                int upTo = i;
                var b = new Button { Content = parts[i], Classes = { "link" }, FontFamily = Ui.MonoFamily, Foreground = i == parts.Count - 1 ? Ui.Fg : Ui.Fg2 };
                b.Click += (_, _) => RevealPath(string.Join("/", parts.Take(upTo + 1)), isValue: false);
                _crumbs.Children.Add(b);
                if (i < parts.Count - 1)
                    _crumbs.Children.Add(new TextBlock { Text = "/", Foreground = Ui.Fg3, VerticalAlignment = VerticalAlignment.Center });
            }
        }
        _segValue.Content = n is { IsContainer: true } ? "Kontener" : "Wartość";
        BuildInspector();
    }

    private void SetPane(Pane pane)
    {
        _pane = pane;
        if (pane != Pane.Value)
            CloseForm(rebuild: false);
        BuildInspector();
    }

    private void BuildInspector()
    {
        _segValue.IsChecked = _pane == Pane.Value;
        _segBytes.IsChecked = _pane == Pane.Bytes;
        _segFile.IsChecked = _pane == Pane.File;
        _inspector.Children.Clear();
        if (_form != FormMode.None)
        {
            BuildForm();
            return;
        }
        var n = _tree.SelectedNode;
        switch (_pane)
        {
            case Pane.Value when n != null: BuildValuePane(n); break;
            case Pane.Bytes when n != null: BuildBytesPane(n); break;
            case Pane.File: BuildFilePane(); break;
        }
    }

    private void BuildValuePane(TreeNode n)
    {
        var parts = n.PathParts();
        _inspector.Children.Add(Kit.Col(2, Kit.Sel(n.Name, "h2 mono"), Kit.T(n.IsContainer ? "Kontener · " + _doc.DisplayOf(n) : TypeLine(n), "secondary")));

        if (!n.IsContainer && n.Value != null && ValueFormat.TryRaw(n.Value, out var code, out var bytes))
        {
            byte[] data = bytes.ToArray();
            bool secret = _doc.IsSecret(n);
            if (_doc.IsEditable)
                _inspector.Children.Add(BuildEditor(n, code, data));
            else
            {
                string text = secret ? "•••••••• ukryte" : ValueFormat.EditText(code, data) ?? ValueFormat.Display(code, data, 2000);
                _inspector.Children.Add(Kit.Section("Wartość", Kit.Code(text.Length > 20000 ? text[..20000] + " …" : text),
                    Kit.T(File != null ? "Edycja wyłączona — plik otwarto tylko do odczytu." : "Ramki są tylko do odczytu. Żeby coś zmienić, zapisz ją jako plik.", "secondary small")));
            }

            var rows = new List<(string, string, string?)>
            {
                ("Typ", ValueFormat.TypeName(code) + $"  (kod {(int)code})", null),
                ("Rozmiar danych", Ui.N(data.Length) + " B", null),
            };
            if (code == DNVType.String)
                rows.Add(("Długość", Ui.N(System.Text.Encoding.UTF8.GetCharCount(data)) + " znaków", null));
            if (code == DNVType.DateTime)
            {
                var dt = new DateTime(BitConverter.ToInt64(data));
                rows.Add(("Jako UTC → lokalnie", ValueFormat.FormatDate(DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime()), "mono"));
                rows.Add(("Ticks", dt.Ticks.ToString(), "mono"));
            }
            string? detected = code == DNVType.ByteArray && !secret ? ValueFormat.Detect(data) : null;
            if (detected != null)
                rows.Add(("Rozpoznano", detected, null));
            _inspector.Children.Add(Kit.Section("Szczegóły", Kit.Defs(rows)));
            if (code == DNVType.ByteArray && ValueFormat.TryParseFrame(data, out _, out _))
                _inspector.Children.Add(Kit.Btn("Otwórz zawartość jako ramkę w nowej karcie", () => _win.OpenFrame(new DNVFrame(data.ToArray()), n.Name + " (ramka)", n.Path)));
        }
        else if (n.IsContainer)
        {
            var (v, c) = TreeDocument.DirectCounts(n.Container!);
            long size = _doc.SizeOf(n);
            var rows = new List<(string, string, string?)> { ("Zawiera", TreeDocument.Summary(v, c), null) };
            if (size >= 0 && _doc.TotalSize > 0)
                rows.Add(("Rozmiar", Ui.Size(size) + $"  ({100.0 * size / _doc.TotalSize:0.0}% danych)", null));
            _inspector.Children.Add(Kit.Section("Szczegóły", Kit.Defs(rows)));
            var buttons = Kit.Wrap();
            if (_doc.IsEditable)
            {
                buttons.Children.Add(Kit.Btn("Dodaj wartość", () => OpenForm(FormMode.AddValue, n), icon: Kit.Icons.Plus));
                buttons.Children.Add(Kit.Btn("Dodaj kontener", () => OpenForm(FormMode.AddContainer, n), "quiet"));
            }
            buttons.Children.Add(Kit.Btn("Otwórz jako ramkę", () => _win.OpenFrame(n.Container!.ExtractToFrame(), n.Name + " (ramka)", n.Path), "quiet"));
            _inspector.Children.Add(buttons);
        }

        _inspector.Children.Add(CopyBlock("Ścieżka", n.Path));
        _inspector.Children.Add(CopyBlock("Odczyt w C#", ValueFormat.CSharp(_doc.RootExpression, parts, !n.IsContainer, n.IsContainer ? DNVType.None : _doc.CodeOf(n))));
        _inspector.Children.Add(Kit.T("Prawy przycisk na wierszu (albo klawisz Menu) otwiera wszystkie akcje: edycję, dodawanie, duplikowanie, usuwanie, kopiowanie.", "secondary small"));
    }

    private string TypeLine(TreeNode n)
    {
        var code = _doc.CodeOf(n);
        return ValueFormat.TypeName(code) + " · " + Ui.Size(_doc.SizeOf(n));
    }

    private Control CopyBlock(string title, string text)
    {
        var copied = Kit.T("Skopiowano", "green small");
        copied.IsVisible = false;
        var copy = Kit.IconBtn(Kit.Icons.Copy, "Kopiuj", async () =>
        {
            await Kit.CopyAsync(this, text);
            copied.IsVisible = true;
            DispatcherTimer.RunOnce(() => copied.IsVisible = false, TimeSpan.FromSeconds(1.4));
        });
        var row = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        copy.Margin = new Thickness(6, 0, 0, 0);
        copy.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(copy);
        row.Children.Add(Kit.Code(text));
        var header = new DockPanel();
        DockPanel.SetDock(copied, Dock.Right);
        header.Children.Add(copied);
        header.Children.Add(Kit.T(title, "section"));
        return Kit.Col(8, header, row);
    }

    // ── Edycja wartości ───────────────────────────────────────────────────────────────

    private TextBox? _editor;

    private Control BuildEditor(TreeNode n, DNVType code, byte[] data)
    {
        string? text = ValueFormat.EditText(code, data);
        if (text == null)
            return Kit.Section("Wartość", Kit.T($"Wartość ma {Ui.Size(data.Length)} — za dużo na pole tekstowe. Bajty zobaczysz w widoku Bajty, a całość możesz wyeksportować.", "secondary"));

        string originalType = ValueFormat.TypeName(code);
        var type = new ComboBox { ItemsSource = ValueFormat.Types, SelectedItem = originalType, MinWidth = 140 };
        bool multiline = ValueFormat.IsMultiline(originalType) || text.Contains('\n');
        var box = _editor = new TextBox
        {
            Text = text,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MaxHeight = 220,
            Classes = { "mono" },
        };
        Avalonia.Automation.AutomationProperties.SetName(box, "Wartość");
        var error = Kit.T("", "orange small");
        error.IsVisible = false;
        var hint = Kit.T("", "secondary small");
        var apply = Kit.Btn("Zastosuj", () => { }, tip: multiline ? "Ctrl+Enter" : "Enter");
        var revert = Kit.Btn("Przywróć", () => { box.Text = text; type.SelectedItem = originalType; }, "quiet", tip: "Esc");

        void Validate()
        {
            string t = (string)type.SelectedItem!;
            bool ok = ValueFormat.TryParse(t, box.Text ?? "", out var value, out string err);
            error.Text = err;
            error.IsVisible = !ok;
            box.Classes.Set("error", !ok);
            bool changed = box.Text != text || t != originalType;
            apply.IsEnabled = ok && changed;
            hint.Text = !ok ? "" : !ValueFormat.WillBeStored(value)
                ? "Pusta wartość nie trafi do pliku — biblioteka pomija puste napisy i tablice."
                : t is "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Byte"
                    ? "Liczby całkowite biblioteka zapisuje w najmniejszym pasującym typie (np. 6144 jako Int16)."
                    : t is "Double" or "Decimal" ? "Liczbę, która mieści się dokładnie we float, biblioteka zapisze jako Single." : "";
            hint.IsVisible = hint.Text.Length > 0;
        }

        void Apply()
        {
            Validate();
            if (!apply.IsEnabled)
                return;
            ValueFormat.TryParse((string)type.SelectedItem!, box.Text ?? "", out var value, out _);
            try
            {
                var node = MainNode(n);
                File!.SetValue(node, value!);
                AfterEdit(node);
            }
            catch (Exception e)
            {
                error.Text = e.Message;
                error.IsVisible = true;
            }
        }

        apply.Click += (_, _) => Apply();
        box.TextChanged += (_, _) => Validate();
        type.SelectionChanged += (_, _) =>
        {
            bool ml = ValueFormat.IsMultiline((string)type.SelectedItem!);
            box.AcceptsReturn = ml;
            box.TextWrapping = ml ? TextWrapping.Wrap : TextWrapping.NoWrap;
            box.PlaceholderText = ValueFormat.Placeholder((string)type.SelectedItem!);
            Validate();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (!box.AcceptsReturn || e.KeyModifiers.HasFlag(KeyModifiers.Control))) { Apply(); e.Handled = true; }
            else if (e.Key == Key.Escape) { box.Text = text; type.SelectedItem = originalType; _tree.Focus(); e.Handled = true; }
        };
        Validate();

        var typeRow = new DockPanel();
        var typeLabel = Kit.T("Typ", "secondary small");
        typeLabel.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(typeLabel, Dock.Left);
        typeRow.Children.Add(typeLabel);
        typeRow.Children.Add(type);
        type.HorizontalAlignment = HorizontalAlignment.Left;

        return Kit.Col(8, Kit.T("Wartość", "section"), box, error, hint, typeRow, Kit.Row(8, apply, revert));
    }

    private void StartEdit()
    {
        _pane = Pane.Value;
        BuildInspector();
        Dispatcher.UIThread.Post(() => { _editor?.Focus(); _editor?.SelectAll(); }, DispatcherPriority.Input);
    }

    // ── Formularze: dodawanie i zmiana nazwy ─────────────────────────────────────────

    private void OpenForm(FormMode mode, TreeNode target)
    {
        if (!_doc.IsEditable)
            return;
        _form = mode;
        _formTarget = target;
        _pane = Pane.Value;
        BuildInspector();
    }

    private void CloseForm(bool rebuild = true)
    {
        if (_form == FormMode.None)
            return;
        _form = FormMode.None;
        _formTarget = null;
        if (rebuild)
            BuildInspector();
    }

    private void BuildForm()
    {
        var target = _formTarget!;
        bool rename = _form == FormMode.Rename;
        var container = rename ? target.Parent!.Container! : (target.IsContainer ? target.Container! : target.Parent!.Container!);
        string where = rename ? target.Parent!.Path : (target.IsContainer ? target.Path : target.Parent!.Path);
        bool isContainer = rename ? target.IsContainer : _form == FormMode.AddContainer;

        var name = new TextBox { Text = rename ? target.Name : "", Classes = { "mono" } };
        Avalonia.Automation.AutomationProperties.SetName(name, "Nazwa");
        var nameError = Kit.T("", "orange small");
        nameError.IsVisible = false;
        var type = new ComboBox { ItemsSource = ValueFormat.Types, SelectedItem = "String", MinWidth = 140 };
        var value = new TextBox { Classes = { "mono" }, PlaceholderText = ValueFormat.Placeholder("String"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 160 };
        Avalonia.Automation.AutomationProperties.SetName(value, "Wartość");
        var valueError = Kit.T("", "orange small");
        valueError.IsVisible = false;
        var hint = Kit.T("", "secondary small");
        var submit = Kit.Btn(rename ? "Zmień nazwę" : "Dodaj", () => { }, "primary");

        bool Validate(bool show)
        {
            string? ne = FileDocument.NameError(name.Text ?? "", container, isContainer, rename ? target.Name : null);
            nameError.Text = ne ?? "";
            nameError.IsVisible = show && ne != null && (name.Text?.Length > 0);
            bool ok = ne == null && !(rename && name.Text == target.Name);
            if (!rename && !isContainer)
            {
                bool valid = ValueFormat.TryParse((string)type.SelectedItem!, value.Text ?? "", out var parsed, out string ve);
                valueError.Text = ve;
                valueError.IsVisible = show && !valid && (value.Text?.Length > 0);
                hint.Text = valid && !ValueFormat.WillBeStored(parsed) ? "Pusta wartość nie trafi do pliku — biblioteka pomija puste napisy i tablice." : "";
                ok &= valid;
            }
            else if (!rename)
                hint.Text = "Pusty kontener nie trafi do pliku — dodaj do niego wartość.";
            hint.IsVisible = hint.Text?.Length > 0;
            submit.IsEnabled = ok;
            return ok;
        }

        void Submit()
        {
            if (!Validate(true))
                return;
            try
            {
                var file = File!;
                string newName = name.Text!;
                TreeNode at = MainNode(target);
                TreeNode result = _form switch
                {
                    FormMode.Rename => file.Rename(at, newName),
                    FormMode.AddContainer => file.AddContainer(at, newName),
                    _ => file.AddValue(at, newName, ParseOrThrow((string)type.SelectedItem!, value.Text ?? "")),
                };
                _form = FormMode.None;
                AfterEdit(result);
            }
            catch (Exception e)
            {
                nameError.Text = e.Message;
                nameError.IsVisible = true;
            }
        }

        submit.Click += (_, _) => Submit();
        name.TextChanged += (_, _) => Validate(true);
        value.TextChanged += (_, _) => Validate(true);
        type.SelectionChanged += (_, _) => { value.PlaceholderText = ValueFormat.Placeholder((string)type.SelectedItem!); Validate(true); };
        void Keys(object? s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (s == name || e.KeyModifiers.HasFlag(KeyModifiers.Control))) { Submit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseForm(); _tree.Focus(); e.Handled = true; }
        }
        name.KeyDown += Keys;
        value.KeyDown += Keys;
        Validate(false);

        string title = _form switch { FormMode.Rename => "Zmień nazwę", FormMode.AddContainer => "Nowy kontener", _ => "Nowa wartość" };
        _inspector.Children.Add(Kit.Col(2, Kit.T(title, "h2"), Kit.Row(4, Kit.T("w", "secondary"), Kit.T(where, "secondary mono"))));
        _inspector.Children.Add(Kit.Col(6, Kit.T("Nazwa", "section"), name, nameError, Kit.T("Bez znaków @ # $ % * ; \" ? — wartość i kontener mogą mieć tę samą nazwę.", "secondary small")));
        if (!rename && !isContainer)
        {
            _inspector.Children.Add(Kit.Col(6, Kit.T("Typ", "section"), type));
            _inspector.Children.Add(Kit.Col(6, Kit.T("Wartość", "section"), value, valueError));
        }
        _inspector.Children.Add(hint);
        _inspector.Children.Add(Kit.Row(8, submit, Kit.Btn("Anuluj", () => { CloseForm(); _tree.Focus(); }, "quiet")));
        _inspector.Children.Add(Kit.T("Zmiana trafi do pliku dopiero po zapisie. Do tego czasu możesz ją cofnąć (Ctrl+Z).", "secondary small"));
        Dispatcher.UIThread.Post(() => { name.Focus(); name.SelectAll(); }, DispatcherPriority.Input);
    }

    private static object ParseOrThrow(string type, string text) =>
        ValueFormat.TryParse(type, text, out var v, out string err) ? v! : throw new FormatException(err);

    // ── Operacje na drzewie ───────────────────────────────────────────────────────────

    /// <summary> W wynikach wyszukiwania węzły są kopiami — operacje robimy na węźle z głównego drzewa </summary>
    private TreeNode MainNode(TreeNode n) => _doc.SearchRows == null ? n : _doc.Reveal(n.Path, !n.IsContainer) ?? n;

    private void AfterEdit(TreeNode? select)
    {
        CloseForm(rebuild: false);
        if (_doc.SearchRows != null)
            _ = RunSearchAsync();
        _tree.RowsChanged();
        if (select != null)
            _tree.SelectNode(select);
        UpdateSelectionUi();
        UpdateStatus();
        _win.RefreshTabStrip();
    }

    private void Toggle(TreeNode n)
    {
        if (_doc.SearchRows != null || !n.IsContainer)
            return;
        var (values, containers) = TreeDocument.DirectCounts(n.Container!);
        _doc.SetExpanded(n, !n.Expanded);
        _tree.RowsChanged();
        _tree.SelectNode(n, center: false);
        if (!n.Expanded || values + containers < 50_000)
            return;
        // Bardzo duży kontener: rozwinięcie trwa chwilę — pokaż, że to normalne
        UpdateStatus();
    }

    private void Delete(TreeNode n)
    {
        if (!_doc.IsEditable || n.Parent == null)
            return;
        var node = MainNode(n);
        int index = _tree.SelectedIndex;
        File!.Delete(node);
        AfterEdit(null);
        _tree.Select(Math.Min(index, _tree.RowCount - 1));
    }

    private void Duplicate(TreeNode n)
    {
        if (!_doc.IsEditable || n.Parent == null)
            return;
        AfterEdit(File!.Duplicate(MainNode(n)));
    }

    private void Undo()
    {
        if (File is not { } f || !f.Undo())
            return;
        AfterEdit(_tree.SelectedNode);
    }

    private void DiscardAll()
    {
        File?.DiscardAll();
        AfterEdit(null);
    }

    internal void RevealPath(string path, bool isValue = true)
    {
        if (_doc.SearchRows != null)
        {
            // Pokazujemy miejsce w pełnym drzewie — wyszukiwanie i warunki przestają obowiązywać
            _search.Text = "";
            _builder.Root = QueryNode.Group();
            UpdateWhereButton();
            _doc.ClearSearch();
        }
        var node = _doc.Reveal(path, isValue);
        _tree.RowsChanged();
        if (node != null)
            _tree.SelectNode(node);
        UpdateSelectionUi();
        UpdateStatus();
    }

    private void OnTreeKey(object? sender, KeyEventArgs e)
    {
        var n = _tree.SelectedNode;
        if (n == null)
            return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Delete when _doc.IsEditable: Delete(n); break;
            case Key.F2 when _doc.IsEditable && n.Parent != null: OpenForm(FormMode.Rename, n); break;
            case Key.Insert when _doc.IsEditable: OpenForm(FormMode.AddValue, n); break;
            case Key.D when ctrl && _doc.IsEditable: Duplicate(n); break;
            case Key.C when ctrl && shift: _ = Kit.CopyAsync(this, n.Path); break;
            case Key.C when ctrl && !n.IsContainer: _ = Kit.CopyAsync(this, RawText(n)); break;
            default: return;
        }
        e.Handled = true;
    }

    private string RawText(TreeNode n)
    {
        if (n.Value == null || !ValueFormat.TryRaw(n.Value, out var code, out var bytes))
            return "";
        return ValueFormat.EditText(code, bytes) ?? Convert.ToBase64String(bytes);
    }

    private void ShowContextMenu(int index, Point? point)
    {
        if (index < 0)
            return;
        var n = _doc.View[index];
        bool edit = _doc.IsEditable, root = n.Parent == null, isValue = !n.IsContainer;
        var items = new List<Control>();
        if (isValue)
            items.Add(Kit.Item("Edytuj wartość", StartEdit, "Enter", edit));
        items.Add(Kit.Item("Zmień nazwę…", () => OpenForm(FormMode.Rename, n), "F2", edit && !root));
        items.Add(Kit.Item("Duplikuj", () => Duplicate(n), "Ctrl+D", edit && !root));
        items.Add(new Separator());
        items.Add(Kit.Item(isValue ? "Dodaj wartość obok…" : "Dodaj wartość…", () => OpenForm(FormMode.AddValue, n), "Insert", edit));
        items.Add(Kit.Item(isValue ? "Dodaj kontener obok…" : "Dodaj kontener…", () => OpenForm(FormMode.AddContainer, n), null, edit));
        items.Add(new Separator());
        items.Add(Kit.Item("Kopiuj ścieżkę", () => _ = Kit.CopyAsync(this, n.Path), "Ctrl+Shift+C"));
        if (isValue)
            items.Add(Kit.Item("Kopiuj wartość", () => _ = Kit.CopyAsync(this, RawText(n)), "Ctrl+C", !_doc.IsSecret(n)));
        items.Add(Kit.Item("Kopiuj jako kod C#", () => _ = Kit.CopyAsync(this, ValueFormat.CSharp(_doc.RootExpression, n.PathParts(), isValue, isValue ? _doc.CodeOf(n) : DNVType.None))));
        if (!isValue)
        {
            items.Add(Kit.Item("Kopiuj jako JSON", () => _ = Kit.CopyAsync(this, JsonExport.ToJson(n.Container!))));
            items.Add(new Separator());
            items.Add(Kit.Item("Rozwiń wszystko", () => { _doc.ExpandAll(MainNode(n), true); AfterEdit(n); }, null, _doc.SearchRows == null));
            items.Add(Kit.Item("Zwiń wszystko", () => { _doc.ExpandAll(MainNode(n), false); AfterEdit(n); }, null, _doc.SearchRows == null));
            items.Add(Kit.Item("Otwórz jako ramkę w nowej karcie", () => _win.OpenFrame(n.Container!.ExtractToFrame(), n.Name + " (ramka)", n.Path)));
        }
        else
        {
            items.Add(Kit.Item("Szukaj tej wartości w pliku", () => { _search.Text = RawText(n).Split('\n')[0] is { Length: > 60 } s ? s[..60] : RawText(n).Split('\n')[0]; }, null, !_doc.IsSecret(n)));
            items.Add(Kit.Item("Pokaż wszystkie wartości o nazwie „" + n.Name + "”", () => AddCondition(new QueryNode { Field = "name", Op = "eq", Value = n.Name })));
            if (n.Value != null && ValueFormat.TryRaw(n.Value, out var code, out var bytes) && code == DNVType.ByteArray && ValueFormat.TryParseFrame(bytes, out _, out _))
            {
                byte[] data = bytes.ToArray();
                items.Add(Kit.Item("Otwórz zawartość jako ramkę", () => _win.OpenFrame(new DNVFrame(data), n.Name + " (ramka)", n.Path)));
            }
        }
        if (!root)
        {
            items.Add(new Separator());
            var del = Kit.Item("Usuń", () => Delete(n), "Delete", edit);
            del.Foreground = edit ? Ui.Orange : null;
            items.Add(del);
        }

        var menu = new ContextMenu { ItemsSource = items, PlacementTarget = _tree };
        if (point != null)
            menu.Placement = PlacementMode.Pointer;
        else
        {
            menu.Placement = PlacementMode.AnchorAndGravity;
            menu.PlacementRect = _tree.RowBounds(index);
            menu.PlacementAnchor = Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.BottomLeft;
            menu.PlacementGravity = Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.BottomRight;
        }
        menu.Open(_tree);
    }

    // ── Wyszukiwanie ──────────────────────────────────────────────────────────────────

    private void QueueSearch()
    {
        _searchDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(220), DispatcherPriority.Input, (_, _) =>
        {
            _searchDebounce!.Stop();
            _ = RunSearchAsync();
        });
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void ShowBuilder(bool show)
    {
        _builder.IsVisible = show;
        UpdateWhereButton();
    }

    private void UpdateWhereButton()
    {
        int active = _builder.ActiveCount;
        var content = Kit.Row(6, Kit.Icon(Kit.Icons.Filter, 13, active > 0 ? Ui.Blue : Ui.Fg), new TextBlock { Text = "Warunki", VerticalAlignment = VerticalAlignment.Center });
        if (active > 0)
            content.Children.Add(new TextBlock { Text = active.ToString(), Foreground = Ui.Blue, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(Kit.Icon(_builder.IsVisible ? "M3.5 10 8 5.5 12.5 10" : Kit.Icons.ChevronDown, 10, Ui.Fg2));
        _whereButton.Content = content;
        _whereButton.Background = _builder.IsVisible ? Ui.TS : null;
    }

    internal void AddCondition(QueryNode condition)
    {
        ShowBuilder(true);
        _builder.AddCondition(condition);
    }

    // ── Sortowanie i kolumny ──────────────────────────────────────────────────────────

    private static string SortName(string key) => key switch { "value" => "wartość", "type" => "typ", "size" => "rozmiar", _ => "nazwa" };

    private void OnSortRequested(Column c)
    {
        if (c.SortKey == null)
            return;
        // rosnąco → malejąco → bez sortowania; rozmiar zaczyna od największych
        bool startDesc = c.SortKey == "size";
        string? key = c.SortKey;
        bool desc = startDesc;
        if (_doc.SortKey == key)
        {
            if (_doc.SortDescending == startDesc) desc = !startDesc;
            else key = null;
        }
        ApplySort(key, desc);
    }

    private void ApplySort(string? key, bool desc)
    {
        var keep = _tree.SelectedNode;
        _doc.SetSort(key, desc);
        _tree.SortKey = key;
        _tree.SortDescending = desc;
        _tree.RowsChanged();
        if (keep != null)
            _tree.SelectNode(keep, center: false);
        UpdateStatus();
    }

    private void ShowHeaderMenu(Point p)
    {
        var items = new List<Control>
        {
            Kit.Item("Wyłącz sortowanie", () => ApplySort(null, false), null, _doc.SortKey != null),
            Kit.Item("Przywróć domyślny układ kolumn", () => _tree.ResetLayout()),
        };
        new ContextMenu { ItemsSource = items, PlacementTarget = _tree, Placement = PlacementMode.Pointer }.Open(_tree);
    }

    private async Task RunSearchAsync()
    {
        var keep = _tree.SelectedNode;
        var where = _builder.ActiveCount > 0 ? TreeQuery.Compile(_builder.Root) : null;
        await _doc.SearchAsync(_search.Text ?? "", where);
        _tree.RowsChanged();
        if (_doc.SearchRows != null)
            _tree.Select(_doc.SearchRows.FindIndex(r => r.IsMatch));
        else if (keep != null)
        {
            var main = _doc.Reveal(keep.Path, !keep.IsContainer);
            _tree.RowsChanged();
            if (main != null) _tree.SelectNode(main);
        }
        UpdateSelectionUi();
        UpdateStatus();
    }

    // ── Bajty ─────────────────────────────────────────────────────────────────────────

    private void BuildBytesPane(TreeNode n)
    {
        _inspector.Children.Add(Kit.Col(2, Kit.Sel(n.Name, "h2 mono"), Kit.T("Jak ten element leży w danych (po odszyfrowaniu i rozpakowaniu).", "secondary")));
        int nameBytes = System.Text.Encoding.UTF8.GetByteCount(n.Name);
        if (n.IsContainer)
        {
            _inspector.Children.Add(Kit.Section("Wpis w indeksie", Kit.Defs(
            [
                ("Nagłówek", $"0x{nameBytes:X4}  (kontener, nazwa {nameBytes} B)", "mono"),
                ("Nazwa (UTF-8)", n.Name, "mono"),
                ("Koniec kontenera", "0x0000", "mono"),
                ("Po kompilacji", _doc.SizeOf(n) >= 0 ? Ui.N(_doc.SizeOf(n)) + " B" : "liczę…", "mono"),
            ])));
            return;
        }
        if (n.Value == null || !ValueFormat.TryRaw(n.Value, out var code, out var bytes))
            return;
        if (_doc.IsSecret(n))
        {
            _inspector.Children.Add(Kit.T("Wartość jest ukryta (wrażliwa nazwa klucza).", "secondary"));
            return;
        }
        long offset = DataOffset(n.Value);
        _inspector.Children.Add(Kit.Section("Wpis w indeksie", Kit.Defs(
        [
            ("Nagłówek", $"0x{0x8000 + nameBytes:X4}  (wartość, nazwa {nameBytes} B)", "mono"),
            ("Nazwa (UTF-8)", n.Name, "mono"),
            ("Kod typu", $"0x{(int)code:X2}  {ValueFormat.TypeName(code)}", "mono"),
            ("Offset danych", offset >= 0 ? $"0x{offset:X8}" : "—", "mono"),
            ("Rozmiar", $"{bytes.Length + 1} B = 1 B nagłówka + {Ui.N(bytes.Length)} B danych", "mono"),
        ])));
        var hex = new HexView { Height = Math.Clamp((bytes.Length / 8 + 2) * 20, 60, 360) };
        hex.SetData(bytes.ToArray(), Math.Max(0, offset));
        var hexHost = new Border { Background = Ui.Window, CornerRadius = new CornerRadius(4), Padding = new Thickness(0, 4), Child = hex };
        _inspector.Children.Add(Kit.Section("Sekcja danych", hexHost,
            Kit.Row(14, Kit.Row(6, Kit.Dot(Ui.Orange, 8), Kit.T("bajt nagłówka (0x00)", "secondary small")), Kit.Row(6, Kit.Dot(Ui.Fg, 8), Kit.T("dane wartości", "secondary small")))));
    }

    /// <summary> Położenie wartości w sekcji danych — kolejność taka sama jak przy zapisie (wartości, potem podkontenery) </summary>
    private long DataOffset(Value target)
    {
        long pos = 0;
        bool found = false;
        void Walk(Container c)
        {
            if (found) return;
            lock (c.SyncRoot)
            {
                if (c.ValuesList.Count + c.ContainerList.Count == 0) return;
                foreach (var v in c.ValuesList.Values)
                {
                    if (!v.TryGetContent(out _, out var b) || b.Length == 0) continue;
                    if (ReferenceEquals(v, target)) { found = true; return; }
                    pos += 1 + b.Length;
                }
                foreach (var sub in c.ContainerList.Values)
                {
                    Walk(sub);
                    if (found) return;
                }
            }
        }
        Walk(_doc.Root);
        return found ? pos : -1;
    }

    // ── Plik i metadane ───────────────────────────────────────────────────────────────

    private void BuildFilePane()
    {
        if (File is not { } f)
        {
            _inspector.Children.Add(Kit.Col(2, Kit.T(_doc.Title, "h2"), Kit.T("Ramka DNV w pamięci", "secondary")));
            _inspector.Children.Add(Kit.Section("Zawartość", Kit.Defs(
            [
                ("Dane", Ui.Size(_doc.TotalSize), null),
                ("Wartości", Ui.N(_doc.TotalValues), null),
                ("Kontenery", Ui.N(_doc.TotalContainers), null),
            ])));
            _inspector.Children.Add(Kit.Btn("Zapisz jako plik .dnv…", () => _ = SaveFrameAsDnvAsync()));
            return;
        }

        var meta = f.Dnv.Meta;
        _inspector.Children.Add(Kit.Col(2, Kit.Sel(f.Title, "h2"), Kit.Sel(f.FilePath, "secondary mono")));
        _inspector.Children.Add(Kit.Section("Dostęp", Kit.Defs(
        [
            ("Tryb", f.ReadOnly ? "Tylko do odczytu" : "Pełny dostęp", null),
            (f.ReadOnly ? "Powód" : "Autozapis", f.ReadOnly ? f.ReadOnlyReason ?? "" : "wyłączony — zapis tylko na Twoje polecenie", null),
            ("Hasło", !f.Encrypted ? "plik bez hasła" : PasswordStore.Has(f.FilePath) ? "zapamiętane na tym komputerze (DPAPI)" : "niezapamiętane", null),
        ])));

        string keyCreated = "—";
        if (f.Metadata is { } m && m.ContainerList.TryGetValue("encryption", out var enc) && enc.ValuesList.TryGetValue("keyCreated", out var kc))
            keyCreated = kc.Get<DateTime>() is var d && d > DateTime.MinValue ? ValueFormat.FormatDateShort(d.ToLocalTime()) : "—";
        if (f.Encrypted)
            _inspector.Children.Add(Kit.Section("Szyfrowanie", Kit.Defs(
            [
                ("Algorytm", "AES-256-CBC", null),
                ("Poziom", meta.encryptionLevel switch { 1 => "Fast — jeden SHA-256", 2 => "Optimal — PBKDF2-SHA256, 5 000 iteracji", 3 => "Best — PBKDF2-SHA256, 100 000 iteracji", var l => l.ToString() }, null),
                ("Klucz utworzony", keyCreated, null),
            ])));
        else
            _inspector.Children.Add(Kit.Section("Szyfrowanie", Kit.T("Brak — plik bez hasła (metadane i tak są zaciemnione XOR).", "secondary")));

        _inspector.Children.Add(Kit.Section("Rozmiar i kompresja", Kit.Defs(
        [
            ("Plik na dysku", Ui.Size(f.FileSize) + $"  ({Ui.N(f.FileSize)} B)", null),
            ("Dane", _doc.SizesReady ? $"{Ui.Size(_doc.TotalSize)} · {Ui.N(_doc.TotalValues)} {Ui.Plural(_doc.TotalValues, "wartość", "wartości", "wartości")}, {Ui.N(_doc.TotalContainers)} {Ui.Plural(_doc.TotalContainers, "kontener", "kontenery", "kontenerów")}" : "liczę…", null),
            ("Kompresja zstd", meta.isCompressed ? $"włączona: {Ui.Size(meta.initialDataSize)} → {Ui.Size(meta.compressedDataSize)} ({100.0 * meta.compressedDataSize / Math.Max(1, meta.initialDataSize):0}%)" : "wyłączona — biblioteka kompresuje od 1 MB", null),
        ])));

        _inspector.Children.Add(Kit.Section("Historia", Kit.Defs(
        [
            ("Autor", meta.author, "mono"),
            ("Utworzono", meta.created == DateTime.MinValue ? "—" : ValueFormat.FormatDateShort(meta.created.ToLocalTime()), null),
            ("Ostatni edytor", meta.editor, "mono"),
            ("Ostatnia edycja", meta.edited == DateTime.MinValue ? "—" : ValueFormat.FormatDateShort(meta.edited.ToLocalTime()), null),
            ("Otwarcia / zapisy", $"{Ui.N(meta.numberOfOpening)} / {Ui.N(meta.numberOfSaving)}", null),
        ])));

        string bak = f.FilePath + ".bak";
        bool hasBak = System.IO.File.Exists(bak);
        _inspector.Children.Add(Kit.Section("Format i kopia", Kit.Defs(
        [
            ("Format", f.OldFormat ? "sprzed AdvancedDNV (bez sygnatury)" : "AdvancedDNV, wersja 1 (DNVFile_byNylium)", null),
            ("Kopia .bak", hasBak ? ValueFormat.FormatDateShort(new FileInfo(bak).LastWriteTime) + " — biblioteka odświeża ją najwyżej co 10 min" : "brak", null),
        ])));
        var buttons = Kit.Wrap();
        if (hasBak)
            buttons.Children.Add(Kit.Btn("Porównaj z kopią .bak", () => _ = CompareWithAsync(bak, "kopia .bak", "teraz")));
        if (PasswordStore.Has(f.FilePath))
            buttons.Children.Add(Kit.Btn("Zapomnij hasło do tego pliku", () => { PasswordStore.Remove(f.FilePath); BuildInspector(); }, "quiet"));
        _inspector.Children.Add(buttons);
    }

    // ── Zapis, eksport, porównanie, przeładowanie ─────────────────────────────────────

    private async Task<bool> SaveAsync()
    {
        if (File is not { ReadOnly: false } f)
            return false;
        IsEnabled = false;
        try
        {
            await Task.Run(f.SaveToDisk);
            f.MarkSaved();
            return true;
        }
        catch (Exception e)
        {
            await Dialogs.MessageAsync(_win, "Nie udało się zapisać", e.Message);
            return false;
        }
        finally
        {
            IsEnabled = true;
            UpdateStatus();
            _tree.InvalidateVisual();
            _win.RefreshTabStrip();
            _tree.Focus();
        }
    }

    private async Task SaveCopyAsync()
    {
        if (File is not { } f)
            return;
        var target = await _win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Zapisz kopię pliku",
            SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(f.FilePath) + "_kopia.dnv",
            DefaultExtension = "dnv",
            FileTypeChoices = [new FilePickerFileType("Plik DNV") { Patterns = ["*.dnv"] }],
        });
        if (target?.TryGetLocalPath() is not { } path)
            return;
        try
        {
            await Task.Run(() => f.SaveCopyAs(path));
            if (await Dialogs.ChooseAsync(_win, "Zapisano kopię", path + (f.Encrypted ? "\n\nKopia ma to samo hasło." : ""), "Otwórz kopię", "Zamknij") == 0)
                await _win.OpenFileAsync(path);
        }
        catch (Exception e)
        {
            await Dialogs.MessageAsync(_win, "Nie udało się zapisać kopii", e.Message);
        }
    }

    private async Task SaveFrameAsDnvAsync()
    {
        var target = await _win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Zapisz ramkę jako plik",
            SuggestedFileName = "ramka.dnv",
            DefaultExtension = "dnv",
            FileTypeChoices = [new FilePickerFileType("Plik DNV") { Patterns = ["*.dnv"] }],
        });
        if (target?.TryGetLocalPath() is not { } path)
            return;
        try
        {
            await Task.Run(() =>
            {
                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                var dnv = new DNV(path, -1);
                dnv.Open();
                ContainerSnapshot.Take(_doc.Root).RestoreInto(dnv.main);
                dnv.SaveAndClose();
            });
            await _win.OpenFileAsync(path);
        }
        catch (Exception e)
        {
            await Dialogs.MessageAsync(_win, "Nie udało się zapisać", e.Message);
        }
    }

    private async Task SaveJsonAsync(Container c)
    {
        var target = await _win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Zapisz jako JSON",
            SuggestedFileName = (File != null ? System.IO.Path.GetFileNameWithoutExtension(File.FilePath) : "ramka") + ".json",
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }],
        });
        if (target?.TryGetLocalPath() is { } path)
            await System.IO.File.WriteAllTextAsync(path, JsonExport.ToJson(c));
    }

    private async Task CompareWithAsync(string otherPath, string otherLabel, string currentLabel, bool diskIsAfter = false)
    {
        if (File is not { } f)
            return;
        var result = await FileDocument.OpenAsync(otherPath, f.Password, forceReadOnly: true);
        if (result.Status != OpenStatus.Ok)
        {
            await Dialogs.MessageAsync(_win, "Nie da się porównać", result.Message);
            return;
        }
        using var other = result.Document!;
        var diff = await Task.Run(() => diskIsAfter ? DnvDiff.Compare(f.Root, other.Root) : DnvDiff.Compare(other.Root, f.Root));
        if (diskIsAfter)
            _win.OpenDiff("Różnice: " + f.Title, currentLabel, otherLabel, diff);
        else
            _win.OpenDiff("Różnice: " + f.Title, otherLabel, currentLabel, diff);
    }

    private async Task ReloadAsync()
    {
        if (File is not { } f)
            return;
        if (f.IsDirty && await Dialogs.ChooseAsync(_win, "Odrzucić niezapisane zmiany?", "Wczytanie pliku z dysku zastąpi to, co masz w programie.", "Wczytaj z dysku", "Anuluj") != 0)
            return;
        var result = await FileDocument.OpenAsync(f.FilePath, f.Password, f.ReadOnly);
        if (result.Status != OpenStatus.Ok)
        {
            await Dialogs.MessageAsync(_win, "Nie da się wczytać", result.Message);
            return;
        }
        f.Dispose();
        _doc = result.Document!;
        result.Document!.StartWatching();
        _externalChangePending = false;
        _search.Text = "";
        _tab.Dirty = () => result.Document.IsDirty;
        AttachDocument();
        _win.RefreshTabStrip(force: true);
    }

    private async Task RemoveReadOnlyAttributeAsync(FileDocument f)
    {
        try
        {
            new FileInfo(f.FilePath).IsReadOnly = false;
        }
        catch (Exception e)
        {
            await Dialogs.MessageAsync(_win, "Nie udało się zdjąć atrybutu", e.Message);
            return;
        }
        var result = await FileDocument.OpenAsync(f.FilePath, f.Password, false);
        if (result.Status != OpenStatus.Ok)
            return;
        f.Dispose();
        _doc = result.Document!;
        result.Document!.StartWatching();
        _tab.ReadOnly = result.Document.ReadOnly;
        _tab.Dirty = () => result.Document.IsDirty;
        AttachDocument();
        _win.RefreshTabStrip(force: true);
    }
}
