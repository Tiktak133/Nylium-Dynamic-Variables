using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AdvancedDNV;
using DNVViewer.Core;

namespace DNVViewer.Model;

internal enum ValueKind { Text, Number, Dim }

/// <summary> Wyświetlanie, edycja i parsowanie wartości DNV (wszystkie 20 typów zapisu) </summary>
internal static class ValueFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary> Typy do wyboru przy dodawaniu wartości (nazwy jak w .NET) </summary>
    public static readonly string[] Types =
    [
        "String", "Boolean", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
        "Single", "Double", "Decimal", "DateTime", "TimeSpan", "Guid",
        "Byte[]", "Int32[]", "Int64[]", "Double[]", "String[]",
    ];

    public static string TypeName(DNVType t) => t switch
    {
        DNVType.Bool => "Boolean", DNVType.Short => "Int16", DNVType.Int => "Int32", DNVType.Long => "Int64",
        DNVType.String => "String", DNVType.Byte => "Byte", DNVType.UShort => "UInt16", DNVType.UInt => "UInt32",
        DNVType.ULong => "UInt64", DNVType.Float => "Single", DNVType.Double => "Double", DNVType.Decimal => "Decimal",
        DNVType.DateTime => "DateTime", DNVType.TimeSpan => "TimeSpan", DNVType.Guid => "Guid",
        DNVType.ByteArray => "Byte[]", DNVType.IntArray => "Int32[]", DNVType.LongArray => "Int64[]",
        DNVType.DoubleArray => "Double[]", DNVType.StringArray => "String[]",
        _ => "—",
    };

    public static string CSharpType(DNVType t) => t switch
    {
        DNVType.Bool => "bool", DNVType.Short => "short", DNVType.Int => "int", DNVType.Long => "long",
        DNVType.String => "string", DNVType.Byte => "byte", DNVType.UShort => "ushort", DNVType.UInt => "uint",
        DNVType.ULong => "ulong", DNVType.Float => "float", DNVType.Double => "double", DNVType.Decimal => "decimal",
        DNVType.DateTime => "DateTime", DNVType.TimeSpan => "TimeSpan", DNVType.Guid => "Guid",
        DNVType.ByteArray => "byte[]", DNVType.IntArray => "int[]", DNVType.LongArray => "long[]",
        DNVType.DoubleArray => "double[]", DNVType.StringArray => "string[]",
        _ => "object",
    };

    public static ValueKind KindOf(DNVType t) => t switch
    {
        DNVType.String or DNVType.DateTime or DNVType.TimeSpan or DNVType.Guid => ValueKind.Text,
        DNVType.ByteArray or DNVType.IntArray or DNVType.LongArray or DNVType.DoubleArray or DNVType.StringArray => ValueKind.Dim,
        _ => ValueKind.Number,
    };

    public static bool IsArray(DNVType t) => t is DNVType.ByteArray or DNVType.IntArray or DNVType.LongArray or DNVType.DoubleArray or DNVType.StringArray;

    /// <summary> Surowa zawartość wartości (bez kopiowania — biblioteka nigdy nie zmienia tablic w miejscu) </summary>
    public static bool TryRaw(Value v, out DNVType code, out ReadOnlySpan<byte> bytes) => v.TryGetContent(out code, out bytes);

    // ── Wyświetlanie ──────────────────────────────────────────────────────────────────

    public static string Display(DNVType code, ReadOnlySpan<byte> b, int maxChars = 240)
    {
        try
        {
            switch (code)
            {
                case DNVType.String:
                {
                    int take = Math.Min(b.Length, maxChars * 4);
                    string s = Encoding.UTF8.GetString(b[..take]);
                    if (s.Length > maxChars) s = s[..maxChars] + "…";
                    else if (take < b.Length) s += "…";
                    return "\"" + Escape(s) + "\"";
                }
                case DNVType.DateTime:
                    return FormatDate(new DateTime(MemoryMarshal.Read<long>(b)));
                case DNVType.TimeSpan:
                    return new TimeSpan(MemoryMarshal.Read<long>(b)).ToString("c", Inv);
                case DNVType.Guid:
                    return new Guid(b[..16]).ToString("D");
                case DNVType.ByteArray:
                    return Ui.Size(b.Length) + "  " + Hex(b, 12) + (b.Length > 12 ? " …" : "");
                case DNVType.IntArray:
                    return ListPreview(MemoryMarshal.Cast<byte, int>(b), x => x.ToString(Inv));
                case DNVType.LongArray:
                    return ListPreview(MemoryMarshal.Cast<byte, long>(b), x => x.ToString(Inv));
                case DNVType.DoubleArray:
                    return ListPreview(MemoryMarshal.Cast<byte, double>(b), x => x.ToString(Inv));
                case DNVType.StringArray:
                {
                    var items = (string[])ValueCodec.Decode(code, b);
                    var sb = new StringBuilder().Append('[').Append(items.Length).Append("]  ");
                    for (int i = 0; i < items.Length && sb.Length < maxChars; i++)
                        sb.Append(i > 0 ? ", " : "").Append('"').Append(Escape(items[i])).Append('"');
                    return sb.ToString();
                }
                case DNVType.Bool:
                    return b[0] != 0 ? "true" : "false";
                default:
                    return Convert.ToString(ValueCodec.Decode(code, b), Inv) ?? "";
            }
        }
        catch (Exception e)
        {
            return "‹nie da się odczytać: " + e.Message + "›";
        }
    }

    private static string ListPreview<T>(ReadOnlySpan<T> items, Func<T, string> f)
    {
        var sb = new StringBuilder().Append('[').Append(items.Length).Append("]  ");
        for (int i = 0; i < items.Length && i < 12; i++)
            sb.Append(i > 0 ? ", " : "").Append(f(items[i]));
        if (items.Length > 12) sb.Append(" …");
        return sb.ToString();
    }

    public static string FormatDate(DateTime d) =>
        d.Millisecond == 0 && d.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? d.ToString("yyyy-MM-dd HH:mm:ss", Inv)
            : d.ToString("yyyy-MM-dd HH:mm:ss.fff", Inv);

    /// <summary> Data bez ułamków sekundy (metadane, historia pliku) </summary>
    public static string FormatDateShort(DateTime d) => d.ToString("yyyy-MM-dd HH:mm:ss", Inv);

    public static string Escape(string s)
    {
        if (s.AsSpan().IndexOfAny('\n', '\r', '\t') < 0)
            return s;
        return s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }

    public static string Hex(ReadOnlySpan<byte> b, int max)
    {
        int n = Math.Min(b.Length, max);
        var sb = new StringBuilder(n * 3);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(b[i].ToString("x2"));
        }
        return sb.ToString();
    }

    // ── Edycja ────────────────────────────────────────────────────────────────────────

    public const int MaxEditableBytes = 256 * 1024;

    /// <summary> Pełny tekst do edycji albo null, gdy wartość jest za duża na pole tekstowe </summary>
    public static string? EditText(DNVType code, ReadOnlySpan<byte> b)
    {
        if (b.Length > MaxEditableBytes)
            return null;
        return code switch
        {
            DNVType.String => Encoding.UTF8.GetString(b),
            DNVType.DateTime => new DateTime(MemoryMarshal.Read<long>(b)).ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", Inv),
            DNVType.TimeSpan => new TimeSpan(MemoryMarshal.Read<long>(b)).ToString("c", Inv),
            DNVType.Guid => new Guid(b[..16]).ToString("D"),
            DNVType.ByteArray => Hex(b, b.Length),
            DNVType.IntArray => string.Join(", ", MemoryMarshal.Cast<byte, int>(b).ToArray()),
            DNVType.LongArray => string.Join(", ", MemoryMarshal.Cast<byte, long>(b).ToArray()),
            DNVType.DoubleArray => string.Join(", ", MemoryMarshal.Cast<byte, double>(b).ToArray().Select(x => x.ToString(Inv))),
            DNVType.StringArray => string.Join("\n", (string[])ValueCodec.Decode(code, b)),
            DNVType.Bool => b[0] != 0 ? "true" : "false",
            _ => Convert.ToString(ValueCodec.Decode(code, b), Inv) ?? "",
        };
    }

    public static bool IsMultiline(string type) => type is "String" or "String[]";

    public static string Placeholder(string type) => type switch
    {
        "String" => "tekst",
        "Boolean" => "true albo false",
        "DateTime" => "2026-11-12 14:00:00",
        "TimeSpan" => "01:30:00",
        "Guid" => "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        "Byte[]" => "01 02 ff  albo  base64:AQL/",
        "Int32[]" or "Int64[]" => "1, 2, 3",
        "Double[]" => "0.5, 1.25",
        "String[]" => "jedna pozycja w linii",
        "Single" or "Double" or "Decimal" => "0,75",
        _ => "0",
    };

    /// <summary> Tekst → obiekt dla Value.Set(object). Liczby całkowite biblioteka i tak zapisuje w najmniejszym typie. </summary>
    public static bool TryParse(string type, string text, out object? value, out string error)
    {
        value = null;
        error = "";
        string t = type is "String" or "String[]" ? text : text.Trim();
        try
        {
            switch (type)
            {
                case "String": value = t; return true;
                case "Boolean":
                    if (t.Equals("true", StringComparison.OrdinalIgnoreCase) || t == "1" || t.Equals("tak", StringComparison.OrdinalIgnoreCase)) { value = true; return true; }
                    if (t.Equals("false", StringComparison.OrdinalIgnoreCase) || t == "0" || t.Equals("nie", StringComparison.OrdinalIgnoreCase)) { value = false; return true; }
                    error = "Dozwolone: true albo false.";
                    return false;
                case "Byte": return Int(t, 0, byte.MaxValue, x => (byte)x, out value, out error, type);
                case "Int16": return Int(t, short.MinValue, short.MaxValue, x => (short)x, out value, out error, type);
                case "UInt16": return Int(t, 0, ushort.MaxValue, x => (ushort)x, out value, out error, type);
                case "Int32": return Int(t, int.MinValue, int.MaxValue, x => (int)x, out value, out error, type);
                case "UInt32": return Int(t, 0, uint.MaxValue, x => (uint)x, out value, out error, type);
                case "Int64": return Int(t, long.MinValue, long.MaxValue, x => x, out value, out error, type);
                case "UInt64":
                    if (ulong.TryParse(t, NumberStyles.Integer, Inv, out ulong u)) { value = u; return true; }
                    error = "Liczba całkowita bez znaku (UInt64).";
                    return false;
                case "Single":
                    if (float.TryParse(Dot(t), NumberStyles.Float, Inv, out float f)) { value = f; return true; }
                    error = "Liczba, np. 0,75.";
                    return false;
                case "Double":
                    if (double.TryParse(Dot(t), NumberStyles.Float, Inv, out double d)) { value = d; return true; }
                    error = "Liczba, np. 0,75.";
                    return false;
                case "Decimal":
                    if (decimal.TryParse(Dot(t), NumberStyles.Float, Inv, out decimal m)) { value = m; return true; }
                    error = "Liczba, np. 0,75.";
                    return false;
                case "DateTime":
                    string[] formats = ["yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "o"];
                    if (DateTime.TryParseExact(t, formats, Inv, DateTimeStyles.None, out var dt)) { value = dt; return true; }
                    error = "Format: RRRR-MM-DD GG:MM:SS.";
                    return false;
                case "TimeSpan":
                    if (TimeSpan.TryParse(t, Inv, out var ts)) { value = ts; return true; }
                    error = "Format: [dni.]GG:MM:SS, np. 01:30:00.";
                    return false;
                case "Guid":
                    if (!Guid.TryParse(t, out var g)) { error = "Format Guid: 8-4-4-4-12 znaków szesnastkowych."; return false; }
                    if (g == Guid.Empty) { error = "Pusty Guid — biblioteka go nie zapisze."; return false; }
                    value = g;
                    return true;
                case "Byte[]":
                    if (TryParseBytes(t, out var bytes)) { value = bytes; return true; }
                    error = "Bajty szesnastkowo (01 02 ff) albo base64:…";
                    return false;
                case "Int32[]":
                    value = Split(t).Select(x => int.Parse(x, Inv)).ToArray();
                    return true;
                case "Int64[]":
                    value = Split(t).Select(x => long.Parse(x, Inv)).ToArray();
                    return true;
                case "Double[]":
                    value = Split(t).Select(x => double.Parse(x, Inv)).ToArray();
                    return true;
                case "String[]":
                    value = t.Replace("\r\n", "\n").Split('\n');
                    return true;
            }
        }
        catch (FormatException) { }
        catch (OverflowException) { }
        error = type switch
        {
            "Int32[]" or "Int64[]" => "Liczby całkowite rozdzielone przecinkami.",
            "Double[]" => "Liczby rozdzielone przecinkami (kropka dziesiętna).",
            _ => "Nieprawidłowa wartość.",
        };
        return false;
    }

    private static bool Int(string t, long min, long max, Func<long, object> make, out object? value, out string error, string type)
    {
        value = null;
        error = $"Liczba całkowita z zakresu {type} ({min.ToString(Inv)}…{max.ToString(Inv)}).";
        if (!long.TryParse(t, NumberStyles.Integer, Inv, out long x) || x < min || x > max)
            return false;
        value = make(x);
        return true;
    }

    private static string Dot(string s) => s.Replace(',', '.').Replace(" ", "");
    private static IEnumerable<string> Split(string s) =>
        s.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);

    public static bool TryParseBytes(string text, out byte[] bytes)
    {
        bytes = [];
        text = text.Trim();
        if (text.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
        {
            try { bytes = Convert.FromBase64String(text[7..].Trim()); return true; }
            catch { return false; }
        }
        var sb = new StringBuilder(text.Length);
        foreach (string part in text.Split([' ', ',', '\n', '\r', '\t', '-'], StringSplitOptions.RemoveEmptyEntries))
            sb.Append(part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part);
        string hex = sb.ToString();
        if (hex.Length % 2 != 0)
            return false;
        try { bytes = Convert.FromHexString(hex); return true; }
        catch { return false; }
    }

    /// <summary> Czy wartość trafi do pliku — biblioteka nie zapisuje pustych napisów ani pustych tablic </summary>
    public static bool WillBeStored(object? value) => value switch
    {
        null => false,
        string s => s.Length > 0,
        Array a => a.Length > 0,
        _ => true,
    };

    // ── Rozpoznawanie zawartości tablic bajtów ────────────────────────────────────────

    public static string? Detect(ReadOnlySpan<byte> b)
    {
        if (b.Length == 0)
            return null;
        if (b.Length >= 16 && Encoding.ASCII.GetString(b[..16]) == "DNVFile_byNylium")
            return "Plik .dnv w całości (sygnatura DNVFile_byNylium)";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            return "Obraz PNG";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return "Obraz JPEG";
        if (b.Length >= 4 && b[0] == 0x28 && b[1] == 0xB5 && b[2] == 0x2F && b[3] == 0xFD)
            return "Dane skompresowane zstd";
        if (b.Length >= 2 && b[0] == 0x1F && b[1] == 0x8B)
            return "Dane skompresowane gzip";
        if (b.Length >= 4 && b[0] == 0x50 && b[1] == 0x4B && b[2] == 0x03 && b[3] == 0x04)
            return "Archiwum ZIP";
        if (TryParseFrame(b, out int values, out int containers))
            return $"Ramka DNV ({values} {Ui.Plural(values, "wartość", "wartości", "wartości")}, {containers} {Ui.Plural(containers, "kontener", "kontenery", "kontenerów")}) — można otworzyć w nowej karcie";
        if (LooksLikeText(b))
        {
            string s = Encoding.UTF8.GetString(b[..Math.Min(b.Length, 120)]);
            return "Tekst UTF-8: \"" + Escape(s) + (b.Length > 120 ? "…" : "") + "\"";
        }
        return b.Length switch
        {
            16 => "16 B — może to być Guid, IV albo klucz AES-128",
            20 => "20 B — prawdopodobnie skrót SHA-1",
            32 => "32 B — prawdopodobnie skrót SHA-256 albo klucz AES-256",
            64 => "64 B — prawdopodobnie skrót SHA-512",
            _ => null,
        };
    }

    public static bool TryParseFrame(ReadOnlySpan<byte> b, out int values, out int containers)
    {
        values = containers = 0;
        if (b.Length < 14 || b.Length > 64 * 1024 * 1024)
            return false;
        try
        {
            var frame = new DNVFrame(b.ToArray());
            Count(frame.main, ref values, ref containers);
            return values > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void Count(Container c, ref int values, ref int containers)
    {
        lock (c.SyncRoot)
        {
            values += c.ValuesList.Count;
            foreach (var child in c.ContainerList.Values)
            {
                containers++;
                Count(child, ref values, ref containers);
            }
        }
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4)
            return false;
        int n = Math.Min(b.Length, 512);
        for (int i = 0; i < n; i++)
            if (b[i] < 0x09 || (b[i] is > 0x0D and < 0x20))
                return false;
        try { _ = new UTF8Encoding(false, true).GetString(b[..n]); return true; }
        catch { return false; }
    }

    // ── Kod C# ────────────────────────────────────────────────────────────────────────

    public static string CSharp(string rootExpression, IReadOnlyList<string> path, bool isValue, DNVType code)
    {
        var sb = new StringBuilder(rootExpression);
        int containers = isValue ? path.Count - 1 : path.Count;
        for (int i = 1; i < containers; i++) // path[0] to "main"
            sb.Append("[\"").Append(path[i].Replace("\"", "\\\"")).Append("\"]");
        if (isValue)
            sb.Append(".Value(\"").Append(path[^1].Replace("\"", "\\\"")).Append("\").Get<").Append(CSharpType(code)).Append(">()");
        return sb.ToString();
    }
}
