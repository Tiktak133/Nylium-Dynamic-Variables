using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AdvancedDNV;
using DNVViewer.Core;

namespace DNVViewer.Model;

/// <summary> Rodzaj pola w kreatorze filtra — od niego zależy lista warunków i pole wartości </summary>
internal enum FieldKind
{
    Text,     // etykieta, kanał, nazwa…
    Number,   // rozmiar, PID, linia…
    Choice,   // poziom, rodzaj, typ
    Time,     // czas ramki
    Value,    // wartość z drzewa: tekst albo liczba
    Key,      // klucz ramki pod podaną ścieżką (istnieje / wartość jak w Value)
    AnyValue, // dowolna wartość w ramce
}

internal sealed record QueryOp(string Id, string Label);

internal sealed class QueryField
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required FieldKind Kind { get; init; }
    /// <summary> Jak pole wygląda w podglądzie C# (np. f.Label) </summary>
    public required string CSharp { get; init; }
    public string[]? Choices { get; init; }
    /// <summary> W podglądzie C# zamiast tekstu wyboru (np. DNVLevel.Error) </summary>
    public string[]? ChoiceCSharp { get; init; }
    public string Placeholder { get; init; } = "";
    public bool Bytes { get; init; }

    public override string ToString() => Label;
}

/// <summary>
/// Drzewo warunków zapisywane w widokach (JSON). Grupa: „wszystkie” (i) albo „dowolny” (lub), opcjonalnie zaprzeczona.
/// Warunek: pole + operator + wartość (albo dwie przy „między”), dla klucza ramki także ścieżka.
/// </summary>
internal sealed class QueryNode
{
    public bool IsGroup { get; set; }
    public bool Any { get; set; }
    public bool Not { get; set; }
    public List<QueryNode> Children { get; set; } = [];

    public string Field { get; set; } = "";
    public string Op { get; set; } = "";
    public string Value { get; set; } = "";
    public string Value2 { get; set; } = "";
    public string Path { get; set; } = "";

    public static QueryNode Group(bool any = false) => new() { IsGroup = true, Any = any };
    public static QueryNode Condition(string field, string op) => new() { Field = field, Op = op };

    public QueryNode Clone() => new()
    {
        IsGroup = IsGroup, Any = Any, Not = Not, Field = Field, Op = Op, Value = Value, Value2 = Value2, Path = Path,
        Children = Children.Select(c => c.Clone()).ToList(),
    };

    [JsonIgnore] public int ConditionCount => IsGroup ? Children.Sum(c => c.ConditionCount) : 1;
}

/// <summary> Wynik kompilacji: predykat + informacje dla interfejsu </summary>
internal sealed class CompiledQuery<T>
{
    public required Func<T, bool> Match { get; init; }
    public required int Active { get; init; }
    public required int Incomplete { get; init; }
    public required List<string> Errors { get; init; }
    public bool NeedsPayload { get; init; }
    public bool IsEmpty => Active == 0;
}

