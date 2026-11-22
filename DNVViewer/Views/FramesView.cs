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

/// <summary>
/// Odebrane ramki (na żywo albo z zapisanej sesji). Nic tu nie zakłada układu ramek: etykietę, kanał i poziom podaje
/// nadawca, a kolumny z kluczy, klucz łączący ramki w pary i gotowe filtry pochodzą z widoku zapisanego przez użytkownika.
/// </summary>
internal sealed class FramesView : Grid, ITabView
{
    private readonly MainWindow _win;
    private readonly FrameStore _store;
    private readonly bool _live;

    private readonly FrameGrid _grid = new();
    private readonly Timeline _timeline = new();
    private readonly TreeGrid _detailTree = new(compact: true);
    private readonly StackPanel _detailHead = new() { Spacing = 14, Margin = new Thickness(16, 14, 16, 10) };
    private readonly TextBox _filter = new() { PlaceholderText = "Filtruj: tekst, klucz=wartość, klucz~tekst, app:, kanał:, poziom:błąd, >8kb" };
    private readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _status = new() { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _followButton = new();
    private readonly Button _viewButton = new();
    private readonly Button _columnsButton = new();
    private readonly Button _whereButton = new();
    private readonly QueryBuilder _builder = new(FrameQuery.Fields, "ramki", "ramki", "f") { IsVisible = false };
    private readonly ToggleButton _receive = new() { Classes = { "chip" } };
    private readonly Button _pill = new() { IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 14), Classes = { "primary" }, CornerRadius = new CornerRadius(15), Height = 30 };

    private ViewProfile _profile;
    private List<string> _keyColumns;
    private bool _profileChosenByUser;
    private readonly HashSet<string> _hidden = [];
    private bool _errorsOnly;
    private DispatcherTimer? _filterDebounce;
    private int _newWhilePaused;
    private long _selectedSeq = -1;
    private FrameDocument? _detailDoc;
    private DateTime _lastStatus;
    private bool _revealSecrets;

    // Sortowanie: posortowana kopia listy liczona w tle; nowe ramki dochodzą przy kolejnym przeliczeniu (najwyżej co 0,4 s)
    private string? _sortKey;
    private bool _sortDesc;
    private bool _sorting, _sortDirty, _sortStale;
    private DateTime _lastSort;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, SortValue> _sortCache = new();

    internal FrameGrid FrameList => _grid;
    internal QueryBuilder Builder => _builder;

