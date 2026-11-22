using System.Buffers.Binary;
using System.Text;
using AdvancedDNV;
using DNVViewer.Core;

namespace DNVViewer.Model;

internal enum StepState { Ok, Warning, Error, Skipped }

internal sealed record DiagnosticStep(string Title, StepState State, string Detail);

/// <summary>
/// Diagnostyka pliku, którego nie da się otworzyć: przechodzi po kolejnych warstwach formatu (sygnatura, metadane,
/// szyfrowanie, kompresja, indeks) i mówi, która zawodzi. Indeks czyta „ostrożnie” — zatrzymuje się na pierwszym
/// błędzie i podaje jego położenie oraz ile wartości i kontenerów dało się odczytać wcześniej.
/// </summary>
internal static class DnvDiagnostics
{
    public static List<DiagnosticStep> Analyze(string path, string? password)
    {
        var steps = new List<DiagnosticStep>();
        byte[] file;
        try
        {
            file = File.ReadAllBytes(path);
            steps.Add(new("Odczyt pliku", StepState.Ok, Ui.Size(file.Length) + $"  ({file.Length:N0} B)"));
        }
        catch (Exception e)
        {
            steps.Add(new("Odczyt pliku", StepState.Error, e.Message));
            return steps;
        }

        if (file.Length < 22 || Encoding.ASCII.GetString(file, 0, Math.Min(16, file.Length)) != "DNVFile_byNylium")
        {
            steps.Add(new("Sygnatura", StepState.Warning, "Brak sygnatury DNVFile_byNylium — to plik w formacie sprzed AdvancedDNV albo nie jest to plik .dnv."));
            return steps;
        }
        steps.Add(new("Sygnatura", StepState.Ok, "DNVFile_byNylium"));

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(16));
        steps.Add(new("Wersja formatu", version >= DNVProperties.MyVersion ? StepState.Ok : StepState.Error, version.ToString()));

