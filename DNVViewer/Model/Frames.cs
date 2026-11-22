using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using AdvancedDNV;
using DNVViewer.Core;

namespace DNVViewer.Model;

/// <summary> Ramka odebrana od debugowanego programu: dane z wywołania SendToViewer + bajty samej ramki </summary>
internal sealed class FrameRecord
{
    public long Seq;
    public DateTime TimeUtc;
    public int Pid;
    public string Process = "";
    public int Thread;
    public string Label = "";
    public string Channel = "";
    public DNVLevel Level;
    public string Member = "";
    public string File = "";
    public int Line;
    public long SenderDropped;
    public byte[] Payload = [];

    public bool Matched;
    public int FilterVersion = -1;
    internal string? SummaryCache;

    public int Size => Payload.Length;
    public string SourceKey => Process + "|" + Pid.ToString(CultureInfo.InvariantCulture);
    public string CallSite => (File.Length > 0 ? System.IO.Path.GetFileName(File) : "?") + ":" + Line.ToString(CultureInfo.InvariantCulture);
    public DateTime LocalTime => TimeUtc.ToLocalTime();

    /// <summary> Nowa kopia ramki (konstruktor DNVFrame odszyfrowuje bufor w miejscu, więc oryginał zostaje nietknięty) </summary>
    public DNVFrame? TryParse()
    {
        try { return new DNVFrame((byte[])Payload.Clone()); }
        catch { return null; }
    }

    public static FrameRecord FromEnvelope(byte[] message)
    {
        var env = new DNVFrame(message).main;
        return new FrameRecord
        {
            Label = Str(env, ViewerLink.KeyLabel),
            Channel = Str(env, ViewerLink.KeyChannel),
            Level = (DNVLevel)Num(env, ViewerLink.KeyLevel),
            Member = Str(env, ViewerLink.KeyMember),
            File = Str(env, ViewerLink.KeyFile),
            Line = (int)Num(env, ViewerLink.KeyLine),
            Pid = (int)Num(env, ViewerLink.KeyPid),
            Process = Str(env, ViewerLink.KeyProcess),
            Thread = (int)Num(env, ViewerLink.KeyThread),
            TimeUtc = env.ValuesList.TryGetValue(ViewerLink.KeyTime, out var t) ? DateTime.SpecifyKind(t.Get<DateTime>(), DateTimeKind.Utc) : DateTime.UtcNow,
            SenderDropped = Num(env, ViewerLink.KeyDropped),
            Payload = env.ValuesList.TryGetValue(ViewerLink.KeyPayload, out var p) ? p.Get<byte[]>() ?? [] : [],
        };
    }

    public byte[] ToEnvelope() => ViewerLink.BuildEnvelope(Payload, Label, Channel, Level, Member, File, Line, Pid, Process, Thread, TimeUtc, SenderDropped);

    private static string Str(Container c, string key) => c.ValuesList.TryGetValue(key, out var v) ? v.Get<string>() ?? "" : "";
    private static long Num(Container c, string key) => c.ValuesList.TryGetValue(key, out var v) ? v.Get<long>() : 0;

    public static string LevelText(DNVLevel l) => l switch { DNVLevel.Error => "błąd", DNVLevel.Warning => "ostrzeżenie", _ => "informacja" };
}

/// <summary> Wartości z ramki po ścieżkach (bez "main/") — nic tu nie zakłada konkretnego układu ramek </summary>
internal static class FrameFields
{
    public delegate void Visitor(string path, string name, DNVType code, ReadOnlySpan<byte> bytes);

    public static void Walk(Container c, string prefix, Visitor visit)
    {
        KeyValuePair<string, Value>[] values;
        KeyValuePair<string, Container>[] subs;
        lock (c.SyncRoot)
        {
            values = c.ValuesList.ToArray();
            subs = c.ContainerList.ToArray();
        }
        foreach (var (name, v) in values)
            if (v.TryGetContent(out var code, out var bytes))
                visit(prefix.Length == 0 ? name : prefix + "/" + name, name, code, bytes);
        foreach (var (name, sub) in subs)
            Walk(sub, prefix.Length == 0 ? name : prefix + "/" + name, visit);
    }

    public static bool PathMatches(string path, string key) =>
        path.Equals(key, StringComparison.OrdinalIgnoreCase) ||
        (path.Length > key.Length && path[^(key.Length + 1)] == '/' && path.EndsWith(key, StringComparison.OrdinalIgnoreCase));

