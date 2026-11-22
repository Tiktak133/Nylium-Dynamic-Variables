using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering;
using DNVViewer.Core;

namespace DNVViewer.Controls;

internal sealed class Column
{
    public string Header { get; init; } = "";
    /// <summary> Stały identyfikator do zapamiętania układu (kolejność, szerokość); domyślnie nagłówek </summary>
    public string Id { get => _id ?? Header; init => _id = value; }
    private readonly string? _id;
    public double Width { get; set; }
    /// <summary> > 0: kolumna dzieli wolne miejsce w tej proporcji (MinWidth to wtedy minimum). Ręczna zmiana szerokości ustawia 0. </summary>
    public double Star { get; set; }
    public double MinWidth { get; init; } = 40;
    public bool AlignRight { get; init; }
    public bool Mono { get; init; }
    /// <summary> Klucz sortowania — null: kliknięcie nagłówka nic nie robi </summary>
    public string? SortKey { get; init; }

    internal double X;
    internal double ActualWidth;
}

internal enum RowVisual { Normal, Hover, Selected, SelectedHover }

/// <summary>
/// Lista o stałej wysokości wiersza, która rysuje WYŁĄCZNIE widoczne wiersze — bez kontrolki na wiersz, bez bindowań.
/// Dzięki temu milion wierszy kosztuje tyle samo co trzydzieści. Przewijanie kółkiem jest płynne (animacja do celu
/// w rytmie odświeżania ekranu), a pozycja jest liczona w liczbach double — nie ma rozjazdu przy końcu długich list,
/// jaki dawałby ogromny ScrollViewer.
/// </summary>
internal abstract class VirtualRows : Control, ICustomHitTest
{
    private readonly ScrollBar _vbar;
    private bool _syncingBar;
    private double _offset, _target;
    private bool _animating;
    private TimeSpan _lastFrame;
    private int _hover = -1;
    private int _resizing = -1;
    private double _resizeStartX, _resizeStartWidth;
    private bool _following;
    private double _viewport;
    private (int Index, bool Center)? _pendingScroll;

    protected VirtualRows()
    {
        Focusable = true;
        ClipToBounds = true;

        _vbar = new ScrollBar { Orientation = Orientation.Vertical, SmallChange = 26, AllowAutoHide = false };
        _vbar.ValueChanged += (_, e) =>
        {
            if (_syncingBar)
                return;
            _offset = _target = e.NewValue;
            _animating = false;
            UserScrolled();
            InvalidateVisual();
        };
        VisualChildren.Add(_vbar);
        LogicalChildren.Add(_vbar);

        AddHandler(ContextRequestedEvent, OnContextRequested, Avalonia.Interactivity.RoutingStrategies.Bubble);
    }

    // ── Do nadpisania ──────────────────────────────────────────────────────────────────

    public abstract int RowCount { get; }
    protected abstract void RenderRow(DrawingContext dc, int index, Rect row, RowVisual visual);
    /// <summary> Kliknięcie w wiersz przed zaznaczeniem — true = obsłużone (np. strzałka rozwijania) </summary>
    protected virtual bool OnRowPressed(int index, Point p, PointerPressedEventArgs e) => false;
    protected virtual bool OnRowKey(KeyEventArgs e) => false;

    public double RowHeight { get; set; } = 26;
    public List<Column>? Columns { get; private set; }

    // ── Układ kolumn: kolejność i szerokości zapamiętywane w ustawieniach ────────────────

    private readonly Dictionary<string, (double Width, double Star)> _defaults = new();
    private List<string> _defaultOrder = [];
    private string? _layoutKey;

    /// <summary> Pod tym kluczem układ kolumn trafia do ustawień (null = nie zapamiętuj) </summary>
    public string? LayoutKey
    {
        get => _layoutKey;
        set
        {
            _layoutKey = value;
            if (Columns != null)
                Columns = ApplySavedLayout(Columns);
            InvalidateVisual();
        }
    }

    public event Action<Point>? HeaderContextRequested;

    /// <summary> Ustawia kolumny (domyślny układ) i nakłada na nie układ zapamiętany przez użytkownika </summary>
    protected void SetColumns(List<Column> columns)
    {
        foreach (var c in columns)
            _defaults.TryAdd(c.Id, (c.Width, c.Star));
        _defaultOrder = columns.Select(c => c.Id).ToList();
        Columns = ApplySavedLayout(columns);
        InvalidateVisual();
    }

