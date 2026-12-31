using System;
using Renci.SshNet;

namespace RdpManager
{
    /// <summary>
    /// Tunel SSH dla sesji VNC: losowy port na 127.0.0.1 → host:port widziany z serwera SSH. Żyje tyle co połączenie
    /// VNC. VNC samo nie szyfruje obrazu ani klawiszy, tunel to załatwia.
    /// </summary>
    public sealed class VncSshTunnel : IDisposable
    {
        private readonly SshClient _client;
        private readonly ForwardedPortLocal _port;

        private VncSshTunnel(SshClient client, ForwardedPortLocal port) { _client = client; _port = port; }

        public int LocalPort => (int)_port.BoundPort;

        /// <summary>Łączy klienta SSH i otwiera port (blokuje — wołać w tle). Przejmuje klienta na własność.</summary>
        public static VncSshTunnel Open(SshClient client, string host, int port)
        {
            ForwardedPortLocal forward = null;
            try
            {
                client.KeepAliveInterval = TimeSpan.FromSeconds(30);   // zerwane łącze zamknie też sesję VNC
                client.Connect();
                forward = new ForwardedPortLocal("127.0.0.1", 0, host, (uint)port);
                client.AddForwardedPort(forward);
                forward.Start();
                return new VncSshTunnel(client, forward);
            }
            catch
            {
                try { forward?.Dispose(); } catch { }
                client.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { _port.Stop(); } catch { }
            try { _port.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }
    }
}