    public static string MatchText(DNVType code, ReadOnlySpan<byte> bytes) =>
        code == DNVType.String ? Encoding.UTF8.GetString(bytes) : ValueFormat.Display(code, bytes, 400);

    /// <summary> Wartość pod dokładną ścieżką (np. control/com) do kolumny listy </summary>
    public static string ValueAt(DNVFrame frame, string path, HashSet<string>? secrets)
    {
        var parts = path.Split('/');
        Container c = frame.main;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            lock (c.SyncRoot)
                if (!c.ContainerList.TryGetValue(parts[i], out c!))
                    return "—";
        }
        Value? v;
        lock (c.SyncRoot)
            c.ValuesList.TryGetValue(parts[^1], out v);
        if (v == null || !v.TryGetContent(out var code, out var bytes))
            return "—";
        if (secrets != null && secrets.Contains(parts[^1].ToLowerInvariant()))
            return "••••••";
        return code == DNVType.String ? ValueFormat.Escape(Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, 400)])) : ValueFormat.Display(code, bytes, 120);
    }

    public static string Summary(DNVFrame frame)
    {
        var main = frame.main;
        string[] tops;
        lock (main.SyncRoot)
            tops = main.ContainerList.Keys.Order(NaturalComparer.Instance).ToArray();
        int values = 0, containers = 0;
        Walk(main, "", (_, _, _, _) => values++);
        CountContainers(main, ref containers);
        string head = tops.Length > 0 ? string.Join(", ", tops.Take(4)) + (tops.Length > 4 ? ", …" : "") + " · " : "";
        return head + values + " " + Ui.Plural(values, "wartość", "wartości", "wartości");
    }

    private static void CountContainers(Container c, ref int n)
    {
        lock (c.SyncRoot)
            foreach (var sub in c.ContainerList.Values)
            {
                n++;
                CountContainers(sub, ref n);
            }
    }
}

/// <summary>
/// Filtr ramek. Składnia: słowa rozdzielone spacją muszą pasować wszystkie; „-” na początku odwraca warunek;
/// cudzysłów łączy słowa. Warunki: tekst, ścieżka=wartość (dokładnie), ścieżka~tekst (zawiera), ścieżka (ma klucz), app:, kanał:, poziom:, etykieta:, &gt;8kb, &lt;500b, #123.
/// </summary>
internal sealed class FrameFilter
{
    private static int _versions;
    public static readonly FrameFilter Empty = new("", false, new HashSet<string>());

    private readonly List<(bool Negate, Func<FrameRecord, Lazy<DNVFrame?>, bool> Test)> _preds = [];

    public string Text { get; }
    public bool ErrorsOnly { get; }
    public IReadOnlySet<string> HiddenSources { get; }
    public int Version { get; } = Interlocked.Increment(ref _versions);
    public bool NeedsPayload { get; private set; }
    public bool IsEmpty => _preds.Count == 0 && !ErrorsOnly && HiddenSources.Count == 0;
    /// <summary> Warunki z kreatora (null = brak); działają razem z filtrem tekstowym </summary>
    public CompiledQuery<(FrameRecord R, Lazy<DNVFrame?> F)>? Advanced { get; }

    public FrameFilter(string text, bool errorsOnly, IReadOnlySet<string> hiddenSources, QueryNode? advanced = null)
    {
        Text = text;
        ErrorsOnly = errorsOnly;
        HiddenSources = hiddenSources;
        foreach (string raw in Tokenize(text))
        {
            bool negate = raw.Length > 1 && raw[0] == '-';
            string token = negate ? raw[1..] : raw;
            var test = Compile(token, out bool payload);
            if (test == null)
                continue;
            NeedsPayload |= payload;
            _preds.Add((negate, test));
        }
        if (advanced != null)
        {
            Advanced = FrameQuery.Compile(advanced);
            if (!Advanced.IsEmpty)
            {
                var match = Advanced.Match;
                NeedsPayload |= Advanced.NeedsPayload;
                _preds.Add((false, (r, f) => match((r, f))));
            }
        }
    }

