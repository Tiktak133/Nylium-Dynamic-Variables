using AdvancedDNV;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using DNVViewer.Core;
using DNVViewer.Model;

namespace DNVViewer.Controls;

/// <summary> Drzewo pliku/ramki jako płaska lista: wcięcie, strzałka, nazwa | wartość | typ | rozmiar </summary>
internal sealed class TreeGrid : VirtualRows
{
    private TreeDocument? _doc;
    private readonly Column _name = new() { Header = "Nazwa", Id = "name", SortKey = "name", Star = 1.15, MinWidth = 120, Width = 260 };
    private readonly Column _value = new() { Header = "Wartość", Id = "value", SortKey = "value", Star = 1.5, MinWidth = 100, Width = 320 };
    private readonly Column _type = new() { Header = "Typ", Id = "type", SortKey = "type", Width = 84 };
    private readonly Column _size = new() { Header = "Rozmiar", Id = "size", SortKey = "size", Width = 118, AlignRight = true };
    private static readonly StreamGeometry Chevron = StreamGeometry.Parse("M 0,0 L 4,4 L 0,8");

    public TreeGrid(bool compact = false)
    {
        if (compact)
            _type.Width = 74;
        SetColumns(compact ? [_name, _value, _type] : [_name, _value, _type, _size]);
    }

    public TreeDocument? Document
    {
        get => _doc;
        set
        {
            _doc = value;
            ResetSelection();
            RowsChanged();
        }
    }

    public event Action<TreeNode>? ToggleRequested;

    public override int RowCount => _doc?.View.Count ?? 0;
    public TreeNode? SelectedNode => _doc != null && SelectedIndex >= 0 && SelectedIndex < _doc.View.Count ? _doc.View[SelectedIndex] : null;

    public void SelectNode(TreeNode node, bool center = true)
    {
        if (_doc == null)
            return;
        int i = IndexOf(node);
        if (i >= 0)
        {
            Select(i, scrollIntoView: false);
            ScrollIntoView(i, center);
        }
    }

    private int IndexOf(TreeNode node)
    {
        var view = _doc!.View;
        for (int i = 0; i < view.Count; i++)
            if (ReferenceEquals(view[i], node))
                return i;
        // po odświeżeniu węzły mogą być nowe — szukamy po ścieżce
        string path = node.Path;
        for (int i = 0; i < view.Count; i++)
            if (view[i].IsContainer == node.IsContainer && view[i].Name == node.Name && view[i].Path == path)
                return i;
        return -1;
    }

    private double Indent(TreeNode n) => 8 + n.Depth * 16;

