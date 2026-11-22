using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using DNVViewer.Controls;
using DNVViewer.Core;
using DNVViewer.Model;

namespace DNVViewer.Views;

/// <summary> Różnice między dwoma drzewami (plik i .bak, plik w programie i na dysku, dwie ramki) </summary>
internal sealed class DiffView : Grid, ITabView
{
    private readonly List<DiffEntry> _all;
    private readonly DiffGrid _grid = new();
    private readonly HashSet<DiffKind> _shown = [DiffKind.Added, DiffKind.Removed, DiffKind.Changed];

    public DiffView(List<DiffEntry> diff, string before, string after)
    {
        _all = diff;
        RowDefinitions = new RowDefinitions("Auto,*");
        int added = diff.Count(d => d.Kind == DiffKind.Added), removed = diff.Count(d => d.Kind == DiffKind.Removed), changed = diff.Count(d => d.Kind == DiffKind.Changed);

        var chips = Kit.Row(6);
        foreach (var (kind, label, count) in new[] { (DiffKind.Added, "dodane", added), (DiffKind.Removed, "usunięte", removed), (DiffKind.Changed, "zmienione", changed) })
        {
            var k = kind;
            var chip = new ToggleButton { Content = $"{label} {count}", IsChecked = true, Classes = { "chip" } };
            chip.Click += (_, _) => { if (chip.IsChecked == true) _shown.Add(k); else _shown.Remove(k); Apply(); };
            chips.Children.Add(chip);
        }
        var head = new DockPanel();
        DockPanel.SetDock(chips, Dock.Right);
        head.Children.Add(chips);
        head.Children.Add(Kit.Col(2,
            Kit.Row(8, Kit.T(before, "h3"), Kit.Icon(Kit.Icons.Compare, 14, Ui.Fg2), Kit.T(after, "h3")),
            Kit.T(diff.Count == 0 ? "Brak różnic." : $"{Ui.N(diff.Count)} {Ui.Plural(diff.Count, "różnica", "różnice", "różnic")}", "secondary")));
        Children.Add(new Border { Background = Ui.Surface, Padding = new Thickness(16, 12), Child = head });

        _grid.RowContextRequested += (i, point) =>
        {
            if (i < 0) return;
            var d = _grid.Items[i];
            var menu = new ContextMenu
            {
                PlacementTarget = _grid,
                Placement = PlacementMode.Pointer,
                ItemsSource = new List<Control>
                {
                    Kit.Item("Kopiuj ścieżkę", () => _ = Kit.CopyAsync(this, d.Path)),
                    Kit.Item("Kopiuj „było”", () => _ = Kit.CopyAsync(this, d.Before), null, d.Before.Length > 0),
                    Kit.Item("Kopiuj „jest”", () => _ = Kit.CopyAsync(this, d.After), null, d.After.Length > 0),
                },
            };
            menu.Open(_grid);
        };
        Grid.SetRow(_grid, 1);
        Children.Add(_grid);
        Apply();
    }

    private void Apply() => _grid.Items = _all.Where(d => _shown.Contains(d.Kind)).ToList();
}

/// <summary> Plik, którego nie da się otworzyć: gdzie dokładnie psuje się odczyt i co można zrobić </summary>
internal sealed class DiagnosticsView : Border, ITabView
{
    private readonly MainWindow _win;
    private readonly string _path;
    private readonly StackPanel _steps = new() { Spacing = 10 };

    public DiagnosticsView(MainWindow win, string path, string? password, string message)
    {
        _win = win;
        _path = path;
        Background = Ui.Surface;
        string bak = path + ".bak";
        var actions = Kit.Row(8, Kit.Btn("Spróbuj ponownie", () => _ = RetryAsync(), "primary"));
        if (File.Exists(bak))
            actions.Children.Add(Kit.Btn("Otwórz kopię .bak", () => _ = _win.OpenFileAsync(bak)));

        Child = new ScrollViewer
        {
            Content = Kit.Col(18,
                Kit.Col(4, Kit.T("Nie da się otworzyć pliku", "h1"), Kit.Sel(path, "mono secondary")),
                Kit.T(message, "orange"),
                Kit.Section("Diagnostyka formatu", _steps),
                actions,
                Kit.T("Biblioteka zapisuje plik przez plik tymczasowy i podmianę, więc przerwany zapis zwykle nie psuje danych. Uszkodzenie najczęściej oznacza nadpisanie pliku przez inny program albo błąd dysku — kopia .bak ma stan sprzed kilku minut.", "secondary small")),
            Padding = new Thickness(32, 28),
        };
        _steps.Children.Add(Kit.T("Sprawdzam…", "secondary"));
        _ = AnalyzeAsync(password);
    }

    private async Task AnalyzeAsync(string? password)
    {
        var steps = await Task.Run(() => DnvDiagnostics.Analyze(_path, password));
        _steps.Children.Clear();
        foreach (var s in steps)
        {
            var (icon, brush) = s.State switch
            {
                StepState.Ok => (Kit.Icons.Check, Ui.Green),
                StepState.Error => (Kit.Icons.Close, Ui.Orange),
                StepState.Warning => (Kit.Icons.Warning, Ui.Orange),
                _ => (Kit.Icons.Pause, Ui.Fg2),
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("22,180,*"), ColumnSpacing = 8 };
            var i = Kit.Icon(icon, 14, brush, 2);
            i.VerticalAlignment = VerticalAlignment.Top;
            i.Margin = new Thickness(0, 2, 0, 0);
            row.Children.Add(i);
            var title = Kit.T(s.Title, s.State == StepState.Error ? "orange" : "");
            title.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(title, 1);
            row.Children.Add(title);
            var detail = Kit.Sel(s.Detail, "secondary");
            Grid.SetColumn(detail, 2);
            row.Children.Add(detail);
            _steps.Children.Add(row);
        }
    }

    private async Task RetryAsync()
    {
        var tab = _win.Tabs.FirstOrDefault(t => t.View == this);
        if (tab != null)
            await _win.CloseTabAsync(tab);
        await _win.OpenFileAsync(_path);
    }
}
