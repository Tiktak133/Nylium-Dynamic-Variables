using AdvancedDNV;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(DNVViewer.Tests.TestAppBuilder))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DNVViewer.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        // Testy nie dotykają prawdziwych ustawień i haseł użytkownika
        Environment.SetEnvironmentVariable("DNVVIEWER_DATA", TestPaths.Data);
        return AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}

internal static class TestPaths
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "DNVViewer.Tests", Environment.ProcessId.ToString());
    public static string Data => Path.Combine(Root, "data");
    public static string Files => Directory.CreateDirectory(Path.Combine(Root, "files")).FullName;
    public static string Snapshots => Directory.CreateDirectory(Environment.GetEnvironmentVariable("DNVVIEWER_SNAPSHOTS") ?? Path.Combine(Root, "snapshots")).FullName;

    public static string NewFile(string name) => Path.Combine(Files, Guid.NewGuid().ToString("N")[..8] + "_" + name);
}

/// <summary> Pliki przykładowe o układzie podobnym do plików launchera (dane wymyślone, bez prawdziwych loginów) </summary>
internal static class SampleFiles
{
    public static string Profiles(string password = "test-haslo")
    {
        string path = TestPaths.NewFile("profiles.dnv");
        var dnv = new DNV(path, password, -1);
        dnv.Open();
        var m = dnv.main;
        m["mcDefault"].Value("RAM").Set(6144);
        m["folders"]["1"].SetValues(("name", "disk 1"), ("path", @"D:\Gry\Nylium"), ("date", new DateTime(2026, 2, 3, 18, 11, 42)));
        m["folders"]["2"].SetValues(("name", "Dysk zewnętrzny"), ("path", @"E:\Nylium"), ("date", new DateTime(2026, 7, 19, 9, 4, 5)));
        string[] ids = ["k7Qx2", "Ab3De", "mP9tR", "Zq4Lw", "Hn6Yc", "Rt2Vb", "Wp8Ks", "Fd5Jm"];
        for (int i = 0; i < ids.Length; i++)
            m["modpack"][ids[i]].SetValues(("folder_id", i % 4 == 1 ? "2" : "1"), ("version", $"1.{i}.{i * 3 % 7}"), ("version_config", (i + 3).ToString()), ("download", i % 3 != 1));
        m["dev_settings"]["dev_test"]["k7Qx2"].SetValues(("dev_mode", true), ("dev_path", @"D:\Dev\Paczki\k7Qx2"));
        m["dev_packs"]["dev_test"]["k7Qx2"].Value("name").Set("Paczka testowa");
        m["types"].SetValues(("guid", Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301")), ("span", TimeSpan.FromMinutes(90)), ("ratio", 0.75), ("big", 9_000_000_000L),
            ("ints", new[] { 1, 2, 3 }), ("names", new[] { "alfa", "beta" }), ("hash", Enumerable.Range(0, 20).Select(x => (byte)(x * 13)).ToArray()));
        var inner = new DNVFrame();
        inner.main["control"].Value("com").Set("login");
        m["types"].Value("frame").Set(inner.SendToByte());
        dnv.SaveAndClose();
        return path;
    }

    /// <summary> Duży plik: <paramref name="containers"/> kontenerów po <paramref name="perContainer"/> wartości </summary>
    public static string Big(int containers, int perContainer, string? password = null)
    {
        string path = TestPaths.NewFile("big.dnv");
        var dnv = new DNV(path, password ?? "", -1);
        dnv.Open();
        var rnd = new Random(7);
        var bucket = dnv.main["index"];
        for (int c = 0; c < containers; c++)
        {
            var con = bucket[c.ToString()];
            for (int v = 0; v < perContainer; v++)
                con.Value("v" + v).Set(v % 3 == 0 ? "wartość " + rnd.Next() : (object)rnd.Next());
        }
        dnv.SaveAndClose();
        return path;
    }

    public static void Pump(int times = 3)
    {
        for (int i = 0; i < times; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }
}
