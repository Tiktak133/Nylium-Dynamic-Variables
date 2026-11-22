using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AdvancedDNV;
using Avalonia.Threading;

namespace DNVViewer.Model;

internal enum OpenStatus { Ok, NeedPassword, WrongPassword, Damaged, NotFound, Failed }

internal sealed record OpenResult(OpenStatus Status, FileDocument? Document, string Message, Exception? Error = null);

internal enum ChangeKind { Added, Removed, Modified, Renamed }

/// <summary> Wpis dziennika niezapisanych zmian (z operacją cofnięcia) </summary>
internal sealed class JournalEntry
{
    public required ChangeKind Kind { get; init; }
    public required string Path { get; init; }
    public required string Detail { get; init; }
    public required Action Undo { get; init; }
    public string KindText => Kind switch
    {
        ChangeKind.Added => "Dodano",
        ChangeKind.Removed => "Usunięto",
        ChangeKind.Renamed => "Nazwa",
        _ => "Wartość",
    };
}

/// <summary> Kopia kontenera do cofania usunięć, zmian nazw i duplikowania (surowe bajty, bez dekodowania) </summary>
internal sealed class ContainerSnapshot
{
    public required string Name { get; init; }
    public required List<(string Name, DNVType Code, byte[] Data)> Values { get; init; }
    public required List<ContainerSnapshot> Children { get; init; }

    public static ContainerSnapshot Take(Container c, string? name = null)
    {
        lock (c.SyncRoot)
        {
            var values = new List<(string, DNVType, byte[])>(c.ValuesList.Count);
            foreach (var (n, v) in c.ValuesList)
                if (v.TryGetContent(out var code, out var bytes))
                    values.Add((n, code, bytes.ToArray()));
            return new ContainerSnapshot
            {
                Name = name ?? c.ContainerName,
                Values = values,
                Children = c.ContainerList.Values.Select(x => Take(x)).ToList(),
            };
        }
    }

    public void RestoreInto(Container target)
    {
        foreach (var (n, code, data) in Values)
            FileDocument.LoadRaw(target, n, code, data);
        foreach (var child in Children)
            child.RestoreInto(target[child.Name]);
    }
}

/// <summary>
/// Otwarty plik .dnv. Zmiany trafiają od razu do drzewa w pamięci (autozapis wyłączony), a na dysk — dopiero po Zapisz.
/// Każda zmiana ma wpis w dzienniku z operacją odwrotną, więc da się ją cofnąć albo odrzucić wszystkie naraz.
/// </summary>
internal sealed class FileDocument : TreeDocument, IDisposable
{
    public string FilePath { get; }
    public string Password { get; }
    public DNV Dnv { get; }
    public bool ReadOnly { get; }
    public string? ReadOnlyReason { get; }
    public bool OldFormat { get; }
    public bool Encrypted { get; }
    public long FileSize { get; private set; }
    public TimeSpan LoadTime { get; }
    public DateTime LastWriteUtc { get; private set; }
    public DateTime? SavedAt { get; private set; }

    public List<JournalEntry> Journal { get; } = [];
    public bool IsDirty => Journal.Count > 0;
    public event Action? Changed;
    public event Action? ExternalChange;

    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _watchDebounce;
    private DateTime _ignoreWatcherUntil;

    private FileDocument(string path, string password, DNV dnv, bool readOnly, string? reason, bool oldFormat, TimeSpan loadTime)
    {
        FilePath = path;
        Password = password;
        Dnv = dnv;
        ReadOnly = readOnly;
        ReadOnlyReason = reason;
        OldFormat = oldFormat;
        LoadTime = loadTime;
        IsEditable = !readOnly;
        Title = System.IO.Path.GetFileName(path);
        Encrypted = dnv.Meta.isEncrypted;
        RootExpression = "dnv.main";
        var info = new FileInfo(path);
        FileSize = info.Exists ? info.Length : 0;
        LastWriteUtc = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
        SetRoot(dnv.main);
    }

    // ── Otwieranie ────────────────────────────────────────────────────────────────────