    public bool Match(FrameRecord r)
    {
        if (HiddenSources.Count > 0 && HiddenSources.Contains(r.SourceKey))
            return false;
        if (ErrorsOnly && r.Level != DNVLevel.Error)
            return false;
        if (_preds.Count == 0)
            return true;
        var frame = new Lazy<DNVFrame?>(r.TryParse, LazyThreadSafetyMode.None);
        foreach (var (negate, test) in _preds)
            if (test(r, frame) == negate)
                return false;
        return true;
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (char ch in text)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0)
            yield return sb.ToString();
    }

    private static Func<FrameRecord, Lazy<DNVFrame?>, bool>? Compile(string token, out bool needsPayload)
    {
        needsPayload = false;
        string t = token.ToLowerInvariant();

        if (Prefix(t, out string? v, "app:", "program:", "proces:"))
            return (r, _) => r.Process.Contains(v!, StringComparison.OrdinalIgnoreCase);
        if (Prefix(t, out v, "kanał:", "kanal:", "channel:"))
            return (r, _) => r.Channel.Contains(v!, StringComparison.OrdinalIgnoreCase);
        if (Prefix(t, out v, "etykieta:", "label:"))
            return (r, _) => r.Label.Contains(v!, StringComparison.OrdinalIgnoreCase);
        if (Prefix(t, out v, "poziom:", "level:"))
        {
            DNVLevel? level = v switch
            {
                "błąd" or "blad" or "error" => DNVLevel.Error,
                "ostrzeżenie" or "ostrzezenie" or "warning" => DNVLevel.Warning,
                "info" or "informacja" => DNVLevel.Info,
                _ => null,
            };
            return level == null ? null : (r, _) => r.Level == level;
        }
        if (t.Length > 1 && (t[0] == '>' || t[0] == '<'))
        {
            string num = t[1..];
            double mult = 1;
            if (num.EndsWith("kb")) { mult = 1024; num = num[..^2]; }
            else if (num.EndsWith("mb")) { mult = 1048576; num = num[..^2]; }
            else if (num.EndsWith('b')) num = num[..^1];
            if (!double.TryParse(num.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                return null;
            double limit = n * mult;
            return t[0] == '>' ? (r, _) => r.Size > limit : (r, _) => r.Size < limit;
        }
        if (t.Length > 1 && t[0] == '#' && long.TryParse(t[1..], out long seq))
            return (r, _) => r.Seq == seq;

        // ścieżka=wartość — dokładnie (identyfikatory: task7 nie łapie task70); ścieżka~tekst — zawiera
        int op = token.IndexOfAny(['=', '~']);
        if (op > 0)
        {
            needsPayload = true;
            bool contains = token[op] == '~';
            string key = token[..op].Trim('/');
            string value = token[(op + 1)..];
            return (_, frame) =>
            {
                var f = frame.Value;
                if (f == null)
                    return false;
                bool found = false;
                FrameFields.Walk(f.main, "", (path, _, code, bytes) =>
                {
                    if (found || !FrameFields.PathMatches(path, key))
                        return;
                    string text = FrameFields.MatchText(code, bytes);
                    found = contains ? text.Contains(value, StringComparison.OrdinalIgnoreCase) : text.Equals(value, StringComparison.OrdinalIgnoreCase);
                });
                return found;
            };
        }
        if (token.Contains('/'))
        {
            needsPayload = true;
            string key = token.Trim('/');
            return (_, frame) =>
            {
                var f = frame.Value;
                if (f == null)
                    return false;
                bool found = false;
                FrameFields.Walk(f.main, "", (path, _, _, _) => found |= FrameFields.PathMatches(path, key) || path.StartsWith(key + "/", StringComparison.OrdinalIgnoreCase));
                return found;
            };
        }

        return (r, _) => r.Label.Contains(token, StringComparison.OrdinalIgnoreCase)
                      || r.Channel.Contains(token, StringComparison.OrdinalIgnoreCase)
                      || r.Process.Contains(token, StringComparison.OrdinalIgnoreCase)
                      || r.Member.Contains(token, StringComparison.OrdinalIgnoreCase)
                      || r.CallSite.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Prefix(string t, out string? value, params string[] prefixes)
    {
        foreach (string p in prefixes)
            if (t.StartsWith(p, StringComparison.Ordinal) && t.Length > p.Length)
            {
                value = t[p.Length..];
                return true;
            }
        value = null;
        return false;
    }
}

/// <summary>
/// Odebrane ramki. Wątki odbierające tylko wkładają ramki do kolejki (filtr liczą od razu u siebie), a wątek interfejsu
/// zabiera je paczkami raz na klatkę — dzięki temu tysiące ramek na sekundę nie blokują okna.
/// </summary>
internal sealed class FrameStore
{
    public sealed class Source
    {
        public required string Key { get; init; }
        public required string Process { get; init; }
        public required int Pid { get; init; }
        public long Count;
        public long Dropped;
    }

    public struct Bucket
    {
        public int All;
        public int Matched;
    }

    private readonly ConcurrentQueue<FrameRecord> _incoming = new();
    private readonly Lock _gate = new();
    private long _seq;

    public List<FrameRecord> All { get; } = [];
    public List<FrameRecord> Visible { get; private set; } = [];
    public List<Source> Sources { get; } = [];
    private readonly Dictionary<string, Source> _sources = new();
    public Dictionary<long, Bucket> Buckets { get; } = new();
    public long FirstSecond = long.MaxValue, LastSecond = long.MinValue;

    public FrameFilter Filter { get; private set; } = FrameFilter.Empty;
    public long TotalBytes { get; private set; }
    public long Evicted { get; private set; }
    public long Received => _seq;
    public int MemoryLimitMb { get; set; } = 1024;
    public bool IsFiltering { get; private set; }

    public event Action? SourcesChanged;

    /// <summary> Dowolny wątek </summary>
    public void Enqueue(FrameRecord r)
    {
        var filter = Filter;
        r.Matched = filter.Match(r);
        r.FilterVersion = filter.Version;
        lock (_gate)
        {
            r.Seq = ++_seq;
            _incoming.Enqueue(r);
        }
    }

    public int Pending => _incoming.Count;

    /// <summary> Wątek interfejsu: zabiera do <paramref name="max"/> ramek z kolejki </summary>
    public int Drain(int max = 200_000)
    {
        int n = 0;
        bool newSource = false;
        var filter = Filter;
        while (n < max && _incoming.TryDequeue(out var r))
        {
            n++;
            if (!_sources.TryGetValue(r.SourceKey, out var source))
            {
                source = new Source { Key = r.SourceKey, Process = r.Process, Pid = r.Pid };
                _sources[r.SourceKey] = source;
                Sources.Add(source);
                newSource = true;
            }
            source.Count++;
            if (r.SenderDropped > source.Dropped)
                source.Dropped = r.SenderDropped;

            if (r.FilterVersion != filter.Version)
            {
                r.Matched = filter.Match(r);
                r.FilterVersion = filter.Version;
            }

            All.Add(r);
            TotalBytes += r.Size;
            long second = r.TimeUtc.Ticks / TimeSpan.TicksPerSecond;
            var bucket = Buckets.GetValueOrDefault(second);
            bucket.All++;
            if (r.Matched)
            {
                Visible.Add(r);
                bucket.Matched++;
            }
            Buckets[second] = bucket;
            if (second < FirstSecond) FirstSecond = second;
            if (second > LastSecond) LastSecond = second;
        }

        if (TotalBytes > MemoryLimitMb * 1048576L)
            Evict((long)(MemoryLimitMb * 1048576L * 0.85));
        if (newSource)
            SourcesChanged?.Invoke();
        return n;
    }

    private void Evict(long target)
    {
        int k = 0;
        long bytes = TotalBytes;
        while (k < All.Count && bytes > target)
            bytes -= All[k++].Size;
        if (k == 0)
            return;
        long lastSeq = All[k - 1].Seq;
        All.RemoveRange(0, k);
        TotalBytes = bytes;
        Evicted += k;
        int v = 0;
        while (v < Visible.Count && Visible[v].Seq <= lastSeq)
            v++;
        Visible.RemoveRange(0, v);
    }

    /// <summary> Nowy filtr: przeliczenie całej historii w tle (równolegle), potem podmiana listy widocznych ramek </summary>
    public async Task ApplyFilterAsync(FrameFilter filter)
    {
        Filter = filter;
        IsFiltering = true;
        var snapshot = All.ToArray();
        bool[] matched = await Task.Run(() =>
        {
            var m = new bool[snapshot.Length];
            if (filter.IsEmpty)
                Array.Fill(m, true);
            else
                Parallel.For(0, snapshot.Length, i => m[i] = filter.Match(snapshot[i]));
            return m;
        });
        if (Filter != filter)
            return; // w międzyczasie przyszedł nowszy filtr

        long firstAlive = All.Count > 0 ? All[0].Seq : long.MaxValue;
        long lastSnap = snapshot.Length > 0 ? snapshot[^1].Seq : 0;
        var visible = new List<FrameRecord>(snapshot.Length);
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Matched = matched[i];
            snapshot[i].FilterVersion = filter.Version;
            if (matched[i] && snapshot[i].Seq >= firstAlive)
                visible.Add(snapshot[i]);
        }
        foreach (var r in All)
        {
            if (r.Seq <= lastSnap)
                continue;
            if (r.FilterVersion != filter.Version)
            {
                r.Matched = filter.Match(r);
                r.FilterVersion = filter.Version;
            }
            if (r.Matched)
                visible.Add(r);
        }
        Visible = visible;

        foreach (long key in Buckets.Keys.ToArray())
        {
            var b = Buckets[key];
            b.Matched = 0;
            Buckets[key] = b;
        }
        foreach (var r in visible)
        {
            long second = r.TimeUtc.Ticks / TimeSpan.TicksPerSecond;
            var b = Buckets.GetValueOrDefault(second);
            b.Matched++;
            Buckets[second] = b;
        }
        IsFiltering = false;
    }

    public void Clear()
    {
        while (_incoming.TryDequeue(out _)) { }
        All.Clear();
        Visible = [];
        Buckets.Clear();
        FirstSecond = long.MaxValue;
        LastSecond = long.MinValue;
        TotalBytes = 0;
        Evicted = 0;
        foreach (var s in Sources)
            s.Count = 0;
    }
}

/// <summary> Serwer nazwanego potoku: przyjmuje wielu nadawców naraz, każdy w osobnym zadaniu </summary>
internal sealed class ViewerServer : IDisposable
{
    private readonly FrameStore _store;
    private CancellationTokenSource? _cts;
    private int _clients;

    public ViewerServer(FrameStore store) => _store = store;

    public bool IsRunning => _cts != null;
    public int Clients => Volatile.Read(ref _clients);
    public string? LastError { get; private set; }
    public string PipeName => ViewerLink.PipeName;

    public void Start()
    {
        if (_cts != null)
            return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => AcceptLoop(ct));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    public void Dispose() => Stop();

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(ViewerLink.PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1 << 20, 0);
            }
            catch (Exception e)
            {
                LastError = e.Message;
                await Task.Delay(1000, ct).ContinueWith(_ => { });
                continue;
            }
            try
            {
                await server.WaitForConnectionAsync(ct);
                LastError = null;
            }
            catch
            {
                await server.DisposeAsync();
                if (ct.IsCancellationRequested)
                    return;
                await Task.Delay(500).ContinueWith(_ => { });
                continue;
            }
            _ = Task.Run(() => ReadLoop(server, ct));
        }
    }

    private async Task ReadLoop(NamedPipeServerStream pipe, CancellationToken ct)
    {
        Interlocked.Increment(ref _clients);
        var header = new byte[4];
        try
        {
            using var reg = ct.Register(() => pipe.Dispose());
            while (!ct.IsCancellationRequested)
            {
                await pipe.ReadExactlyAsync(header, ct);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > ViewerLink.MaxMessageBytes)
                    break; // zły nagłówek — rozłączamy, nadawca połączy się od nowa
                var message = new byte[length];
                await pipe.ReadExactlyAsync(message, ct);
                try { _store.Enqueue(FrameRecord.FromEnvelope(message)); }
                catch { /* pojedyncza zepsuta koperta nie zrywa połączenia */ }
            }
        }
        catch { /* nadawca zakończył działanie */ }
        finally
        {
            Interlocked.Decrement(ref _clients);
            await pipe.DisposeAsync();
        }
    }
}

