using Xunit;
using AdvancedDNV;
using Avalonia.Headless.XUnit;
using DNVViewer.Model;

namespace DNVViewer.Tests;

public class DocumentTests
{
    [AvaloniaFact]
    public async Task Open_EncryptedWithPassword_BuildsTreeAndSizes()
    {
        string path = SampleFiles.Profiles();
        var r = await FileDocument.OpenAsync(path, "test-haslo", false);
        Assert.Equal(OpenStatus.Ok, r.Status);
        using var doc = r.Document!;
        Assert.True(doc.Encrypted);
        Assert.False(doc.ReadOnly);
        Assert.Contains(doc.RootNode.Children!, n => n.Name == "modpack" && n.IsContainer);
        Assert.True(doc.TotalValues > 40, $"wartości: {doc.TotalValues}");
        Assert.True(doc.TotalSize > 0);
    }

    [AvaloniaFact]
    public async Task Open_WithoutPassword_AsksForIt_AndWrongPasswordIsReported()
    {
        string path = SampleFiles.Profiles();
        Assert.Equal(OpenStatus.NeedPassword, (await FileDocument.OpenAsync(path, null, false)).Status);
        Assert.Equal(OpenStatus.WrongPassword, (await FileDocument.OpenAsync(path, "zle", false)).Status);
    }

    [AvaloniaFact]
    public async Task Open_ReadOnlyAttribute_OpensReadOnlyWithReason()
    {
        string path = SampleFiles.Profiles();
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var r = await FileDocument.OpenAsync(path, "test-haslo", false);
            Assert.Equal(OpenStatus.Ok, r.Status);
            using var doc = r.Document!;
            Assert.True(doc.ReadOnly);
            Assert.False(doc.IsEditable);
            Assert.Contains("Tylko do odczytu", doc.ReadOnlyReason);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [AvaloniaFact]
    public async Task Edits_AreJournaled_Undoable_AndSurviveSaveAndReopen()
    {
        string path = SampleFiles.Profiles();
        var doc = (await FileDocument.OpenAsync(path, "test-haslo", false)).Document!;

        var modpack = doc.Reveal("main/modpack", isValue: false)!;
        doc.AddValue(modpack, "nowa", 42);
        doc.AddContainer(modpack, "pusty"); // pusty kontener nie trafi do pliku
        var renamed = doc.Rename(doc.Reveal("main/modpack/k7Qx2", isValue: false)!, "k7Qx2_nowy");
        Assert.Equal("k7Qx2_nowy", renamed.Name);
        doc.SetValue(doc.Reveal("main/modpack/Ab3De/version", isValue: true)!, "9.9.9");
        doc.Delete(doc.Reveal("main/folders/2", isValue: false)!);
        var copy = doc.Duplicate(doc.Reveal("main/mcDefault/RAM", isValue: true)!);
        Assert.Equal("RAM_kopia", copy.Name);
        Assert.Equal(6, doc.Journal.Count);

        Assert.True(doc.Undo()); // cofa duplikat
        Assert.True(doc.Undo()); // przywraca folders/2
        Assert.Contains(doc.Root["folders"].GetContainers(), c => c.ContainerName == "2");
        Assert.DoesNotContain(doc.Root["mcDefault"].GetValues(), v => v.ValueName == "RAM_kopia");
        Assert.Equal(4, doc.Journal.Count);

        doc.Save();
        Assert.False(doc.IsDirty);
        doc.Dispose();

        using var again = (await FileDocument.OpenAsync(path, "test-haslo", false)).Document!;
        var m = again.Root;
        Assert.Equal(42, m["modpack"].Value("nowa").Get<int>());
        Assert.DoesNotContain(m["modpack"].GetContainers(), c => c.ContainerName == "k7Qx2");
        Assert.Equal("1.0.0", m["modpack"]["k7Qx2_nowy"].Value("version").Get<string>());
        Assert.Equal("9.9.9", m["modpack"]["Ab3De"].Value("version").Get<string>());
        Assert.Equal("Dysk zewnętrzny", m["folders"]["2"].Value("name").Get<string>());
        Assert.DoesNotContain(m["modpack"].GetContainers(), c => c.ContainerName == "pusty");
    }

    [AvaloniaFact]
    public async Task DiscardAll_RestoresExactBytes()
    {
        string path = SampleFiles.Profiles();
        using var doc = (await FileDocument.OpenAsync(path, "test-haslo", false)).Document!;
        string before = JsonExport.ToJson(doc.Root);

        doc.SetValue(doc.Reveal("main/mcDefault/RAM", true)!, 1);
        doc.Delete(doc.Reveal("main/types", false)!);
        doc.Rename(doc.Reveal("main/folders", false)!, "katalogi");
        doc.AddValue(doc.RootNode, "x", "y");
        doc.DiscardAll();

        Assert.Equal(before, JsonExport.ToJson(doc.Root));
        Assert.False(doc.IsDirty);
    }

    [AvaloniaFact]
    public async Task Search_FindsValuesInsideCollapsedContainers()
    {
        string path = SampleFiles.Profiles();
        using var doc = (await FileDocument.OpenAsync(path, "test-haslo", false)).Document!;
        await doc.SearchAsync("Paczki");
        Assert.NotNull(doc.SearchRows);
        Assert.Contains(doc.SearchRows!, n => n.IsMatch && n.Name == "dev_path");
        Assert.Equal(1, doc.SearchMatches);
        doc.ClearSearch();
        Assert.Null(doc.SearchRows);
    }

    [AvaloniaFact]
    public async Task Diff_ReportsAddedRemovedAndChanged()
    {
        string path = SampleFiles.Profiles();
        using var a = (await FileDocument.OpenAsync(path, "test-haslo", true)).Document!;
        var b = a.Root.ExtractToFrame();
        b.main["mcDefault"].Value("RAM").Set(8192);
        b.main["folders"]["2"].DropContainer();
        b.main.Value("nowa").Set(true);
        var diff = DnvDiff.Compare(a.Root, b.main);
        Assert.Contains(diff, d => d.Kind == DiffKind.Changed && d.Path == "main/mcDefault/RAM");
        Assert.Contains(diff, d => d.Kind == DiffKind.Removed && d.Path == "main/folders/2" && d.IsContainer);
        Assert.Contains(diff, d => d.Kind == DiffKind.Added && d.Path == "main/nowa");
        Assert.Equal(3, diff.Count);
    }

    [AvaloniaFact]
    public async Task TruncatedFile_IsReportedAsDamaged_AndDiagnosticsPinpointTheIndex()
    {
        string path = TestPaths.NewFile("damaged.dnv");
        var dnv = new DNV(path, -1);
        dnv.Open();
        for (int i = 0; i < 50; i++)
            dnv.main["data"].Value("v" + i).Set("tekst " + i);
        dnv.SaveAndClose();
        byte[] bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^40]);