    public static Task<OpenResult> OpenAsync(string path, string? password, bool forceReadOnly) => Task.Run(() => Open(path, password, forceReadOnly));

    private static OpenResult Open(string path, string? password, bool forceReadOnly)
    {
        var sw = Stopwatch.StartNew();
        path = System.IO.Path.GetFullPath(path);
        if (!File.Exists(path))
            return new(OpenStatus.NotFound, null, "Plik nie istnieje.");

        bool oldFormat = IsOldFormat(path);
        string? reason = forceReadOnly ? "Otwarto na Twoje żądanie w trybie tylko do odczytu." : CheckWriteAccess(path);
        if (oldFormat && reason == null)
            reason = "Plik ma format sprzed AdvancedDNV — zapis zamieniłby go na nowy format, więc edycja jest wyłączona.";
        if (path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) && reason == null)
            reason = "To kopia zapasowa (.bak) — żeby jej przypadkiem nie nadpisać, otwiera się tylko do odczytu.";

        var dnv = new DNV(path, password ?? string.Empty, -1); // -1: bez autozapisu — zapis tylko na polecenie
        try
        {
            dnv.Open();
        }
        catch (CryptographicException e)
        {
            return string.IsNullOrEmpty(password)
                ? new(OpenStatus.NeedPassword, null, "Plik jest zaszyfrowany.")
                : new(OpenStatus.WrongPassword, null, "Złe hasło albo uszkodzony plik. Biblioteka nie odróżnia tych dwóch przypadków.", e);
        }
        catch (FormatException e)
        {
            return new(OpenStatus.Damaged, null, "Uszkodzona struktura danych: " + e.Message, e);
        }
        catch (IOException e)
        {
            return new(OpenStatus.Failed, null, "Nie da się odczytać pliku: " + e.Message, e);
        }
        catch (UnauthorizedAccessException e)
        {
            return new(OpenStatus.Failed, null, "Brak uprawnień do odczytu pliku.", e);
        }
        catch (Exception e) when (e.Message == "Password is required")
        {
            return new(OpenStatus.NeedPassword, null, "Plik jest zaszyfrowany.");
        }
        catch (Exception e)
        {
            return new(OpenStatus.Failed, null, e.Message, e);
        }

