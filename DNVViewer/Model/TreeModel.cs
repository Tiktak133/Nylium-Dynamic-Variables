using System.Text;
using AdvancedDNV;
using DNVViewer.Core;

namespace DNVViewer.Model;

/// <summary> Węzeł drzewa w widoku. Dzieci powstają dopiero przy pierwszym rozwinięciu. </summary>
internal sealed class TreeNode
{
    public TreeNode(TreeNode? parent, Container? container, Value? value, string name, int depth)
    {
        Parent = parent;
        Container = container;
        Value = value;
        Name = name;
        Depth = depth;
    }

    public TreeNode? Parent { get; }
    public Container? Container { get; internal set; }
    public Value? Value { get; internal set; }
    public string Name { get; internal set; }
    public int Depth { get; }
    public bool IsContainer => Container != null;
    public bool Expanded { get; internal set; }
    internal List<TreeNode>? Children;
    // Dzieci w kolejności sortowania — liczone od nowa, gdy zmieni się lista dzieci albo sposób sortowania
    internal List<TreeNode>? SortedChildren;
    internal List<TreeNode>? SortedFrom;
    internal int SortStamp = -1;
    /// <summary> W wynikach wyszukiwania: czy ten wiersz pasuje (pozostałe to przodkowie dla kontekstu) </summary>
    public bool IsMatch { get; internal set; }

    // Pamięć podręczna do rysowania (czyszczona po zmianie)
    internal string? DisplayCache;
    internal DNVType CodeCache;
    internal int DataLength = -1;

    public string Path
    {
        get
        {
            if (Parent == null)
                return Name;
            var parts = new List<string>();
            for (var n = this; n != null; n = n.Parent)
                parts.Add(n.Name);
            parts.Reverse();
            return string.Join("/", parts);
        }
    }

    public List<string> PathParts()
    {
        var parts = new List<string>();
        for (var n = this; n != null; n = n.Parent)
            parts.Add(n.Name);
        parts.Reverse();
        return parts;
    }

    internal void Invalidate()
    {
        DisplayCache = null;
        DataLength = -1;
    }
}

/// <summary> Porządek „naturalny”: 2 przed 10, wielkość liter bez znaczenia (a potem porządek bajtowy dla pewności) </summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return -1;
        if (b == null) return 1;
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                int si = i, sj = j;
                while (si < a.Length && a[si] == '0') si++;
                while (sj < b.Length && b[sj] == '0') sj++;
                int ei = si, ej = sj;
                while (ei < a.Length && char.IsAsciiDigit(a[ei])) ei++;
                while (ej < b.Length && char.IsAsciiDigit(b[ej])) ej++;
                int len = (ei - si) - (ej - sj);
                if (len != 0) return len;
                int cmp = string.CompareOrdinal(a, si, b, sj, ei - si);
                if (cmp != 0) return cmp;
                i = ei; j = ej;
                continue;
            }
            int c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
            if (c != 0) return c;
            i++; j++;
        }
        int rest = (a.Length - i) - (b.Length - j);
        return rest != 0 ? rest : string.CompareOrdinal(a, b);
    }
}

/// <summary>
/// Drzewo pliku albo ramki w widoku: lista widocznych wierszy (tylko rozwinięte gałęzie), rozmiary liczone w tle,
/// wyszukiwanie w całym drzewie poza wątkiem interfejsu.
/// </summary>
internal class TreeDocument
{
    public Container Root { get; private set; } = null!;
    public TreeNode RootNode { get; private set; } = null!;
    public List<TreeNode> Rows { get; } = [];
    public List<TreeNode>? SearchRows { get; private set; }
    public string? SearchQuery { get; private set; }
    public int SearchMatches { get; private set; }
    public bool SearchTruncated { get; private set; }
    public IReadOnlyList<TreeNode> View => SearchRows ?? Rows;

    public bool IsEditable { get; protected set; }
    public string RootExpression { get; protected set; } = "dnv.main";
    public string Title { get; protected set; } = "";

    /// <summary> Wartości o tych nazwach są maskowane (ramki), dopóki RevealSecrets == false </summary>
    public HashSet<string>? SecretNames { get; set; }
    public bool RevealSecrets { get; set; }

    /// <summary> Ścieżki zmienione od ostatniego zapisu (kropka przy nazwie) </summary>
    public HashSet<string> ChangedPaths { get; } = new(StringComparer.Ordinal);

    /// <summary> Sortowanie rodzeństwa: name / value / type / size (null = wartości, potem kontenery, po nazwie) </summary>
    public string? SortKey { get; private set; }
    public bool SortDescending { get; private set; }
    private int _sortStamp;

