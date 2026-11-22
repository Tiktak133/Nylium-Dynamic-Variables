using Xunit;
using System.Diagnostics;
using AdvancedDNV;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using DNVViewer.Controls;
using DNVViewer.Core;
using DNVViewer.Model;
using DNVViewer.Views;

namespace DNVViewer.Tests;

/// <summary> Kreator warunków („Where” w GUI), sortowanie i układ kolumn (przesuwanie, szerokość, zapamiętywanie) </summary>
public class QueryAndSortTests
{
    private static QueryNode C(string field, string op, string value = "", string value2 = "", string path = "") =>
        new() { Field = field, Op = op, Value = value, Value2 = value2, Path = path };

    private static QueryNode All(params QueryNode[] children) => new() { IsGroup = true, Children = [.. children] };
    private static QueryNode Any(params QueryNode[] children) => new() { IsGroup = true, Any = true, Children = [.. children] };

    private static FrameRecord Record(int i)
    {
        var f = new DNVFrame();
        f.main["control"].Value("com").Set(i % 2 == 0 ? "login" : "cloud_exchange");
        f.main["control"].Value("arg_task").Set("task" + i / 2);
        f.main["data"].Value("n").Set(i);
        return new FrameRecord
        {
            Label = i % 10 == 0 ? "odpowiedź peera" : "przed wysłaniem",
            Channel = i % 4 == 0 ? "Cloud" : "NTLS",
            Level = i % 50 == 0 ? DNVLevel.Error : DNVLevel.Info,
            Process = i < 150 ? "Launcher" : "testhost",
            Pid = i < 150 ? 100 : 200,
            TimeUtc = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc).AddSeconds(i),
            File = @"C:\src\NTLS.cs",
            Line = 289,
            Member = "Send",
            Payload = f.SendToByte(),
        };
    }

    [AvaloniaFact]
    public async Task FrameConditions_WorkLikeWhere()
    {
        var store = new FrameStore();
        for (int i = 0; i < 200; i++)
            store.Enqueue(Record(i));
        store.Drain();

        async Task<int> Count(QueryNode root, string text = "")
        {
            await store.ApplyFilterAsync(new FrameFilter(text, false, new HashSet<string>(), root));
            return store.Visible.Count;
        }

        Assert.Equal(200, await Count(All()));
        Assert.Equal(20, await Count(All(C("label", "eq", "Odpowiedź PEERA"))));               // bez rozróżniania wielkości liter
        Assert.Equal(180, await Count(All(C("label", "ne", "odpowiedź peera"))));
        Assert.Equal(100, await Count(All(C("key", "eq", "login", path: "com"))));               // wystarczy koniec ścieżki
        Assert.Equal(2, await Count(All(C("key", "eq", "task7", path: "main/control/arg_task")))); // dokładnie: task7, nie task70
        Assert.Equal(49, await Count(All(C("key", "gt", "150", path: "data/n"))));               // liczby jak liczby
        Assert.Equal(10, await Count(All(C("key", "between", "10", "19", path: "data/n"))));
        Assert.Equal(200, await Count(All(C("key", "notexists", path: "data/brak"))));
        Assert.Equal(22, await Count(All(C("anyvalue", "contains", "task1"))));
        Assert.Equal(4, await Count(All(C("level", "eq", "błąd"))));
        Assert.Equal(50, await Count(All(C("pid", "eq", "200"))));
        Assert.Equal(0, await Count(All(C("size", "gt", "10kb"))));
        // Czas jak na liście: lokalny
        var t0 = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc).ToLocalTime();
        Assert.Equal(10, await Count(All(C("time", "between", t0.ToString("HH:mm:ss"), t0.AddSeconds(9).ToString("HH:mm:ss")))));
        Assert.Equal(190, await Count(All(C("time", "after", t0.AddSeconds(9).ToString("yyyy-MM-dd HH:mm:ss")))));

        // (kanał = Cloud LUB poziom = błąd) I com = login
        var grouped = All(Any(C("channel", "eq", "Cloud"), C("level", "eq", "błąd")), C("key", "eq", "login", path: "control/com"));
        Assert.Equal(52, await Count(grouped));

        // NIE odwraca grupę; niedokończony warunek jest pomijany, a błędny nie psuje reszty
        var negated = All(C("channel", "eq", "Cloud"));
        negated.Not = true;
        Assert.Equal(150, await Count(negated));
        Assert.Equal(200, await Count(All(C("label", "contains", ""))));
        var withError = All(C("size", "gt", "dużo"), C("channel", "eq", "Cloud"));
        var compiled = FrameQuery.Compile(withError);
        Assert.Single(compiled.Errors);
        Assert.Equal(50, await Count(withError));

        // Razem z filtrem tekstowym
        Assert.Equal(2, await Count(All(C("level", "eq", "błąd")), "kanał:cloud"));

        // Podgląd C#
        Assert.Equal("ramki.Where(f => f.Channel == \"NTLS\" && f[\"control/com\"] == \"login\")",
            Query.Preview(All(C("channel", "eq", "NTLS"), C("key", "eq", "login", path: "control/com")), FrameQuery.Fields, "ramki", "f"));
        Assert.Equal("ramki.Where(f => (f.Channel == \"Cloud\" || f.Level == DNVLevel.Error) && f.Size > 8192)",
            Query.Preview(All(Any(C("channel", "eq", "Cloud"), C("level", "eq", "błąd")), C("size", "gt", "8kb")), FrameQuery.Fields, "ramki", "f"));
    }

    [AvaloniaFact]
    public async Task TreeConditions_FindValuesAndContainers()
    {
        string path = SampleFiles.Profiles();
        using var doc = (await FileDocument.OpenAsync(path, "test-haslo", false)).Document!;
        doc.ComputeSizesNow();

        async Task<List<TreeNode>> Find(QueryNode root, string text = "")
        {
            await doc.SearchAsync(text, TreeQuery.Compile(root));
            return doc.SearchRows?.Where(n => n.IsMatch).ToList() ?? [];
        }

        var versions = await Find(All(C("name", "eq", "version")));
        Assert.Equal(8, versions.Count);
        Assert.All(versions, n => Assert.Equal("version", n.Name));
        Assert.Contains(doc.SearchRows!, n => n.Name == "modpack" && !n.IsMatch); // przodkowie jako kontekst
        Assert.True(doc.WhereActive);

        Assert.Equal(5, (await Find(All(C("name", "eq", "version_config"), C("value", "gt", "5")))).Count);
        Assert.Equal(9, (await Find(All(C("type", "eq", "Boolean")))).Count);
        Assert.Equal(4, (await Find(All(C("kind", "eq", "kontener"), C("name", "starts", "dev")))).Count);
        Assert.Equal(4, (await Find(All(C("path", "contains", "folders/2")))).Count);
        Assert.Equal(6, (await Find(All(C("depth", "eq", "1")))).Count);
        Assert.Single(await Find(All(C("name", "eq", "version")), "1.0.0"));        // tekst i warunki razem

        doc.ClearSearch();
        Assert.False(doc.WhereActive);

        // Wartości wrażliwe: warunek nie widzi ich treści
        var frame = new DNVFrame();
        frame.main["control"].Value("cert").Set("tajny-certyfikat");
        frame.main["control"].Value("com").Set("login");
        var fd = new FrameDocument(frame, "#1", new HashSet<string> { "cert" });
        await fd.SearchAsync("", TreeQuery.Compile(All(C("value", "contains", "tajny"))));
        Assert.Equal(0, fd.SearchMatches);
        fd.RevealSecrets = true;
        await fd.SearchAsync("", TreeQuery.Compile(All(C("value", "contains", "tajny"))));
        Assert.Equal(1, fd.SearchMatches);
    }

    [AvaloniaFact]
    public async Task TreeSorting_ByNameValueTypeAndSize()
    {
        Assert.True(SortValue.Compare(SortValue.Of("10"), SortValue.Of("9"), false) > 0);
        Assert.True(SortValue.Compare(SortValue.Of("plik2"), SortValue.Of("plik10"), false) < 0);
        Assert.True(SortValue.Compare(SortValue.None, SortValue.Of("a"), true) > 0); // brak zawsze na końcu

        string path = SampleFiles.Profiles();
        using var doc = (await FileDocument.OpenAsync(path, "test-haslo", false)).Document!;
        doc.ComputeSizesNow();
        var modpack = doc.Reveal("main/modpack", false)!;
        doc.SetExpanded(modpack, true);
        List<TreeNode> Kids(TreeNode parent) => doc.Rows.Where(n => n.Parent == parent).ToList();

        var natural = Kids(modpack).Select(n => n.Name).ToList();
        Assert.Equal(["Ab3De", "Fd5Jm", "Hn6Yc", "k7Qx2", "mP9tR", "Rt2Vb", "Wp8Ks", "Zq4Lw"], natural);

        doc.SetSort("name", true);
        Assert.Equal(natural.AsEnumerable().Reverse(), Kids(modpack).Select(n => n.Name));

        doc.SetSort("size", true);
        var sizes = Kids(modpack).Select(doc.SizeOf).ToList();
        Assert.Equal(sizes.OrderByDescending(s => s), sizes);

        var pack = doc.Reveal("main/modpack/k7Qx2", false)!;
        doc.SetExpanded(pack, true);
        doc.SetSort("value", false);
        var byValue = Kids(pack).Select(n => n.Name).ToList();
        Assert.Equal(["folder_id", "version_config"], byValue.Take(2)); // "1" i "3" to liczby — przed tekstem
        doc.SetSort("type", false);
        Assert.Equal("download", Kids(pack)[0].Name); // Boolean przed String

        doc.SetSort(null, false);
        Assert.Equal(natural, Kids(modpack).Select(n => n.Name));
    }

    // ── Interfejs: mysz na nagłówku listy ─────────────────────────────────────────────

    private static MainWindow NewWindow()
    {
        AppSettings.Load();
        AppSettings.Current.ReceivingEnabled = false;
        AppSettings.Current.ColumnLayouts.Clear();
        var win = new MainWindow { Width = 1360, Height = 860 };
        win.Show();
        SampleFiles.Pump();
        return win;
    }

    private static void Snap(Window win, string name)
    {
        SampleFiles.Pump(4);
        // Rysowanie wprost do bitmapy: wyjątek w Render() wychodzi tutaj, zamiast po cichu zatrzymać odświeżanie okna
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)win.Width, (int)win.Height));
        bitmap.Render(win);
        bitmap.Save(Path.Combine(TestPaths.Snapshots, name));
    }

    private static Point HeaderPoint(VirtualRows list, Window win, double x) => list.TranslatePoint(new Point(x, 14), win)!.Value;

    private static void Drag(Window win, VirtualRows list, double fromX, double toX)
    {
        win.MouseMove(HeaderPoint(list, win, fromX));
        win.MouseDown(HeaderPoint(list, win, fromX), MouseButton.Left);
        win.MouseMove(HeaderPoint(list, win, (fromX + toX) / 2));
        win.MouseMove(HeaderPoint(list, win, toX));
        win.MouseUp(HeaderPoint(list, win, toX), MouseButton.Left);
        SampleFiles.Pump();
    }

    private static void Click(Window win, VirtualRows list, Column c)
    {
        double x = c.X + c.ActualWidth / 2;
        win.MouseMove(HeaderPoint(list, win, x));
        win.MouseDown(HeaderPoint(list, win, x), MouseButton.Left);
        win.MouseUp(HeaderPoint(list, win, x), MouseButton.Left);
        SampleFiles.Pump();
    }

    private static async Task Until(Func<bool> condition, string what, int ms = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms)
                throw new TimeoutException("Nie doczekano się: " + what);
            await Task.Delay(20);
            SampleFiles.Pump(1);
        }
    }

    [AvaloniaFact]
    public async Task TreeColumns_DragResizeSortAndRemember()
    {
        var win = NewWindow();
        string path = SampleFiles.Profiles();
        PasswordStore.Set(path, "test-haslo");
        await win.OpenFileAsync(path);
        SampleFiles.Pump();
        var view = (FileView)win.ActiveTab!.View;
        var tree = view.Tree;
        view.RevealPath("main/modpack/k7Qx2/version");
        SampleFiles.Pump();
        Column Col(string id) => tree.Columns!.First(c => c.Id == id);

        // Szerokość kolumny stałej
        var type = Col("type");
        double before = type.ActualWidth, edge = type.X + type.ActualWidth;
        Drag(win, tree, edge, edge + 40);
        Assert.Equal(before + 40, Col("type").Width, 1);

        // Szerokość kolumny dopasowującej się (Nazwa) — od tej chwili ma stałą szerokość
        var name = Col("name");
        before = name.ActualWidth;
        edge = name.X + name.ActualWidth;
        Drag(win, tree, edge, edge - 60);
        Assert.Equal(0, Col("name").Star);
        Assert.Equal(before - 60, Col("name").Width, 1);

        // Przesunięcie: Rozmiar na początek
        var size = Col("size");
        Drag(win, tree, size.X + size.ActualWidth / 2, 4);
        Assert.Equal(["size", "name", "value", "type"], tree.Columns!.Select(c => c.Id));
        var saved = AppSettings.Current.ColumnLayouts["drzewo"];
        Assert.Equal(["size", "name", "value", "type"], saved.Select(c => c.Id));

        // Sortowanie kliknięciem: rosnąco → malejąco → bez sortowania (rozmiar zaczyna od największych)
        Click(win, tree, Col("name"));
        Assert.Equal("name", view.Document.SortKey);
        Assert.False(view.Document.SortDescending);
        Click(win, tree, Col("name"));
        Assert.True(view.Document.SortDescending);
        Click(win, tree, Col("name"));
        Assert.Null(view.Document.SortKey);
        Click(win, tree, Col("size"));
        Assert.Equal("size", tree.SortKey);
        Assert.True(tree.SortDescending);
        Snap(win, "16-kolumny-przesuniete-sortowanie.png");

        // Układ wraca w nowej karcie (i po ponownym uruchomieniu — jest w ustawieniach)
        string other = SampleFiles.Profiles();
        PasswordStore.Set(other, "test-haslo");
        await win.OpenFileAsync(other);
        SampleFiles.Pump();
        var tree2 = ((FileView)win.ActiveTab!.View).Tree;
        Assert.Equal(["size", "name", "value", "type"], tree2.Columns!.Select(c => c.Id));
        Assert.Equal(type.Width, tree2.Columns!.First(c => c.Id == "type").Width, 1);

        tree2.ResetLayout();
        Assert.Equal(["name", "value", "type", "size"], tree2.Columns!.Select(c => c.Id));
        Assert.False(AppSettings.Current.ColumnLayouts.ContainsKey("drzewo"));
    }

    [AvaloniaFact]
    public async Task Frames_SortByHeaderAndBuilderConditions()
    {
        var win = NewWindow();
        var rnd = new Random(5);
        for (int i = 0; i < 3000; i++)
        {
            var r = Record(i);
            if (i % 7 == 0)
            {
                var f = new DNVFrame(r.Payload);
                f.main["data"].Value("chunk").Set(new byte[512 + rnd.Next(12000)]);
                r.Payload = f.SendToByte();
            }
            r.Process = i % 9 == 0 ? "testhost" : "Nylium Launcher";
            win.Frames.Enqueue(r);
        }
        win.ShowReceived();
        SampleFiles.Pump(6);
        var view = (FramesView)win.ActiveTab!.View;
        var list = view.FrameList;
        await Until(() => list.RowCount == 3000, "3000 ramek na liście");

        // Klik w „Rozmiar”: od największych
        Click(win, list, list.Columns!.First(c => c.Id == "size"));
        await Until(() => list.IsSorted, "posortowana lista");
        var sizes = list.Rows.Select(r => r.Size).ToList();
        Assert.Equal(sizes.OrderByDescending(s => s), sizes);

        // Kreator: kanał = NTLS I (com = login LUB com zawiera cloud) I rozmiar ≥ 2 kb
        view.AddCondition(C("channel", "eq", "NTLS"));
        view.AddCondition(Any(C("key", "eq", "login", path: "control/com"), C("key", "contains", "cloud", path: "control/com")));
        view.AddCondition(C("size", "ge", "2kb"));
        SampleFiles.Pump();
        int expected = 0;
        for (int i = 0; i < 3000; i++)
        {
            var r = win.Frames.All[i];
            if (r.Channel == "NTLS" && r.Size >= 2048) expected++;
        }
        await Until(() => !win.Frames.IsFiltering && list.IsSorted && list.RowCount == expected, $"{expected} ramek po warunkach");
        Assert.All(list.Rows, r => Assert.Equal("NTLS", r.Channel));
        sizes = list.Rows.Select(r => r.Size).ToList();
        Assert.Equal(sizes.OrderByDescending(s => s), sizes); // nadal posortowane
        list.Select(2);
        Snap(win, "14-warunki-ramki.png");

        // Błędny warunek: komunikat przy polu, reszta działa
        view.AddCondition(C("size", "gt", "dużo"));
        Snap(win, "14b-warunki-blad.png");
    }

    [AvaloniaFact]
    public async Task File_BuilderScreenshot()
    {
        var win = NewWindow();
        string path = SampleFiles.Profiles();
        PasswordStore.Set(path, "test-haslo");
        await win.OpenFileAsync(path);
        SampleFiles.Pump();
        var view = (FileView)win.ActiveTab!.View;
        view.AddCondition(C("kind", "eq", "wartość"));
        view.AddCondition(C("name", "starts", "version"));
        view.AddCondition(C("value", "notempty"));
        await Until(() => view.Document.SearchRows != null && view.Document.SearchMatches == 16, "16 trafień (version + version_config)");
        Snap(win, "15-warunki-plik.png");
    }
}