/// <summary> Wspólna logika operatorów, walidacji i podglądu C# dla ramek i drzewa pliku </summary>
internal static class Query
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly QueryOp[] TextOps =
    [
        new("eq", "jest równe"), new("ne", "jest różne od"), new("contains", "zawiera"), new("notcontains", "nie zawiera"),
        new("starts", "zaczyna się od"), new("ends", "kończy się na"), new("regex", "pasuje do wzorca (regex)"),
        new("empty", "jest puste"), new("notempty", "nie jest puste"),
    ];
    private static readonly QueryOp[] NumberOps =
    [
        new("eq", "równe (=)"), new("ne", "różne (≠)"), new("gt", "większe niż (>)"), new("ge", "co najmniej (≥)"),
        new("lt", "mniejsze niż (<)"), new("le", "co najwyżej (≤)"), new("between", "między"),
    ];
    private static readonly QueryOp[] ChoiceOps = [new("eq", "jest"), new("ne", "nie jest")];
    private static readonly QueryOp[] TimeOps = [new("after", "po"), new("before", "przed"), new("between", "między")];
    private static readonly QueryOp[] ValueOps =
    [
        new("eq", "jest równe"), new("ne", "jest różne od"), new("contains", "zawiera"), new("notcontains", "nie zawiera"),
        new("starts", "zaczyna się od"), new("ends", "kończy się na"), new("regex", "pasuje do wzorca (regex)"),
        new("gt", "większe niż (>)"), new("ge", "co najmniej (≥)"), new("lt", "mniejsze niż (<)"), new("le", "co najwyżej (≤)"),
        new("between", "między (liczby)"), new("empty", "jest puste"), new("notempty", "nie jest puste"),
    ];
    private static readonly QueryOp[] KeyOps = [new("exists", "istnieje"), new("notexists", "nie istnieje"), .. ValueOps];
    private static readonly QueryOp[] AnyValueOps =
    [
        new("contains", "zawiera"), new("eq", "jest równa"), new("starts", "zaczyna się od"), new("ends", "kończy się na"),
        new("regex", "pasuje do wzorca (regex)"), new("notcontains", "żadna nie zawiera"),
    ];

    public static QueryOp[] OpsFor(FieldKind kind) => kind switch
    {
        FieldKind.Text => TextOps,
        FieldKind.Number => NumberOps,
        FieldKind.Choice => ChoiceOps,
        FieldKind.Time => TimeOps,
        FieldKind.Value => ValueOps,
        FieldKind.Key => KeyOps,
        FieldKind.AnyValue => AnyValueOps,
        _ => TextOps,
    };

    public static bool NeedsValue(string op) => op is not ("exists" or "notexists" or "empty" or "notempty");
    public static bool NeedsSecondValue(string op) => op == "between";
    private static bool IsNumericOp(string op) => op is "gt" or "ge" or "lt" or "le" or "between";

    // ── Parsowanie wartości ───────────────────────────────────────────────────────────

    /// <summary> Liczba z tekstu: 1500, 1,5, 0x1F, a dla rozmiarów także 8kb, 1.5 MB </summary>
    public static bool TryNumber(string? text, out double value, bool bytes = false)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string s = text.Trim().Replace(" ", "").ToLowerInvariant();
        if (s.StartsWith("0x") && long.TryParse(s[2..], NumberStyles.HexNumber, Inv, out long hex))
        {
            value = hex;
            return true;
        }
        double mult = 1;
        if (bytes)
        {
            if (s.EndsWith("gb")) { mult = 1073741824; s = s[..^2]; }
            else if (s.EndsWith("mb")) { mult = 1048576; s = s[..^2]; }
            else if (s.EndsWith("kb")) { mult = 1024; s = s[..^2]; }
            else if (s.EndsWith('b')) s = s[..^1];
        }
        if (!double.TryParse(s.Replace(',', '.'), NumberStyles.Float, Inv, out double d))
            return false;
        value = d * mult;
        return true;
    }

    /// <summary> Czas: „14:02”, „14:02:11.250” (pora dnia) albo „2026-11-12 14:02:11” (konkretna chwila) </summary>
    public static bool TryTime(string? text, out DateTime moment, out TimeSpan timeOfDay, out bool hasDate)
    {
        moment = default;
        timeOfDay = default;
        hasDate = false;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string s = text.Trim();
        string[] withDate = ["yyyy-MM-dd HH:mm:ss.FFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"];
        if (DateTime.TryParseExact(s, withDate, Inv, DateTimeStyles.None, out moment))
        {
            hasDate = true;
            return true;
        }
        string[] timeOnly = [@"h\:mm", @"h\:mm\:ss", @"h\:mm\:ss\.FFF"];
        return TimeSpan.TryParseExact(s, timeOnly, Inv, out timeOfDay);
    }

    /// <summary> Problem z warunkiem (null = poprawny). Niekompletne warunki zwracają "" — są pomijane bez błędu. </summary>
    public static string? Validate(QueryNode c, QueryField field)
    {
        if (field.Kind == FieldKind.Key && string.IsNullOrWhiteSpace(c.Path))
            return "";
        if (!NeedsValue(c.Op))
            return null;
        if (c.Value.Length == 0 && !(field.Kind is FieldKind.Text or FieldKind.Value or FieldKind.Key && c.Op is "eq" or "ne"))
            return "";
        if (NeedsSecondValue(c.Op) && c.Value2.Length == 0)
            return "";

        bool numeric = field.Kind == FieldKind.Number || (field.Kind is FieldKind.Value or FieldKind.Key && IsNumericOp(c.Op));
        if (numeric)
        {
            if (!TryNumber(c.Value, out _, field.Bytes))
                return $"„{c.Value}” to nie liczba.";
            if (NeedsSecondValue(c.Op) && !TryNumber(c.Value2, out _, field.Bytes))
                return $"„{c.Value2}” to nie liczba.";
        }
        if (field.Kind == FieldKind.Time)
        {
            if (!TryTime(c.Value, out _, out _, out _))
                return "Czas w formacie GG:MM:SS (albo RRRR-MM-DD GG:MM:SS).";
            if (NeedsSecondValue(c.Op) && !TryTime(c.Value2, out _, out _, out _))
                return "Drugi czas w formacie GG:MM:SS.";
        }
        if (c.Op == "regex")
        {
            try { _ = new Regex(c.Value); }
            catch (ArgumentException e) { return "Zły wzorzec: " + e.Message; }
        }
        if (field.Kind == FieldKind.Choice && field.Choices != null && !field.Choices.Contains(c.Value))
            return "";
        return null;
    }

    // ── Ocena operatorów ──────────────────────────────────────────────────────────────

    public static bool Text(string op, string? actual, string value, Regex? rx) => op switch
    {
        "eq" => actual != null && actual.Equals(value, StringComparison.OrdinalIgnoreCase),
        "ne" => actual == null || !actual.Equals(value, StringComparison.OrdinalIgnoreCase),
        "contains" => actual != null && actual.Contains(value, StringComparison.OrdinalIgnoreCase),
        "notcontains" => actual == null || !actual.Contains(value, StringComparison.OrdinalIgnoreCase),
        "starts" => actual != null && actual.StartsWith(value, StringComparison.OrdinalIgnoreCase),
        "ends" => actual != null && actual.EndsWith(value, StringComparison.OrdinalIgnoreCase),
        "regex" => actual != null && rx!.IsMatch(actual),
        "empty" => string.IsNullOrEmpty(actual),
        "notempty" => !string.IsNullOrEmpty(actual),
        _ => false,
    };

    public static bool Number(string op, double? actual, double a, double b)
    {
        if (actual is not { } x)
            return op == "ne";
        return op switch
        {
            "eq" => Math.Abs(x - a) < 1e-9,
            "ne" => Math.Abs(x - a) >= 1e-9,
            "gt" => x > a,
            "ge" => x >= a,
            "lt" => x < a,
            "le" => x <= a,
            "between" => x >= Math.Min(a, b) && x <= Math.Max(a, b),
            _ => false,
        };
    }

    /// <summary> Wartość, która może być tekstem albo liczbą: porównania liczbowe, gdy obie strony są liczbami </summary>
    public static bool Value(string op, string? text, string value, string value2, Regex? rx)
    {
        if (IsNumericOp(op))
        {
            if (text == null || !TryNumber(text, out double x))
                return false;
            TryNumber(value, out double a);
            TryNumber(value2, out double b);
            return Number(op, x, a, b);
        }
        if (op is "eq" or "ne" && text != null && TryNumber(text, out double tx) && TryNumber(value, out double tv))
            return op == "eq" ? Math.Abs(tx - tv) < 1e-9 : Math.Abs(tx - tv) >= 1e-9;
        return Text(op, text, value, rx);
    }

    /// <summary> Te operatory są „zaprzeczeniami” — przy wielu dopasowanych kluczach liczy się to, że żaden nie spełnia wersji pozytywnej </summary>
    public static string? PositiveOf(string op) => op switch { "ne" => "eq", "notcontains" => "contains", _ => null };

    // ── Kompilacja drzewa warunków ────────────────────────────────────────────────────

    public static CompiledQuery<T> Compile<T>(QueryNode root, IReadOnlyList<QueryField> fields, Func<QueryNode, QueryField, Func<T, bool>> condition)
    {
        int active = 0, incomplete = 0;
        var errors = new List<string>();
        bool payload = false;

        Func<T, bool>? Build(QueryNode n)
        {
            if (!n.IsGroup)
            {
                var field = fields.FirstOrDefault(f => f.Id == n.Field);
                if (field == null) { incomplete++; return null; }
                string? problem = Validate(n, field);
                if (problem == "") { incomplete++; return null; }
                if (problem != null) { errors.Add(field.Label + ": " + problem); return null; }
                active++;
                if (field.Kind is FieldKind.Key or FieldKind.AnyValue) payload = true;
                return condition(n, field);
            }
            var parts = n.Children.Select(Build).Where(p => p != null).Cast<Func<T, bool>>().ToArray();
            if (parts.Length == 0)
                return null;
            Func<T, bool> combined = n.Any
                ? x => { foreach (var p in parts) if (p(x)) return true; return false; }
                : x => { foreach (var p in parts) if (!p(x)) return false; return true; };
            return n.Not ? x => !combined(x) : combined;
        }

        var match = Build(root) ?? (_ => true);
        return new CompiledQuery<T> { Match = match, Active = active, Incomplete = incomplete, Errors = errors, NeedsPayload = payload };
    }

    public static Regex? RegexFor(QueryNode c) => c.Op == "regex" ? new Regex(c.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) : null;

    // ── Podgląd C# ────────────────────────────────────────────────────────────────────

    public static string Preview(QueryNode root, IReadOnlyList<QueryField> fields, string list, string v)
    {
        string body = Expr(root, fields, v, top: true) ?? "true";
        return $"{list}.Where({v} => {body})";
    }

    private static string? Expr(QueryNode n, IReadOnlyList<QueryField> fields, string v, bool top)
    {
        if (!n.IsGroup)
        {
            var field = fields.FirstOrDefault(f => f.Id == n.Field);
            if (field == null || Validate(n, field) != null)
                return null;
            return Condition(n, field, v);
        }
        var parts = n.Children.Select(c => Expr(c, fields, v, top: false)).Where(p => p != null).ToList();
        if (parts.Count == 0)
            return null;
        string joined = string.Join(n.Any ? " || " : " && ", parts);
        bool wrap = parts.Count > 1 && (!top || n.Not);
        if (wrap) joined = "(" + joined + ")";
        return n.Not ? "!" + (wrap ? joined : "(" + joined + ")") : joined;
    }

    private static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Num(string s, QueryField f) => TryNumber(s, out double d, f.Bytes) ? d.ToString(Inv) : s;

    private static string Condition(QueryNode c, QueryField f, string v)
    {
        string x = f.Kind == FieldKind.Key ? $"{v}[{Q(c.Path.Trim())}]" : f.CSharp.Replace("{v}", v);
        string a = c.Value, b = c.Value2;
        switch (f.Kind)
        {
            case FieldKind.Number:
                return NumberExpr(c.Op, x, Num(a, f), Num(b, f));
            case FieldKind.Choice:
            {
                int i = Array.IndexOf(f.Choices!, a);
                string choice = f.ChoiceCSharp != null && i >= 0 ? f.ChoiceCSharp[i] : Q(a);
                if (f.Id == "kind") // rodzaj: wartość / kontener
                    return (c.Op == "eq") == (a == "kontener") ? $"{v}.IsContainer" : $"!{v}.IsContainer";
                return $"{x} {(c.Op == "eq" ? "==" : "!=")} {choice}";
            }
            case FieldKind.Time:
            {
                Query.TryTime(a, out _, out _, out bool hasDate);
                string t = hasDate ? x : x + ".TimeOfDay";
                string Lit(string s) => hasDate ? $"DateTime.Parse({Q(s)})" : $"TimeSpan.Parse({Q(s)})";
                return c.Op switch
                {
                    "after" => $"{t} > {Lit(a)}",
                    "before" => $"{t} < {Lit(a)}",
                    _ => $"({t} >= {Lit(a)} && {t} <= {Lit(b)})",
                };
            }
            case FieldKind.AnyValue:
                return c.Op == "notcontains"
                    ? $"!{v}.Values.Any(x => x.Contains({Q(a)}))"
                    : $"{v}.Values.Any(x => {TextExpr(c.Op, "x", a)})";
            case FieldKind.Key when c.Op is "exists" or "notexists":
                return (c.Op == "exists" ? "" : "!") + $"{v}.Has({Q(c.Path.Trim())})";
            case FieldKind.Value or FieldKind.Key when IsNumericOp(c.Op):
                return NumberExpr(c.Op, x, Num(a, f), Num(b, f));
            case FieldKind.Value or FieldKind.Key when c.Op is "eq" or "ne" && TryNumber(a, out _):
                return $"{x} {(c.Op == "eq" ? "==" : "!=")} {Num(a, f)}";
            default:
                return TextExpr(c.Op, x, a);
        }
    }

    private static string NumberExpr(string op, string x, string a, string b) => op switch
    {
        "eq" => $"{x} == {a}",
        "ne" => $"{x} != {a}",
        "gt" => $"{x} > {a}",
        "ge" => $"{x} >= {a}",
        "lt" => $"{x} < {a}",
        "le" => $"{x} <= {a}",
        _ => $"({x} >= {a} && {x} <= {b})",
    };

    private static string TextExpr(string op, string x, string a) => op switch
    {
        "eq" => $"{x} == {Q(a)}",
        "ne" => $"{x} != {Q(a)}",
        "contains" => $"{x}.Contains({Q(a)})",
        "notcontains" => $"!{x}.Contains({Q(a)})",
        "starts" => $"{x}.StartsWith({Q(a)})",
        "ends" => $"{x}.EndsWith({Q(a)})",
        "regex" => $"Regex.IsMatch({x}, {Q(a)})",
        "empty" => $"string.IsNullOrEmpty({x})",
        _ => $"!string.IsNullOrEmpty({x})",
    };

    public static string Describe(int active) =>
        $"{active} {Ui.Plural(active, "warunek", "warunki", "warunków")}";
}