    private List<Column> ApplySavedLayout(List<Column> columns)
    {
        if (_layoutKey == null || !AppSettings.Current.ColumnLayouts.TryGetValue(_layoutKey, out var saved) || saved.Count == 0)
            return columns;
        var index = new Dictionary<string, int>();
        for (int i = 0; i < saved.Count; i++)
            index.TryAdd(saved[i].Id, i);
        // Kolumny bez zapisu (np. nowa kolumna z klucza) zostają tuż za swoim domyślnym poprzednikiem
        var ranked = new List<(Column Column, double Rank)>();
        double rank = -1;
        foreach (var c in columns)
        {
            if (index.TryGetValue(c.Id, out int i))
            {
                rank = i;
                c.Width = Math.Max(c.MinWidth, saved[i].Width);
                c.Star = saved[i].Star;
            }
            else
                rank += 0.001;
            ranked.Add((c, rank));
        }
        return ranked.OrderBy(x => x.Rank).Select(x => x.Column).ToList();
    }

    private void SaveLayout()
    {
        if (_layoutKey == null || Columns == null)
            return;
        AppSettings.Current.ColumnLayouts[_layoutKey] = Columns.Select(c => new ColumnLayout { Id = c.Id, Width = Math.Round(c.Width), Star = c.Star }).ToList();
        AppSettings.Current.Save();
    }

    public void ResetLayout()
    {
        if (Columns == null)
            return;
        if (_layoutKey != null && AppSettings.Current.ColumnLayouts.Remove(_layoutKey))
            AppSettings.Current.Save();
        foreach (var c in Columns)
            if (_defaults.TryGetValue(c.Id, out var d))
            {
                c.Width = d.Width;
                c.Star = d.Star;
            }
        Columns = Columns.OrderBy(c => _defaultOrder.IndexOf(c.Id) is var i && i >= 0 ? i : int.MaxValue).ToList();
        InvalidateVisual();
    }
    public double HeaderHeight => Columns != null && ShowHeader ? 28 : 0;
    public bool ShowHeader { get; set; } = true;
    /// <summary> Czy lista sama zjeżdża na koniec, gdy przybywa wierszy (odebrane ramki) </summary>
    public bool AutoFollowEnabled { get; set; }

    public int SelectedIndex { get; private set; } = -1;
    public event Action<int>? SelectionChanged;
    public event Action<int>? RowActivated;
    /// <summary> Menu kontekstowe dla wiersza; punkt == null, gdy wywołane z klawiatury </summary>
    public event Action<int, Point?>? RowContextRequested;
    public event Action<bool>? FollowingChanged;

    /// <summary> Kliknięto nagłówek kolumny, którą da się sortować </summary>
    public event Action<Column>? SortRequested;
    /// <summary> Kolumna, po której lista jest posortowana (strzałka w nagłówku) </summary>
    public string? SortKey { get; set; }
    public bool SortDescending { get; set; }

    public bool Following
    {
        get => _following;
        set
        {
            if (_following == value)
                return;
            _following = value;
            if (value)
                ScrollToEnd();
            FollowingChanged?.Invoke(value);
        }
    }

    protected double ContentWidth => Math.Max(0, Bounds.Width - (_vbar.IsVisible ? _vbar.Bounds.Width : 0));
    protected double ViewportHeight => _viewport > 0 ? _viewport : Math.Max(0, Bounds.Height - HeaderHeight);
    private double MaxOffset => Math.Max(0, RowCount * RowHeight - ViewportHeight);
    public int FirstVisibleIndex => (int)(_offset / RowHeight);
    public int VisibleRowCount => (int)Math.Ceiling(ViewportHeight / RowHeight);

    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    // ── Dane się zmieniły ─────────────────────────────────────────────────────────────

    /// <summary> Wywołaj po zmianie liczby wierszy lub ich treści </summary>
    public void RowsChanged()
    {
        if (SelectedIndex >= RowCount)
            SelectedIndex = RowCount - 1;
        if (_following)
            _offset = _target = MaxOffset;
        else
        {
            _offset = Math.Min(_offset, MaxOffset);
            _target = Math.Min(_target, MaxOffset);
        }
        SyncBar();
        InvalidateVisual();
    }