    protected override void RenderRow(DrawingContext dc, int index, Rect row, RowVisual visual)
    {
        var doc = _doc!;
        var n = doc.View[index];
        bool searching = doc.SearchRows != null;

        // Nazwa: wcięcie + strzałka + nazwa (+ kropka zmiany)
        double x = _name.X + Indent(n);
        if (n.IsContainer)
        {
            bool open = searching || n.Expanded;
            var center = new Point(x + 7, row.Y + row.Height / 2);
            using (dc.PushTransform(Matrix.CreateTranslation(-2, -4) * (open ? Matrix.CreateRotation(Math.PI / 2) : Matrix.Identity) * Matrix.CreateTranslation(center.X, center.Y)))
                dc.DrawGeometry(null, Ui.ChevronPen, Chevron);
        }
        x += 20;
        double nameRight = _name.X + _name.ActualWidth - 8;
        string name = n.Name;
        var nameStyle = n.IsContainer ? Ui.TextSemi : Ui.Text;
        var nameRect = new Rect(x, row.Y, Math.Max(0, nameRight - x), row.Height);
        if (searching && n.IsMatch && (string.IsNullOrEmpty(doc.SearchQuery) || n.Name.Contains(doc.SearchQuery, StringComparison.OrdinalIgnoreCase)))
        {
            double w = Math.Min(nameRect.Width, Ui.MeasureText(name, nameStyle));
            dc.FillRectangle(Ui.HitTint, new Rect(x - 2, row.Y + 4, w + 4, row.Height - 8), 2);
        }
        Ui.DrawText(dc, name, nameStyle, nameRect);
        if (doc.ChangedPaths.Count > 0 && doc.ChangedPaths.Contains(n.Path))
        {
            double w = Math.Min(nameRect.Width, Ui.MeasureText(name, nameStyle));
            dc.DrawEllipse(Ui.Blue, null, new Point(x + w + 7, row.Y + row.Height / 2), 3, 3);
        }

        // Wartość
        string display = doc.DisplayOf(n);
        TextStyle valueStyle;
        if (n.IsContainer)
            valueStyle = Ui.Text2;
        else if (doc.IsSecret(n))
            valueStyle = Ui.MonoText2;
        else
            valueStyle = ValueFormat.KindOf(doc.CodeOf(n)) switch
            {
                ValueKind.Number => Ui.MonoBlue,
                ValueKind.Dim => Ui.MonoText2,
                _ => Ui.MonoText,
            };
        Ui.DrawText(dc, display, valueStyle, Cell(_value, row));

        if (!n.IsContainer)
            Ui.DrawText(dc, ValueFormat.TypeName(doc.CodeOf(n)), Ui.Small2, Cell(_type, row));

        // Rozmiar (+ udział w całości dla kontenerów)
        if (Columns!.Count > 3)
        {
            long size = doc.SizeOf(n);
            var cell = Cell(_size, row);
            if (size >= 0)
            {
                Ui.DrawText(dc, Ui.Size(size), Ui.Small2, cell, alignRight: true);
                if (n.IsContainer && doc.TotalSize > 0 && cell.Width > 90)
                {
                    double barW = 34, share = Math.Clamp((double)size / doc.TotalSize, 0, 1);
                    var track = new Rect(cell.X, row.Y + row.Height / 2 - 2, barW, 4);
                    dc.FillRectangle(Ui.BarTrack, track, 2);
                    dc.FillRectangle(Ui.BarFill, new Rect(track.X, track.Y, Math.Max(2, barW * share), 4), 2);
                }
            }
            else if (n.IsContainer)
                Ui.DrawText(dc, "…", Ui.Small2, cell, alignRight: true);
        }
    }

    protected override void RenderEmpty(DrawingContext dc, Rect area)
    {
        if (_doc?.SearchRows != null)
            Ui.DrawText(dc, _doc.WhereActive ? "Nic nie spełnia warunków." : "Nic nie pasuje do wyszukiwania.", Ui.Text2, new Rect(area.X + 16, area.Y + 8, area.Width - 32, 26));
    }

    protected override bool OnRowPressed(int index, Point p, PointerPressedEventArgs e)
    {
        var n = _doc!.View[index];
        if (!n.IsContainer || _doc.SearchRows != null)
            return false;
        double x = _name.X + Indent(n);
        if (p.X >= x - 4 && p.X <= x + 18)
        {
            Select(index, scrollIntoView: false);
            ToggleRequested?.Invoke(n);
            return true;
        }
        return false;
    }

    protected override bool OnRowKey(KeyEventArgs e)
    {
        var n = SelectedNode;
        if (n == null || _doc == null || _doc.SearchRows != null || e.KeyModifiers != KeyModifiers.None)
            return false;
        if (e.Key == Key.Right && n.IsContainer)
        {
            if (!n.Expanded) ToggleRequested?.Invoke(n);
            else if (n.Children?.Count > 0) Select(SelectedIndex + 1);
            return true;
        }
        if (e.Key == Key.Left)
        {
            if (n.IsContainer && n.Expanded) ToggleRequested?.Invoke(n);
            else if (n.Parent != null) SelectNode(n.Parent, center: false);
            return true;
        }
        return false;
    }
}

