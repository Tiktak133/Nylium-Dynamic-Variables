using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace AdvancedDNV
{
    /// <summary> Poziom ramki wysłanej do podglądu. Ustawia go nadawca — podgląd nie zgaduje go z treści ramki. </summary>
    public enum DNVLevel : byte
    {
        Info    = 0,
        Warning = 1,
        Error   = 2,
    }

    /// <summary>
    /// Wysyłanie ramek do programu DNV Viewer w czasie debugowania.
    /// <para>
    /// Metody mają <c>[Conditional("DEBUG")]</c>: w buildzie Release kompilator usuwa całe wywołanie (razem z obliczaniem
    /// argumentów). W Debug, gdy podgląd nie odbiera albo nie jest zainstalowany, wywołanie wraca od razu — sprawdza
    /// tylko jedną flagę. Plik, linię i metodę wywołania dokłada kompilator.
    /// </para>
    /// </summary>
    public static class DNVViewerExtensions
    {
        /// <summary> Wyłącza wysyłanie w tym procesie (np. w testach, które nie mają nic wysyłać) </summary>
        public static bool Enabled { get; set; } = true;

        /// <summary> Wysyła kopię ramki do podglądu (jeśli ten odbiera) </summary>
        /// <param name="label">Etykieta widoczna na liście, np. "przed wysłaniem"</param>
        /// <param name="channel">Dowolna grupa, np. "NTLS" — po niej można filtrować</param>
        /// <param name="level">Poziom ramki; Error wyróżnia ją na liście</param>
        [Conditional("DEBUG")]
        public static void SendToViewer(this DNVFrame frame, string label, string? channel = null, DNVLevel level = DNVLevel.Info,
            [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            if (Enabled && ViewerLink.ShouldSend())
                ViewerLink.Send(() => frame.SendToByte(), label, channel, level, member, file, line);
        }

        /// <summary> Wysyła kopię kontenera (jako Main nowej ramki) do podglądu (jeśli ten odbiera) </summary>
        [Conditional("DEBUG")]
        public static void SendToViewer(this Container container, string label, string? channel = null, DNVLevel level = DNVLevel.Info,
            [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            if (Enabled && ViewerLink.ShouldSend())
                ViewerLink.Send(() => container.ExtractToFrame().SendToByte(), label, channel, level, member, file, line);
        }
    }

    /// <summary>
    /// Połączenie z DNV Viewer: nazwany potok tylko dla bieżącego użytkownika. Wiadomość = [4B długość LE][koperta],
    /// koperta to zwykła ramka DNV (pola niżej), a ramka użytkownika siedzi w niej jako bajty "payload".
    /// Wysyłaniem zajmuje się jeden wątek w tle; kolejka ma limit, a nadmiar jest liczony jako utracony — wywołujący nigdy nie czeka.
    /// </summary>
    internal static class ViewerLink
    {
        internal const int ProtocolVersion = 1;
        internal const int MaxMessageBytes = 256 << 20;

        private const int  QueueLimitMessages = 10_000;
        private const long QueueLimitBytes    = 64L << 20;
        private const int  ReconnectDelayMs   = 1000;

        // Pola koperty
        internal const string KeyVersion = "v",       KeyLabel   = "label",   KeyChannel = "channel", KeyLevel   = "level";
        internal const string KeyMember  = "member",  KeyFile    = "file",    KeyLine    = "line",    KeyPid     = "pid";
        internal const string KeyProcess = "process", KeyThread  = "thread",  KeyTime    = "time",    KeyDropped = "dropped";
        internal const string KeyPayload = "payload";

        internal static string PipeName { get; } = "Nylium.DNVViewer.v1." + SafeName(Environment.UserName);

        private static readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(QueueLimitMessages) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        private static int  _started;
        private static volatile bool _connected;
        private static long _dropped;
        private static long _queuedBytes;
        private static string? _processName;

        /// <summary> Czy podgląd jest połączony (uruchamia wątek łączący przy pierwszym użyciu) </summary>
        internal static bool ShouldSend()
        {
            if (Volatile.Read(ref _started) == 0)
                Start();
            return _connected;
        }

        internal static bool IsConnected => _connected;
        internal static long Dropped     => Interlocked.Read(ref _dropped);

        internal static void Send(Func<byte[]> payload, string label, string? channel, DNVLevel level, string member, string file, int line)
        {
            byte[] message;
            try
            {
                message = BuildEnvelope(payload(), label, channel, level, member, file, line,
                    Environment.ProcessId, ProcessName(), Environment.CurrentManagedThreadId, DateTime.UtcNow, Dropped);
            }
            catch
            {
                Interlocked.Increment(ref _dropped); // np. ramka zmieniana równolegle — debugowanie nie może wywrócić programu
                return;
            }

            if (Interlocked.Add(ref _queuedBytes, message.Length) > QueueLimitBytes || !Queue.Writer.TryWrite(message))
            {
                Interlocked.Add(ref _queuedBytes, -message.Length);
                Interlocked.Increment(ref _dropped);
            }
        }

        internal static byte[] BuildEnvelope(byte[] payload, string label, string? channel, DNVLevel level, string member, string file,
            int line, int pid, string process, int thread, DateTime timeUtc, long dropped)
        {
            var envelope = new DNVFrame();
            var m = envelope.main;
            m.Value(KeyVersion).Set(ProtocolVersion);
            m.Value(KeyLabel).Set(label ?? string.Empty);
            m.Value(KeyChannel).Set(channel ?? string.Empty);
            m.Value(KeyLevel).Set((byte)level);
            m.Value(KeyMember).Set(member ?? string.Empty);
            m.Value(KeyFile).Set(file ?? string.Empty);
            m.Value(KeyLine).Set(line);
            m.Value(KeyPid).Set(pid);
            m.Value(KeyProcess).Set(process ?? string.Empty);
            m.Value(KeyThread).Set(thread);
            m.Value(KeyTime).Set(timeUtc);
            if (dropped > 0)
                m.Value(KeyDropped).Set(dropped);
            m.Value(KeyPayload).Set(payload);
            return envelope.SendToByte();
        }

        private static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;

            // Na telefonach i w przeglądarce nie ma podglądu ani nazwanych potoków
            if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
                return;

            // Pierwsza próba od razu, w wątku wywołującym — inaczej ramki z pierwszej sekundy przepadałyby, choć podgląd
            // działa. Bez podglądu to jedna nieudana próba otwarcia potoku (ułamek milisekundy, raz na cały proces).
            var first = TryConnect();
            if (first != null)
                _connected = true;

            new Thread(() => Run(first)) { IsBackground = true, Name = "DNV Viewer link", Priority = ThreadPriority.BelowNormal }.Start();
        }

        private static NamedPipeClientStream? TryConnect()
        {
            var candidate = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            try
            {
                candidate.Connect(0); // jedna próba — brak podglądu kończy się od razu wyjątkiem
                return candidate;
            }
            catch
            {
                candidate.Dispose();
                return null;
            }
        }

        private static void Run(NamedPipeClientStream? pipe)
        {
            byte[] header = new byte[4];

            while (true)
            {
                try
                {
                    if (pipe == null)
                    {
                        pipe = TryConnect();
                        if (pipe == null)
                        {
                            Thread.Sleep(ReconnectDelayMs);
                            continue;
                        }
                        _connected = true;
                    }

                    if (!Queue.Reader.TryRead(out var message))
                    {
                        Queue.Reader.WaitToReadAsync().AsTask().Wait(ReconnectDelayMs);
                        continue;
                    }

                    Interlocked.Add(ref _queuedBytes, -message.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(header, message.Length);
                    pipe.Write(header);
                    pipe.Write(message);
                }
                catch
                {
                    // Podgląd zamknięty albo wyłączył odbieranie: to, co czeka w kolejce, przepada (i jest liczone)
                    _connected = false;
                    pipe?.Dispose();
                    pipe = null;
                    while (Queue.Reader.TryRead(out var lost))
                    {
                        Interlocked.Add(ref _queuedBytes, -lost.Length);
                        Interlocked.Increment(ref _dropped);
                    }
                    Thread.Sleep(ReconnectDelayMs);
                }
            }
        }

        private static string ProcessName()
        {
            if (_processName != null)
                return _processName;
            try
            {
                using var p = Process.GetCurrentProcess();
                return _processName = p.ProcessName;
            }
            catch
            {
                return _processName = "?";
            }
        }

        private static string SafeName(string name)
        {
            Span<char> buffer = stackalloc char[Math.Min(name.Length, 64)];
            int n = 0;
            foreach (char c in name)
            {
                if (n == buffer.Length)
                    break;
                buffer[n++] = char.IsAsciiLetterOrDigit(c) ? c : '_';
            }
            return new string(buffer[..n]);
        }
    }
}