    public void ResetSelection(int index = -1)
    {
        SelectedIndex = Math.Min(index, RowCount - 1);
        InvalidateVisual();
    }

    public void Select(int index, bool scrollIntoView = true, bool raise = true)
    {
        if (RowCount == 0)
            index = -1;
        else
            index = Math.Clamp(index, 0, RowCount - 1);
        bool changed = index != SelectedIndex;
        SelectedIndex = index;
        if (scrollIntoView && index >= 0)
            ScrollIntoView(index);
        InvalidateVisual();
        if (changed && raise)
            SelectionChanged?.Invoke(index);
    }

    public void ScrollIntoView(int index, bool center = false)
    {
        if (_viewport <= 0)
        {
            // Lista nie ma jeszcze wymiarów (np. tuż po otwarciu karty) — przewiniemy po pierwszym ułożeniu
            _pendingScroll = (index, center);
            return;
        }
        double top = index * RowHeight, vh = ViewportHeight;
        if (center && (top < _offset || top + RowHeight > _offset + vh))
            _offset = _target = Math.Clamp(top - vh / 2 + RowHeight / 2, 0, MaxOffset);
        else if (top < _offset)
            _offset = _target = top;
        else if (top + RowHeight > _offset + vh)
            _offset = _target = Math.Min(MaxOffset, top + RowHeight - vh);
        _animating = false;
        if (_following && _offset < MaxOffset - 1)
            Following = false;
        SyncBar();
        InvalidateVisual();
    }

    public void ScrollToEnd()
    {
        _offset = _target = MaxOffset;
        _animating = false;
        SyncBar();
        InvalidateVisual();
    }

    public Rect RowBounds(int index) => new(0, HeaderHeight + index * RowHeight - _offset, ContentWidth, RowHeight);

    public int RowAt(Point p)
    {
        if (p.Y < HeaderHeight || p.X > ContentWidth)
            return -1;
        int i = (int)((p.Y - HeaderHeight + _offset) / RowHeight);
        return i >= 0 && i < RowCount ? i : -1;
    }

    // ── Układ ─────────────────────────────────────────────────────────────────────────

