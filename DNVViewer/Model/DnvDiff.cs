using AdvancedDNV;

namespace DNVViewer.Model;

internal enum DiffKind { Added, Removed, Changed }

internal sealed record DiffEntry(DiffKind Kind, string Path, bool IsContainer, string Before, string After);

/// <summary> Różnice między dwoma drzewami DNV (A = przed, B = po). Porównanie po surowych bajtach i kodzie typu. </summary>
internal static class DnvDiff
{
    public static List<DiffEntry> Compare(Container a, Container b, string rootName = "main")
    {
        var result = new List<DiffEntry>();
        Walk(a, b, rootName, result);
        return result;
    }

    private static void Walk(Container a, Container b, string path, List<DiffEntry> result)
    {
        Dictionary<string, Value> av, bv;
        Dictionary<string, Container> ac, bc;
        lock (a.SyncRoot) { av = new(a.ValuesList); ac = new(a.ContainerList); }
        lock (b.SyncRoot) { bv = new(b.ValuesList); bc = new(b.ContainerList); }

        foreach (string name in av.Keys.Union(bv.Keys).Order(NaturalComparer.Instance))
        {
            bool inA = av.TryGetValue(name, out var x) && x.TryGetContent(out _, out var xb) && xb.Length > 0;
            bool inB = bv.TryGetValue(name, out var y) && y.TryGetContent(out _, out var yb) && yb.Length > 0;
            string p = path + "/" + name;
            if (inA && !inB)
                result.Add(new(DiffKind.Removed, p, false, Show(x!), ""));
            else if (!inA && inB)
                result.Add(new(DiffKind.Added, p, false, "", Show(y!)));
            else if (inA && inB)
            {
                x!.TryGetContent(out var xc, out var xs);
                y!.TryGetContent(out var yc, out var ys);
                if (xc != yc || !xs.SequenceEqual(ys))
                    result.Add(new(DiffKind.Changed, p, false, Show(x), Show(y)));
            }
        }

        foreach (string name in ac.Keys.Union(bc.Keys).Order(NaturalComparer.Instance))
        {
            string p = path + "/" + name;
            bool inA = ac.TryGetValue(name, out var x) && !IsEmpty(x);
            bool inB = bc.TryGetValue(name, out var y) && !IsEmpty(y);
            if (inA && !inB)
                result.Add(new(DiffKind.Removed, p, true, CountText(x!), ""));
            else if (!inA && inB)
                result.Add(new(DiffKind.Added, p, true, "", CountText(y!)));
            else if (inA && inB)
                Walk(x!, y!, p, result);
        }
    }

    private static bool IsEmpty(Container c)
    {
        lock (c.SyncRoot)
            return c.ValuesList.Count == 0 && c.ContainerList.Values.All(IsEmpty);
    }

    private static string Show(Value v) =>
        v.TryGetContent(out var code, out var bytes) ? ValueFormat.TypeName(code) + "  " + ValueFormat.Display(code, bytes, 160) : "";

    private static string CountText(Container c)
    {
        var (v, n) = TreeDocument.DirectCounts(c);
        return "kontener · " + TreeDocument.Summary(v, n);
    }
}
