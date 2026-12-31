using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RdpManager.Core;
using RdpManager.Core.Rfb;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Klient VNC rozmawia z małym serwerem na pętli zwrotnej: zmiana rozdzielczości, kursor, obraz, schowek.</summary>
    public class RfbClientTests
    {
        private static void W(Stream s, params int[] bytes) { foreach (int b in bytes) s.WriteByte((byte)b); }
        private static void W16(Stream s, params int[] v) { foreach (int x in v) W(s, x >> 8, x); }
        private static void W32(Stream s, int v) => W(s, v >> 24, v >> 16, v >> 8, v);
        private static byte[] R(Stream s, int n) { var b = new byte[n]; s.ReadExactly(b); return b; }

        private static void Rect(Stream s, int x, int y, int w, int h, int enc) { W16(s, x, y, w, h); W32(s, enc); }
        private static void Send(Stream s, Action<MemoryStream> build) { var ms = new MemoryStream(); build(ms); s.Write(ms.ToArray()); }

        // Zwraca kolejną prośbę o obraz [przyrostowa, szerokość, wysokość]; inne komunikaty klienta pomija.
        private static (bool Incremental, int W, int H) NextRequest(Stream s)
        {
            while (true)
            {
                int type = R(s, 1)[0];
                if (type == 3) { var m = R(s, 9); return (m[0] != 0, m[5] << 8 | m[6], m[7] << 8 | m[8]); }
                R(s, type == 4 ? 7 : type == 5 ? 5 : throw new InvalidDataException("typ " + type));
            }
        }

        private static async Task Run(Action<NetworkStream> server, Action<RfbClient, Func<bool, bool>> client, string version = "RFB 003.889\n")
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var serverTask = Task.Run(() =>
            {
                using var tcp = listener.AcceptTcpClient();
                tcp.ReceiveTimeout = 10000;
                var s = tcp.GetStream();
                s.Write(Encoding.ASCII.GetBytes(version));
                Assert.Equal("RFB 003.008\n", Encoding.ASCII.GetString(R(s, 12)));
                W(s, 1, 1); R(s, 1); W32(s, 0);          // bez hasła
                R(s, 1);
                Send(s, m => { W16(m, 4, 3); m.Write(new byte[16]); W32(m, 3); W(m, 'M', 'a', 'c'); });
                R(s, 20);
                var enc = R(s, 4);
                R(s, (enc[2] << 8 | enc[3]) * 4);
                server(s);
            });
            using var c = new RfbClient();
            try { client(c, _ => { c.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ""); c.Start(); return true; }); }
            finally { c.Close(); listener.Stop(); }
            await serverTask.WaitAsync(TimeSpan.FromSeconds(15));
        }

        [Fact]
        public async Task PoZmianieRozdzielczosciProsiOCalyObrazWNowymRozmiarze()
        {
            var done = new ManualResetEventSlim();
            await Run(s =>
            {
                Assert.Equal((false, 4, 3), NextRequest(s));
                Send(s, m => { W(m, 0, 0); W16(m, 1); Rect(m, 0, 0, 6, 5, -223); });
                Assert.Equal((false, 6, 5), NextRequest(s));   // RemoteViewing prosiło tu o przyrost w starym rozmiarze
                Send(s, m => { W(m, 0, 0); W16(m, 1); Rect(m, 5, 4, 1, 1, 0); W(m, 3, 2, 1, 0); });
                Assert.Equal((true, 6, 5), NextRequest(s));
                done.Set();
            }, (c, connect) =>
            {
                connect(true);
                Assert.Equal("Mac", c.DesktopName);
                Assert.True(done.Wait(10000));
                Assert.Equal(6, c.Framebuffer.Width);
                Assert.Equal(0x010203, c.Framebuffer.Pixels[29]);
            });
        }

        [Fact]
        public async Task KursorObrazZrleISchowek()
        {
            RfbCursor cursor = null; string clip = null; var got = new CountdownEvent(3);
            await Run(s =>
            {
                NextRequest(s);
                var z = new MemoryStream();
                using (var deflate = new ZLibStream(z, CompressionLevel.Fastest, true))
                {
                    // Paleta 2 kolorów, po bicie na piksel, każdy wiersz od nowego bajtu.
                    W(deflate, 2, 0, 0, 255, 255, 0, 0, 0b01010000, 0b10100000, 0b11110000);
                    deflate.Flush();
                }
                Send(s, m =>
                {
                    W(m, 0, 0); W16(m, 2);
                    Rect(m, 1, 0, 2, 1, -239); W(m, 30, 20, 10, 0, 9, 9, 9, 0); W(m, 0b10000000);
                    Rect(m, 0, 0, 4, 3, 16); W32(m, (int)z.Length); m.Write(z.ToArray());
                    var text = Encoding.UTF8.GetBytes("żółć\nx");
                    W(m, 3, 0, 0, 0); W32(m, text.Length); m.Write(text);
                });
                Assert.True(got.Wait(10000));
            }, (c, connect) =>
            {
                c.CursorChanged += (o, x) => { cursor = x; got.Signal(); };
                c.FramebufferChanged += (o, x) => got.Signal();
                c.ClipboardReceived += (o, x) => { clip = x; got.Signal(); };
                connect(true);
                Assert.True(got.Wait(10000));
                Assert.Equal((1, 0), (cursor.HotX, cursor.HotY));
                Assert.Equal(new[] { unchecked((int)0xFF0A141E), 0 }, cursor.Argb);
                const int red = 0xFF0000, blue = 0x0000FF;
                Assert.Equal(new[] { red, blue, red, blue, blue, red, blue, red, blue, blue, blue, blue }, c.Framebuffer.Pixels);
                Assert.Equal("żółć\r\nx", clip);
            });
        }

        [Fact]
        public void BrakSerweraToBladSieci()
        {
            var ex = Assert.Throws<RfbException>(() => new RfbClient().Connect("127.0.0.1", 1, ""));
            Assert.Equal(RfbError.Network, ex.Error);
        }

        [Fact]
        public void SchowekPoZaLatin1IdzieWUtf8()
        {
            Assert.Equal(new byte[] { 0xE9 }, RfbClipboard.EncodePlain("é"));
            Assert.Equal(Encoding.UTF8.GetBytes("ą\n"), RfbClipboard.EncodePlain("ą\r\n"));
            Assert.Equal("é", RfbClipboard.DecodePlain(new byte[] { 0xE9 }));
        }

        [Theory]
        [InlineData(32, 32, 1.0, 1.0, 1.0)]     // jak obraz
        [InlineData(32, 48, 0.25, 1.0, 0.5)]    // mocno zmniejszony ekran: kursor nie schodzi poniżej 24
        [InlineData(256, 256, 1.0, 1.0, 0.5)]   // i nie przekracza 128
        [InlineData(24, 24, 0.5, 2.0, 2.0)]     // granice w punktach, nie pikselach
        public void SkalaKursora(int w, int h, double image, double dpi, double expected)
            => Assert.Equal(expected, VncInput.CursorScale(w, h, image, dpi), 3);
    }
}