    private Dictionary<Container, long>? _sizes;
    public long TotalSize { get; private set; }
    public int TotalValues { get; private set; }
    public int TotalContainers { get; private set; }
    public bool SizesReady => _sizes != null;
    public event Action? SizesComputed;

    protected void SetRoot(Container root, string name = "main")
    {
        Root = root;
        RootNode = new TreeNode(null, root, null, name, 0) { Expanded = true };
        SearchRows = null;
        RebuildRows();
    }

    // ── Struktura ─────────────────────────────────────────────────────────────────────

    /// <summary> Dzieci w kolejności: wartości, potem kontenery, każde w porządku naturalnym. Istniejące węzły są zachowywane. </summary>
    internal static List<TreeNode> BuildChildren(TreeNode node)
    {
        var c = node.Container!;
        KeyValuePair<string, Value>[] values;
        KeyValuePair<string, Container>[] containers;
        lock (c.SyncRoot)
        {
            values = c.ValuesList.ToArray();
            containers = c.ContainerList.ToArray();
        }
        Array.Sort(values, (x, y) => NaturalComparer.Instance.Compare(x.Key, y.Key));
        Array.Sort(containers, (x, y) => NaturalComparer.Instance.Compare(x.Key, y.Key));

        Dictionary<string, TreeNode>? oldValues = null, oldContainers = null;
        if (node.Children != null)
        {
            oldValues = new(StringComparer.Ordinal);
            oldContainers = new(StringComparer.Ordinal);
            foreach (var old in node.Children)
                (old.IsContainer ? oldContainers : oldValues)[old.Name] = old;
        }

        var list = new List<TreeNode>(values.Length + containers.Length);
        foreach (var (name, value) in values)
        {
            if (oldValues != null && oldValues.TryGetValue(name, out var keep))
            {
                keep.Value = value;
                keep.Invalidate();
                list.Add(keep);
            }
            else
                list.Add(new TreeNode(node, null, value, name, node.Depth + 1));
        }
        foreach (var (name, container) in containers)
        {
            if (oldContainers != null && oldContainers.TryGetValue(name, out var keep))
            {
                keep.Container = container;
                keep.Invalidate();
                if (keep.Children != null)
                    keep.Children = BuildChildren(keep);
                list.Add(keep);
            }
            else
                list.Add(new TreeNode(node, container, null, name, node.Depth + 1));
        }
        return list;
    }

    public static (int values, int containers) DirectCounts(Container c)
    {
        lock (c.SyncRoot)
            return (c.ValuesList.Count, c.ContainerList.Count);
    }

    public void RebuildRows()
    {
        Rows.Clear();
        AddVisible(RootNode);
    }

    private void AddVisible(TreeNode n)
    {
        Rows.Add(n);
        if (!n.IsContainer || !n.Expanded)
            return;
        n.Children ??= BuildChildren(n);
        foreach (var child in Ordered(n))
            AddVisible(child);
    }

    // ── Sortowanie ────────────────────────────────────────────────────────────────────

    public void SetSort(string? key, bool descending)
    {
        SortKey = key;
        SortDescending = descending;
        _sortStamp++;
        RebuildRows();
        if (SearchRows != null)
            SearchRows = OrderResults(SearchRows, key, descending);
    }

    /// <summary> Dzieci węzła w bieżącej kolejności (posortowana kopia jest zapamiętywana w węźle) </summary>
    internal IReadOnlyList<TreeNode> Ordered(TreeNode n)
    {
        var children = n.Children!;
        if (SortKey == null)
            return children;
        if (n.SortedChildren == null || !ReferenceEquals(n.SortedFrom, children) || n.SortStamp != _sortStamp)
        {
            n.SortedChildren = SortSiblings(children, SortKey, SortDescending);
            n.SortedFrom = children;
            n.SortStamp = _sortStamp;
        }
        return n.SortedChildren;
    }