/// <summary> Lista odebranych ramek. Kolumny z kluczy ramki definiuje widok (profil) — nic nie jest wpisane na sztywno. </summary>
internal sealed class FrameGrid : VirtualRows
{
    private FrameStore? _store;
    private readonly Column _seq = new() { Header = "#", Id = "seq", SortKey = "seq", Width = 64, AlignRight = true };
    private readonly Column _time = new() { Header = "Czas", Id = "time", SortKey = "time", Width = 116 };
    private readonly Column _app = new() { Header = "Program", Id = "process", SortKey = "process", Width = 132 };
    private readonly Column _channel = new() { Header = "Kanał", Id = "channel", SortKey = "channel", Width = 70 };
    private readonly Column _label = new() { Header = "Etykieta", Id = "label", SortKey = "label", Star = 1, MinWidth = 100, Width = 200 };
    private readonly Column _summary = new() { Header = "Zawartość", Id = "summary", SortKey = "summary", Width = 190 };
    private readonly Column _call = new() { Header = "Wywołanie", Id = "call", SortKey = "call", Width = 150 };
    private readonly Column _size = new() { Header = "Rozmiar", Id = "size", SortKey = "size", Width = 76, AlignRight = true };
    private List<(string Path, Column Col)> _keyCols = [];
    private readonly Dictionary<long, string[]> _keyCache = new();
    private IReadOnlyList<FrameRecord>? _sorted;
    private Dictionary<long, int>? _sortedIndex;

    public FrameGrid()
    {
        AutoFollowEnabled = true;
        RebuildColumns();
    }

    public HashSet<string>? SecretNames { get; set; }

    public FrameStore? Store
    {
        get => _store;
        set { _store = value; RowsChanged(); }
    }

    /// <summary> Wiersze w kolejności wyświetlania: posortowana kopia albo (bez sortowania) lista ramek w kolejności przyjścia </summary>
    public IReadOnlyList<FrameRecord> Rows => _sorted ?? (IReadOnlyList<FrameRecord>?)_store?.Visible ?? [];
    public bool IsSorted => _sorted != null;

    /// <summary> Podmiana posortowanej kopii (null = kolejność przyjścia) </summary>
    public void SetSortedRows(IReadOnlyList<FrameRecord>? rows)
    {
        _sorted = rows;
        _sortedIndex = null;
        RowsChanged();
    }

    public static string KeyColumnId(string path) => "key:" + path;

    public void SetKeyColumns(IReadOnlyList<string> paths)
    {
        _keyCols = paths.Select(p => (p, new Column { Header = p, Id = KeyColumnId(p), SortKey = KeyColumnId(p), Width = 130, Mono = true })).ToList();
        _keyCache.Clear();
        RebuildColumns();
        InvalidateVisual();
    }

    private void RebuildColumns()
    {
        var cols = new List<Column> { _seq, _time, _app, _channel, _label };
        cols.AddRange(_keyCols.Select(k => k.Col));
        if (_keyCols.Count == 0)
            cols.Add(_summary);
        cols.Add(_call);
        cols.Add(_size);
        SetColumns(cols);
    }

    public override int RowCount => Rows.Count;
    public FrameRecord? SelectedFrame => SelectedIndex >= 0 && SelectedIndex < Rows.Count ? Rows[SelectedIndex] : null;