        int metaLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(18));
        if (metaLength < 0 || 22L + metaLength > file.Length)
        {
            steps.Add(new("Długość metadanych", StepState.Error, $"{metaLength} B — wychodzi poza plik ({file.Length} B)."));
            return steps;
        }
        steps.Add(new("Długość metadanych", StepState.Ok, metaLength + " B"));

        byte[] meta = file.AsSpan(22, metaLength).ToArray();
        byte[] main = file.AsSpan(22 + metaLength).ToArray();
        Container metadata;
        try
        {
            DNVEncryption.SimpleEncryptInPlace(meta, DNVProperties.MetadataEncryption);
            metadata = Container.Parse(meta, 0, meta.Length, "MetaData");
            steps.Add(new("Metadane", StepState.Ok, "odczytane"));
        }
        catch (Exception e)
        {
            steps.Add(new("Metadane", StepState.Warning, "Uszkodzone (" + e.Message + "). Biblioteka i tak próbuje czytać dane."));
            metadata = new DNVFrame().main;
        }

        byte[] salt = metadata["encryption"].ValuesList.TryGetValue("salt", out var sv) ? sv.Get<byte[]>() ?? [] : [];
        if (salt.Length > 0)
        {
            if (string.IsNullOrEmpty(password))
            {
                steps.Add(new("Szyfrowanie", StepState.Skipped, "Plik jest zaszyfrowany — bez hasła dalsze kroki są niemożliwe."));
                return steps;
            }
            var enc = metadata["encryption"];
            int level = enc.ValuesList.TryGetValue("securityLevel", out var lv) ? lv.Get<int>() : 0;
            byte[] control = enc.ValuesList.TryGetValue("controlBlock", out var cv) ? cv.Get<byte[]>() ?? [] : [];
            var (key, iv) = DNVEncryption.GenerateAESKeyFromPassword(password, salt, level);
            if (!DNVEncryption.VerifyControlBlock(control, key, iv))
            {
                steps.Add(new("Hasło", StepState.Error, "Blok kontrolny nie pasuje — hasło jest złe albo metadane szyfrowania są uszkodzone."));
                return steps;
            }
            steps.Add(new("Hasło", StepState.Ok, "pasuje do bloku kontrolnego (poziom " + LevelName(level) + ")"));
            try
            {
                main = DNVEncryption.DecryptData(main, key, iv);
                steps.Add(new("Odszyfrowanie danych", StepState.Ok, Ui.Size(main.Length)));
            }
            catch (Exception e)
            {
                steps.Add(new("Odszyfrowanie danych", StepState.Error, "Dane nie dają się odszyfrować (" + e.Message + ") — prawdopodobnie ucięty albo nadpisany plik."));
                return steps;
            }
        }
        else
            steps.Add(new("Szyfrowanie", StepState.Ok, "brak — plik bez hasła"));

        bool compressed = metadata["compression"].ValuesList.TryGetValue("enable", out var ce) && ce.Get<bool>();
        if (compressed)
        {
            try
            {
                main = ZstdHelper.Decompress(main);
                steps.Add(new("Dekompresja zstd", StepState.Ok, Ui.Size(main.Length)));
            }
            catch (Exception e)
            {
                steps.Add(new("Dekompresja zstd", StepState.Error, e.Message));
                return steps;
            }
        }

        steps.Add(WalkIndex(main));
        return steps;
    }

    private static string LevelName(int level) => level switch { 1 => "Fast", 2 => "Optimal", 3 => "Best", _ => level.ToString() };

    /// <summary> Ostrożny odczyt indeksu: [4B koniec indeksu][nagłówki kontenerów i wartości][dane] </summary>
    public static DiagnosticStep WalkIndex(byte[] b)
    {
        if (b.Length <= 4)
            return new("Indeks", StepState.Ok, "pusty plik (brak danych)");
        int indexEnd = BinaryPrimitives.ReadInt32LittleEndian(b);
        if (indexEnd < 4 || indexEnd > b.Length)
            return new("Indeks", StepState.Error, $"Koniec indeksu {indexEnd} poza danymi ({b.Length} B) — nagłówek danych jest uszkodzony.");

        int pos = 4, values = 0, containers = 0, depth = 0;
        var path = new List<string>();
        try
        {
            // nagłówek głównego kontenera
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos)); pos += 2;
            path.Add(Encoding.UTF8.GetString(b, pos, nameLen)); pos += nameLen;
            depth = 1;
            while (depth > 0)
            {
                if (pos + 2 > indexEnd)
                    return Fail("indeks kończy się w środku kontenera", pos, values, containers, path);
                ushort header = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos));
                if (header == 0)
                {
                    pos += 2;
                    depth--;
                    path.RemoveAt(path.Count - 1);
                    continue;
                }
                pos += 2;
                if (header < 0x8000)
                {
                    if (pos + header > indexEnd)
                        return Fail("nazwa kontenera wychodzi poza indeks", pos, values, containers, path);
                    path.Add(Encoding.UTF8.GetString(b, pos, header)); pos += header;
                    containers++;
                    depth++;
                    continue;
                }
                int len = header - 0x8000;
                if (pos + len + 9 > indexEnd)
                    return Fail("wpis wartości wychodzi poza indeks", pos, values, containers, path);
                string name = Encoding.UTF8.GetString(b, pos, len); pos += len;
                byte type = b[pos]; pos += 1;
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos)); pos += 4;
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos)); pos += 4;
                if (!DNVProperties.IsKnownType(type))
                    return Fail($"wartość \"{name}\" ma nieznany kod typu {type}", pos - 9, values, containers, path);
                if (size == 0 || (long)indexEnd + offset + size > b.Length)
                    return Fail($"wartość \"{name}\" wskazuje poza sekcję danych (offset {offset}, rozmiar {size})", pos - 8, values, containers, path);
                values++;
            }
        }
        catch (Exception e)
        {
            return Fail(e.Message, pos, values, containers, path);
        }
        return new("Indeks", StepState.Ok, $"{values:N0} {Ui.Plural(values, "wartość", "wartości", "wartości")}, {containers:N0} {Ui.Plural(containers, "kontener", "kontenery", "kontenerów")} — struktura jest spójna");
    }

    private static DiagnosticStep Fail(string what, int pos, int values, int containers, List<string> path) =>
        new("Indeks", StepState.Error,
            $"Błąd przy bajcie 0x{pos:X8} danych: {what}. W miejscu: {string.Join("/", path)}. " +
            $"Wcześniej odczytano poprawnie {values:N0} {Ui.Plural(values, "wartość", "wartości", "wartości")} i {containers:N0} {Ui.Plural(containers, "kontener", "kontenery", "kontenerów")}.");
}