    public FramesView(MainWindow win, FrameStore store, bool live)
    {
        _win = win;
        _store = store;
        _live = live;
        _profile = AppSettings.Current.FindProfile(AppSettings.Current.ActiveProfile);
        _keyColumns = [.. _profile.KeyColumns];
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,26");

        // ── Pasek narzędzi
        _receive.Click += (_, _) => SetReceiving(_receive.IsChecked == true);
        _receive.IsChecked = _win.Server.IsRunning || (live && AppSettings.Current.ReceivingEnabled);
        _receive.IsVisible = live;
        Avalonia.Automation.AutomationProperties.SetName(_filter, "Filtr ramek");
        _filter.Classes.Add("mono");
        var help = new Button { Content = "?", Classes = { "tabx" }, Margin = new Thickness(0, 0, 4, 0) };
        ToolTip.SetTip(help, "Składnia filtra");
        help.Flyout = new Flyout { Content = FilterHelp(), Placement = PlacementMode.BottomEdgeAlignedLeft };
        _filter.InnerRightContent = help;
        _filter.InnerLeftContent = new Border { Child = Kit.Icon(Kit.Icons.Filter, 14, Ui.Fg2), Margin = new Thickness(8, 0, 0, 0) };
        _filter.TextChanged += (_, _) => QueueFilter();

        _viewButton.Click += (_, _) => ShowViewMenu();
        _columnsButton.Click += (_, _) => ShowColumnsMenu();
        _whereButton.Click += (_, _) => ShowBuilder(!_builder.IsVisible);
        ToolTip.SetTip(_whereButton, "Kreator warunków — filtrowanie jak .Where() w C#, bez pamiętania składni (Ctrl+Shift+F)");
        _followButton.Click += (_, _) => SetFollowing(!_grid.Following);
        _followButton.IsVisible = live;

        var left = Kit.Row(8, _receive, _viewButton);
        var right = Kit.Row(8, _whereButton, _columnsButton, _followButton,
            Kit.Btn("Zapisz sesję…", () => _ = SaveSessionAsync(), "quiet"),
            live ? Kit.Btn("Wyczyść", Clear, "quiet") : new Control());
        var toolbar = new DockPanel();
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        left.Margin = new Thickness(0, 0, 8, 0);
        right.Margin = new Thickness(8, 0, 0, 0);
        toolbar.Children.Add(left);
        toolbar.Children.Add(right);
        toolbar.Children.Add(_filter);
        Children.Add(new Border { Background = Ui.Surface, Padding = new Thickness(10, 8, 10, 6), Child = toolbar });

        // ── Kreator warunków (pod paskiem, chowany)
        _builder.KeySuggestions = RecentKeys;
        _builder.Changed += () => { UpdateWhereButton(); _ = ApplyFilterAsync(); };
        _builder.CloseRequested += () => ShowBuilder(false);
        _builder.Actions.Children.Add(Kit.Btn("Zapisz jako filtr widoku", () => _ = SaveCurrentFilterAsync(), "sm quiet"));
        Grid.SetRow(_builder, 1);
        Children.Add(_builder);
        UpdateWhereButton();

        var chipsHost = new Border { Background = Ui.Surface, Padding = new Thickness(10, 0, 10, 8), Child = new ScrollViewer { Content = _chips, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled } };
        Grid.SetRow(chipsHost, 2);
        Children.Add(chipsHost);

        _timeline.Store = store;
        _timeline.Live = live;
        _timeline.SecondClicked += JumpToSecond;
        var timelineHost = new Border { Padding = new Thickness(12, 6, 12, 4), BorderBrush = Ui.Surface, BorderThickness = new Thickness(0, 0, 0, 1), Child = _timeline };
        Grid.SetRow(timelineHost, 3);
        Children.Add(timelineHost);

        // ── Lista | szczegóły
        _grid.Store = store;
        _grid.SecretNames = _win.SecretNames();
        _grid.LayoutKey = "ramki";
        _grid.SetKeyColumns(_keyColumns);
        _grid.SortRequested += OnSortRequested;
        _grid.HeaderContextRequested += ShowHeaderMenu;
        _grid.Following = live;
        _grid.FollowingChanged += f => { if (f) _newWhilePaused = 0; UpdateFollowUi(); };
        _grid.SelectionChanged += _ => { if (_live && _grid.Following) _grid.Following = false; ShowDetail(_grid.SelectedFrame); };
        _grid.RowActivated += _ => OpenSelectedInTab();
        _grid.RowContextRequested += (i, p) => ShowRowMenu(i, p);
        _pill.Click += (_, _) => SetFollowing(true);

        var listPanel = new Panel { Children = { _grid, _pill } };
        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,420") };
        split.ColumnDefinitions[2].MinWidth = 320;
        split.ColumnDefinitions[0].MinWidth = 420;
        split.Children.Add(listPanel);
        var splitter = new GridSplitter { Background = Ui.Window, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        split.Children.Add(splitter);

        _detailTree.ShowHeader = false;
        _detailTree.RowContextRequested += ShowFieldMenu;
        _detailTree.ToggleRequested += n => { _detailDoc?.SetExpanded(n, !n.Expanded); _detailTree.RowsChanged(); };
        var detailDock = new DockPanel();
        var headScroll = new ScrollViewer { Content = _detailHead, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DockPanel.SetDock(headScroll, Dock.Top);
        detailDock.Children.Add(headScroll);
        detailDock.Children.Add(new Border { Margin = new Thickness(12, 0, 12, 12), Background = Ui.Window, CornerRadius = new CornerRadius(4), Child = _detailTree });
        var detail = new Border { Background = Ui.Surface, Child = detailDock };
        Grid.SetColumn(detail, 2);
        split.Children.Add(detail);
        Grid.SetRow(split, 4);
        Children.Add(split);

        var statusHost = new Border { BorderBrush = Ui.Surface, BorderThickness = new Thickness(0, 1, 0, 0), Child = _status };
        Grid.SetRow(statusHost, 5);
        Children.Add(statusHost);

        _store.SourcesChanged += OnSourcesChanged;
        UpdateViewButton();
        BuildChips();
        UpdateFollowUi();
        ShowDetail(null);
        UpdateStatus(force: true);

        // Paczki ramek co klatkę (~30 razy na sekundę) — nie przy każdej ramce
        var pump = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => Pump());
        pump.Start();
    }

    // ── Napływ ramek ──────────────────────────────────────────────────────────────────

    private void Pump()
    {
        int before = _store.Visible.Count;
        int drained = _store.Drain();
        if (drained > 0)
        {
            int added = _store.Visible.Count - before;
            if (!_grid.Following && added > 0)
                _newWhilePaused += added;
            if (_sortKey != null && added > 0)
                _sortStale = true;
            _grid.RowsChanged();
            UpdateFollowUi();
            if (_selectedSeq < 0 && _waitingShown)
                ShowDetail(null); // „Czekam na ramki” → „Wybierz ramkę z listy”
        }
        if (_sortStale && !_sorting && (DateTime.UtcNow - _lastSort).TotalMilliseconds > 400)
        {
            _sortStale = false;
            _ = ResortAsync();
        }
        if (_live)
            _timeline.InvalidateVisual();
        UpdateStatus();
    }

    private bool _waitingShown;

    private void OnSourcesChanged()
    {
        BuildChips();
        if (_profileChosenByUser)
            return;
        // Widok przypisany do programu włącza się sam przy pierwszej ramce z tego programu
        foreach (var source in _store.Sources)
        {
            var match = AppSettings.Current.Profiles.FirstOrDefault(p => !string.IsNullOrEmpty(p.AutoForProcess) && string.Equals(p.AutoForProcess, source.Process, StringComparison.OrdinalIgnoreCase));
            if (match != null && match.Name != _profile.Name)
            {
                ApplyProfile(match, byUser: false);
                break;
            }
        }
    }

    private void SetReceiving(bool on)
    {
        if (on) _win.Server.Start();
        else _win.Server.Stop();
        AppSettings.Current.ReceivingEnabled = on;
        AppSettings.Current.Save();
        _receive.IsChecked = on;
        UpdateReceiveUi();
        UpdateStatus(force: true);
        _win.RefreshTabStrip(force: true);
    }

    private void UpdateReceiveUi()
    {
        _receive.Content = Kit.Row(8, Kit.Dot(_win.Server.IsRunning ? Ui.Green : Ui.Fg3, 8), new TextBlock { Text = _win.Server.IsRunning ? "Odbieranie włączone" : "Odbieranie wyłączone", VerticalAlignment = VerticalAlignment.Center });
    }

    private void SetFollowing(bool follow)
    {
        if (follow && _sortKey != null)
            ClearSort(); // „najnowsze na dole” ma sens tylko w kolejności przyjścia
        _grid.Following = follow;
        if (follow)
            _newWhilePaused = 0;
        UpdateFollowUi();
    }

    private void UpdateFollowUi()
    {
        UpdateReceiveUi();
        bool following = _grid.Following;
        _followButton.Content = following
            ? Kit.Row(6, Kit.Icon(Kit.Icons.Pause, 13, Ui.Fg), new TextBlock { Text = "Wstrzymaj przewijanie" })
            : Kit.Row(6, Kit.Icon(Kit.Icons.ArrowDown, 13, Ui.Fg), new TextBlock { Text = "Wróć do najnowszych" });
        _pill.IsVisible = _live && !following && _newWhilePaused > 0;
        _pill.Content = Kit.Row(6, Kit.Icon(Kit.Icons.ArrowDown, 13, Ui.B("#0F1417"), 1.8),
            new TextBlock { Text = $"{Ui.N(_newWhilePaused)} {Ui.Plural(_newWhilePaused, "nowa ramka", "nowe ramki", "nowych ramek")}" });
    }

    private void UpdateStatus(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastStatus).TotalMilliseconds < 250)
            return;
        _lastStatus = DateTime.UtcNow;
        _status.Children.Clear();
        if (_live)
        {
            bool on = _win.Server.IsRunning;
            string text = on
                ? $"Odbieranie włączone · {_win.Server.Clients} {Ui.Plural(_win.Server.Clients, "połączony program", "połączone programy", "połączonych programów")}"
                : "Odbieranie wyłączone — wywołania SendToViewer w programach nic nie robią";
            if (_win.Server.LastError is { } err)
                text = "Odbieranie nie działa: " + err;
            _status.Children.Add(Kit.Row(6, Kit.Dot(on && _win.Server.LastError == null ? Ui.Green : _win.Server.LastError != null ? Ui.Orange : Ui.Fg3, 7), Kit.Line(text)));
        }
        else
            _status.Children.Add(Kit.Line("Zapisana sesja", "secondary small"));
        _status.Children.Add(Kit.Line("odebrano " + Ui.N(_store.Received), "secondary small"));
        _status.Children.Add(Kit.Line(_store.Visible.Count == _store.All.Count ? "wszystkie widoczne" : "wyświetlono " + Ui.N(_store.Visible.Count) + (_store.IsFiltering ? " (filtruję…)" : ""), "secondary small"));
        if (_live)
        {
            long sec = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond - 1;
            int rate = _store.Buckets.TryGetValue(sec, out var b) ? b.All : 0;
            _status.Children.Add(Kit.Line($"{Ui.N(rate)} ramek/s", "secondary small"));
        }
        _status.Children.Add(Kit.Line($"w pamięci {Ui.Size(_store.TotalBytes)} z {Ui.Size(_store.MemoryLimitMb * 1048576L)}", "secondary small"));
        if (_store.Evicted > 0)
            _status.Children.Add(Kit.Line($"najstarsze usunięte: {Ui.N(_store.Evicted)}", "orange small"));
        long dropped = _store.Sources.Sum(s => s.Dropped);
        _status.Children.Add(Kit.Line($"utracone u nadawców: {Ui.N(dropped)}", dropped > 0 ? "orange small" : "secondary small"));
    }

    // ── Filtr, źródła, widoki ─────────────────────────────────────────────────────────

    private void QueueFilter()
    {
        _filterDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Input, (_, _) =>
        {
            _filterDebounce!.Stop();
            _ = ApplyFilterAsync();
        });
        _filterDebounce.Stop();
        _filterDebounce.Start();
    }

    private async Task ApplyFilterAsync()
    {
        var filter = new FrameFilter(_filter.Text ?? "", _errorsOnly, new HashSet<string>(_hidden), _builder.Root);
        UpdateStatus(force: true);
        await _store.ApplyFilterAsync(filter);
        if (_store.Filter != filter)
            return; // w międzyczasie przyszedł nowszy filtr
        _newWhilePaused = 0;
        if (_sortKey != null)
        {
            _sortDirty = true;
            await ResortAsync(scrollToSelection: true);
        }
        else
        {
            _grid.RowsChanged();
            RestoreSelection(scroll: !_grid.Following);
        }
        _timeline.InvalidateVisual();
        UpdateFollowUi();
        UpdateStatus(force: true);
    }

    private void RestoreSelection(bool scroll)
    {
        int index = _selectedSeq >= 0 ? _grid.IndexOfSeq(_selectedSeq) : -1;
        _grid.ResetSelection(index);
        if (scroll && index >= 0)
            _grid.ScrollIntoView(index, center: true);
    }

    private void SetFilterText(string text)
    {
        _filter.Text = text;
        _filterDebounce?.Stop();
        _ = ApplyFilterAsync();
    }

    private void ApplySavedFilter(SavedFilter f)
    {
        _filter.Text = f.Query;
        _filterDebounce?.Stop();
        _builder.Root = f.Advanced?.Clone() ?? QueryNode.Group();
        if (f.Advanced is { ConditionCount: > 0 })
            ShowBuilder(true);
        UpdateWhereButton();
        _ = ApplyFilterAsync();
    }

    // ── Kreator warunków ──────────────────────────────────────────────────────────────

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

    /// <summary> Ścieżki kluczy z ostatnich ramek — podpowiedzi w kreatorze </summary>
    private IReadOnlyList<string> RecentKeys()
    {
        var all = _store.All;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (int i = all.Count - 1, n = 0; i >= 0 && n < 300; i--, n++)
            if (all[i].TryParse() is { } f)
                FrameFields.Walk(f.main, "", (path, _, _, _) => paths.Add(path));
        return paths.Order(NaturalComparer.Instance).ToList();
    }

    // ── Sortowanie ────────────────────────────────────────────────────────────────────

    private void OnSortRequested(Column c)
    {
        if (c.SortKey == null)
            return;
        // Kliknięcia: rosnąco → malejąco → bez sortowania. Rozmiar zaczyna od największych, „#” od najnowszych
        // (a „#” rosnąco to zwykła kolejność przyjścia, więc drugi klik od razu wyłącza sortowanie).
        bool startDesc = c.SortKey is "seq" or "size";
        if (_sortKey != c.SortKey)
        {
            _sortKey = c.SortKey;
            _sortDesc = startDesc;
        }
        else if (_sortDesc == startDesc && c.SortKey != "seq")
            _sortDesc = !startDesc;
        else
            _sortKey = null;

        _sortCache.Clear();
        _grid.SortKey = _sortKey;
        _grid.SortDescending = _sortDesc;
        if (_sortKey == null)
        {
            ClearSort();
            RestoreSelection(scroll: true);
        }
        else
        {
            if (_grid.Following)
                _grid.Following = false;
            _sortDirty = true;
            _ = ResortAsync(scrollToSelection: true);
        }
        UpdateFollowUi();
        _grid.InvalidateVisual();
    }

    private void ClearSort()
    {
        _sortKey = null;
        _sortStale = false;
        _sortCache.Clear();
        _grid.SortKey = null;
        _grid.SetSortedRows(null);
    }

    private async Task ResortAsync(bool scrollToSelection = false)
    {
        if (_sorting)
        {
            _sortDirty = true;
            return;
        }
        _sorting = true;
        try
        {
            do
            {
                _sortDirty = false;
                string? key = _sortKey;
                if (key == null)
                    return;
                bool desc = _sortDesc;
                var rows = _store.Visible.ToArray();
                var extract = SortExtractor(key);
                bool slow = key == "summary" || key.StartsWith("key:", StringComparison.Ordinal);
                var cache = _sortCache;
                var sorted = await Task.Run(() =>
                {
                    var keys = new SortValue[rows.Length];
                    Parallel.For(0, rows.Length, i =>
                    {
                        var r = rows[i];
                        keys[i] = slow ? cache.GetOrAdd(r.Seq, _ => extract(r)) : extract(r);
                    });
                    var order = new int[rows.Length];
                    for (int i = 0; i < order.Length; i++)
                        order[i] = i;
                    Array.Sort(order, (x, y) =>
                    {
                        int c = SortValue.Compare(keys[x], keys[y], desc);
                        return c != 0 ? c : rows[x].Seq.CompareTo(rows[y].Seq);
                    });
                    var result = new FrameRecord[rows.Length];
                    for (int i = 0; i < order.Length; i++)
                        result[i] = rows[order[i]];
                    return result;
                });
                if (key != _sortKey || desc != _sortDesc)
                {
                    if (_sortKey != null)
                        _sortDirty = true;
                    continue;
                }
                _grid.SetSortedRows(sorted);
                if (scrollToSelection)
                {
                    RestoreSelection(scroll: true);
                    if (_grid.SelectedIndex < 0)
                        _grid.ScrollIntoView(0);
                    scrollToSelection = false;
                }
                else
                    RestoreSelection(scroll: false);
                _lastSort = DateTime.UtcNow;
                if (cache.Count > _store.All.Count * 2 + 1000)
                    cache.Clear(); // wpisy po ramkach usuniętych z pamięci
            } while (_sortDirty);
        }
        finally
        {
            _sorting = false;
        }
    }

    private Func<FrameRecord, SortValue> SortExtractor(string key)
    {
        var secrets = _grid.SecretNames;
        static SortValue TextOrNone(string s) => s.Length == 0 ? SortValue.None : SortValue.Of(s);
        switch (key)
        {
            case "seq": return r => SortValue.Of(r.Seq);
            case "time": return r => SortValue.Of(r.TimeUtc.Ticks);
            case "process": return r => SortValue.Of(r.Process);
            case "channel": return r => TextOrNone(r.Channel);
            case "label": return r => TextOrNone(r.Label);
            case "call": return r => SortValue.Of(r.CallSite);
            case "size": return r => SortValue.Of(r.Size);
            case "summary": return r => SortValue.Of(r.SummaryCache ??= r.TryParse() is { } f ? FrameFields.Summary(f) : "‹ramka nieczytelna›");
        }
        string path = key.StartsWith("key:", StringComparison.Ordinal) ? key[4..] : key;
        return r =>
        {
            if (r.TryParse() is not { } f)
                return SortValue.None;
            string v = FrameFields.ValueAt(f, path, secrets);
            return v == "—" ? SortValue.None : SortValue.Of(v);
        };
    }

    private void ShowHeaderMenu(Point p)
    {
        var items = new List<Control>
        {
            Kit.Item("Wyłącz sortowanie", () => { ClearSort(); RestoreSelection(scroll: true); UpdateFollowUi(); }, null, _sortKey != null),
            Kit.Item("Przywróć domyślny układ kolumn", () => _grid.ResetLayout()),
            new Separator(),
            Kit.Item("Kolumny z kluczy ramki…", ShowColumnsMenu),
        };
        new ContextMenu { ItemsSource = items, PlacementTarget = _grid, Placement = PlacementMode.Pointer }.Open(_grid);
    }

    private void BuildChips()
    {
        _chips.Children.Clear();
        if (_store.Sources.Count > 0)
        {
            _chips.Children.Add(Kit.T("Programy", "secondary small"));
            foreach (var s in _store.Sources)
            {
                var chip = new ToggleButton
                {
                    IsChecked = !_hidden.Contains(s.Key),
                    Classes = { "chip" },
                    Content = Kit.Row(6, new TextBlock { Text = s.Process }, new TextBlock { Text = "PID " + s.Pid, Foreground = Ui.Fg2, FontSize = 12 }),
                };
                ToolTip.SetTip(chip, "Pokaż albo ukryj ramki z tego programu");
                string key = s.Key;
                chip.Click += (_, _) =>
                {
                    if (chip.IsChecked == true) _hidden.Remove(key); else _hidden.Add(key);
                    _ = ApplyFilterAsync();
                };
                _chips.Children.Add(chip);
            }
            _chips.Children.Add(new Border { Width = 1, Height = 18, Background = Ui.Divider, Margin = new Thickness(6, 0) });
        }
        var errors = new ToggleButton { Content = "Tylko poziom „błąd”", IsChecked = _errorsOnly, Classes = { "chip" } };
        ToolTip.SetTip(errors, "Poziom ustawia program w wywołaniu SendToViewer — podgląd nie zgaduje go z treści ramki");
        errors.Click += (_, _) => { _errorsOnly = errors.IsChecked == true; _ = ApplyFilterAsync(); };
        _chips.Children.Add(errors);
        _chips.Children.Add(new Border { Width = 1, Height = 18, Background = Ui.Divider, Margin = new Thickness(6, 0) });
        _chips.Children.Add(Kit.T("Filtry widoku", "secondary small"));
        foreach (var f in _profile.SavedFilters)
        {
            var b = new Button { Content = f.Name, Classes = { "sm" } };
            string tip = f.Query;
            if (f.Advanced is { } adv && Query.Compile<object>(adv, FrameQuery.Fields, (_, _) => _ => true).Active > 0)
                tip = (tip.Length > 0 ? tip + "\n+ " : "") + Query.Preview(adv, FrameQuery.Fields, "ramki", "f");
            ToolTip.SetTip(b, tip);
            var saved = f;
            b.Click += (_, _) => ApplySavedFilter(saved);
            _chips.Children.Add(b);
        }
        _chips.Children.Add(Kit.Btn("+ Zapisz bieżący", () => _ = SaveCurrentFilterAsync(), "sm quiet"));
    }

    private void UpdateViewButton()
    {
        _viewButton.Content = Kit.Row(6, Kit.Icon(Kit.Icons.Tree, 13, Ui.Fg), new TextBlock { Text = "Widok: " + _profile.Name }, Kit.Icon(Kit.Icons.ChevronDown, 10, Ui.Fg2));
        _columnsButton.Content = Kit.Row(6, new TextBlock { Text = "Kolumny" }, new TextBlock { Text = _keyColumns.Count > 0 ? _keyColumns.Count.ToString() : "", Foreground = Ui.Fg2 }, Kit.Icon(Kit.Icons.ChevronDown, 10, Ui.Fg2));
    }

    private void ApplyProfile(ViewProfile profile, bool byUser)
    {
        _profile = profile;
        _profileChosenByUser |= byUser;
        _keyColumns = [.. profile.KeyColumns];
        _grid.SetKeyColumns(_keyColumns);
        AppSettings.Current.ActiveProfile = profile.Name;
        AppSettings.Current.Save();
        UpdateViewButton();
        BuildChips();
        ShowDetail(_grid.SelectedFrame);
    }

    private void SetKeyColumns(List<string> columns)
    {
        _keyColumns = columns;
        _grid.SetKeyColumns(columns);
        if (!_profile.BuiltIn)
        {
            _profile.KeyColumns = [.. columns];
            AppSettings.Current.Save();
        }
        UpdateViewButton();
    }

    private void ShowViewMenu()
    {
        var list = new StackPanel { Spacing = 2, Width = 440 };
        list.Children.Add(Kit.T("Widok listy", "section"));
        foreach (var p in AppSettings.Current.AllProfiles())
        {
            var profile = p;
            string desc = p.BuiltIn
                ? "Wbudowany. Nie zakłada niczego o zawartości ramek — kolumny pochodzą z wywołania (etykieta, kanał, poziom, miejsce w kodzie) i z podsumowania drzewa."
                : DescribeProfile(p);
            var content = Kit.Col(3,
                Kit.Row(8, Kit.T(p.Name, "h3"), Kit.T(p.BuiltIn ? "wbudowany" : "Twój", "secondary small")),
                Kit.T(desc, "secondary small"));
            var b = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Classes = { p.Name == _profile.Name ? "active-item" : "quiet" }, Padding = new Thickness(10, 8) };
            if (p.Name == _profile.Name) b.Background = Ui.TS;
            b.Click += (_, _) => { ApplyProfile(profile, byUser: true); _viewButton.Flyout?.Hide(); };
            list.Children.Add(b);
        }
        list.Children.Add(new Border { Height = 1, Background = Ui.Divider, Margin = new Thickness(0, 6) });
        list.Children.Add(Kit.Btn("+ Zapisz bieżące kolumny i filtry jako widok…", () => { _viewButton.Flyout?.Hide(); _ = SaveAsProfileAsync(); }, "quiet"));
        if (!_profile.BuiltIn)
        {
            var auto = new ComboBox { MinWidth = 200 };
            var names = new List<string> { "nigdy" };
            names.AddRange(_store.Sources.Select(s => s.Process).Distinct());
            if (_profile.AutoForProcess is { } a && !names.Contains(a)) names.Add(a);
            auto.ItemsSource = names;
            auto.SelectedItem = _profile.AutoForProcess ?? "nigdy";
            auto.SelectionChanged += (_, _) =>
            {
                _profile.AutoForProcess = auto.SelectedItem as string is { } s && s != "nigdy" ? s : null;
                AppSettings.Current.Save();
            };
            list.Children.Add(Kit.Row(8, Kit.T("Włączaj sam dla programu:", "secondary small"), auto));
            list.Children.Add(Kit.Btn("Usuń widok „" + _profile.Name + "”", () =>
            {
                AppSettings.Current.Profiles.Remove(_profile);
                _viewButton.Flyout?.Hide();
                ApplyProfile(ViewProfile.General(), byUser: true);
            }, "quiet danger"));
        }
        list.Children.Add(Kit.T("Wbudowany jest tylko „Ogólny”. Gdy zmieni się układ ramek w Twoich programach, zmieniasz widok — nie podgląd.", "secondary small"));
        _viewButton.Flyout = new Flyout { Content = list, Placement = PlacementMode.BottomEdgeAlignedLeft };
        _viewButton.Flyout.ShowAt(_viewButton);
    }

    private static string DescribeProfile(ViewProfile p)
    {
        var parts = new List<string>();
        parts.Add(p.KeyColumns.Count == 0 ? "bez kolumn z kluczy" : "kolumny: " + string.Join(", ", p.KeyColumns));
        if (p.CorrelationKey != null) parts.Add("pary przez " + p.CorrelationKey);
        if (p.SavedFilters.Count > 0) parts.Add($"{p.SavedFilters.Count} {Ui.Plural(p.SavedFilters.Count, "filtr", "filtry", "filtrów")}");
        if (p.AutoForProcess != null) parts.Add("włącza się sam dla " + p.AutoForProcess);
        return string.Join(" · ", parts);
    }

    private async Task SaveAsProfileAsync()
    {
        string? name = await Dialogs.TextAsync(_win, "Nowy widok", "Nazwa widoku", "", n =>
            n.Length == 0 ? "Podaj nazwę." : AppSettings.Current.AllProfiles().Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) ? "Widok o tej nazwie już istnieje." : null);
        if (name == null)
            return;
        var profile = new ViewProfile
        {
            Name = name,
            KeyColumns = [.. _keyColumns],
            CorrelationKey = _profile.CorrelationKey,
            SavedFilters = _profile.SavedFilters.Select(f => new SavedFilter { Name = f.Name, Query = f.Query, Advanced = f.Advanced?.Clone() }).ToList(),
        };
        AppSettings.Current.Profiles.Add(profile);
        ApplyProfile(profile, byUser: true);
    }

    private async Task SaveCurrentFilterAsync()
    {
        string query = _filter.Text?.Trim() ?? "";
        bool advanced = _builder.ActiveCount > 0;
        if (query.Length == 0 && !advanced)
        {
            await Dialogs.MessageAsync(_win, "Filtr jest pusty", "Wpisz filtr w polu u góry albo dodaj warunki w kreatorze („Warunki”), a potem go zapisz.");
            return;
        }
        if (_profile.BuiltIn)
        {
            await Dialogs.MessageAsync(_win, "Najpierw utwórz widok", "Widok „Ogólny” jest wbudowany i się nie zmienia. Zapisz bieżący stan jako własny widok — filtr dodasz do niego.");
            await SaveAsProfileAsync();
            if (_profile.BuiltIn)
                return;
        }
        string suggested = query.Length > 24 ? query[..24] : query.Length > 0 ? query : "Moje warunki";
        string? name = await Dialogs.TextAsync(_win, "Zapisz filtr", "Nazwa przycisku", suggested);
        if (name == null)
            return;
        _profile.SavedFilters.Add(new SavedFilter { Name = name, Query = query, Advanced = advanced ? _builder.Root.Clone() : null });
        AppSettings.Current.Save();
        BuildChips();
    }

    private void ShowColumnsMenu()
    {
        var panel = new StackPanel { Spacing = 6, Width = 440 };
        panel.Children.Add(Kit.T("Kolumny z kluczy ramki", "section"));
        if (_keyColumns.Count == 0)
            panel.Children.Add(Kit.T("Brak. Lista pokazuje tylko dane z wywołania i podsumowanie zawartości ramki.", "secondary small"));
        foreach (string path in _keyColumns)
        {
            string p = path;
            var row = new DockPanel();
            var remove = Kit.Btn("Usuń", () => { SetKeyColumns(_keyColumns.Where(x => x != p).ToList()); ShowColumnsMenu(); }, "sm quiet");
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            row.Children.Add(Kit.Line(p, "mono"));
            panel.Children.Add(row);
        }
        panel.Children.Add(new Border { Height = 1, Background = Ui.Divider, Margin = new Thickness(0, 4) });
        panel.Children.Add(Kit.T("Propozycje z ostatnich 2 000 ramek", "section"));
        var suggestions = new StackPanel { Spacing = 4, Children = { Kit.T("Liczę…", "secondary small") } };
        panel.Children.Add(suggestions);
        panel.Children.Add(new Border { Height = 1, Background = Ui.Divider, Margin = new Thickness(0, 4) });
        var input = new TextBox { PlaceholderText = "dowolna ścieżka, np. data/paczka_id", Classes = { "mono" } };
        var add = Kit.Btn("Dodaj", () => AddColumn(input.Text), "sm");
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { AddColumn(input.Text); e.Handled = true; } };
        var inputRow = new DockPanel();
        DockPanel.SetDock(add, Dock.Right);
        add.Margin = new Thickness(6, 0, 0, 0);
        inputRow.Children.Add(add);
        inputRow.Children.Add(input);
        panel.Children.Add(inputRow);
        if (_profile.BuiltIn)
            panel.Children.Add(Kit.T("To zmiany tylko na tę sesję — żeby je zachować, zapisz widok.", "secondary small"));

        _columnsButton.Flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedRight };
        _columnsButton.Flyout.ShowAt(_columnsButton);
        _ = FillSuggestionsAsync(suggestions);

        void AddColumn(string? text)
        {
            string path = (text ?? "").Trim().Trim('/');
            if (path.StartsWith("main/", StringComparison.Ordinal)) path = path[5..];
            if (path.Length == 0 || _keyColumns.Contains(path)) return;
            SetKeyColumns([.. _keyColumns, path]);
            ShowColumnsMenu();
        }
    }

    private async Task FillSuggestionsAsync(StackPanel target)
    {
        var sample = _store.All.Skip(Math.Max(0, _store.All.Count - 2000)).ToArray();
        var secrets = _win.SecretNames();
        var stats = await Task.Run(() =>
        {
            var map = new Dictionary<string, (int Count, HashSet<string> Distinct)>();
            foreach (var r in sample)
            {
                var f = r.TryParse();
                if (f == null) continue;
                FrameFields.Walk(f.main, "", (path, name, code, bytes) =>
                {
                    if (secrets.Contains(name.ToLowerInvariant()) || ValueFormat.IsArray(code)) return;
                    if (!map.TryGetValue(path, out var s)) s = (0, new HashSet<string>());
                    s.Count++;
                    if (s.Distinct.Count < 201) s.Distinct.Add(FrameFields.MatchText(code, bytes));
                    map[path] = s;
                });
            }
            return map.Select(kv => (Path: kv.Key, Freq: (double)kv.Value.Count / Math.Max(1, sample.Length), Distinct: kv.Value.Distinct.Count))
                      .Where(x => x.Freq >= 0.05 && x.Distinct >= 2)
                      .OrderByDescending(x => x.Freq * (x.Distinct <= 50 ? 1 : 0.4))
                      .ToList();
        });
        target.Children.Clear();
        var shown = stats.Where(s => !_keyColumns.Contains(s.Path)).Take(6).ToList();
        if (shown.Count == 0)
        {
            target.Children.Add(Kit.T(sample.Length == 0 ? "Brak ramek do analizy." : "Brak kluczy, które powtarzają się w ramkach.", "secondary small"));
            return;
        }
        foreach (var s in shown)
        {
            string path = s.Path;
            string desc = $"w {s.Freq * 100:0}% ramek · " + (s.Distinct > 200 ? "ponad 200 różnych — wygląda na identyfikator" : $"{s.Distinct} {Ui.Plural(s.Distinct, "wartość", "różne wartości", "różnych wartości")}");
            var row = new DockPanel();
            var add = Kit.Btn("Dodaj", () => { SetKeyColumns([.. _keyColumns, path]); ShowColumnsMenu(); }, "sm");
            DockPanel.SetDock(add, Dock.Right);
            row.Children.Add(add);
            row.Children.Add(Kit.Col(1, Kit.Line(path, "mono"), Kit.Line(desc, "secondary small")));
            target.Children.Add(row);
        }
    }

    private static Control FilterHelp()
    {
        var rows = new (string, string)[]
        {
            ("tekst", "etykieta, kanał, program albo miejsce wywołania"),
            ("ścieżka=wartość", "dowolny klucz ramki, dokładna wartość; wystarczy koniec ścieżki, np. paczka_id=k7Qx2"),
            ("ścieżka~tekst", "wartość zawiera tekst, np. com~cloud"),
            ("ścieżka/z/ukośnikiem", "ramki, które mają taki klucz"),
            ("app:  kanał:  etykieta:", "program, kanał i etykieta podane przez nadawcę"),
            ("poziom:błąd", "poziom ustawiony w wywołaniu (info, ostrzeżenie, błąd)"),
            (">8kb  <500b", "rozmiar ramki"),
            ("#1234", "ramka o tym numerze"),
            ("-warunek", "zaprzeczenie, np. -app:testhost"),
            ("\"dwa słowa\"", "cudzysłów łączy słowa w jeden warunek"),
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*"), RowSpacing = 6, ColumnSpacing = 12, Width = 480 };
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = Kit.T(rows[i].Item1, "mono blue");
            Grid.SetRow(k, i);
            var v = Kit.T(rows[i].Item2, "secondary");
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
        }
        return Kit.Col(10, Kit.T("Składnia filtra", "h3"), grid,
            Kit.T("Warunki rozdzielone spacją muszą być spełnione razem. Filtr nie zna żadnego formatu ramek — sprawdza to, co w nich faktycznie jest. Filtr tylko ukrywa ramki, historia zostaje.", "secondary small"),
            Kit.T("Nie pamiętasz składni? Przycisk „Warunki” obok otwiera kreator: wybierasz pole, porównanie i wartość z list, łączysz warunki przez I / LUB, a pod spodem widać to samo jako .Where() w C#.", "blue small"));
    }

    // ── Szczegóły ramki ───────────────────────────────────────────────────────────────

    private void ShowDetail(FrameRecord? r)
    {
        _detailHead.Children.Clear();
        if (r == null)
        {
            _selectedSeq = -1;
            _detailDoc = null;
            _detailTree.Document = null;
            _waitingShown = _store.All.Count == 0;
            _detailHead.Children.Add(Kit.Col(8,
                Kit.T(_store.All.Count == 0 ? "Czekam na ramki" : "Wybierz ramkę z listy", "h2"),
                Kit.T(_store.All.Count == 0
                    ? "W programie uruchomionym w trybie Debug wywołaj:"
                    : "Strzałki przesuwają zaznaczenie, Enter otwiera ramkę w osobnej karcie, prawy przycisk pokazuje więcej akcji.", "secondary"),
                _store.All.Count == 0 ? Kit.Code("frame.SendToViewer(\"przed wysłaniem\",\n                   channel: \"NTLS\");") : new Control()));
            return;
        }

        _selectedSeq = r.Seq;
        _detailHead.Children.Add(Kit.Col(2, Kit.Sel(r.Label.Length > 0 ? r.Label : "(bez etykiety)", "h2"),
            Kit.T($"#{Ui.N(r.Seq)} · {r.LocalTime:HH:mm:ss.fff}", "secondary")));

        var frame = r.TryParse();
        int values = 0, containers = 0;
        if (frame != null)
            ValueFormat.TryParseFrame(r.Payload, out values, out containers);
        _detailHead.Children.Add(Kit.Defs(
        [
            ("Program", $"{r.Process} · PID {r.Pid}", null),
            ("Kanał", r.Channel.Length > 0 ? r.Channel : "—", null),
            ("Poziom", FrameRecord.LevelText(r.Level), r.Level == DNVLevel.Error ? "orange" : null),
            ("Wywołanie", $"{r.CallSite} · {r.Member}", "mono"),
            ("Wątek", r.Thread.ToString(), null),
            ("Rozmiar", $"{Ui.Size(r.Size)}  ({Ui.N(r.Size)} B)", null),
            ("Zawartość", frame == null ? "ramka nieczytelna" : TreeDocument.Summary(values, containers), null),
        ], 96));

        var actions = Kit.Wrap(Kit.Btn("Otwórz w karcie", OpenSelectedInTab, "sm"));
        if (_profile.CorrelationKey is { } corr && frame != null)
        {
            string value = FrameFields.ValueAt(frame, corr, null);
            if (value != "—")
                actions.Children.Add(Kit.Btn("Powiązane przez " + corr, () => SetFilterText($"{corr}={value}"), "sm"));
        }
        actions.Children.Add(Kit.Btn("Porównaj z poprzednią", () => _ = CompareWithPreviousAsync(r), "sm quiet"));
        actions.Children.Add(Kit.Btn("Kopiuj Base64", () => _ = Kit.CopyAsync(this, Convert.ToBase64String(r.Payload)), "sm quiet"));
        _detailHead.Children.Add(actions);

        var secretsToggle = Kit.Btn(_revealSecrets ? "Ukryj wrażliwe" : "Pokaż ukryte", () =>
        {
            _revealSecrets = !_revealSecrets;
            ShowDetail(r);
        }, "sm quiet");
        var header = new DockPanel();
        DockPanel.SetDock(secretsToggle, Dock.Right);
        header.Children.Add(secretsToggle);
        header.Children.Add(Kit.T("Zawartość ramki", "section"));
        _detailHead.Children.Add(header);

        if (frame == null)
        {
            _detailDoc = null;
            _detailTree.Document = null;
            _detailHead.Children.Add(Kit.T(DnvDiagnostics.WalkIndex(r.Payload).Detail, "orange"));
            return;
        }
        _detailDoc = new FrameDocument(frame, $"#{r.Seq}", _win.SecretNames()) { RevealSecrets = _revealSecrets };
        _detailDoc.ExpandAll(_detailDoc.RootNode, true, 5000);
        _detailTree.Document = _detailDoc;
    }

    private void OpenSelectedInTab()
    {
        var r = _grid.SelectedFrame;
        if (r?.TryParse() is not { } frame)
            return;
        _win.OpenFrame(frame, $"#{Ui.N(r.Seq)} · {(r.Label.Length > 0 ? r.Label : "ramka")}", $"{r.Process} · {r.CallSite} · {r.LocalTime:HH:mm:ss.fff}");
    }

    private async Task CompareWithPreviousAsync(FrameRecord r)
    {
        FrameRecord? previous = null;
        for (int i = _store.All.Count - 1; i >= 0; i--)
        {
            var x = _store.All[i];
            if (x.Seq < r.Seq && x.Label == r.Label && x.SourceKey == r.SourceKey && x.Channel == r.Channel)
            {
                previous = x;
                break;
            }
        }
        if (previous == null)
        {
            await Dialogs.MessageAsync(_win, "Brak wcześniejszej ramki", $"Nie ma wcześniejszej ramki z etykietą „{r.Label}” z tego samego programu.");
            return;
        }
        var a = previous.TryParse();
        var b = r.TryParse();
        if (a == null || b == null)
            return;
        var diff = await Task.Run(() => DnvDiff.Compare(a.main, b.main));
        _win.OpenDiff($"#{previous.Seq} → #{r.Seq}", $"#{Ui.N(previous.Seq)} ({previous.LocalTime:HH:mm:ss.fff})", $"#{Ui.N(r.Seq)} ({r.LocalTime:HH:mm:ss.fff})", diff);
    }

    private void ShowRowMenu(int index, Point? point)
    {
        if (index < 0 || index >= _grid.Rows.Count)
            return;
        var r = _grid.Rows[index];
        var items = new List<Control>
        {
            Kit.Item("Otwórz w karcie", OpenSelectedInTab, "Enter"),
            Kit.Item("Porównaj z poprzednią o tej etykiecie", () => _ = CompareWithPreviousAsync(r)),
            new Separator(),
            Kit.Item("Pokaż tylko ten program", () => { foreach (var s in _store.Sources) if (s.Key != r.SourceKey) _hidden.Add(s.Key); BuildChips(); _ = ApplyFilterAsync(); }),
            Kit.Item("Filtruj po tej etykiecie", () => SetFilterText($"etykieta:\"{r.Label}\"")),
            Kit.Item("Filtruj po tym kanale", () => SetFilterText($"kanał:{r.Channel}"), null, r.Channel.Length > 0),
            Kit.Item("Dodaj warunek: etykieta = „" + Shorten(r.Label) + "”", () => AddCondition(new QueryNode { Field = "label", Op = "eq", Value = r.Label }), null, r.Label.Length > 0),
            new Separator(),
            Kit.Item("Kopiuj jako Base64", () => _ = Kit.CopyAsync(this, Convert.ToBase64String(r.Payload))),
            Kit.Item("Kopiuj jako JSON", () => { if (r.TryParse() is { } f) _ = Kit.CopyAsync(this, JsonExport.ToJson(f.main)); }),
            Kit.Item("Kopiuj miejsce wywołania", () => _ = Kit.CopyAsync(this, $"{r.File}:{r.Line}")),
        };
        OpenMenu(_grid, items, index, point);
    }

    private void ShowFieldMenu(int index, Point? point)
    {
        if (_detailDoc == null || index < 0)
            return;
        var n = _detailDoc.View[index];
        string path = n.Path.StartsWith("main/", StringComparison.Ordinal) ? n.Path[5..] : n.Path;
        if (n.Parent == null)
            return;
        bool secret = _detailDoc.IsSecret(n);
        string text = "";
        if (n.Value != null && ValueFormat.TryRaw(n.Value, out var code, out var bytes))
            text = FrameFields.MatchText(code, bytes);
        var items = new List<Control>();
        if (!n.IsContainer)
        {
            items.Add(Kit.Item("Filtruj po tej wartości", () => SetFilterText($"{path}=\"{text}\""), null, !secret && text.Length < 300));
            items.Add(Kit.Item("Dodaj warunek: " + path + " = „" + Shorten(text) + "”", () => AddCondition(new QueryNode { Field = "key", Path = path, Op = "eq", Value = text }), null, !secret && text.Length < 300));
            items.Add(Kit.Item("Dodaj jako kolumnę", () => { if (!_keyColumns.Contains(path)) SetKeyColumns([.. _keyColumns, path]); }, null, !_keyColumns.Contains(path)));
            items.Add(Kit.Item("Łącz ramki w pary po tym kluczu", () =>
            {
                _profile.CorrelationKey = path;
                AppSettings.Current.Save();
                ShowDetail(_grid.SelectedFrame);
            }, null, !_profile.BuiltIn));
            items.Add(new Separator());
            items.Add(Kit.Item("Kopiuj wartość", () => _ = Kit.CopyAsync(this, text), "Ctrl+C", !secret));
        }
        items.Add(Kit.Item("Pokaż ramki z tym kluczem", () => SetFilterText(path.Contains('/') ? path : path + "/")));
        items.Add(Kit.Item("Dodaj warunek: " + path + " istnieje", () => AddCondition(new QueryNode { Field = "key", Path = path, Op = "exists" })));
        items.Add(Kit.Item("Kopiuj ścieżkę", () => _ = Kit.CopyAsync(this, path)));
        if (_profile.BuiltIn && !n.IsContainer)
            items.Add(Kit.Item("(„Łącz w pary” wymaga własnego widoku)", () => { }, null, false));
        OpenMenu(_detailTree, items, index, point);
    }

    internal void AddCondition(QueryNode condition)
    {
        ShowBuilder(true);
        _builder.AddCondition(condition);
    }

    private static string Shorten(string s) => s.Length > 28 ? s[..28] + "…" : s;

    private static void OpenMenu(VirtualRows target, List<Control> items, int index, Point? point)
    {
        var menu = new ContextMenu { ItemsSource = items, PlacementTarget = target };
        if (point != null)
            menu.Placement = PlacementMode.Pointer;
        else
        {
            menu.Placement = PlacementMode.AnchorAndGravity;
            menu.PlacementRect = target.RowBounds(index);
            menu.PlacementAnchor = Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.BottomLeft;
            menu.PlacementGravity = Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.BottomRight;
        }
        menu.Open(target);
    }

    private void JumpToSecond(long second)
    {
        int index = _grid.IndexOfSecond(second);
        if (index < 0)
            return;
        _grid.Following = false;
        _grid.Select(index, scrollIntoView: false, raise: false);
        _grid.ScrollIntoView(index, center: true);
        ShowDetail(_grid.SelectedFrame);
        UpdateFollowUi();
    }

    private void Clear()
    {
        _store.Clear();
        _sortCache.Clear();
        if (_sortKey != null)
            _grid.SetSortedRows(Array.Empty<FrameRecord>());
        _grid.RowsChanged();
        _grid.ResetSelection();
        ShowDetail(null);
        _newWhilePaused = 0;
        BuildChips();
        UpdateFollowUi();
        UpdateStatus(force: true);
    }

    private async Task SaveSessionAsync()
    {
        IReadOnlyList<FrameRecord> frames = _store.All;
        if (_store.Visible.Count != _store.All.Count)
        {
            int choice = await Dialogs.ChooseAsync(_win, "Co zapisać?", $"Filtr pokazuje {Ui.N(_store.Visible.Count)} z {Ui.N(_store.All.Count)} ramek.", "Wszystkie ramki", "Tylko widoczne", "Anuluj");
            if (choice is < 0 or 2) return;
            if (choice == 1) frames = _store.Visible;
        }
        if (frames.Count == 0)
        {
            await Dialogs.MessageAsync(_win, "Nie ma czego zapisać", "Lista ramek jest pusta.");
            return;
        }
        Directory.CreateDirectory(AppPaths.Sessions);
        var folder = await _win.StorageProvider.TryGetFolderFromPathAsync(new Uri(AppPaths.Sessions));
        var target = await _win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Zapisz sesję odbierania",
            SuggestedFileName = $"Sesja {DateTime.Now:yyyy-MM-dd HH-mm}.dnvsession",
            SuggestedStartLocation = folder,
            DefaultExtension = "dnvsession",
            FileTypeChoices = [new FilePickerFileType("Sesja DNV Viewer") { Patterns = ["*.dnvsession"] }],
        });
        if (target?.TryGetLocalPath() is not { } path)
            return;
        var snapshot = frames.ToArray();
        await Task.Run(() => SessionFile.Save(path, snapshot));
    }

    public bool HandleShortcut(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (ctrl && shift && e.Key == Key.F) { ShowBuilder(!_builder.IsVisible); return true; }
        if (ctrl && e.Key == Key.F) { _filter.Focus(); _filter.SelectAll(); return true; }
        if (e.Key == Key.Space && ctrl && _live) { SetFollowing(!_grid.Following); return true; }
        return false;
    }

    public void Activated() => Dispatcher.UIThread.Post(() => _grid.Focus(), DispatcherPriority.Input);
}