    public int IndexOfSeq(long seq)
    {
        if (_sorted != null)
        {
            if (_sortedIndex == null)
            {
                _sortedIndex = new Dictionary<long, int>(_sorted.Count);
                for (int i = 0; i < _sorted.Count; i++)
                    _sortedIndex[_sorted[i].Seq] = i;
            }
            return _sortedIndex.TryGetValue(seq, out int at) ? at : -1;
        }
        var list = _store?.Visible;
        if (list == null)
            return -1;
        int lo = 0, hi = list.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            long s = list[mid].Seq;
            if (s == seq) return mid;
            if (s < seq) lo = mid + 1; else hi = mid - 1;
        }
        return -1;
    }

    /// <summary> Pierwsza widoczna ramka z danej sekundy (oś czasu) </summary>
    public int IndexOfSecond(long second)
    {
        if (_sorted != null)
        {
            // Posortowane inaczej niż po czasie: najwcześniejsza ramka z tej sekundy, gdziekolwiek jest na liście
            int best = -1;
            for (int i = 0; i < _sorted.Count; i++)
                if (_sorted[i].TimeUtc.Ticks / TimeSpan.TicksPerSecond == second && (best < 0 || _sorted[i].Seq < _sorted[best].Seq))
                    best = i;
            return best;
        }
        var list = _store?.Visible;
        if (list == null)
            return -1;
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (list[mid].TimeUtc.Ticks / TimeSpan.TicksPerSecond < second) lo = mid + 1; else hi = mid;
        }
        return lo < list.Count ? lo : -1;
    }

    protected override void RenderRow(DrawingContext dc, int index, Rect row, RowVisual visual)
    {
        var r = Rows[index];
        if (r.Level == DNVLevel.Error && visual == RowVisual.Normal)
            dc.FillRectangle(Ui.ErrorTint, row);

        Ui.DrawText(dc, r.Seq.ToString("#,0", Ui.Pl), Ui.MonoText2, Cell(_seq, row), alignRight: true);
        Ui.DrawText(dc, r.LocalTime.ToString("HH:mm:ss.fff"), Ui.MonoText2, Cell(_time, row));
        Ui.DrawText(dc, r.Process, Ui.Text2, Cell(_app, row));
        Ui.DrawText(dc, r.Channel, Ui.Text2, Cell(_channel, row));

        var labelCell = Cell(_label, row);
        if (r.Level != DNVLevel.Info)
        {
            string tag = r.Level == DNVLevel.Error ? "błąd" : "uwaga";
            var style = r.Level == DNVLevel.Error ? Ui.TextOrange : Ui.Text2;
            double w = Ui.MeasureText(tag + " · ", style);
            Ui.DrawText(dc, tag + " · ", style, labelCell);
            labelCell = new Rect(labelCell.X + w, labelCell.Y, Math.Max(0, labelCell.Width - w), labelCell.Height);
        }
        Ui.DrawText(dc, r.Label, Ui.Text, labelCell);

        if (_keyCols.Count > 0)
        {
            var values = KeyValues(r);
            for (int i = 0; i < _keyCols.Count; i++)
                Ui.DrawText(dc, values[i], Ui.MonoText, Cell(_keyCols[i].Col, row));
        }
        else
        {
            r.SummaryCache ??= r.TryParse() is { } f ? FrameFields.Summary(f) : "‹ramka nieczytelna›";
            Ui.DrawText(dc, r.SummaryCache, Ui.Text2, Cell(_summary, row));
        }
        Ui.DrawText(dc, r.CallSite, Ui.MonoText2, Cell(_call, row));
        Ui.DrawText(dc, Ui.Size(r.Size), Ui.Small2, Cell(_size, row), alignRight: true);
    }

    public string KeyValueForSort(FrameRecord r, string path)
    {
        var frame = r.TryParse();
        return frame == null ? "" : FrameFields.ValueAt(frame, path, SecretNames);
    }

    private string[] KeyValues(FrameRecord r)
    {
        if (_keyCache.TryGetValue(r.Seq, out var cached))
            return cached;
        if (_keyCache.Count > 5000)
            _keyCache.Clear();
        var frame = r.TryParse();
        var values = _keyCols.Select(k => frame == null ? "?" : FrameFields.ValueAt(frame, k.Path, SecretNames)).ToArray();
        _keyCache[r.Seq] = values;
        return values;
    }

    protected override void RenderEmpty(DrawingContext dc, Rect area)
    {
        string text = _store == null || _store.All.Count == 0
            ? "Brak ramek. Wywołaj frame.SendToViewer(\"etykieta\") w programie uruchomionym w trybie Debug."
            : "Żadna ramka nie pasuje do filtra.";
        Ui.DrawText(dc, text, Ui.Text2, new Rect(area.X + 16, area.Y + 10, area.Width - 32, 26));
    }
}

/// <summary> Bajty wartości w wierszach po 16 (wirtualizowane — 16 MB to milion wierszy i nadal płynnie) </summary>
internal sealed class HexView : VirtualRows
{
    private byte[] _data = [];
    private int _headerLen;      // bajt nagłówka danych (0x00) przed wartością
    private long _baseOffset;

