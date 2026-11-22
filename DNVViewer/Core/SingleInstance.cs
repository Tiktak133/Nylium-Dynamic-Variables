using System.IO.Pipes;

namespace DNVViewer.Core;

/// <summary>
/// Jedno okno programu: drugie uruchomienie (np. dwuklik na kolejnym pliku .dnv) przekazuje ścieżki działającemu
/// programowi przez nazwany potok bieżącego użytkownika i od razu się kończy.
/// </summary>
internal static class SingleInstance
{
    private static string PipeName => "Nylium.DNVViewer.open." + string.Concat(Environment.UserName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));

    public static bool TryHandOver(string[] files)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(250);
            using var writer = new StreamWriter(client);
            foreach (string file in files)
                writer.WriteLine(Path.GetFullPath(file));
            writer.Flush();
            return true;
        }
        catch
        {
            return false; // nikt nie słucha — to jest pierwsze okno
        }
    }

    public static void Listen(Action<string[]> onFiles)
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server);
                    var files = new List<string>();
                    while (reader.ReadLine() is { } line)
                        if (line.Length > 0)
                            files.Add(line);
                    onFiles(files.ToArray());
                }
                catch
                {
                    Thread.Sleep(1000);
                }
            }
        }) { IsBackground = true, Name = "DNV Viewer: otwieranie plików" };
        thread.Start();
    }
}