/// <summary> Pola i kompilacja kreatora dla odebranych ramek </summary>
internal static class FrameQuery
{
    public static readonly string[] Levels = ["informacja", "ostrzeżenie", "błąd"];

    public static readonly QueryField[] Fields =
    [
        new() { Id = "label", Label = "Etykieta", Kind = FieldKind.Text, CSharp = "{v}.Label", Placeholder = "np. przed wysłaniem" },
        new() { Id = "channel", Label = "Kanał", Kind = FieldKind.Text, CSharp = "{v}.Channel", Placeholder = "np. NTLS" },
        new() { Id = "process", Label = "Program", Kind = FieldKind.Text, CSharp = "{v}.Process", Placeholder = "np. Nylium Launcher" },
        new() { Id = "level", Label = "Poziom", Kind = FieldKind.Choice, CSharp = "{v}.Level", Choices = Levels, ChoiceCSharp = ["DNVLevel.Info", "DNVLevel.Warning", "DNVLevel.Error"] },
        new() { Id = "key", Label = "Klucz ramki…", Kind = FieldKind.Key, CSharp = "{v}[…]", Placeholder = "wartość" },
        new() { Id = "anyvalue", Label = "Dowolna wartość w ramce", Kind = FieldKind.AnyValue, CSharp = "{v}.Values", Placeholder = "tekst" },
        new() { Id = "size", Label = "Rozmiar", Kind = FieldKind.Number, CSharp = "{v}.Size", Placeholder = "np. 8kb", Bytes = true },
        new() { Id = "time", Label = "Czas", Kind = FieldKind.Time, CSharp = "{v}.Time", Placeholder = "np. 14:02:00" },
        new() { Id = "file", Label = "Plik wywołania", Kind = FieldKind.Text, CSharp = "{v}.File", Placeholder = "np. NTLS.cs" },
        new() { Id = "line", Label = "Linia wywołania", Kind = FieldKind.Number, CSharp = "{v}.Line", Placeholder = "np. 289" },
        new() { Id = "member", Label = "Metoda wywołania", Kind = FieldKind.Text, CSharp = "{v}.Member", Placeholder = "np. SendAsyncWait" },
        new() { Id = "thread", Label = "Wątek", Kind = FieldKind.Number, CSharp = "{v}.Thread", Placeholder = "np. 8" },
        new() { Id = "pid", Label = "PID", Kind = FieldKind.Number, CSharp = "{v}.Pid", Placeholder = "np. 8812" },
        new() { Id = "seq", Label = "Numer ramki (#)", Kind = FieldKind.Number, CSharp = "{v}.Number", Placeholder = "np. 1200" },
    ];