    public HexView()
    {
        RowHeight = 20;
        ShowHeader = false;
    }

    public void SetData(byte[] valueBytes, long dataOffset)
    {
        _data = new byte[valueBytes.Length + 1];
        valueBytes.CopyTo(_data, 1);
        _headerLen = 1;
        _baseOffset = dataOffset;
        ResetSelection();
        RowsChanged();
    }

    private int _perRow = 16;

    /// <summary> 16 bajtów w wierszu, gdy jest miejsce, inaczej 8 (wąski inspektor) </summary>
    public override int RowCount => (_data.Length + _perRow - 1) / _perRow;

    protected override Size ArrangeOverride(Size finalSize)
    {
        double cw = Ui.MeasureText("00 ", Ui.MonoText), aw = Ui.MeasureText("0", Ui.MonoText);
        int perRow = finalSize.Width - 20 >= 84 + 16 * cw + 6 + 10 + 16 * aw ? 16 : 8;
        if (perRow != _perRow)
        {
            _perRow = perRow;
            RowsChanged();
        }
        return base.ArrangeOverride(finalSize);
    }

    protected override void RenderRow(DrawingContext dc, int index, Rect row, RowVisual visual)
    {
        int per = _perRow, start = index * per;
        double x = 8;
        Ui.DrawText(dc, (_baseOffset + start).ToString("X8"), Ui.MonoText2, new Rect(x, row.Y, 80, row.Height));
        x = 84;
        double cw = Ui.MeasureText("00 ", Ui.MonoText);
        var ascii = new char[per];
        int n = Math.Min(per, _data.Length - start);
        for (int i = 0; i < per; i++)
        {
            if (i < n)
            {
                byte b = _data[start + i];
                var style = start + i < _headerLen ? Ui.MonoOrange : Ui.MonoText;
                Ui.DrawText(dc, b.ToString("X2"), style, new Rect(x, row.Y, cw + 2, row.Height));
                ascii[i] = start + i < _headerLen ? '·' : (b >= 32 && b < 127 ? (char)b : '.');
            }
            else
                ascii[i] = ' ';
            x += cw + (i == 7 && per == 16 ? 6 : 0);
        }
        Ui.DrawText(dc, new string(ascii, 0, n), Ui.MonoText2, new Rect(x + 10, row.Y, 160, row.Height));
    }
}

/// <summary> Liczba ramek na sekundę (szare: wszystkie, niebieskie: pasujące do filtra); klik przenosi do tej sekundy </summary>
internal sealed class Timeline : Avalonia.Controls.Control
{
    private FrameStore? _store;
    private int _hover = -1;
    private long _endSecond;
    public const int Seconds = 120;

    public Timeline()
    {
        Height = 56;
        ClipToBounds = true;
    }

    public FrameStore? Store { get => _store; set { _store = value; InvalidateVisual(); } }
    public event Action<long>? SecondClicked;
    /// <summary> Koniec osi: gdy null — ostatnia sekunda z ramkami (albo teraz przy odbieraniu na żywo) </summary>
    public bool Live { get; set; } = true;

