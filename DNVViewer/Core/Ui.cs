using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DNVViewer.Core;

internal sealed record TextStyle(int Id, Typeface Typeface, double Size, IBrush Brush);

/// <summary> Tokeny Nylium dla kontrolek rysowanych ręcznie (listy, drzewo, podgląd bajtów, oś czasu) </summary>
internal static class Ui
{
    public static IImmutableSolidColorBrush B(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));

    public static readonly IBrush Window      = B("#1C2226");
    public static readonly IBrush Surface     = B("#252A2E");
    public static readonly IBrush T           = B("#40404646");
    public static readonly IBrush THover      = B("#40545758");
    public static readonly IBrush TS          = B("#40545D61");
    public static readonly IBrush TSHover     = B("#40677073");
    public static readonly IBrush Fg          = B("#E4E4E4");
    public static readonly IBrush Fg2         = B("#C4C4C4");
    public static readonly IBrush Fg3         = B("#676767");
    public static readonly IBrush Blue        = B("#5AB7EF");
    public static readonly IBrush Green       = B("#99CD2B");
    public static readonly IBrush Orange      = B("#FF7800");
    public static readonly IBrush Divider     = B("#3B4246");
    public static readonly IBrush HitTint     = B("#335AB7EF");
    public static readonly IBrush ErrorTint   = B("#14FF7800");
    public static readonly IBrush BarTrack    = B("#40545758");
    public static readonly IBrush BarFill     = B("#8A9396");
    public static readonly IBrush TimelineAll = B("#3B4246");

    public static readonly IPen DividerPen = new ImmutablePen(B("#2E3437"), 1);
    public static readonly IPen FocusPen   = new ImmutablePen(B("#5AB7EF"), 1);
    public static readonly IPen ChevronPen = new ImmutablePen(B("#C4C4C4"), 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    public static readonly IPen SortPen    = new ImmutablePen(B("#5AB7EF"), 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    public static readonly FontFamily SansFamily = new("Segoe UI Variable Text, Segoe UI, Inter, Noto Sans, sans-serif");
    public static readonly FontFamily MonoFamily = new("Cascadia Mono, Cascadia Code, Consolas, Menlo, DejaVu Sans Mono, monospace");

    public static readonly Typeface Sans     = new(SansFamily);
    public static readonly Typeface SansSemi = new(SansFamily, FontStyle.Normal, FontWeight.SemiBold);
    public static readonly Typeface Mono     = new(MonoFamily);

    private static int _ids;
    private static TextStyle S(Typeface t, double size, IBrush b) => new(Interlocked.Increment(ref _ids), t, size, b);

    public static readonly TextStyle Text        = S(Sans, 13, Fg);
    public static readonly TextStyle TextSemi    = S(SansSemi, 13, Fg);
    public static readonly TextStyle Text2       = S(Sans, 13, Fg2);
    public static readonly TextStyle Small2      = S(Sans, 12, Fg2);
    public static readonly TextStyle SmallSemi2  = S(SansSemi, 12, Fg2);
    public static readonly TextStyle SmallSemiBlue = S(SansSemi, 12, Blue);
    public static readonly TextStyle SmallBlue   = S(Sans, 11, Blue);
    public static readonly TextStyle SmallOrange = S(Sans, 11, Orange);
    public static readonly TextStyle TextOrange  = S(Sans, 13, Orange);
    public static readonly TextStyle MonoText    = S(Mono, 12, Fg);
    public static readonly TextStyle MonoText2   = S(Mono, 12, Fg2);
    public static readonly TextStyle MonoText3   = S(Mono, 12, Fg3);
    public static readonly TextStyle MonoBlue    = S(Mono, 12, Blue);
    public static readonly TextStyle MonoOrange  = S(Mono, 12, Orange);

    public static readonly TextCache Cache = new();

    /// <summary> Tekst w komórce: jedna linia, przycięty wielokropkiem, wyśrodkowany w pionie </summary>
    public static void DrawText(DrawingContext dc, string text, TextStyle style, Rect cell, bool alignRight = false)
    {
        if (cell.Width < 6 || string.IsNullOrEmpty(text))
            return;
        if (text.Length > 400)
            text = text[..400]; // dłuższy tekst i tak się nie zmieści — nie kształtujemy go na darmo
        var ft = Cache.Get(text, style, cell.Width);
        double x = alignRight ? cell.Right - ft.WidthIncludingTrailingWhitespace : cell.X;
        double y = cell.Y + (cell.Height - ft.Height) / 2;
        dc.DrawText(ft, new Point(Math.Round(x), Math.Round(y)));
    }

    public static double MeasureText(string text, TextStyle style) => Cache.Get(text, style, 0).WidthIncludingTrailingWhitespace;

    public static string Plural(long n, string one, string few, string many)
    {
        if (n == 1) return one;
        long d = n % 10, h = n % 100;
        return d is >= 2 and <= 4 && h is < 12 or > 14 ? few : many;
    }

    public static string N(long n) => n.ToString("#,0", Pl);
    public static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    public static string Size(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0", Pl) + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1048576.0).ToString("0.0", Pl) + " MB";
        return (bytes / 1073741824.0).ToString("0.00", Pl) + " GB";
    }
}

/// <summary>
/// Pamięć podręczna sformatowanego tekstu. Kształtowanie tekstu (HarfBuzz) jest najdroższą częścią rysowania wiersza,
/// a przy przewijaniu te same napisy wracają co klatkę — więc trzymamy gotowe obiekty i tylko je rysujemy.
/// </summary>
internal sealed class TextCache
{
    private readonly Dictionary<(string Text, int Style, int Width), FormattedText> _map = new();

    public FormattedText Get(string text, TextStyle style, double maxWidth)
    {
        int width = maxWidth <= 0 ? 0 : (int)Math.Ceiling(maxWidth);
        var key = (text, style.Id, width);
        if (_map.TryGetValue(key, out var cached))
            return cached;

        if (_map.Count > 12000)
            _map.Clear(); // prosto i skutecznie: po wyczyszczeniu widoczne napisy wracają w jednej klatce

        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, style.Typeface, style.Size, style.Brush)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (width > 0)
            ft.MaxTextWidth = width;
        _map[key] = ft;
        return ft;
    }
}
