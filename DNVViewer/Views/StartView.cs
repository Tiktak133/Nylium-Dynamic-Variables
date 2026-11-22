using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DNVViewer.Core;

namespace DNVViewer.Views;

/// <summary> Start: ostatnie pliki (z informacją o haśle), otwieranie, odbieranie ramek, ustawienia haseł i danych </summary>
internal sealed class StartView : Grid, ITabView
{
    private readonly MainWindow _win;
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly TextBox _filter = new() { PlaceholderText = "Filtruj po nazwie lub ścieżce", Width = 280 };
    private readonly StackPanel _right = new() { Spacing = 24, Margin = new Thickness(20, 24, 28, 24) };

    public StartView(MainWindow win)
    {
        _win = win;
        Background = Ui.Surface;
        ColumnDefinitions = new ColumnDefinitions("*,1,420");

        var head = new DockPanel { Margin = new Thickness(28, 24, 28, 12) };
        DockPanel.SetDock(_filter, Dock.Right);
        _filter.InnerLeftContent = new Border { Child = Kit.Icon(Kit.Icons.Search, 14, Ui.Fg2), Margin = new Thickness(8, 0, 0, 0) };
        Avalonia.Automation.AutomationProperties.SetName(_filter, "Filtruj ostatnie pliki");
        _filter.TextChanged += (_, _) => BuildList();
        head.Children.Add(_filter);
        head.Children.Add(Kit.T("Ostatnie pliki", "h1"));

        var columns = RecentRowGrid(Kit.T("Plik", "section"), Kit.T("Hasło", "section"), Kit.T("Otwarty", "section"), Kit.T("Rozmiar", "section"));
        columns.Margin = new Thickness(40, 0, 48, 6);

        var left = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(columns, Dock.Top);
        left.Children.Add(head);
        left.Children.Add(columns);
        left.Children.Add(new ScrollViewer { Content = _list, Padding = new Thickness(28, 0, 28, 16) });
        Children.Add(left);

        var divider = new Border { Background = Ui.Window };
        Grid.SetColumn(divider, 1);
        Children.Add(divider);

        var rightScroll = new ScrollViewer { Content = _right, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(rightScroll, 2);
        Children.Add(rightScroll);

        Refresh();
    }

    public void Activated() => Refresh();

    public void Refresh()
    {
        BuildList();
        BuildRight();
    }

    private static Grid RecentRowGrid(Control file, Control password, Control opened, Control size)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150,130,80"), ColumnSpacing = 12 };
        Grid.SetColumn(password, 1);
        Grid.SetColumn(opened, 2);
        Grid.SetColumn(size, 3);
        size.HorizontalAlignment = HorizontalAlignment.Right;
        g.Children.Add(file);
        g.Children.Add(password);
        g.Children.Add(opened);
        g.Children.Add(size);
        return g;
    }

