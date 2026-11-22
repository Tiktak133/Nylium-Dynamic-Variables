using System.Globalization;

namespace DNVViewer.Model;

/// <summary>
/// Klucz sortowania: liczba (porównywana jako liczba) albo tekst (porządek naturalny). Liczby idą przed tekstem,
/// a brak wartości (np. ramka bez klucza z kolumny) zawsze na końcu — niezależnie od kierunku.
/// </summary>
internal readonly struct SortValue
{
    public readonly double Number;
    public readonly string? Text;
    public readonly bool IsNumber;
    public readonly bool Missing;

    private SortValue(double number, string? text, bool isNumber, bool missing)
    {
        Number = number;
        Text = text;
        IsNumber = isNumber;
        Missing = missing;
    }

    public static readonly SortValue None = new(0, null, false, true);

    public static SortValue Of(double number) => new(number, null, true, false);

    /// <summary> Tekst, który wygląda na liczbę (12, -3.5, 1e6), sortuje się jak liczba </summary>
    public static SortValue Of(string? text)
    {
        if (text == null)
            return None;
        if (text.Length is > 0 and < 40 && (char.IsAsciiDigit(text[0]) || text[0] is '-' or '+' or '.')
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
            return Of(d);
        return new(0, text, false, false);
    }

    public static int Compare(in SortValue a, in SortValue b, bool descending)
    {
        if (a.Missing || b.Missing)
            return a.Missing == b.Missing ? 0 : a.Missing ? 1 : -1;
        int c;
        if (a.IsNumber && b.IsNumber)
            c = a.Number.CompareTo(b.Number);
        else if (a.IsNumber != b.IsNumber)
            c = a.IsNumber ? -1 : 1;
        else
            c = NaturalComparer.Instance.Compare(a.Text, b.Text);
        return descending ? -c : c;
    }
}
