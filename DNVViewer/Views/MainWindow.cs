using AdvancedDNV;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DNVViewer.Core;
using DNVViewer.Model;

namespace DNVViewer.Views;

internal interface ITabView
{
    bool HandleShortcut(KeyEventArgs e) => false;
    Task<bool> CanCloseAsync() => Task.FromResult(true);
    void Closed() { }
    void Activated() { }
}

internal sealed class TabInfo
{
    public required string Title { get; set; }
    public required Control View { get; set; }
    public string Icon { get; set; } = Kit.Icons.File;
    public string? Key { get; init; }
    public string? Tooltip { get; set; }
    public bool Closable { get; init; } = true;
    public bool LiveDot { get; set; }
    public bool ReadOnly { get; set; }
    public bool Encrypted { get; set; }
    public Func<bool>? Dirty { get; set; }
    public Func<string?>? Badge { get; set; }
}

internal sealed class MainWindow : Window
{
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ContentControl _host = new();
    private readonly Panel _overlay = new() { IsVisible = false };
    private readonly ContentControl _overlayContent = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 110, 16, 16) };
    private readonly Border _dropHint;
    private readonly List<TabInfo> _tabs = [];
    private TabInfo? _active;
    private string _stripSignature = "";
    private Action? _cancelOverlay;
    private bool _closingConfirmed;
    private int _smokeErrors;

    public FrameStore Frames { get; } = new();
    public ViewerServer Server { get; }
    private readonly FramesView _framesView;
    private readonly TabInfo _framesTab;

    public MainWindow()
    {
        Title = "DNV Viewer";
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://DNVViewer/Assets/icon.ico")));
        Width = AppSettings.Current.WindowWidth;
        Height = AppSettings.Current.WindowHeight;
        MinWidth = 900;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (AppSettings.Current.WindowMaximized)
            WindowState = WindowState.Maximized;
        // Własny pasek tytułu: zakładki zamiast tytułu. Systemowa zostaje tylko ramka (zmiana rozmiaru, cień),
        // a przyciski okna rysujemy sami — z rolami, więc system traktuje je jak swoje (np. układy przyciągania w Win11).
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorations = WindowDecorations.BorderOnly;
        Background = Ui.Window;

        Frames.MemoryLimitMb = AppSettings.Current.FrameMemoryLimitMb;
        Server = new ViewerServer(Frames);

        // Pasek tytułu: znak programu, zakładki, pusty obszar do przeciągania okna, miejsce na przyciski systemowe
        var mark = new Border { Width = 36, Child = Kit.Icon(Kit.Icons.Tree, 18, Ui.Blue), HorizontalAlignment = HorizontalAlignment.Center };
        var newTab = new Button { Content = Kit.Icon(Kit.Icons.Plus, 14, Ui.Fg2), Classes = { "tabx" }, Width = 30, Height = 30, Margin = new Thickness(4, 0, 0, 1), VerticalAlignment = VerticalAlignment.Bottom };
        ToolTip.SetTip(newTab, "Nowa karta (Ctrl+T)");
        newTab.Click += (_, _) => ShowStart();
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Children = { _tabStrip, newTab } };
        var tabScroll = new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        WindowDecorationProperties.SetElementRole(tabScroll, WindowDecorationsElementRole.User);

        var drag = new Border { Background = Brushes.Transparent };
        WindowDecorationProperties.SetElementRole(drag, WindowDecorationsElementRole.TitleBar);

        var caption = BuildCaptionButtons();

        var titleBar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), Height = 40, Background = Ui.Window };
        WindowDecorationProperties.SetElementRole(titleBar, WindowDecorationsElementRole.TitleBar);
        Grid.SetColumn(tabScroll, 1);
        Grid.SetColumn(drag, 2);
        Grid.SetColumn(caption, 3);
        titleBar.Children.Add(mark);
        titleBar.Children.Add(tabScroll);
        titleBar.Children.Add(drag);
        titleBar.Children.Add(caption);

        var root = new Grid { RowDefinitions = new RowDefinitions("40,*") };
        Grid.SetRow(_host, 1);
        root.Children.Add(titleBar);
        root.Children.Add(_host);

        var scrim = new Border { Background = Ui.B("#8C0A0D0F") };
        scrim.PointerPressed += (_, _) => _cancelOverlay?.Invoke();
        _overlay.Children.Add(scrim);
        _overlay.Children.Add(_overlayContent);

        _dropHint = new Border
        {
            IsVisible = false,
            Background = Ui.B("#D91C2226"),
            BorderBrush = Ui.Blue,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(12, 52, 12, 12),
            IsHitTestVisible = false,
            Child = Kit.Col(8, Kit.Icon(Kit.Icons.File, 32, Ui.Blue), Kit.T("Upuść pliki .dnv albo .dnvsession, żeby je otworzyć", "h3")),
        };
        ((StackPanel)_dropHint.Child).HorizontalAlignment = HorizontalAlignment.Center;
        ((StackPanel)_dropHint.Child).VerticalAlignment = VerticalAlignment.Center;

        Content = new Panel { Children = { root, _dropHint, _overlay } };

        // Karta odebranych ramek jest zawsze pierwsza
        _framesView = new FramesView(this, Frames, live: true);
        _framesTab = new TabInfo
        {
            Title = "Odebrane",
            View = _framesView,
            Icon = Kit.Icons.Inbox,
            Closable = false,
            Badge = () => Ui.N(Frames.Received),
        };
        _framesTab.LiveDot = true;
        _tabs.Add(_framesTab);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => _dropHint.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);

        var stripTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => RefreshTabStrip());
        stripTimer.Start();

        Opened += (_, _) =>
        {
            if (AppSettings.Current.ReceivingEnabled)
                Server.Start();
            if (Program.StartupFiles.Length == 0)
                ShowStart();
            else
                Activate(_framesTab);
        };
        Closing += OnClosing;

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            _smokeErrors++;
            e.Handled = true;
            _ = Dialogs.MessageAsync(this, "Nieoczekiwany błąd", e.Exception.Message);
        };
    }

    public int SmokeTestResult() => _smokeErrors == 0 ? 0 : 1;

    private Control BuildCaptionButtons()
    {
        const string min = "M0 5h10", max = "M0.5 0.5h9v9h-9z", restore = "M2.5 0.5h7v7 M0.5 2.5h7v7h-7z", close = "M0 0l10 10 M10 0L0 10";
        Button Make(string data, string tip, WindowDecorationsElementRole role, Action click, bool isClose = false)
        {
            var icon = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(data), Stroke = Ui.Fg2, StrokeThickness = 1, Width = 10, Height = 10, Stretch = Stretch.None };
            var b = new Button { Content = icon, Classes = { "caption" } };
            if (isClose) b.Classes.Add("close");
            ToolTip.SetTip(b, tip);
            Avalonia.Automation.AutomationProperties.SetName(b, tip);
            WindowDecorationProperties.SetElementRole(b, role);
            b.Click += (_, _) => click();
            return b;
        }
        var maximize = Make(max, "Maksymalizuj", WindowDecorationsElementRole.MaximizeButton,
            () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            bool maxed = WindowState == WindowState.Maximized;
            ((Avalonia.Controls.Shapes.Path)maximize.Content!).Data = Geometry.Parse(maxed ? restore : max);
            ToolTip.SetTip(maximize, maxed ? "Przywróć" : "Maksymalizuj");
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Children =
            {
                Make(min, "Minimalizuj", WindowDecorationsElementRole.MinimizeButton, () => WindowState = WindowState.Minimized),
                maximize,
                Make(close, "Zamknij", WindowDecorationsElementRole.CloseButton, Close, isClose: true),
            },
        };
    }

    internal void CloseOverlay() => _cancelOverlay?.Invoke();

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    // ── Zakładki ──────────────────────────────────────────────────────────────────────

    public IReadOnlyList<TabInfo> Tabs => _tabs;
    public TabInfo? ActiveTab => _active;

    public void AddTab(TabInfo tab, bool activate = true)
    {
        _tabs.Add(tab);
        if (activate)
            Activate(tab);
        else
            RefreshTabStrip(force: true);
    }

    public void Activate(TabInfo tab)
    {
        _active = tab;
        _host.Content = tab.View;
        (tab.View as ITabView)?.Activated();
        RefreshTabStrip(force: true);
    }

    public async Task CloseTabAsync(TabInfo tab)
    {
        if (!tab.Closable)
            return;
        if (tab.View is ITabView view && !await view.CanCloseAsync())
            return;
        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        (tab.View as ITabView)?.Closed();
        if (_active == tab)
        {
            var next = _tabs.Count == 0 ? null : _tabs[Math.Clamp(index - 1, 0, _tabs.Count - 1)];
            if (next != null) Activate(next);
            else { _active = null; _host.Content = null; }
        }
        RefreshTabStrip(force: true);
    }

    public void RefreshTabStrip(bool force = false)
    {
        string signature = string.Join("|", _tabs.Select(t => $"{t.Title}:{t.Dirty?.Invoke()}:{t.Badge?.Invoke()}:{t.ReadOnly}:{t == _active}:{(t.LiveDot && Server.IsRunning)}"));
        if (!force && signature == _stripSignature)
            return;
        _stripSignature = signature;
        _tabStrip.Children.Clear();
        foreach (var tab in _tabs)
            _tabStrip.Children.Add(BuildTab(tab));
    }

    private Control BuildTab(TabInfo tab)
    {
        bool active = tab == _active;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (tab.LiveDot)
            content.Children.Add(Kit.Dot(Server.IsRunning ? Ui.Green : Ui.Fg3, 8));
        else
            content.Children.Add(Kit.Icon(tab.Icon, 14, active ? Ui.Fg : Ui.Fg2));
        content.Children.Add(new TextBlock { Text = tab.Title, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        if (tab.Encrypted)
            content.Children.Add(Kit.Icon(Kit.Icons.Lock, 11, Ui.Fg2));
        if (tab.ReadOnly)
            content.Children.Add(new Border
            {
                BorderBrush = Ui.B("#80FF7800"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "tylko odczyt", FontSize = 11, Foreground = Ui.Orange },
            });
        if (tab.Dirty?.Invoke() == true)
            content.Children.Add(Kit.Dot(Ui.Blue, 7));
        if (tab.Badge?.Invoke() is { } badge)
            content.Children.Add(new TextBlock { Text = badge, FontSize = 12, Foreground = Ui.Fg2, VerticalAlignment = VerticalAlignment.Center });

        var main = new Button { Content = content, Classes = { "tabmain" } };
        if (tab.Tooltip != null) ToolTip.SetTip(main, tab.Tooltip);
        main.Click += (_, _) => Activate(tab);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { main } };
        if (tab.Closable)
        {
            var close = new Button { Content = Kit.Icon(Kit.Icons.Close, 9, Ui.Fg2, 1.8), Classes = { "tabx" }, Margin = new Thickness(0, 0, 4, 0) };
            ToolTip.SetTip(close, "Zamknij kartę (Ctrl+W)");
            Avalonia.Automation.AutomationProperties.SetName(close, "Zamknij " + tab.Title);
            close.Click += async (_, _) => await CloseTabAsync(tab);
            row.Children.Add(close);
        }

        var shell = new Border
        {
            Child = row,
            Height = 32,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Background = active ? Ui.Surface : Brushes.Transparent,
            Padding = new Thickness(2, 0, tab.Closable ? 0 : 8, 0),
        };
        if (!active)
        {
            shell.PointerEntered += (_, _) => shell.Background = Ui.T;
            shell.PointerExited += (_, _) => shell.Background = Brushes.Transparent;
        }
        shell.PointerReleased += async (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Middle)
                await CloseTabAsync(tab);
        };
        return shell;
    }

    // ── Nakładka (okna dialogowe) ─────────────────────────────────────────────────────

    public Task<T> ShowOverlayAsync<T>(Func<Action<T>, Control> build, T cancelValue = default!)
    {
        _cancelOverlay?.Invoke();
        var tcs = new TaskCompletionSource<T>();
        void Done(T value)
        {
            if (tcs.Task.IsCompleted)
                return;
            _overlay.IsVisible = false;
            _overlayContent.Content = null;
            _cancelOverlay = null;
            tcs.TrySetResult(value);
            (_active?.View as Control)?.Focus();
        }
        _overlayContent.Content = build(Done);
        _cancelOverlay = () => Done(cancelValue);
        _overlay.IsVisible = true;
        return tcs.Task;
    }

    // ── Otwieranie ────────────────────────────────────────────────────────────────────

    public async Task OpenFileAsync(string path, bool forceReadOnly = false)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch { return; }

        if (full.EndsWith(".dnvsession", StringComparison.OrdinalIgnoreCase))
        {
            await OpenSessionAsync(full);
            return;
        }

        var existing = _tabs.FirstOrDefault(t => string.Equals(t.Key, full, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            Activate(existing);
            return;
        }

        // Karta „wczytywanie” od razu — duży plik nie blokuje okna, a użytkownik widzi, że coś się dzieje
        var loading = new TabInfo
        {
            Title = System.IO.Path.GetFileName(full),
            Key = full,
            Tooltip = full,
            View = LoadingView(full),
        };
        AddTab(loading);

        string? password = PasswordStore.Get(full);
        bool fromStore = password != null;
        string? error = null;
        while (true)
        {
            var result = await FileDocument.OpenAsync(full, password, forceReadOnly);
            switch (result.Status)
            {
                case OpenStatus.Ok:
                    var doc = result.Document!;
                    if (password != null && !fromStore && _rememberRequested)
                        PasswordStore.Set(full, password);
                    _rememberRequested = false;
                    doc.StartWatching();
                    AppSettings.Current.AddRecent(full, doc.FileSize, doc.ReadOnly, doc.Encrypted);
                    var view = new FileView(this, doc, loading);
                    loading.View = view;
                    loading.ReadOnly = doc.ReadOnly;
                    loading.Encrypted = doc.Encrypted;
                    loading.Dirty = () => doc.IsDirty;
                    if (_active == loading)
                        Activate(loading);
                    RefreshTabStrip(force: true);
                    return;

                case OpenStatus.NeedPassword:
                case OpenStatus.WrongPassword:
                    if (result.Status == OpenStatus.WrongPassword)
                    {
                        if (fromStore)
                        {
                            PasswordStore.Remove(full);
                            error = "Zapamiętane hasło już nie pasuje — plik zmienił hasło albo jest uszkodzony.";
                        }
                        else
                            error = result.Message;
                    }
                    fromStore = false;
                    Activate(loading);
                    var answer = await Dialogs.PasswordAsync(this, full, error, forceReadOnly);
                    if (answer == null)
                    {
                        await CloseTabAsync(loading);
                        return;
                    }
                    password = answer.Password;
                    forceReadOnly = answer.ReadOnly;
                    _rememberRequested = answer.Remember;
                    continue;

                case OpenStatus.Damaged:
                    loading.View = new DiagnosticsView(this, full, password, result.Message);
                    loading.Title = System.IO.Path.GetFileName(full) + " — uszkodzony";
                    loading.Icon = Kit.Icons.Warning;
                    Activate(loading);
                    return;

                default:
                    await CloseTabAsync(loading);
                    await Dialogs.MessageAsync(this, "Nie da się otworzyć pliku", full + "\n\n" + result.Message);
                    return;
            }
        }
    }

    private bool _rememberRequested;

    private static Control LoadingView(string path) => new Border
    {
        Background = Ui.Surface,
        Child = Kit.Col(12,
            new ProgressBar { IsIndeterminate = true, Width = 260 },
            Kit.T("Wczytywanie " + System.IO.Path.GetFileName(path) + "…", "secondary")),
        Padding = new Thickness(40),
    };

    public async Task PickAndOpenAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Otwórz plik DNV",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Pliki DNV") { Patterns = ["*.dnv", "*.bak", "*.dnvsession"] },
                new FilePickerFileType("Wszystkie pliki") { Patterns = ["*"] },
            ],
        });
        foreach (var f in files)
            if (f.TryGetLocalPath() is { } local)
                await OpenFileAsync(local);
    }

    public void OpenFrame(DNVFrame frame, string title, string? tooltip = null)
    {
        var doc = new FrameDocument(frame, title, SecretNames());
        var tab = new TabInfo { Title = title, Icon = Kit.Icons.Frame, Tooltip = tooltip, View = null! };
        tab.View = new FileView(this, doc, tab);
        AddTab(tab);
    }

    public void OpenDiff(string title, string before, string after, List<DiffEntry> diff)
    {
        var tab = new TabInfo { Title = title, Icon = Kit.Icons.Compare, View = new DiffView(diff, before, after) };
        AddTab(tab);
    }

    public void ShowStart()
    {
        var start = _tabs.FirstOrDefault(t => t.View is StartView);
        if (start != null)
        {
            ((StartView)start.View).Refresh();
            Activate(start);
            return;
        }
        AddTab(new TabInfo { Title = "Start", Icon = Kit.Icons.Home, View = new StartView(this) });
    }

    public void ShowReceived() => Activate(_framesTab);

    public async Task OpenSessionAsync(string path)
    {
        try
        {
            var records = await Task.Run(() => SessionFile.Load(path));
            var store = new FrameStore { MemoryLimitMb = int.MaxValue / 2 };
            foreach (var r in records)
                store.Enqueue(r);
            store.Drain(int.MaxValue);
            var tab = new TabInfo { Title = System.IO.Path.GetFileNameWithoutExtension(path), Icon = Kit.Icons.Inbox, Tooltip = path, Key = path, View = null! };
            tab.View = new FramesView(this, store, live: false);
            tab.Badge = () => Ui.N(store.All.Count);
            AddTab(tab);
        }
        catch (Exception e)
        {
            await Dialogs.MessageAsync(this, "Nie da się otworzyć sesji", e.Message);
        }
    }

    /// <summary> Ramka ze schowka: Base64 albo bajty szesnastkowo (np. skopiowane z logu) </summary>
    public async Task PasteFrameAsync()
    {
        string? text = await Kit.PasteTextAsync(this);
        if (string.IsNullOrWhiteSpace(text))
        {
            await Dialogs.MessageAsync(this, "Schowek jest pusty", "Skopiuj ramkę jako Base64 albo bajty szesnastkowo i spróbuj ponownie.");
            return;
        }
        text = text.Trim();
        byte[]? bytes = null;
        try { bytes = Convert.FromBase64String(text); } catch { }
        if (bytes == null && ValueFormat.TryParseBytes(text, out var hex))
            bytes = hex;
        if (bytes == null)
        {
            await Dialogs.MessageAsync(this, "To nie wygląda na ramkę", "W schowku nie ma ani Base64, ani bajtów zapisanych szesnastkowo.");
            return;
        }
        try
        {
            OpenFrame(new DNVFrame(bytes), "Ramka ze schowka", $"{bytes.Length} B ze schowka");
        }
        catch (Exception e)
        {
            await Dialogs.MessageAsync(this, "Nie da się odczytać ramki", e.Message + "\n\n" + DnvDiagnostics.WalkIndex(bytes).Detail);
        }
    }

    public HashSet<string> SecretNames() => new(AppSettings.Current.SecretKeyNames.Select(s => s.ToLowerInvariant()));

    // ── Przeciąganie plików, skróty, zamykanie ────────────────────────────────────────

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool files = e.DataTransfer.TryGetFiles() is { Length: > 0 };
        e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
        _dropHint.IsVisible = files;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        _dropHint.IsVisible = false;
        if (e.DataTransfer.TryGetFiles() is not { } items)
            return;
        foreach (var item in items)
            if (item.TryGetLocalPath() is { } path && File.Exists(path))
                await OpenFileAsync(path);
    }

    private async void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_overlay.IsVisible)
            return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (ctrl && e.Key == Key.O) { e.Handled = true; await PickAndOpenAsync(); return; }
        if (ctrl && e.Key == Key.T) { e.Handled = true; ShowStart(); return; }
        if (ctrl && e.Key == Key.W) { e.Handled = true; if (_active != null) await CloseTabAsync(_active); return; }
        if (ctrl && shift && e.Key == Key.V && FocusManager?.GetFocusedElement() is not TextBox) { e.Handled = true; await PasteFrameAsync(); return; }
        if (ctrl && e.Key == Key.Tab && _tabs.Count > 1 && _active != null)
        {
            int i = _tabs.IndexOf(_active);
            Activate(_tabs[(i + (shift ? -1 : 1) + _tabs.Count) % _tabs.Count]);
            e.Handled = true;
            return;
        }
        if (_active?.View is ITabView view && view.HandleShortcut(e))
            e.Handled = true;
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closingConfirmed)
        {
            SaveWindowState();
            Server.Stop();
            foreach (var t in _tabs)
                (t.View as ITabView)?.Closed();
            return;
        }
        var dirty = _tabs.Where(t => t.Dirty?.Invoke() == true).ToList();
        if (dirty.Count == 0)
        {
            _closingConfirmed = true;
            SaveWindowState();
            Server.Stop();
            foreach (var t in _tabs)
                (t.View as ITabView)?.Closed();
            return;
        }
        e.Cancel = true;
        foreach (var tab in dirty)
        {
            Activate(tab);
            if (tab.View is ITabView view && !await view.CanCloseAsync())
                return; // anulowano zamykanie
        }
        _closingConfirmed = true;
        Close();
    }

    private void SaveWindowState()
    {
        var s = AppSettings.Current;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            s.WindowWidth = Bounds.Width;
            s.WindowHeight = Bounds.Height;
        }
        s.Save();
    }
}