    protected override Size MeasureOverride(Size availableSize)
    {
        _vbar.Measure(availableSize);
        return new Size(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width,
                        double.IsInfinity(availableSize.Height) ? 300 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double w = _vbar.DesiredSize.Width;
        _viewport = Math.Max(0, finalSize.Height - HeaderHeight);
        _vbar.Arrange(new Rect(finalSize.Width - w, HeaderHeight, w, _viewport));
        if (_following)
            _offset = _target = MaxOffset;
        else
        {
            _offset = Math.Clamp(_offset, 0, MaxOffset);
            _target = Math.Clamp(_target, 0, MaxOffset);
        }
        if (_pendingScroll is { } pending && _viewport > 0)
        {
            _pendingScroll = null;
            ScrollIntoView(pending.Index, pending.Center);
        }
        SyncBar();
        return finalSize;
    }

    private void SyncBar()
    {
        _syncingBar = true;
        double max = MaxOffset;
        _vbar.Maximum = max;
        _vbar.ViewportSize = ViewportHeight;
        _vbar.LargeChange = Math.Max(RowHeight, ViewportHeight - RowHeight);
        _vbar.SmallChange = RowHeight;
        _vbar.Value = Math.Clamp(_offset, 0, max);
        _vbar.IsVisible = max > 0.5;
        _syncingBar = false;
    }

    protected void LayoutColumns()
    {
        if (Columns == null)
            return;
        double total = ContentWidth, fixedSum = 0, stars = 0;
        foreach (var c in Columns)
        {
            if (c.Star > 0) { stars += c.Star; fixedSum += c.MinWidth; }
            else fixedSum += c.Width;
        }
        // Gdy brakuje miejsca, kolumny proporcjonalne kurczą się poniżej minimum (do 40 px), żeby ostatnie kolumny nie znikały
        double free = total - fixedSum;
        double x = 0;
        foreach (var c in Columns)
        {
            c.ActualWidth = c.Star > 0 ? Math.Max(40, c.MinWidth + free * c.Star / stars) : c.Width;
            c.X = x;
            x += c.ActualWidth;
        }
        // Wszystkie kolumny mają stałą szerokość (użytkownik zmienił je ręcznie): ostatnia wypełnia resztę miejsca
        if (stars == 0 && Columns.Count > 0 && x < total)
            Columns[^1].ActualWidth += total - x;
    }

    // ── Rysowanie ─────────────────────────────────────────────────────────────────────

    private static readonly StreamGeometry ArrowUp = StreamGeometry.Parse("M -3.5,2 L 0,-2 L 3.5,2");
    private static readonly StreamGeometry ArrowDown = StreamGeometry.Parse("M -3.5,-2 L 0,2 L 3.5,-2");

    public override void Render(DrawingContext dc)
    {
        double width = ContentWidth, top = HeaderHeight, vh = ViewportHeight;
        LayoutColumns();

        int count = RowCount;
        int first = Math.Max(0, (int)(_offset / RowHeight));
        double y = top + first * RowHeight - _offset;
        using (dc.PushClip(new Rect(0, top, width, vh)))
        {
            for (int i = first; i < count && y < top + vh; i++, y += RowHeight)
            {
                bool sel = i == SelectedIndex, hov = i == _hover;
                var visual = sel ? (hov ? RowVisual.SelectedHover : RowVisual.Selected) : hov ? RowVisual.Hover : RowVisual.Normal;
                var rect = new Rect(0, y, width, RowHeight);
                if (visual != RowVisual.Normal)
                    dc.FillRectangle(visual switch { RowVisual.Hover => Ui.T, RowVisual.Selected => Ui.TS, _ => Ui.TSHover }, rect);
                RenderRow(dc, i, rect, visual);
                if (sel && IsFocused)
                    dc.DrawRectangle(Ui.FocusPen, rect.Deflate(0.5), 0);
            }
            if (count == 0)
                RenderEmpty(dc, new Rect(0, top, width, vh));
        }

        if (HeaderHeight > 0 && Columns != null)
        {
            var header = new Rect(0, 0, width, HeaderHeight);
            dc.FillRectangle(Ui.Window, header);
            foreach (var c in Columns)
            {
                var cell = new Rect(c.X + 10, 0, Math.Max(0, c.ActualWidth - 20), HeaderHeight);
                bool sorted = c.SortKey != null && c.SortKey == SortKey;
                if (c.SortKey != null && c == _hoverHeader)
                    dc.FillRectangle(Ui.T, new Rect(c.X, 0, c.ActualWidth, HeaderHeight));
                if (sorted)
                {
                    // Strzałka kierunku sortowania obok nazwy kolumny
                    // W kolumnie do prawej strzałka zajmuje prawy margines, żeby wąska kolumna (np. Rozmiar) nie ucinała nazwy
                    double tw = Math.Min(cell.Width - 14, Ui.MeasureText(c.Header, Ui.SmallSemi2));
                    double ax = c.AlignRight ? c.X + c.ActualWidth - 8 : cell.X + tw + 8;
                    var textCell = c.AlignRight ? new Rect(c.X + 6, 0, Math.Max(0, c.ActualWidth - 22), HeaderHeight) : cell;
                    Ui.DrawText(dc, c.Header, Ui.SmallSemiBlue, textCell, c.AlignRight);
                    // Gotowe kształty przesunięte na miejsce (tekst ścieżki z liczbami zależałby od ustawień regionalnych)
                    using (dc.PushTransform(Matrix.CreateTranslation(ax, HeaderHeight / 2)))
                        dc.DrawGeometry(null, Ui.SortPen, SortDescending ? ArrowDown : ArrowUp);
                }
                else
                    Ui.DrawText(dc, c.Header, Ui.SmallSemi2, cell, c.AlignRight);
            }
            dc.DrawLine(Ui.DividerPen, new Point(0, HeaderHeight - 0.5), new Point(width, HeaderHeight - 0.5));

            // Przeciąganie kolumny: podświetlony nagłówek i linia w miejscu, gdzie kolumna wyląduje
            if (_dragging && _pressColumn != null)
            {
                var src = _pressColumn;
                dc.FillRectangle(Ui.TSHover, new Rect(src.X, 0, src.ActualWidth, HeaderHeight));
                var last = Columns[^1];
                double x = _dropIndex < Columns.Count ? Columns[_dropIndex].X : last.X + last.ActualWidth;
                dc.FillRectangle(Ui.Blue, new Rect(Math.Max(0, x - 1), 0, 2, Bounds.Height));
                var ghost = new Rect(Math.Clamp(_dragX - src.ActualWidth / 2, 0, Math.Max(0, width - src.ActualWidth)), 2, src.ActualWidth, HeaderHeight - 4);
                dc.DrawRectangle(Ui.Surface, Ui.FocusPen, ghost, 4, 4);
                Ui.DrawText(dc, src.Header, Ui.SmallSemiBlue, ghost.Deflate(new Thickness(10, 0)), src.AlignRight);
            }
        }
    }

    protected virtual void RenderEmpty(DrawingContext dc, Rect area) { }

    /// <summary> Komórka kolumny w wierszu (z marginesem 10 px) </summary>
    protected static Rect Cell(Column c, Rect row, double padLeft = 10, double padRight = 10) =>
        new(c.X + padLeft, row.Y, Math.Max(0, c.ActualWidth - padLeft - padRight), row.Height);

    // ── Przewijanie ───────────────────────────────────────────────────────────────────

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (MaxOffset <= 0)
            return;
        _target = Math.Clamp(_target - e.Delta.Y * RowHeight * 3, 0, MaxOffset);
        StartAnimation();
        UserScrolled(_target);
        e.Handled = true;
    }