    /// <summary>
    /// Rodzeństwo w kolejności sortowania. Według nazwy, wartości i typu wartości zostają przed kontenerami (jak w pliku);
    /// według rozmiaru wszystko jest razem, żeby od razu było widać, co zajmuje najwięcej miejsca.
    /// </summary>
    internal List<TreeNode> SortSiblings(IReadOnlyList<TreeNode> list, string? key, bool descending)
    {
        var keys = new SortValue[list.Count];
        for (int i = 0; i < list.Count; i++)
            keys[i] = SortKeyOf(list[i], key);
        bool grouped = key != "size";
        var order = new int[list.Count];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;
        Array.Sort(order, (x, y) =>
        {
            var a = list[x];
            var b = list[y];
            if (grouped && a.IsContainer != b.IsContainer)
                return a.IsContainer ? 1 : -1;
            int c = SortValue.Compare(keys[x], keys[y], descending);
            if (c == 0)
                c = NaturalComparer.Instance.Compare(a.Name, b.Name);
            return c != 0 ? c : x.CompareTo(y);
        });
        var result = new List<TreeNode>(list.Count);
        foreach (int i in order)
            result.Add(list[i]);
        return result;
    }

    private SortValue SortKeyOf(TreeNode n, string? key)
    {
        switch (key)
        {
            case "value":
                if (n.IsContainer)
                {
                    var (v, c) = DirectCounts(n.Container!);
                    return SortValue.Of(v + c);
                }
                if (IsSecret(n) || n.Value == null || !ValueFormat.TryRaw(n.Value, out var code, out var bytes))
                    return SortValue.None;
                return SortValue.Of(FrameFields.MatchText(code, bytes.Length > 400 && code == DNVType.String ? bytes[..400] : bytes));
            case "type":
                return SortValue.Of(n.IsContainer ? "Kontener" : ValueFormat.TypeName(CodeOf(n)));
            case "size":
                long size = SizeOf(n);
                return size < 0 ? SortValue.None : SortValue.Of(size);
            default:
                return SortValue.Of(n.Name);
        }
    }

    /// <summary> Wyniki wyszukiwania (płaska lista z rodzicami) ułożone od nowa w kolejności sortowania </summary>
    internal List<TreeNode> OrderResults(List<TreeNode> rows, string? key, bool descending)
    {
        if (rows.Count < 2)
            return rows;
        var kids = new Dictionary<TreeNode, List<TreeNode>>(ReferenceEqualityComparer.Instance as IEqualityComparer<TreeNode>);
        for (int i = 1; i < rows.Count; i++)
        {
            var parent = rows[i].Parent;
            if (parent == null)
                continue;
            if (!kids.TryGetValue(parent, out var list))
                kids[parent] = list = [];
            list.Add(rows[i]);
        }
        var result = new List<TreeNode>(rows.Count);
        void Emit(TreeNode n)
        {
            result.Add(n);
            if (kids.TryGetValue(n, out var list))
                foreach (var child in SortSiblings(list, key, descending))
                    Emit(child);
        }
        Emit(rows[0]);
        return result;
    }

    public void SetExpanded(TreeNode n, bool expanded)
    {
        if (!n.IsContainer || n.Expanded == expanded)
            return;
        n.Expanded = expanded;
        RebuildRows();
    }

    public void ExpandAll(TreeNode n, bool expanded, int maxNodes = 200_000)
    {
        int budget = maxNodes;
        void Walk(TreeNode x)
        {
            if (!x.IsContainer || budget-- <= 0)
                return;
            x.Expanded = expanded;
            if (!expanded)
                return;
            x.Children ??= BuildChildren(x);
            foreach (var c in x.Children)
                Walk(c);
        }
        Walk(n);
        if (!expanded)
            n.Expanded = false;
        RebuildRows();
    }

    /// <summary> Rozwija przodków i zwraca węzeł o podanej ścieżce (main/a/b) </summary>
    public TreeNode? Reveal(string path, bool isValue)
    {
        var parts = path.Split('/');
        var node = RootNode;
        for (int i = 1; i < parts.Length; i++)
        {
            node.Children ??= BuildChildren(node);
            node.Expanded = true;
            bool last = i == parts.Length - 1;
            var next = node.Children.FirstOrDefault(c => c.Name == parts[i] && (!last || c.IsContainer != isValue))
                       ?? node.Children.FirstOrDefault(c => c.Name == parts[i]);
            if (next == null)
                break;
            node = next;
        }
        RebuildRows();
        return node;
    }

    /// <summary> Po zmianie zawartości kontenera: odśwież jego dzieci (zachowując rozwinięcia) i listę wierszy </summary>
    public void RefreshContainer(TreeNode n)
    {
        if (n.IsContainer && n.Children != null)
            n.Children = BuildChildren(n);
        n.Invalidate();
        RebuildRows();
        ComputeSizesInBackground();
    }

    // ── Wartości do wyświetlenia ──────────────────────────────────────────────────────

    public bool IsSecret(TreeNode n) => SecretNames != null && !RevealSecrets && !n.IsContainer && SecretNames.Contains(n.Name.ToLowerInvariant());

