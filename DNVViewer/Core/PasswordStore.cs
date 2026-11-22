using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DNVViewer.Core;

/// <summary>
/// Zapamiętane hasła do plików. Każde hasło jest szyfrowane przez Windows DPAPI (zakres: bieżący użytkownik), więc plik
/// passwords.dat odczyta tylko to samo konto Windows. Na innych systemach zapamiętywanie jest wyłączone — nie ma tam
/// odpowiednika DPAPI w .NET, a trzymanie haseł jawnym tekstem nie wchodzi w grę.
/// </summary>
internal static class PasswordStore
{
    private static readonly byte[] Entropy = "Nylium.DNVViewer.passwords.v1"u8.ToArray();
    private static Dictionary<string, string> _map = new(StringComparer.Ordinal);

    public static bool Supported => OperatingSystem.IsWindows();
    public static int Count => _map.Count;

    public static void Load()
    {
        _map = new(StringComparer.Ordinal);
        if (!Supported)
            return;
        try
        {
            if (File.Exists(AppPaths.PasswordsFile))
                _map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(AppPaths.PasswordsFile)) ?? _map;
        }
        catch { /* uszkodzony plik haseł = brak zapamiętanych haseł */ }
    }

    public static bool Has(string path) => _map.ContainsKey(Key(path));

    public static string? Get(string path)
    {
        if (!Supported || !_map.TryGetValue(Key(path), out string? stored))
            return null;
        try
        {
            byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null; // np. profil Windows odtworzony z kopii — hasło trzeba podać ponownie
        }
    }

    public static void Set(string path, string password)
    {
        if (!Supported)
            return;
        byte[] secret = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser);
        _map[Key(path)] = Convert.ToBase64String(secret);
        Save();
    }

    public static void Remove(string path)
    {
        if (_map.Remove(Key(path)))
            Save();
    }

    public static void Clear()
    {
        _map.Clear();
        Save();
    }

    private static string Key(string path)
    {
        string full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    private static void Save()
    {
        try { AppPaths.WriteAtomically(AppPaths.PasswordsFile, JsonSerializer.Serialize(_map)); }
        catch { }
    }
}