/// <summary> Plik sesji: "DNVSESSION" + wersja + kolejne koperty [4B długość][koperta] — takie same jak w potoku </summary>
internal static class SessionFile
{
    private static readonly byte[] Magic = "DNVSESSION"u8.ToArray();

    public static void Save(string path, IReadOnlyList<FrameRecord> frames)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        fs.Write(Magic);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, 1);
        fs.Write(buf);
        foreach (var f in frames)
        {
            byte[] env = f.ToEnvelope();
            BinaryPrimitives.WriteInt32LittleEndian(buf, env.Length);
            fs.Write(buf);
            fs.Write(env);
        }
    }

    public static List<FrameRecord> Load(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var magic = new byte[Magic.Length];
        fs.ReadExactly(magic);
        if (!magic.AsSpan().SequenceEqual(Magic))
            throw new FormatException("To nie jest plik sesji DNV Viewer.");
        var buf = new byte[4];
        fs.ReadExactly(buf);
        var list = new List<FrameRecord>();
        while (fs.Read(buf, 0, 4) == 4)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(buf);
            if (len <= 0 || len > ViewerLink.MaxMessageBytes)
                throw new FormatException("Uszkodzony plik sesji.");
            var env = new byte[len];
            fs.ReadExactly(env);
            list.Add(FrameRecord.FromEnvelope(env));
        }
        return list;
    }
}