    public string DisplayOf(TreeNode n)
    {
        if (n.DisplayCache != null)
            return n.DisplayCache;
        if (n.IsContainer)
        {
            var (v, c) = DirectCounts(n.Container!);
            n.DisplayCache = Summary(v, c);
        }
        else if (IsSecret(n))
            n.DisplayCache = "•••••••• ukryte";
        else if (n.Value != null && ValueFormat.TryRaw(n.Value, out var code, out var bytes))
        {
            n.CodeCache = code;
            n.DataLength = bytes.Length;
            n.DisplayCache = ValueFormat.Display(code, bytes);
        }
        else
            n.DisplayCache = "‹brak›";
        return n.DisplayCache;
    }

    public static string Summary(int values, int containers)
    {
        var sb = new StringBuilder();
        if (containers > 0) sb.Append(Ui.N(containers)).Append(' ').Append(Ui.Plural(containers, "kontener", "kontenery", "kontenerów"));
        if (values > 0) sb.Append(sb.Length > 0 ? ", " : "").Append(Ui.N(values)).Append(' ').Append(Ui.Plural(values, "wartość", "wartości", "wartości"));
        return sb.Length > 0 ? sb.ToString() : "pusty — nie trafi do zapisu";
    }

    public DNVType CodeOf(TreeNode n)
    {
        if (n.DisplayCache == null)
            DisplayOf(n);
        if (n.Value != null && n.DataLength < 0 && ValueFormat.TryRaw(n.Value, out var code, out var bytes))
        {
            n.CodeCache = code;
            n.DataLength = bytes.Length;
        }
        return n.CodeCache;
    }

    public long SizeOf(TreeNode n)
    {
        if (!n.IsContainer)
        {
            CodeOf(n);
            return Math.Max(0, n.DataLength);
        }
        var sizes = _sizes;
        return sizes != null && sizes.TryGetValue(n.Container!, out long s) ? s : -1;
    }

    // ── Rozmiary (jak przy zapisie: indeks + dane) ────────────────────────────────────

    private CancellationTokenSource? _sizesCts;

