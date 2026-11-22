using System.Text.Json;
using System.Text.Json.Serialization;

namespace DNVViewer.Core;

/// <summary> Foldery programu: %AppData%\Nylium\DNVViewer (ustawienia, widoki, hasła) i %LocalAppData%\…\sessions (duże sesje) </summary>
internal static class AppPaths
{
    // DNVVIEWER_DATA przenosi wszystkie dane w inne miejsce (testy, wersja przenośna)
    private static readonly string? Override = Environment.GetEnvironmentVariable("DNVVIEWER_DATA");

    // SpecialFolder.ApplicationData to %AppData% na Windows i ~/.config na Linuksie — jeden kod dla obu
    public static string Roaming { get; } = Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nylium", "DNVViewer");
    public static string Local { get; } = Override != null ? Path.Combine(Override, "local") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nylium", "DNVViewer");

    public static string SettingsFile  => Path.Combine(Roaming, "settings.json");
    public static string PasswordsFile => Path.Combine(Roaming, "passwords.dat");
    public static string Sessions      => Path.Combine(Local, "sessions");

    public static void WriteAtomically(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}

internal enum PasswordMode { Always, Ask, Never }

internal sealed class RecentFile
{
    public string Path { get; set; } = "";
    public DateTime LastOpened { get; set; }
    public long Size { get; set; }
    public bool ReadOnly { get; set; }
    public bool Encrypted { get; set; }
}

internal sealed class SavedFilter
{
    public string Name { get; set; } = "";
    public string Query { get; set; } = "";
    /// <summary> Warunki z kreatora filtra (null = tylko filtr tekstowy) </summary>
    public DNVViewer.Model.QueryNode? Advanced { get; set; }
}

/// <summary> Zapamiętana kolumna listy: kolejność wynika z pozycji na liście </summary>
internal sealed class ColumnLayout
{
    public string Id { get; set; } = "";
    public double Width { get; set; }
    public double Star { get; set; }
}

/// <summary>
/// Widok listy odebranych ramek. Podgląd nie zna żadnego formatu ramek — to, które klucze są kolumnami, który klucz łączy
/// ramki w pary i jakie są gotowe filtry, zapisuje użytkownik. Wbudowany jest tylko widok „Ogólny” (bez kolumn z kluczy).
/// </summary>
internal sealed class ViewProfile
{
    public const string GeneralName = "Ogólny";

    public string Name { get; set; } = "";
    public List<string> KeyColumns { get; set; } = [];
    public string? CorrelationKey { get; set; }
    public List<SavedFilter> SavedFilters { get; set; } = [];
    /// <summary> Widok włącza się sam, gdy pierwsza ramka sesji przyjdzie z programu o tej nazwie (null = nigdy) </summary>
    public string? AutoForProcess { get; set; }

    [JsonIgnore] public bool BuiltIn => Name == GeneralName;

    public static ViewProfile General() => new()
    {
        Name = GeneralName,
        SavedFilters = [new() { Name = "Duże ramki", Query = ">8kb" }, new() { Name = "Poziom błąd", Query = "poziom:błąd" }],
    };

    public ViewProfile Clone() => new()
    {
        Name = Name, KeyColumns = [.. KeyColumns], CorrelationKey = CorrelationKey, AutoForProcess = AutoForProcess,
        SavedFilters = SavedFilters.Select(f => new SavedFilter { Name = f.Name, Query = f.Query, Advanced = f.Advanced?.Clone() }).ToList(),
    };
}

internal sealed class AppSettings
{
    public static AppSettings Current { get; private set; } = new();

    public List<RecentFile> Recent { get; set; } = [];
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PasswordMode PasswordMode { get; set; } = PasswordMode.Always;
    public bool ReceivingEnabled { get; set; } = true;
    public int FrameMemoryLimitMb { get; set; } = 1024;
    public List<string> SecretKeyNames { get; set; } = ["pass", "password", "cert", "token", "secret"];
    public List<ViewProfile> Profiles { get; set; } = [];
    /// <summary> Układ kolumn list (kolejność i szerokości), np. "drzewo", "ramki" </summary>
    public Dictionary<string, List<ColumnLayout>> ColumnLayouts { get; set; } = new();
    public string ActiveProfile { get; set; } = ViewProfile.GeneralName;
    public bool ProfilesSeeded { get; set; }
    public double WindowWidth { get; set; } = 1360;
    public double WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new();
        }
        catch
        {
            Current = new(); // uszkodzone ustawienia nie blokują startu
        }

        // Pierwsze uruchomienie: przykładowy widok dla dzisiejszego układu ramek NyliumAPI. To zwykły widok użytkownika —
        // można go zmienić albo usunąć, gdy format ramek się zmieni.
        if (!Current.ProfilesSeeded)
        {
            Current.Profiles.Add(new ViewProfile
            {
                Name = "Nylium API",
                KeyColumns = ["control/com"],
                CorrelationKey = "control/arg_task",
                SavedFilters =
                [
                    new() { Name = "Synchronizacja chmury", Query = "com~cloud" },
                    new() { Name = "Logowanie", Query = "com=login" },
                    new() { Name = "Odpowiedzi z błędem", Query = "control/success=false" },
                ],
            });
            Current.ProfilesSeeded = true;
        }

        Current.Profiles.RemoveAll(p => p.Name == ViewProfile.GeneralName);
        PasswordStore.Load();
    }

    public void Save()
    {
        try { AppPaths.WriteAtomically(AppPaths.SettingsFile, JsonSerializer.Serialize(this, Json)); }
        catch { /* brak zapisu ustawień nie może przerwać pracy */ }
    }

    public void AddRecent(string path, long size, bool readOnly, bool encrypted)
    {
        string full = System.IO.Path.GetFullPath(path);
        Recent.RemoveAll(r => string.Equals(r.Path, full, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, new RecentFile { Path = full, LastOpened = DateTime.Now, Size = size, ReadOnly = readOnly, Encrypted = encrypted });
        if (Recent.Count > 40)
            Recent.RemoveRange(40, Recent.Count - 40);
        Save();
    }

    public IEnumerable<ViewProfile> AllProfiles()
    {
        yield return ViewProfile.General();
        foreach (var p in Profiles)
            yield return p;
    }

    public ViewProfile FindProfile(string name) =>
        AllProfiles().FirstOrDefault(p => p.Name == name) ?? ViewProfile.General();
}