    private void BuildList()
    {
        _list.Children.Clear();
        string q = _filter.Text?.Trim() ?? "";
        var items = AppSettings.Current.Recent.Where(r => q.Length == 0 || r.Path.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (AppSettings.Current.Recent.Count == 0)
        {
            _list.Children.Add(Kit.Col(8,
                Kit.T("Tu pojawią się otwierane pliki.", "secondary"),
                Kit.T("Otwórz plik przyciskiem po prawej, przeciągnij go na okno albo kliknij dwukrotnie plik .dnv w Eksploratorze.", "secondary small")));
            return;
        }
        if (items.Count == 0)
        {
            _list.Children.Add(Kit.T($"Nic nie pasuje do „{q}”.", "secondary"));
            return;
        }

        foreach (var r in items)
        {
            var recent = r;
            bool exists = File.Exists(r.Path);
            bool remembered = PasswordStore.Has(r.Path);
            string pw = !r.Encrypted ? "bez hasła" : remembered ? "zapamiętane" : "wymaga hasła";

            var name = Kit.Row(8, Kit.Line(Path.GetFileName(r.Path), "h3"));
            if (r.ReadOnly)
                name.Children.Add(new Border
                {
                    BorderBrush = Ui.B("#80FF7800"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 0),
                    VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = "tylko odczyt", FontSize = 11, Foreground = Ui.Orange },
                });
            if (!exists)
                name.Children.Add(Kit.T("nie istnieje", "orange small"));
            // DockPanel (a nie StackPanel) daje tekstowi skończoną szerokość — długa ścieżka przycina się wielokropkiem
            var icon = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(4), Background = Ui.T, Margin = new Thickness(0, 0, 10, 0), Child = Kit.Icon(r.Path.EndsWith(".dnvsession", StringComparison.OrdinalIgnoreCase) ? Kit.Icons.Inbox : Kit.Icons.File, 15, Ui.Fg2) };
            var pathLine = Kit.Line(r.Path, "mono secondary");
            pathLine.TextTrimming = TextTrimming.LeadingCharacterEllipsis;
            ToolTip.SetTip(pathLine, r.Path);
            var fileCell = new DockPanel { Children = { icon, Kit.Col(1, name, pathLine) } };
            DockPanel.SetDock(icon, Dock.Left);
            var pwCell = Kit.Row(6, Kit.Icon(r.Encrypted ? Kit.Icons.Lock : Kit.Icons.File, 12, remembered ? Ui.Fg : Ui.Fg2), Kit.Line(pw, remembered ? "" : "secondary"));
            var row = RecentRowGrid(fileCell, pwCell, Kit.Line(When(r.LastOpened), "secondary small"), Kit.Line(Ui.Size(r.Size), "secondary small"));

            var button = new Button
            {
                Content = row,
                Classes = { "quiet" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 8),
                Opacity = exists ? 1 : 0.6,
            };
            button.Click += async (_, _) => await _win.OpenFileAsync(recent.Path);
            button.ContextRequested += (_, e) =>
            {
                var menu = new ContextMenu
                {
                    PlacementTarget = button,
                    Placement = PlacementMode.Pointer,
                    ItemsSource = new List<Control>
                    {
                        Kit.Item("Otwórz", () => _ = _win.OpenFileAsync(recent.Path), "Enter", exists),
                        Kit.Item("Otwórz tylko do odczytu", () => _ = _win.OpenFileAsync(recent.Path, forceReadOnly: true), null, exists),
                        Kit.Item("Pokaż w folderze", () => ShowInFolder(recent.Path), null, exists),
                        Kit.Item("Kopiuj ścieżkę", () => _ = Kit.CopyAsync(this, recent.Path)),
                        new Separator(),
                        Kit.Item("Zapomnij hasło", () => { PasswordStore.Remove(recent.Path); Refresh(); }, null, PasswordStore.Has(recent.Path)),
                        Kit.Item("Usuń z listy", () => { AppSettings.Current.Recent.Remove(recent); AppSettings.Current.Save(); Refresh(); }, "Delete"),
                    },
                };
                menu.Open(button);
                e.Handled = true;
            };
            button.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Delete) { AppSettings.Current.Recent.Remove(recent); AppSettings.Current.Save(); Refresh(); e.Handled = true; }
            };
            _list.Children.Add(button);
        }
    }

    private static string When(DateTime t)
    {
        if (t.Date == DateTime.Today) return "dziś, " + t.ToString("HH:mm");
        if (t.Date == DateTime.Today.AddDays(-1)) return "wczoraj, " + t.ToString("HH:mm");
        return t.ToString(t.Year == DateTime.Today.Year ? "d MMMM" : "d MMMM yyyy", Ui.Pl);
    }

    private static void ShowInFolder(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else
                Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path)!) { UseShellExecute = true });
        }
        catch { }
    }

    private void BuildRight()
    {
        _right.Children.Clear();

        _right.Children.Add(Kit.Section("Otwórz",
            WideButton(Kit.Icons.Folder, "Plik .dnv z dysku…", "Ctrl+O", () => _ = _win.PickAndOpenAsync()),
            WideButton(Kit.Icons.Clipboard, "Ramkę ze schowka (Base64 lub hex)", "Ctrl+Shift+V", () => _ = _win.PasteFrameAsync()),
            WideButton(Kit.Icons.Inbox, "Zapisaną sesję odbierania…", null, () => _ = PickSessionAsync()),
            Kit.T("Pliki możesz też upuścić w dowolnym miejscu okna. Drugie uruchomienie programu nie otwiera nowego okna, tylko dokłada kartę.", "secondary small")));

        bool on = _win.Server.IsRunning;
        var status = Kit.Row(6, Kit.Dot(on ? Ui.Green : Ui.Fg3, 8), Kit.T(on ? "włączone" : "wyłączone", "secondary small"));
        var head = new DockPanel();
        DockPanel.SetDock(status, Dock.Right);
        head.Children.Add(status);
        head.Children.Add(Kit.T("Odbieranie ramek", "section"));
        _right.Children.Add(Kit.Col(10, head,
            Kit.Code("// w programie, który debugujesz\nframe.SendToViewer(\"przed wysłaniem\",\n                   channel: \"NTLS\");\n\n// poziom ustawiasz sam\nframe.SendToViewer(\"odpowiedź\",\n                   channel: \"NTLS\",\n                   level: DNVLevel.Error);"),
            Kit.T("Metoda ma atrybut [Conditional(\"DEBUG\")]: w buildzie Release kompilator usuwa całe wywołanie. W Debug, gdy podgląd nie odbiera albo nie jest zainstalowany, wraca od razu. Plik, linię i metodę dokłada kompilator.", "secondary small"),
            Kit.Btn("Przejdź do odebranych ramek", _win.ShowReceived, "quiet")));

        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (mode, label) in new[] { (PasswordMode.Always, "Zawsze"), (PasswordMode.Ask, "Pytaj"), (PasswordMode.Never, "Nigdy") })
        {
            var m = mode;
            var b = new ToggleButton { Content = label, IsChecked = AppSettings.Current.PasswordMode == mode, Classes = { "chip" }, IsEnabled = PasswordStore.Supported };
            b.Click += (_, _) => { AppSettings.Current.PasswordMode = m; AppSettings.Current.Save(); BuildRight(); };
            modes.Children.Add(b);
        }
        string hint = !PasswordStore.Supported
            ? "Zapamiętywanie haseł działa tylko na Windows (DPAPI)."
            : AppSettings.Current.PasswordMode switch
            {
                PasswordMode.Always => "Hasło zapisuje się po pierwszym udanym otwarciu. W oknie hasła możesz to wyłączyć dla jednego pliku.",
                PasswordMode.Ask => "Okno hasła pyta za każdym razem, czy zapamiętać — pole jest domyślnie odznaczone.",
                _ => "Program nie zapisuje nowych haseł. Już zapisane zostają, dopóki ich nie zapomnisz.",
            };
        var forget = Kit.Btn(PasswordStore.Count > 0 ? $"Zapomnij wszystkie hasła ({PasswordStore.Count})" : "Brak zapamiętanych haseł",
            () => { PasswordStore.Clear(); Refresh(); }, "sm");
        forget.IsEnabled = PasswordStore.Count > 0;
        _right.Children.Add(Kit.Section("Zapamiętywanie haseł do plików", modes, Kit.T(hint, "secondary small"), forget));

        var secrets = new TextBox { Text = string.Join(", ", AppSettings.Current.SecretKeyNames), Classes = { "mono" } };
        Avalonia.Automation.AutomationProperties.SetName(secrets, "Ukrywane klucze");
        secrets.LostFocus += (_, _) =>
        {
            AppSettings.Current.SecretKeyNames = (secrets.Text ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Distinct().ToList();
            AppSettings.Current.Save();
        };
        var limit = new TextBox { Text = AppSettings.Current.FrameMemoryLimitMb.ToString(), Width = 90 };
        Avalonia.Automation.AutomationProperties.SetName(limit, "Limit pamięci na ramki w MB");
        limit.LostFocus += (_, _) =>
        {
            if (int.TryParse(limit.Text, out int mb) && mb >= 16)
            {
                AppSettings.Current.FrameMemoryLimitMb = mb;
                _win.Frames.MemoryLimitMb = mb;
                AppSettings.Current.Save();
            }
            else limit.Text = AppSettings.Current.FrameMemoryLimitMb.ToString();
        };
        _right.Children.Add(Kit.Section("Odebrane ramki",
            Kit.T("Ukrywane klucze (nazwy, rozdzielone przecinkami)", "secondary small"), secrets,
            Kit.Row(8, Kit.T("Limit pamięci", "secondary small"), limit, Kit.T("MB", "secondary small")),
            Kit.T("Po przekroczeniu limitu najstarsze ramki są usuwane z listy (zapisane sesje zostają).", "secondary small")));

        _right.Children.Add(Kit.Section("Gdzie program trzyma dane", Kit.Defs(
        [
            ("Ustawienia, widoki", AppPaths.Roaming, "mono"),
            ("Hasła", Path.Combine(AppPaths.Roaming, "passwords.dat") + (PasswordStore.Supported ? " — zaszyfrowane DPAPI" : ""), "mono"),
            ("Zapisane sesje", AppPaths.Sessions, "mono"),
        ], 120), Kit.Btn("Otwórz folder", () =>
        {
            Directory.CreateDirectory(AppPaths.Roaming);
            try { Process.Start(new ProcessStartInfo(AppPaths.Roaming) { UseShellExecute = true }); } catch { }
        }, "sm quiet")));
    }

    private static Button WideButton(string icon, string text, string? gesture, Action run)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(Kit.Icon(icon, 15, Ui.Fg));
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (gesture != null)
        {
            var g = new TextBlock { Text = gesture, FontSize = 11, Foreground = Ui.Fg2, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(g, 2);
            grid.Children.Add(g);
        }
        var b = new Button { Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
        b.Click += (_, _) => run();
        return b;
    }

    private async Task PickSessionAsync()
    {
        Directory.CreateDirectory(AppPaths.Sessions);
        var files = await _win.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Otwórz sesję odbierania",
            SuggestedStartLocation = await _win.StorageProvider.TryGetFolderFromPathAsync(new Uri(AppPaths.Sessions)),
            FileTypeFilter = [new FilePickerFileType("Sesja DNV Viewer") { Patterns = ["*.dnvsession"] }],
        });
        foreach (var f in files)
            if (f.TryGetLocalPath() is { } path)
                await _win.OpenSessionAsync(path);
    }
}