    public void ComputeSizesInBackground()
    {
        _sizesCts?.Cancel();
        var cts = _sizesCts = new CancellationTokenSource();
        var root = Root;
        Task.Run(() =>
        {
            var sizes = new Dictionary<Container, long>(ReferenceEqualityComparer.Instance as IEqualityComparer<Container>);
            int values = 0, containers = 0;
            long total = Measure(root, sizes, ref values, ref containers, cts.Token);
            if (cts.IsCancellationRequested)
                return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested)
                    return;
                _sizes = sizes;
                TotalSize = total + 4;
                TotalValues = values;
                TotalContainers = containers;
                if (SortKey == "size")
                    SetSort(SortKey, SortDescending); // rozmiary kontenerów dopiero teraz są znane
                SizesComputed?.Invoke();
            });
        });
    }

    internal void ComputeSizesNow()
    {
        var sizes = new Dictionary<Container, long>(ReferenceEqualityComparer.Instance as IEqualityComparer<Container>);
        int values = 0, containers = 0;
        long total = Measure(Root, sizes, ref values, ref containers, CancellationToken.None);
        _sizes = sizes;
        TotalSize = total + 4;
        TotalValues = values;
        TotalContainers = containers;
    }

    private static long Measure(Container c, Dictionary<Container, long> sizes, ref int values, ref int containers, CancellationToken ct)
    {
        Value[] vals;
        Container[] subs;
        lock (c.SyncRoot)
        {
            vals = c.ValuesList.Values.ToArray();
            subs = c.ContainerList.Values.ToArray();
        }
        long size = 0;
        foreach (var v in vals)
        {
            if (v.TryGetContent(out _, out var bytes) && bytes.Length > 0)
            {
                size += v.IndexSize + 1 + bytes.Length;
                values++;
            }
        }
        foreach (var sub in subs)
        {
            if (ct.IsCancellationRequested)
                return 0;
            containers++;
            size += Measure(sub, sizes, ref values, ref containers, ct);
        }
        if (size > 0)
            size += 2 + c.NameByteCount + 2;
        sizes[c] = size;
        return size;
    }

    // ── Wyszukiwanie ──────────────────────────────────────────────────────────────────

    private CancellationTokenSource? _searchCts;

    /// <summary> Czy wynik pochodzi także z warunków kreatora („Where”), a nie tylko z tekstu </summary>
    public bool WhereActive { get; private set; }

    /// <summary> Wyszukiwanie tekstu i/lub warunków kreatora w całym drzewie (w tle). Wynik: pasujące elementy z przodkami. </summary>
    public async Task SearchAsync(string query, CompiledQuery<TreeItem>? where = null, int limit = 200_000)
    {
        _searchCts?.Cancel();
        bool hasWhere = where is { IsEmpty: false };
        if (string.IsNullOrWhiteSpace(query) && !hasWhere)
        {
            ClearSearch();
            return;
        }
        var cts = _searchCts = new CancellationTokenSource();
        var root = RootNode;
        var secrets = RevealSecrets ? null : SecretNames;
        var sizes = _sizes;
        string? sortKey = SortKey;
        bool sortDesc = SortDescending;
        var predicate = hasWhere ? where!.Match : null;
        string q = (query ?? "").Trim();
        var result = await Task.Run(() =>
        {
            var r = Search(root, q, predicate, secrets, sizes, limit, cts.Token);
            if (sortKey != null && !cts.IsCancellationRequested)
                r.rows = OrderResults(r.rows, sortKey, sortDesc);
            return r;
        });
        if (cts.IsCancellationRequested)
            return;
        SearchRows = sortKey == SortKey && sortDesc == SortDescending ? result.rows : OrderResults(result.rows, SortKey, SortDescending);
        SearchQuery = q;
        SearchMatches = result.matches;
        SearchTruncated = result.truncated;
        WhereActive = hasWhere;
    }

    public void ClearSearch()
    {
        _searchCts?.Cancel();
        SearchRows = null;
        SearchQuery = null;
        SearchMatches = 0;
        WhereActive = false;
    }

    private static (List<TreeNode> rows, int matches, bool truncated) Search(TreeNode root, string q, Func<TreeItem, bool>? where,
        HashSet<string>? secrets, Dictionary<Container, long>? sizes, int limit, CancellationToken ct)
    {
        var rows = new List<TreeNode>();
        int matches = 0;
        bool truncated = false;
        Func<Container, long> sizeOf = c => sizes != null && sizes.TryGetValue(c, out long s) ? s : 0;

        // Pusty tekst = sam kreator: tekst nie ogranicza wyników
        bool Hit(string s) => q.Length == 0 || s.Contains(q, StringComparison.OrdinalIgnoreCase);

        // Zwraca true, gdy w poddrzewie coś pasuje (wtedy kontener zostaje w wynikach jako kontekst)
        bool Walk(Container c, string name, TreeNode? parent, int depth, string parentPath)
        {
            if (ct.IsCancellationRequested || truncated)
                return false;
            string path = parentPath.Length == 0 ? name : parentPath + "/" + name;
            KeyValuePair<string, Value>[] values;
            KeyValuePair<string, Container>[] subs;
            lock (c.SyncRoot)
            {
                values = c.ValuesList.ToArray();
                subs = c.ContainerList.ToArray();
            }
            Array.Sort(values, (x, y) => NaturalComparer.Instance.Compare(x.Key, y.Key));
            Array.Sort(subs, (x, y) => NaturalComparer.Instance.Compare(x.Key, y.Key));

            bool selfHit = depth > 0 && Hit(name)
                && (where == null || where(new TreeItem { Name = name, Parent = parentPath, Depth = depth, Container = c, ContainerSize = sizeOf }));
            var self = new TreeNode(parent, c, null, name, depth) { Expanded = true, IsMatch = selfHit };
            int at = rows.Count;
            rows.Add(self);
            bool any = self.IsMatch;
            if (self.IsMatch) matches++;

            foreach (var (vn, v) in values)
            {
                bool secret = secrets != null && secrets.Contains(vn.ToLowerInvariant());
                bool hit = Hit(vn);
                if (!hit && !secret && v.TryGetContent(out var code, out var bytes))
                    hit = Hit(ValueFormat.Display(code, bytes, 400));
                if (hit && where != null)
                    hit = where(new TreeItem { Name = vn, Parent = path, Depth = depth + 1, Value = v, Hidden = secret });
                if (!hit)
                    continue;
                rows.Add(new TreeNode(self, null, v, vn, depth + 1) { IsMatch = true });
                matches++;
                any = true;
                if (matches >= limit) { truncated = true; break; }
            }
            foreach (var (sn, sub) in subs)
                if (Walk(sub, sn, self, depth + 1, path))
                    any = true;

            if (!any)
                rows.RemoveRange(at, rows.Count - at);
            return any;
        }

        Walk(root.Container!, root.Name, null, 0, "");
        return (rows, matches, truncated);
    }
}
