using Xunit;
using System.Diagnostics;
using AdvancedDNV;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using DNVViewer.Core;
using DNVViewer.Model;
using DNVViewer.Views;

namespace DNVViewer.Tests;

/// <summary> Prawdziwe renderowanie (Skia, bez okna systemowego): zrzuty ekranu do obejrzenia i pomiar czasu klatki </summary>
public class UiTests
{
    private static MainWindow NewWindow()
    {
        AppSettings.Load();
        AppSettings.Current.ReceivingEnabled = false; // testy nie zajmują potoku prawdziwego podglądu
        var win = new MainWindow { Width = 1360, Height = 860 };
        win.Show();
        SampleFiles.Pump();
        return win;
    }

    private static void Snap(Window win, string name)
    {
        SampleFiles.Pump(4);
        var frame = win.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(TestPaths.Snapshots, name), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static T ActiveView<T>(MainWindow win) where T : Control => (T)win.ActiveTab!.View;

    [AvaloniaFact]
    public async Task Screenshots_OfEveryScreen()
    {
        var win = NewWindow();
        Snap(win, "01-start-pusty.png");

        string path = SampleFiles.Profiles();
        PasswordStore.Set(path, "test-haslo");
        await win.OpenFileAsync(path);
        SampleFiles.Pump();
        var view = ActiveView<FileView>(win);
        view.RevealPath("main/modpack/k7Qx2/version");
        Snap(win, "02-plik-wartosc.png");

        view.RevealPath("main/types/hash");
        view.ShowPane(1);
        Snap(win, "03-plik-bajty.png");

        view.ShowPane(2);
        Snap(win, "04-plik-metadane.png");

        view.ShowPane(0);
        view.RevealPath("main/types/frame");
        Snap(win, "05-plik-ramka-w-bajtach.png");

        // Zmiany czekające na zapis: kropki przy nazwach, licznik w pasku stanu, kropka na karcie
        var doc = (FileDocument)view.Tree.Document!;
        doc.SetValue(doc.Reveal("main/mcDefault/RAM", true)!, 8192);
        doc.AddValue(doc.Reveal("main/modpack/k7Qx2", false)!, "beta", true);
        view.RevealPath("main/modpack/k7Qx2/beta");
        Snap(win, "06-plik-niezapisane-zmiany.png");

        // Tryb tylko do odczytu
        string ro = SampleFiles.Profiles();
        PasswordStore.Set(ro, "test-haslo");
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        try
        {
            await win.OpenFileAsync(ro);
            ActiveView<FileView>(win).RevealPath("main/folders/1/path");
            Snap(win, "07-tylko-do-odczytu.png");
        }
        finally
        {
            File.SetAttributes(ro, FileAttributes.Normal);
        }

        // Odebrane ramki: kilka programów, kanały, poziomy
        var rnd = new Random(3);
        string[] coms = ["login", "cloud_exchange", "get_cloud", "newestversion", "modpack_start"];
        string[] labels = ["przed wysłaniem", "odpowiedź serwera", "chunk do wysłania", "handshake synchronizacji"];
        var start = DateTime.UtcNow.AddSeconds(-110);
        for (int i = 0; i < 6000; i++)
        {
            var f = new DNVFrame();
            f.main["control"].Value("com").Set(coms[i % coms.Length]);
            f.main["control"].Value("arg_task").Set("fK2Lp" + i / 2);
            f.main["control"].Value("cert").Set("tajny-certyfikat");
            if (i % 3 == 0) f.main["data"].Value("paczka_id").Set("k7Qx2");
            if (i % 5 == 0) f.main["data"].Value("chunk").Set(new byte[1024 + rnd.Next(16000)]);
            win.Frames.Enqueue(new FrameRecord
            {
                Label = labels[i % labels.Length],
                Channel = i % 4 == 0 ? "Cloud" : "NTLS",
                Level = i % 97 == 0 ? DNVLevel.Error : DNVLevel.Info,
                Process = i % 9 == 0 ? "testhost" : "Nylium Launcher",
                Pid = i % 9 == 0 ? 15236 : 8812,
                Thread = 8 + i % 5,
                File = @"C:\src\NyliumAPI\Connection\NTLS.cs",
                Line = 289,
                Member = "SendAsyncWait",
                TimeUtc = start.AddMilliseconds(i * 18 + rnd.Next(10)),
                Payload = f.SendToByte(),
            });
        }
        win.ShowReceived();
        SampleFiles.Pump(6);
        var frames = ActiveView<FramesView>(win);
        frames.FrameList.Select(frames.FrameList.RowCount - 8);
        Snap(win, "08-odebrane.png");

        // Okno hasła
        _ = Dialogs.PasswordAsync(win, @"C:\Users\dev\AppData\Roaming\Nylium\accounts.dnv", null, false);
        Snap(win, "09-haslo.png");
        _ = Dialogs.PasswordAsync(win, @"C:\Users\dev\AppData\Roaming\Nylium\accounts.dnv", "Złe hasło albo uszkodzony plik. Biblioteka nie odróżnia tych dwóch przypadków.", false);
        Snap(win, "10-haslo-blad.png");
        win.CloseOverlay();
        SampleFiles.Pump();

        win.ShowStart();
        Snap(win, "11-start.png");

        // Uszkodzony plik
        string damaged = TestPaths.NewFile("uszkodzony.dnv");
        var dnv = new DNV(damaged, -1);
        dnv.Open();
        for (int i = 0; i < 30; i++) dnv.main["data"].Value("v" + i).Set("tekst " + i);
        dnv.SaveAndClose();
        File.WriteAllBytes(damaged, File.ReadAllBytes(damaged)[..^30]);
        await win.OpenFileAsync(damaged);
        await Task.Delay(300);
        Snap(win, "12-uszkodzony.png");
    }

    [AvaloniaFact]
    public async Task Performance_MillionValues_OpenScrollAndSearch()
    {
        var sw = Stopwatch.StartNew();
        string path = SampleFiles.Big(1000, 1000);
        long generate = sw.ElapsedMilliseconds;
        long fileSize = new FileInfo(path).Length;

        var win = NewWindow();
        sw.Restart();
        await win.OpenFileAsync(path);
        long open = sw.ElapsedMilliseconds;
        var view = ActiveView<FileView>(win);
        var doc = (FileDocument)view.Tree.Document!;

        // Rozwijamy kontener z 1000 kontenerami, a potem 200 z nich (200 000 widocznych wierszy)
        sw.Restart();
        var index = doc.Reveal("main/index", false)!;
        doc.SetExpanded(index, true);
        foreach (var child in index.Children!.Take(200))
            child.Expanded = true;
        doc.RebuildRows();
        view.Tree.RowsChanged();
        long expand = sw.ElapsedMilliseconds;
        int rows = view.Tree.RowCount;

        // Klatki przy przewijaniu w różne miejsca listy (pełne rysowanie i rasteryzacja do bitmapy)
        SampleFiles.Pump(4);
        var times = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            view.Tree.ScrollIntoView((int)((long)i * rows / 60), center: true);
            var t = Stopwatch.StartNew();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            win.CaptureRenderedFrame();
            times.Add(t.Elapsed.TotalMilliseconds);
        }
        times.Sort();

        sw.Restart();
        await doc.SearchAsync("v999");
        long search = sw.ElapsedMilliseconds;

        File.AppendAllText(Path.Combine(TestPaths.Snapshots, "perf.txt"),
            $"Plik 1 000 000 wartości ({Ui.Size(fileSize)}): wygenerowanie {generate} ms, otwarcie {open} ms (w tym rozmiary), " +
            $"rozwinięcie do {rows:N0} wierszy {expand} ms, klatka przy przewijaniu: mediana {times[times.Count / 2]:0.0} ms, najgorsza {times[^1]:0.0} ms " +
            $"(z rasteryzacją do bitmapy), wyszukiwanie w całym pliku {search} ms ({doc.SearchMatches:N0} trafień){Environment.NewLine}");
        Snap(win, "13-milion-wartosci.png");

        Assert.True(times[times.Count / 2] < 50, $"mediana klatki {times[times.Count / 2]:0.0} ms");
    }
}