        var doc = new FileDocument(path, password ?? string.Empty, dnv, reason != null, reason, oldFormat, sw.Elapsed);
        doc.ComputeSizesNow();
        return new(OpenStatus.Ok, doc, "");
    }

    private static bool IsOldFormat(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> sig = stackalloc byte[16];
            return fs.Read(sig) < 16 || Encoding.ASCII.GetString(sig) != "DNVFile_byNylium";
        }
        catch
        {
            return false;
        }
    }

    /// <summary> null = pełny dostęp; inaczej powód trybu tylko do odczytu </summary>
    private static string? CheckWriteAccess(string path)
    {
        try
        {
            if (new FileInfo(path).IsReadOnly)
                return "Plik ma w systemie atrybut „Tylko do odczytu”.";
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { }

            // Zapis biblioteki idzie przez plik tymczasowy obok i podmianę — folder też musi być zapisywalny
            string probe = path + ".dnvviewer-probe";
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "Brak uprawnień do zapisu w tym folderze.";
        }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33)
        {
            return "Plik jest otwarty do zapisu przez inny program.";
        }
        catch (IOException e)
        {
            return "Nie da się otworzyć do zapisu: " + e.Message;
        }
    }

    // ── Obserwowanie pliku na dysku ───────────────────────────────────────────────────

    public void StartWatching()
    {
        try
        {
            _watcher = new FileSystemWatcher(System.IO.Path.GetDirectoryName(FilePath)!, System.IO.Path.GetFileName(FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => Dispatcher.UIThread.Post(QueueCheck);
            _watcher.Created += (_, _) => Dispatcher.UIThread.Post(QueueCheck);
            _watcher.Renamed += (_, _) => Dispatcher.UIThread.Post(QueueCheck);
        }
        catch
        {
            _watcher = null; // np. udział sieciowy bez powiadomień — po prostu nie obserwujemy
        }
    }

    private void QueueCheck()
    {
        _watchDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) =>
        {
            _watchDebounce!.Stop();
            if (DateTime.UtcNow < _ignoreWatcherUntil)
                return;
            try
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.LastWriteTimeUtc != LastWriteUtc)
                    ExternalChange?.Invoke();
            }
            catch { }
        });
        _watchDebounce.Stop();
        _watchDebounce.Start();
    }

    /// <summary> Użytkownik zignorował zmianę na dysku — nie pokazuj jej ponownie, dopóki plik znów się nie zmieni </summary>
    public void AcknowledgeDiskVersion()
    {
        try { LastWriteUtc = new FileInfo(FilePath).LastWriteTimeUtc; } catch { }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watchDebounce?.Stop();
        Dnv.Close();
    }

    // ── Zapis ─────────────────────────────────────────────────────────────────────────

    public void Save()
    {
        SaveToDisk();
        MarkSaved();
    }

    /// <summary> Zapis na dysk — można wołać z wątku w tle (drzewo w tym czasie się nie zmienia, bo widok jest zablokowany) </summary>
    public void SaveToDisk()
    {
        if (ReadOnly)
            throw new InvalidOperationException("Plik otwarto tylko do odczytu.");
        _ignoreWatcherUntil = DateTime.UtcNow.AddSeconds(3);
        Dnv.Save();
    }

    /// <summary> Po udanym zapisie (wątek interfejsu): wyczyść dziennik zmian i zapamiętaj stan pliku na dysku </summary>
    public void MarkSaved()
    {
        _ignoreWatcherUntil = DateTime.UtcNow.AddSeconds(2);
        var info = new FileInfo(FilePath);
        FileSize = info.Length;
        LastWriteUtc = info.LastWriteTimeUtc;
        SavedAt = DateTime.Now;
        Journal.Clear();
        ChangedPaths.Clear();
        Changed?.Invoke();
    }

    /// <summary> Zapis całej zawartości do nowego pliku (z tym samym hasłem) — działa też w trybie tylko do odczytu </summary>
    public void SaveCopyAs(string target)
    {
        if (File.Exists(target))
            File.Delete(target);
        var copy = new DNV(target, Password, -1);
        copy.Open();
        ContainerSnapshot.Take(Root).RestoreInto(copy.main);
        copy.SaveAndClose();
    }

    // ── Edycja ────────────────────────────────────────────────────────────────────────

    /// <summary> Ustawienie surowej zawartości (dokładnie ten sam kod typu i bajty) — do cofania zmian </summary>
    internal static void LoadRaw(Container parent, string name, DNVType code, byte[] data)
    {
        var v = parent.Value(name);
        lock (parent.SyncRoot)
            v.Load(code, data, 0, data.Length);
        parent.OnValueUpdated();
    }

    public static string? NameError(string name, Container parent, bool container, string? except = null)
    {
        if (string.IsNullOrEmpty(name))
            return "Podaj nazwę.";
        if (name.AsSpan().IndexOfAny("@#$%*;\"?") >= 0)
            return "Nazwa nie może zawierać znaków @ # $ % * ; \" ?";
        if (Encoding.UTF8.GetByteCount(name) >= 32768)
            return "Nazwa jest za długa.";
        if (name == except)
            return null;
        lock (parent.SyncRoot)
        {
            if (container ? parent.ContainerList.ContainsKey(name) : parent.ValuesList.ContainsKey(name))
                return (container ? "Kontener" : "Wartość") + " o tej nazwie już tu jest.";
        }
        return null;
    }

    private void Record(ChangeKind kind, string path, string detail, Action undo)
    {
        Journal.Add(new JournalEntry { Kind = kind, Path = path, Detail = detail, Undo = undo });
        ChangedPaths.Add(path);
        Changed?.Invoke();
    }

    private static TreeNode ContainerNodeOf(TreeNode n) => n.IsContainer ? n : n.Parent!;

    public void SetValue(TreeNode node, object value)
    {
        var parent = node.Parent!.Container!;
        string name = node.Name, path = node.Path;
        bool had = node.Value!.TryGetContent(out var oldCode, out var oldBytes);
        byte[] old = oldBytes.ToArray();
        string before = had ? ValueFormat.Display(oldCode, old) : "‹brak›";

        node.Value.Set(value);
        node.Invalidate();
        var parentNode = node.Parent;
        string after = node.Value.TryGetContent(out var c2, out var b2) ? ValueFormat.Display(c2, b2) : "‹brak›";

        Record(ChangeKind.Modified, path, before + "  →  " + after, () =>
        {
            if (had) LoadRaw(parent, name, oldCode, old);
            else parent.Value(name).Drop();
            RefreshContainer(FindNode(parentNode));
        });
        ComputeSizesInBackground();
    }

    public TreeNode AddValue(TreeNode at, string name, object value)
    {
        var parentNode = ContainerNodeOf(at);
        var parent = parentNode.Container!;
        parent.Value(name).Set(value);
        parentNode.Expanded = true;
        RefreshContainer(parentNode);
        string path = parentNode.Path + "/" + name;
        var v = parent.ValuesList.GetValueOrDefault(name);
        string shown = v != null && v.TryGetContent(out var code, out var bytes) ? ValueFormat.TypeName(code) + " = " + ValueFormat.Display(code, bytes) : "pusta — nie trafi do zapisu";
        Record(ChangeKind.Added, path, shown, () =>
        {
            parent.ValuesList.GetValueOrDefault(name)?.Drop();
            RefreshContainer(FindNode(parentNode));
        });
        return parentNode.Children!.First(c => !c.IsContainer && c.Name == name);
    }

    public TreeNode AddContainer(TreeNode at, string name)
    {
        var parentNode = ContainerNodeOf(at);
        var parent = parentNode.Container!;
        _ = parent[name];
        parentNode.Expanded = true;
        RefreshContainer(parentNode);
        Record(ChangeKind.Added, parentNode.Path + "/" + name, "kontener (pusty nie trafi do zapisu — dodaj do niego wartość)", () =>
        {
            parent.ContainerList.GetValueOrDefault(name)?.DropContainer();
            RefreshContainer(FindNode(parentNode));
        });
        return parentNode.Children!.First(c => c.IsContainer && c.Name == name);
    }

    public void Delete(TreeNode node)
    {
        var parentNode = node.Parent!;
        var parent = parentNode.Container!;
        string name = node.Name, path = node.Path;
        if (node.IsContainer)
        {
            var snapshot = ContainerSnapshot.Take(node.Container!);
            var (v, c) = DirectCounts(node.Container!);
            node.Container!.DropContainer();
            RefreshContainer(parentNode);
            Record(ChangeKind.Removed, path, "kontener · " + Summary(v, c), () =>
            {
                snapshot.RestoreInto(parent[name]);
                RefreshContainer(FindNode(parentNode));
            });
        }
        else
        {
            bool had = node.Value!.TryGetContent(out var code, out var bytes);
            byte[] data = bytes.ToArray();
            string shown = had ? ValueFormat.Display(code, data) : "‹brak›";
            node.Value.Drop();
            RefreshContainer(parentNode);
            Record(ChangeKind.Removed, path, shown, () =>
            {
                if (had) LoadRaw(parent, name, code, data);
                RefreshContainer(FindNode(parentNode));
            });
        }
    }

    public TreeNode Rename(TreeNode node, string newName)
    {
        var parentNode = node.Parent!;
        var parent = parentNode.Container!;
        string oldName = node.Name, oldPath = node.Path;
        bool isContainer = node.IsContainer;
        bool wasExpanded = node.Expanded;

        MoveEntry(parent, oldName, newName, isContainer);
        node.Name = newName; // zachowuje rozwinięcie przy odświeżeniu
        RefreshContainer(parentNode);
        Record(ChangeKind.Renamed, parentNode.Path + "/" + newName, oldName + "  →  " + newName, () =>
        {
            MoveEntry(parent, newName, oldName, isContainer);
            var p = FindNode(parentNode);
            var renamed = p.Children?.FirstOrDefault(x => x.Name == newName && x.IsContainer == isContainer);
            if (renamed != null) renamed.Name = oldName;
            RefreshContainer(p);
        });
        ChangedPaths.Add(oldPath);
        var result = parentNode.Children!.First(c => c.Name == newName && c.IsContainer == isContainer);
        result.Expanded = wasExpanded;
        RebuildRows();
        return result;
    }

    private static void MoveEntry(Container parent, string from, string to, bool isContainer)
    {
        if (isContainer)
        {
            var source = parent.ContainerList[from];
            var snapshot = ContainerSnapshot.Take(source, to);
            snapshot.RestoreInto(parent[to]);
            source.DropContainer();
        }
        else
        {
            var source = parent.ValuesList[from];
            if (source.TryGetContent(out var code, out var bytes))
                LoadRaw(parent, to, code, bytes.ToArray());
            source.Drop();
        }
    }

    public TreeNode Duplicate(TreeNode node)
    {
        var parentNode = node.Parent!;
        var parent = parentNode.Container!;
        string name = UniqueName(parent, node.Name, node.IsContainer);
        if (node.IsContainer)
            ContainerSnapshot.Take(node.Container!, name).RestoreInto(parent[name]);
        else if (node.Value!.TryGetContent(out var code, out var bytes))
            LoadRaw(parent, name, code, bytes.ToArray());
        bool isContainer = node.IsContainer;
        RefreshContainer(parentNode);
        Record(ChangeKind.Added, parentNode.Path + "/" + name, "kopia " + node.Name, () =>
        {
            if (isContainer) parent.ContainerList.GetValueOrDefault(name)?.DropContainer();
            else parent.ValuesList.GetValueOrDefault(name)?.Drop();
            RefreshContainer(FindNode(parentNode));
        });
        return parentNode.Children!.First(c => c.Name == name && c.IsContainer == isContainer);
    }

    private static string UniqueName(Container parent, string baseName, bool container)
    {
        string name = baseName + "_kopia";
        for (int i = 2; NameError(name, parent, container) != null; i++)
            name = baseName + "_kopia" + i;
        return name;
    }

    /// <summary> Węzły bywają odtwarzane przy odświeżaniu — szukamy aktualnego węzła po ścieżce </summary>
    private TreeNode FindNode(TreeNode stale)
    {
        if (stale.Parent == null)
            return RootNode;
        var parts = stale.PathParts();
        var node = RootNode;
        for (int i = 1; i < parts.Count; i++)
        {
            node.Children ??= BuildChildren(node);
            var next = node.Children.FirstOrDefault(c => c.IsContainer && c.Name == parts[i]);
            if (next == null)
                return node;
            node = next;
        }
        return node;
    }

    public bool Undo()
    {
        if (Journal.Count == 0)
            return false;
        var last = Journal[^1];
        Journal.RemoveAt(Journal.Count - 1);
        last.Undo();
        RebuildChangedPaths();
        Changed?.Invoke();
        return true;
    }

    public void DiscardAll()
    {
        while (Journal.Count > 0)
        {
            var last = Journal[^1];
            Journal.RemoveAt(Journal.Count - 1);
            last.Undo();
        }
        ChangedPaths.Clear();
        Changed?.Invoke();
    }

    private void RebuildChangedPaths()
    {
        ChangedPaths.Clear();
        foreach (var e in Journal)
            ChangedPaths.Add(e.Path);
    }

    // ── Metadane ──────────────────────────────────────────────────────────────────────

    public Container? Metadata => Dnv.MetadataContainer;
}

/// <summary> Ramka DNV w widoku (odebrana, wklejona ze schowka albo wyodrębniona z kontenera) — tylko do odczytu </summary>
internal sealed class FrameDocument : TreeDocument
{
    public DNVFrame Frame { get; }

    public FrameDocument(DNVFrame frame, string title, HashSet<string>? secretNames)
    {
        Frame = frame;
        Title = title;
        SecretNames = secretNames;
        RootExpression = "frame.main";
        IsEditable = false;
        SetRoot(frame.main);
        ComputeSizesNow();
    }
}
