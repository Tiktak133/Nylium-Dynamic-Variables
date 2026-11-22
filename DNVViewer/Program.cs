using Avalonia;
using DNVViewer.Core;

namespace DNVViewer;

internal static class Program
{
    /// <summary> Pliki z wiersza poleceń (skojarzenie .dnv, „Otwórz za pomocą”) </summary>
    internal static string[] StartupFiles { get; private set; } = [];

    /// <summary> Uruchomienie testowe: okno startuje, wczytuje podane pliki i zamyka się samo </summary>
    internal static bool SmokeTest { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        SmokeTest    = args.Contains("--smoke-test");
        StartupFiles = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();

        // Drugie uruchomienie nie otwiera nowego okna — przekazuje pliki do działającego programu
        if (!SmokeTest && SingleInstance.TryHandOver(StartupFiles))
            return 0;

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