    public override void Render(DrawingContext dc)
    {
        dc.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        double w = Bounds.Width, top = 18, bottom = Bounds.Height - 14, h = bottom - top;
        Ui.DrawText(dc, "Ramki na sekundę · ostatnie 2 minuty", Ui.Small2, new Rect(0, 0, w / 2, 16));
        Ui.DrawText(dc, "szare: wszystkie · niebieskie: pasujące do filtra", Ui.Small2, new Rect(w / 2, 0, w / 2, 16), alignRight: true);
        if (_store == null)
            return;

        long nowSecond = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;
        _endSecond = Live ? nowSecond : (_store.LastSecond == long.MinValue ? nowSecond : _store.LastSecond);
        long start = _endSecond - Seconds + 1;
        int max = 1;
        for (long s = start; s <= _endSecond; s++)
            if (_store.Buckets.TryGetValue(s, out var b) && b.All > max)
                max = b.All;

        double slot = w / Seconds;
        for (int i = 0; i < Seconds; i++)
        {
            if (!_store.Buckets.TryGetValue(start + i, out var b) || b.All == 0)
                continue;
            double x = i * slot;
            double ha = Math.Max(1, h * b.All / max), hm = b.Matched == 0 ? 0 : Math.Max(1, h * b.Matched / max);
            var bar = new Rect(x + 0.5, bottom - ha, Math.Max(1, slot - 1), ha);
            dc.FillRectangle(i == _hover ? Ui.Fg3 : Ui.TimelineAll, bar);
            if (hm > 0)
                dc.FillRectangle(Ui.Blue, new Rect(bar.X, bottom - hm, bar.Width, hm));
        }

        string Clock(long s) => new DateTime(s * TimeSpan.TicksPerSecond, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
        Ui.DrawText(dc, Clock(start), Ui.Small2, new Rect(0, bottom + 1, 80, 13));
        Ui.DrawText(dc, Clock(start + Seconds / 2), Ui.Small2, new Rect(w / 2 - 30, bottom + 1, 80, 13));
        Ui.DrawText(dc, (Live ? "teraz · " : "") + Clock(_endSecond), Ui.Small2, new Rect(w - 160, bottom + 1, 160, 13), alignRight: true);

        if (_hover >= 0 && _store.Buckets.TryGetValue(start + _hover, out var hb))
        {
            string tip = $"{Clock(start + _hover)} — {Ui.N(hb.All)} {Ui.Plural(hb.All, "ramka", "ramki", "ramek")}, pasuje {Ui.N(hb.Matched)}";
            double tx = Math.Clamp(_hover * slot - 80, 0, Math.Max(0, w - 260));
            Ui.DrawText(dc, tip, Ui.Small2, new Rect(tx, top - 2, 260, 16));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int i = (int)(e.GetPosition(this).X / (Bounds.Width / Seconds));
        if (i != _hover) { _hover = i; InvalidateVisual(); }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        int i = (int)(e.GetPosition(this).X / (Bounds.Width / Seconds));
        SecondClicked?.Invoke(_endSecond - Seconds + 1 + i);
    }
}

/// <summary> Lista różnic między dwoma drzewami </summary>
internal sealed class DiffGrid : VirtualRows
{
    private List<DiffEntry> _items = [];
    private readonly Column _kind = new() { Header = "Zmiana", Width = 90 };
    private readonly Column _path = new() { Header = "Ścieżka", Star = 1, MinWidth = 200 };
    private readonly Column _before = new() { Header = "Było", Star = 1, MinWidth = 140 };
    private readonly Column _after = new() { Header = "Jest", Star = 1, MinWidth = 140 };

    public DiffGrid()
    {
        SetColumns([_kind, _path, _before, _after]);
        LayoutKey = "różnice";
    }

    public List<DiffEntry> Items
    {
        get => _items;
        set { _items = value; ResetSelection(); RowsChanged(); }
    }

    public override int RowCount => _items.Count;

    protected override void RenderRow(DrawingContext dc, int index, Rect row, RowVisual visual)
    {
        var d = _items[index];
        var (text, style) = d.Kind switch
        {
            DiffKind.Added => ("dodano", Ui.TextSemi),
            DiffKind.Removed => ("usunięto", Ui.TextOrange),
            _ => ("zmieniono", Ui.Text),
        };
        Ui.DrawText(dc, text, style, Cell(_kind, row));
        Ui.DrawText(dc, d.Path + (d.IsContainer ? "/" : ""), Ui.MonoText, Cell(_path, row));
        Ui.DrawText(dc, d.Before, Ui.MonoText2, Cell(_before, row));
        Ui.DrawText(dc, d.After, Ui.MonoText, Cell(_after, row));
    }

    protected override void RenderEmpty(DrawingContext dc, Rect area) =>
        Ui.DrawText(dc, "Brak różnic — oba drzewa mają tę samą zawartość.", Ui.Text2, new Rect(area.X + 16, area.Y + 10, area.Width - 32, 26));
}
