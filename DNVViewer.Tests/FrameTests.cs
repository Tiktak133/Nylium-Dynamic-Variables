using Xunit;
using System.Diagnostics;
using AdvancedDNV;
using Avalonia.Headless.XUnit;
using DNVViewer.Model;

namespace DNVViewer.Tests;

public class FrameTests
{
    private static FrameRecord Record(int i, string label, string channel, DNVLevel level = DNVLevel.Info, string process = "Launcher", int pid = 100)
    {
        var f = new DNVFrame();
        f.main["control"].Value("com").Set(i % 2 == 0 ? "login" : "cloud_exchange");
        f.main["control"].Value("arg_task").Set("task" + i / 2);
        f.main["data"].Value("n").Set(i);
        return new FrameRecord { Label = label, Channel = channel, Level = level, Process = process, Pid = pid, TimeUtc = DateTime.UtcNow, File = @"C:\src\NTLS.cs", Line = 289, Member = "Send", Payload = f.SendToByte() };
    }

    [AvaloniaFact]
    public async Task Filter_UsesSenderFieldsAndAnyFrameKey()
    {
        var store = new FrameStore();
        for (int i = 0; i < 200; i++)
            store.Enqueue(Record(i, i % 10 == 0 ? "odpowiedź peera" : "przed wysłaniem", i % 4 == 0 ? "Cloud" : "NTLS", i % 50 == 0 ? DNVLevel.Error : DNVLevel.Info, i < 150 ? "Launcher" : "testhost", i < 150 ? 100 : 200));
        Assert.Equal(200, store.Drain());

        async Task<int> Count(string q, bool errors = false, params string[] hidden)
        {
            await store.ApplyFilterAsync(new FrameFilter(q, errors, new HashSet<string>(hidden)));
            return store.Visible.Count;
        }

        Assert.Equal(200, await Count(""));
        Assert.Equal(50, await Count("kanał:cloud"));
        Assert.Equal(150, await Count("-kanał:cloud"));
        Assert.Equal(100, await Count("com=login"));
        Assert.Equal(100, await Count("control/com~cloud"));
        Assert.Equal(2, await Count("arg_task=task7"));
        Assert.Equal(20, await Count("\"odpowiedź peera\""));
        Assert.Equal(4, await Count("", errors: true));
        Assert.Equal(150, await Count("", false, "testhost|200"));
        Assert.Equal(1, await Count("#17"));
        Assert.Equal(200, await Count("data/n"));
        Assert.Equal(0, await Count(">10kb"));
    }

    [AvaloniaFact]
    public async Task Throughput_HundredThousandFrames()
    {
        var store = new FrameStore { MemoryLimitMb = 4096 };
        var payload = Record(1, "x", "NTLS").Payload;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 100_000; i++)
            store.Enqueue(new FrameRecord { Label = "ramka " + (i % 7), Channel = i % 3 == 0 ? "Cloud" : "NTLS", Process = "Launcher", Pid = 1, TimeUtc = DateTime.UtcNow, Payload = payload });
        long enqueueMs = sw.ElapsedMilliseconds;
        sw.Restart();
        store.Drain(int.MaxValue);
        long drainMs = sw.ElapsedMilliseconds;
        sw.Restart();
        await store.ApplyFilterAsync(new FrameFilter("kanał:cloud", false, new HashSet<string>()));
        long simpleFilterMs = sw.ElapsedMilliseconds;
        sw.Restart();
        await store.ApplyFilterAsync(new FrameFilter("com=login", false, new HashSet<string>()));
        long keyFilterMs = sw.ElapsedMilliseconds;

        File.AppendAllText(Path.Combine(TestPaths.Snapshots, "perf.txt"),
            $"Ramki 100 000: kolejka {enqueueMs} ms, przyjęcie do listy {drainMs} ms, filtr po kanale {simpleFilterMs} ms, filtr po kluczu ramki (parsowanie każdej) {keyFilterMs} ms{Environment.NewLine}");
        Assert.Equal(100_000, store.All.Count);
        Assert.True(drainMs < 2000, $"przyjęcie trwało {drainMs} ms");
    }

    [AvaloniaFact]
    public void MemoryLimit_EvictsOldestFrames()
    {
        var store = new FrameStore { MemoryLimitMb = 1 };
        var big = new byte[64 * 1024];
        var frame = new DNVFrame();
        frame.main.Value("blob").Set(big);
        byte[] payload = frame.SendToByte();
        for (int i = 0; i < 40; i++)
            store.Enqueue(new FrameRecord { Label = "b" + i, Process = "p", Pid = 1, TimeUtc = DateTime.UtcNow, Payload = payload });
        store.Drain();
        Assert.True(store.TotalBytes <= 1024 * 1024);
        Assert.True(store.Evicted > 0);
        Assert.Equal("b39", store.All[^1].Label);
        Assert.Equal(store.All.Count, store.Visible.Count);
    }

    [AvaloniaFact]
    public void Session_SaveAndLoad_KeepsEverything()
    {
        var frames = Enumerable.Range(0, 30).Select(i => Record(i, "etykieta " + i, "NTLS", i == 3 ? DNVLevel.Error : DNVLevel.Info)).ToList();
        string path = TestPaths.NewFile("sesja.dnvsession");
        SessionFile.Save(path, frames);
        var loaded = SessionFile.Load(path);
        Assert.Equal(30, loaded.Count);
        Assert.Equal("etykieta 3", loaded[3].Label);
        Assert.Equal(DNVLevel.Error, loaded[3].Level);
        Assert.Equal(289, loaded[3].Line);
        Assert.Equal(frames[3].Payload, loaded[3].Payload);
    }

#if DEBUG
    [AvaloniaFact]
    public async Task SendToViewer_ReachesTheViewerThroughThePipe()
    {
        var store = new FrameStore();
        using var server = new ViewerServer(store);
        server.Start();

        var frame = new DNVFrame();
        frame.main["control"].Value("com").Set("login");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (store.All.Count == 0 && DateTime.UtcNow < deadline)
        {
            frame.SendToViewer("przed wysłaniem", channel: "NTLS", level: DNVLevel.Error);
            await Task.Delay(100);
            store.Drain();
        }

        Assert.NotEmpty(store.All);
        var r = store.All[0];
        Assert.Equal("przed wysłaniem", r.Label);
        Assert.Equal("NTLS", r.Channel);
        Assert.Equal(DNVLevel.Error, r.Level);
        Assert.Equal(Environment.ProcessId, r.Pid);
        Assert.EndsWith("FrameTests.cs", r.File);
        Assert.Equal(nameof(SendToViewer_ReachesTheViewerThroughThePipe), r.Member);
        Assert.Equal("login", r.TryParse()!.main["control"].Value("com").Get<string>());
    }
#endif
}
