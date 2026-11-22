using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace AdvancedDNV.Tests
{
    public class DNVViewerLinkTests : DNVTestBase
    {
        public DNVViewerLinkTests(ITestOutputHelper output) : base(output) { }

        [Fact]
        public void Envelope_RoundTrip_KeepsSenderFieldsAndPayload()
        {
            var frame = new DNVFrame();
            frame.main["control"].Value("com").Set("login");
            frame.main["data"].Value("n").Set(1234);

            var when = new DateTime(2026, 11, 12, 13, 2, 11, DateTimeKind.Utc);
            byte[] bytes = ViewerLink.BuildEnvelope(frame.SendToByte(), "przed wysłaniem", "NTLS", DNVLevel.Error,
                "SendAsyncWait", @"C:\src\NTLS.cs", 289, 8812, "Nylium Launcher", 14, when, 3);

            var envelope = new DNVFrame(bytes).main;
            Assert.Equal(ViewerLink.ProtocolVersion, envelope.Value(ViewerLink.KeyVersion).Get<int>());
            Assert.Equal("przed wysłaniem", envelope.Value(ViewerLink.KeyLabel).Get<string>());
            Assert.Equal("NTLS", envelope.Value(ViewerLink.KeyChannel).Get<string>());
            Assert.Equal((byte)DNVLevel.Error, envelope.Value(ViewerLink.KeyLevel).Get<byte>());
            Assert.Equal(289, envelope.Value(ViewerLink.KeyLine).Get<int>());
            Assert.Equal(8812, envelope.Value(ViewerLink.KeyPid).Get<int>());
            Assert.Equal(when.Ticks, envelope.Value(ViewerLink.KeyTime).Get<DateTime>().Ticks);
            Assert.Equal(3, envelope.Value(ViewerLink.KeyDropped).Get<long>());

            var inner = new DNVFrame(envelope.Value(ViewerLink.KeyPayload).Get<byte[]>()!).main;
            Assert.Equal("login", inner["control"].Value("com").Get<string>());
            Assert.Equal(1234, inner["data"].Value("n").Get<int>());
        }

        [Fact]
        public async Task Send_WithListeningViewer_DeliversFrameThroughPipe()
        {
            using var server = new NamedPipeServerStream(ViewerLink.PipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Task waiting = server.WaitForConnectionAsync(timeout.Token);
            while (!ViewerLink.ShouldSend()) // wątek łączący próbuje co sekundę
                await Task.Delay(50, timeout.Token);
            await waiting;

            var frame = new DNVFrame();
            frame.main.Value("hello").Set("viewer");
            ViewerLink.Send(() => frame.SendToByte(), "test", null, DNVLevel.Info, "member", "file.cs", 7);

            byte[] header = new byte[4];
            await server.ReadExactlyAsync(header, timeout.Token);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            Assert.InRange(length, 1, ViewerLink.MaxMessageBytes);

            byte[] message = new byte[length];
            await server.ReadExactlyAsync(message, timeout.Token);

            var envelope = new DNVFrame(message).main;
            Assert.Equal("test", envelope.Value(ViewerLink.KeyLabel).Get<string>());
            Assert.Equal(7, envelope.Value(ViewerLink.KeyLine).Get<int>());
            Assert.Equal(Environment.ProcessId, envelope.Value(ViewerLink.KeyPid).Get<int>());
            var inner = new DNVFrame(envelope.Value(ViewerLink.KeyPayload).Get<byte[]>()!).main;
            Assert.Equal("viewer", inner.Value("hello").Get<string>());
        }
    }
}