    private void StartAnimation()
    {
        if (_animating)
            return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(OnAnimationFrame);
    }

    private void OnAnimationFrame(TimeSpan now)
    {
        if (!_animating)
            return;
        double dt = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _lastFrame).TotalSeconds, 0.001, 0.1);
        _lastFrame = now;

        double diff = _target - _offset;
        if (Math.Abs(diff) < 0.5)
        {
            _offset = _target;
            _animating = false;
        }
        else
        {
            _offset += diff * (1 - Math.Exp(-dt * 22)); // wygasanie wykładnicze: szybki start, miękkie zatrzymanie
        }
        SyncBar();
        InvalidateVisual();
        if (_animating)
            TopLevel.GetTopLevel(this)?.RequestAnimationFrame(OnAnimationFrame);
    }

    /// <summary> Użytkownik przewinął: odejście od końca wyłącza śledzenie, powrót na koniec je włącza </summary>
    private void UserScrolled(double? target = null)
    {
        if (!AutoFollowEnabled)
            return;
        double pos = target ?? _offset;
        bool atEnd = pos >= MaxOffset - 2;
        if (atEnd != _following)
        {
            _following = atEnd;
            FollowingChanged?.Invoke(atEnd);
        }
    }

    // ── Mysz i klawiatura ─────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        // Zmiana szerokości kolumny: chwyt przy prawej krawędzi nagłówka
        if (Columns != null && p.Y < HeaderHeight && props.IsLeftButtonPressed)
        {
            int col = ColumnEdgeAt(p.X);
            if (col >= 0)
            {
                // Kolumna dopasowująca się sama staje się stała, gdy ktoś świadomie zmieni jej szerokość
                var c = Columns[col];
                if (c.Star > 0)
                {
                    c.Width = c.ActualWidth;
                    c.Star = 0;
                }
                _resizing = col;
                _resizeStartX = p.X;
                _resizeStartWidth = c.ActualWidth;
                e.Pointer.Capture(this);
                e.Handled = true;
            }
            else if (ColumnAt(p.X) is { } pressed)
            {
                // Kliknięcie = sortowanie, przeciągnięcie = przesunięcie kolumny (rozstrzyga się przy puszczeniu)
                _pressColumn = pressed;
                _pressX = p.X;
                _dragging = false;
                e.Pointer.Capture(this);
                e.Handled = true;
            }
            return;
        }

        int index = RowAt(p);
        if (index < 0)
            return;
        if (props.IsLeftButtonPressed && OnRowPressed(index, p, e))
        {
            e.Handled = true;
            return;
        }
        Select(index, scrollIntoView: false);
        if (props.IsLeftButtonPressed && e.ClickCount == 2)
            RowActivated?.Invoke(index);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_resizing >= 0 && Columns != null)
        {
            var c = Columns[_resizing];
            c.Width = Math.Max(c.MinWidth, _resizeStartWidth + p.X - _resizeStartX);
            InvalidateVisual();
            return;
        }
        if (_pressColumn != null && Columns != null)
        {
            if (!_dragging && Math.Abs(p.X - _pressX) > 6)
                _dragging = true;
            if (_dragging)
            {
                _dragX = p.X;
                _dropIndex = Columns.Count(c => c.X + c.ActualWidth / 2 < p.X);
                Cursor = new Cursor(StandardCursorType.DragMove);
                InvalidateVisual();
            }
            return;
        }

        bool inHeader = Columns != null && p.Y < HeaderHeight;
        bool onEdge = inHeader && ColumnEdgeAt(p.X) >= 0;
        var headerColumn = inHeader && !onEdge ? ColumnAt(p.X) : null;
        Cursor = onEdge ? new Cursor(StandardCursorType.SizeWestEast)
               : headerColumn?.SortKey != null ? new Cursor(StandardCursorType.Hand)
               : Cursor.Default;
        if (headerColumn != _hoverHeader)
            ToolTip.SetTip(this, headerColumn == null ? null
                : (headerColumn.SortKey != null ? "Kliknij: sortuj według „" + headerColumn.Header + "” (drugi raz: odwrotnie, trzeci: bez sortowania). " : "")
                  + "Przeciągnij, żeby przesunąć kolumnę; chwyć krawędź, żeby zmienić szerokość.");
        int hover = RowAt(p);
        if (hover != _hover || headerColumn != _hoverHeader)
        {
            _hover = hover;
            _hoverHeader = headerColumn;
            InvalidateVisual();
        }
    }

    private Column? _hoverHeader;

    private Column? ColumnAt(double x) => Columns?.FirstOrDefault(c => x >= c.X && x < c.X + c.ActualWidth);

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_resizing >= 0)
        {
            _resizing = -1;
            e.Pointer.Capture(null);
            SaveLayout();
            return;
        }
        if (_pressColumn != null && Columns != null)
        {
            var column = _pressColumn;
            bool dragged = _dragging;
            _pressColumn = null;
            _dragging = false;
            e.Pointer.Capture(null);
            Cursor = Cursor.Default;
            if (dragged)
            {
                int from = Columns.IndexOf(column);
                int to = _dropIndex > from ? _dropIndex - 1 : _dropIndex;
                if (from >= 0 && to != from)
                {
                    Columns.RemoveAt(from);
                    Columns.Insert(Math.Clamp(to, 0, Columns.Count), column);
                    SaveLayout();
                }
                InvalidateVisual();
            }
            else if (column.SortKey != null)
                SortRequested?.Invoke(column);
        }
    }

    private Column? _pressColumn;
    private double _pressX, _dragX;
    private bool _dragging;
    private int _dropIndex;

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover != -1 || _hoverHeader != null)
        {
            _hover = -1;
            _hoverHeader = null;
            InvalidateVisual();
        }
    }

    private int ColumnEdgeAt(double x)
    {
        if (Columns == null)
            return -1;
        for (int i = 0; i < Columns.Count; i++)
        {
            var c = Columns[i];
            if (i == Columns.Count - 1 && c.Star > 0)
                continue; // prawa krawędź ostatniej dopasowującej się kolumny to krawędź listy
            if (Math.Abs(c.X + c.ActualWidth - x) <= 4)
                return i;
        }
        return -1;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (OnRowKey(e))
        {
            e.Handled = true;
            return;
        }

        int page = Math.Max(1, VisibleRowCount - 1);
        int current = SelectedIndex;
        int? next = e.Key switch
        {
            Key.Down     => current + 1,
            Key.Up       => Math.Max(0, current - 1),
            Key.PageDown => current + page,
            Key.PageUp   => Math.Max(0, current - page),
            Key.Home     => 0,
            Key.End      => RowCount - 1,
            _ => null,
        };
        if (next != null && RowCount > 0)
        {
            Select(next.Value);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && SelectedIndex >= 0)
        {
            RowActivated?.Invoke(SelectedIndex);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(this, out var p))
        {
            if (p.Y < HeaderHeight)
            {
                HeaderContextRequested?.Invoke(p);
                e.Handled = true;
                return;
            }
            int index = RowAt(p);
            if (index >= 0)
                Select(index, scrollIntoView: false);
            RowContextRequested?.Invoke(index, p);
        }
        else
        {
            RowContextRequested?.Invoke(SelectedIndex, null);
        }
        e.Handled = true;
    }
}