    public static CompiledQuery<(FrameRecord R, Lazy<DNVFrame?> F)> Compile(QueryNode root) =>
        Query.Compile<(FrameRecord R, Lazy<DNVFrame?> F)>(root, Fields, Condition);

    private static Func<(FrameRecord R, Lazy<DNVFrame?> F), bool> Condition(QueryNode c, QueryField f)
    {
        string op = c.Op, a = c.Value, b = c.Value2;
        var rx = Query.RegexFor(c);
        Query.TryNumber(a, out double na, f.Bytes);
        Query.TryNumber(b, out double nb, f.Bytes);
        switch (f.Id)
        {
            case "label": return x => Query.Text(op, x.R.Label, a, rx);
            case "channel": return x => Query.Text(op, x.R.Channel, a, rx);
            case "process": return x => Query.Text(op, x.R.Process, a, rx);
            case "file": return x => Query.Text(op, x.R.File, a, rx);
            case "member": return x => Query.Text(op, x.R.Member, a, rx);
            case "size": return x => Query.Number(op, x.R.Size, na, nb);
            case "line": return x => Query.Number(op, x.R.Line, na, nb);
            case "thread": return x => Query.Number(op, x.R.Thread, na, nb);
            case "pid": return x => Query.Number(op, x.R.Pid, na, nb);
            case "seq": return x => Query.Number(op, x.R.Seq, na, nb);
            case "level":
            {
                var level = (DNVLevel)Array.IndexOf(Levels, a);
                return op == "eq" ? x => x.R.Level == level : x => x.R.Level != level;
            }
            case "time":
            {
                Query.TryTime(a, out var ma, out var ta, out bool dateA);
                Query.TryTime(b, out var mb, out var tb, out _);
                if (dateA)
                    return op switch
                    {
                        "after" => x => x.R.LocalTime > ma,
                        "before" => x => x.R.LocalTime < ma,
                        _ => x => x.R.LocalTime >= (ma < mb ? ma : mb) && x.R.LocalTime <= (ma < mb ? mb : ma),
                    };
                return op switch
                {
                    "after" => x => x.R.LocalTime.TimeOfDay > ta,
                    "before" => x => x.R.LocalTime.TimeOfDay < ta,
                    _ => x => x.R.LocalTime.TimeOfDay >= (ta < tb ? ta : tb) && x.R.LocalTime.TimeOfDay <= (ta < tb ? tb : ta),
                };
            }
            case "anyvalue":
            {
                string positive = op == "notcontains" ? "contains" : op;
                Func<(FrameRecord R, Lazy<DNVFrame?> F), bool> any = x =>
                {
                    var frame = x.F.Value;
                    if (frame == null) return false;
                    bool found = false;
                    FrameFields.Walk(frame.main, "", (_, _, code, bytes) =>
                    {
                        if (!found && Query.Text(positive, FrameFields.MatchText(code, bytes), a, rx))
                            found = true;
                    });
                    return found;
                };
                return op == "notcontains" ? x => !any(x) : any;
            }
            default: // klucz ramki
            {
                string key = c.Path.Trim().Trim('/');
                if (key.StartsWith("main/", StringComparison.Ordinal)) key = key[5..];
                string? positive = Query.PositiveOf(op);
                return x =>
                {
                    var frame = x.F.Value;
                    if (frame == null) return false;
                    bool exists = false, any = false, anyEmpty = false;
                    FrameFields.Walk(frame.main, "", (path, _, code, bytes) =>
                    {
                        if (!FrameFields.PathMatches(path, key)) return;
                        exists = true;
                        string text = FrameFields.MatchText(code, bytes);
                        if (text.Length == 0) anyEmpty = true;
                        if (!any && op is not ("exists" or "notexists" or "empty" or "notempty"))
                            any = Query.Value(positive ?? op, text, a, b, rx);
                    });
                    return op switch
                    {
                        "exists" => exists,
                        "notexists" => !exists,
                        "empty" => !exists || anyEmpty,
                        "notempty" => exists && !anyEmpty,
                        _ => positive != null ? !any : any,
                    };
                };
            }
        }
    }
}