        var r = await FileDocument.OpenAsync(path, null, false);
        Assert.Equal(OpenStatus.Damaged, r.Status);
        var steps = DnvDiagnostics.Analyze(path, null);
        var index = steps.Last();
        Assert.Equal("Indeks", index.Title);
        Assert.Equal(StepState.Error, index.State);
        Assert.Contains("poza sekcję danych", index.Detail);
    }

    [AvaloniaFact]
    public void ValueFormat_ParsesEveryTypeAndLibraryAcceptsIt()
    {
        var samples = new Dictionary<string, string>
        {
            ["String"] = "zażółć", ["Boolean"] = "true", ["Byte"] = "200", ["Int16"] = "-300", ["UInt16"] = "60000",
            ["Int32"] = "123456", ["UInt32"] = "4000000000", ["Int64"] = "-9000000000", ["UInt64"] = "18000000000000000000",
            ["Single"] = "0,75", ["Double"] = "3.14159", ["Decimal"] = "12.3456789012345678", ["DateTime"] = "2026-11-12 14:00:00",
            ["TimeSpan"] = "01:30:00", ["Guid"] = "3f2504e0-4f89-11d3-9a0c-0305e82c3301", ["Byte[]"] = "01 02 ff",
            ["Int32[]"] = "1, 2, 3", ["Int64[]"] = "4, 5", ["Double[]"] = "0.5, 1.25", ["String[]"] = "a\nb",
        };
        Assert.Equal(ValueFormat.Types.Length, samples.Count);
        var frame = new DNVFrame();
        foreach (var (type, text) in samples)
        {
            Assert.True(ValueFormat.TryParse(type, text, out var value, out string err), type + ": " + err);
            frame.main.Value(type).Set(value);
        }
        var back = new DNVFrame(frame.SendToByte()).main;
        Assert.Equal("zażółć", back.Value("String").Get<string>());
        Assert.Equal(new byte[] { 1, 2, 255 }, back.Value("Byte[]").Get<byte[]>());
        Assert.Equal(18000000000000000000UL, back.Value("UInt64").Get<ulong>());
        Assert.False(ValueFormat.TryParse("Byte", "300", out _, out _));
        Assert.False(ValueFormat.TryParse("Guid", Guid.Empty.ToString(), out _, out _));
    }
}
