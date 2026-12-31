using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RdpManager.Core.Rfb;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Cały widok VNC z prawdziwym klientem: obraz trafia do bitmapy, kursor zmienia kształt, tryb 1:1 działa.</summary>
    public class VncViewTests
    {
        [Fact]
        public void PokazujeObrazIKursorSerwera()
        {
            Exception error = null;
            var t = new Thread(() =>
            {
                try { Check(); }
                catch (Exception ex) { error = ex; }
                finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            Assert.True(t.Join(30000), "test nie skończył się na czas");
            if (error != null) throw new Xunit.Sdk.XunitException(error.ToString());
        }

        private static void Check()
        {
            const int w = 40, h = 30;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var stop = new ManualResetEventSlim();
            var server = Task.Run(() =>
            {
                using var tcp = listener.AcceptTcpClient();
                var s = tcp.GetStream();
                void Out(params int[] b) => s.Write(b.Select(x => (byte)x).ToArray());
                void In(int n) => s.ReadExactly(new byte[n]);
                Out("RFB 003.008\n".Select(c => (int)c).ToArray()); In(12);
                Out(1, 1); In(1); Out(0, 0, 0, 0); In(1);
                Out(new[] { 0, w, 0, h }.Concat(new int[16]).Concat(new int[4]).ToArray());
                In(20); In(4 + 11 * 4); In(10);
                // Kursor 2×2 i cały ekran czerwony (B, G, R, 0).
                Out(new[] { 0, 0, 0, 2, 0, 1, 0, 1, 0, 2, 0, 2, 0xFF, 0xFF, 0xFF, 0x11 }.Concat(Enumerable.Repeat(255, 16)).Concat(new[] { 0xC0, 0xC0 }).ToArray());
                Out(new[] { 0, 0, 0, 0, 0, w, 0, h, 0, 0, 0, 0 }.Concat(Enumerable.Range(0, w * h * 4).Select(i => i % 4 == 2 ? 255 : 0)).ToArray());
                stop.Wait(20000);
            });

            var view = new VncView { ShareClipboard = false };
            Exception drawError = null;
            view.DrawFailed += ex => drawError = ex;
            view.Measure(new Size(400, 300));
            view.Arrange(new Rect(0, 0, 400, 300));
            var image = (Image)((ScrollViewer)view.Child).Content;

            using var client = new RfbClient();
            view.Client = client;
            client.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "");
            client.Start();
            Pump(() => image.Source != null && image.Cursor != null && image.Cursor != Cursors.Arrow);
            Assert.Null(drawError);

            var bitmap = Assert.IsAssignableFrom<BitmapSource>(image.Source);
            var px = new int[w * h];
            bitmap.CopyPixels(px, w * 4, 0);
            Assert.All(px, p => Assert.Equal(0xFF0000, p & 0xFFFFFF));
            Assert.NotEqual(Cursors.Arrow, image.Cursor);

            // Dopasowanie: cały ekran w oknie, z zachowaniem proporcji.
            Assert.Equal(Stretch.Uniform, image.Stretch);
            view.ActualSize = true;
            double dpi = VisualTreeHelper.GetDpi(view).DpiScaleX;
            Assert.Equal(w / dpi, image.Width, 3);
            Assert.Equal(h / dpi, image.Height, 3);
            view.ActualSize = false;
            Assert.True(double.IsNaN(image.Width));

            view.Client = null;
            Assert.Equal(Cursors.Arrow, image.Cursor);
            client.Close();
            stop.Set();
            listener.Stop();
        }

        private static void Pump(Func<bool> until)
        {
            var end = DateTime.UtcNow.AddSeconds(10);
            while (!until() && DateTime.UtcNow < end)
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Thread.Sleep(10);
            }
        }
    }
}