/// <summary> Element drzewa pliku widziany przez kreator (wartości liczone leniwie) </summary>
internal sealed class TreeItem
{
    public required string Name { get; init; }
    public required string Parent { get; init; }
    public required int Depth { get; init; }
    public Value? Value { get; init; }
    public Container? Container { get; init; }
    public Func<Container, long>? ContainerSize { get; init; }
    /// <summary> Wartość wrażliwa (np. hasło) — warunki nie widzą jej treści </summary>
    public bool Hidden { get; init; }

    public bool IsContainer => Container != null;
    public string Path => Parent.Length == 0 ? Name : Parent + "/" + Name;

    private bool _decoded;
    private DNVType _code;
    private string? _text;
    private long _size;

    private void Decode()
    {
        if (_decoded) return;
        _decoded = true;
        if (Value != null && Value.TryGetContent(out var code, out var bytes))
        {
            _code = code;
            _size = bytes.Length;
            _text = FrameFields.MatchText(code, bytes);
        }
        else if (Container != null)
            _size = ContainerSize?.Invoke(Container) ?? 0;
    }

    public string? Text { get { Decode(); return Hidden ? null : _text; } }
    public string TypeName { get { Decode(); return IsContainer ? "Kontener" : ValueFormat.TypeName(_code); } }
    public long Size { get { Decode(); return _size; } }
}

/// <summary> Pola i kompilacja kreatora dla drzewa pliku/ramki („Where” po wartościach i kontenerach) </summary>
internal static class TreeQuery
{
    public static readonly QueryField[] Fields =
    [
        new() { Id = "name", Label = "Nazwa", Kind = FieldKind.Text, CSharp = "{v}.Name", Placeholder = "np. version" },
        new() { Id = "value", Label = "Wartość", Kind = FieldKind.Value, CSharp = "{v}.Value", Placeholder = "tekst albo liczba" },
        new() { Id = "type", Label = "Typ", Kind = FieldKind.Choice, CSharp = "{v}.Type", Choices = ["Kontener", .. ValueFormat.Types] },
        new() { Id = "kind", Label = "Rodzaj", Kind = FieldKind.Choice, CSharp = "{v}.IsContainer", Choices = ["wartość", "kontener"] },
        new() { Id = "path", Label = "Ścieżka", Kind = FieldKind.Text, CSharp = "{v}.Path", Placeholder = "np. main/modpack" },
        new() { Id = "size", Label = "Rozmiar", Kind = FieldKind.Number, CSharp = "{v}.Size", Placeholder = "np. 1kb", Bytes = true },
        new() { Id = "depth", Label = "Głębokość", Kind = FieldKind.Number, CSharp = "{v}.Depth", Placeholder = "np. 2" },
    ];

    public static CompiledQuery<TreeItem> Compile(QueryNode root) => Query.Compile<TreeItem>(root, Fields, Condition);

    private static Func<TreeItem, bool> Condition(QueryNode c, QueryField f)
    {
        string op = c.Op, a = c.Value, b = c.Value2;
        var rx = Query.RegexFor(c);
        Query.TryNumber(a, out double na, f.Bytes);
        Query.TryNumber(b, out double nb, f.Bytes);
        return f.Id switch
        {
            "name" => x => Query.Text(op, x.Name, a, rx),
            "path" => x => Query.Text(op, x.Path, a, rx),
            "value" => x => !x.IsContainer && Query.Value(op, x.Text, a, b, rx),
            "type" => op == "eq" ? x => x.TypeName == a : x => x.TypeName != a,
            "kind" => op == "eq" ? x => x.IsContainer == (a == "kontener") : x => x.IsContainer != (a == "kontener"),
            "size" => x => Query.Number(op, x.Size, na, nb),
            _ => x => Query.Number(op, x.Depth, na, nb),
        };
    }
}
