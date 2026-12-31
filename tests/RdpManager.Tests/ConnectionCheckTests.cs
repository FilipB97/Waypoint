using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    public class ConnectionCheckTests
    {
        [Theory]
        [InlineData(RemoteProtocol.Ssh, "SSH-2.0-OpenSSH_9.6\r\n", ServiceResult.Expected, "SSH-2.0-OpenSSH_9.6")]
        [InlineData(RemoteProtocol.Sftp, "Uwaga: monitorowane\r\nSSH-2.0-X\r\n", ServiceResult.Expected, "SSH-2.0-X")]
        [InlineData(RemoteProtocol.Ssh, "HTTP/1.1 400 Bad Request\r\n", ServiceResult.Different, "HTTP/1.1 400 Bad Request")]
        [InlineData(RemoteProtocol.Vnc, "RFB 003.008\n", ServiceResult.Expected, "RFB 003.008")]
        [InlineData(RemoteProtocol.Vnc, "SSH-2.0-X\r\n", ServiceResult.Different, "SSH-2.0-X")]
        [InlineData(RemoteProtocol.Ftp, "220 ProFTPD\r\n", ServiceResult.Expected, "220 ProFTPD")]
        [InlineData(RemoteProtocol.Telnet, "\u001b[2JRouter\u0007 login:", ServiceResult.Expected, "[2JRouter login:")]
        public void RozpoznajeUsluge(RemoteProtocol protocol, string reply, ServiceResult service, string banner)
            => Assert.Equal((service, banner), ConnectionCheck.Recognize(protocol, Encoding.UTF8.GetBytes(reply)));

        [Theory]
        [InlineData(2, "RDP, NLA")]
        [InlineData(8, "RDP, NLA")]
        [InlineData(1, "RDP, TLS")]
        [InlineData(0, "RDP")]
        public void RdpMowiJakieMaZabezpieczenie(byte selected, string banner)
        {
            var reply = new byte[] { 3, 0, 0, 19, 14, 0xD0, 0, 0, 0x34, 0x12, 0, 2, 0, 8, 0, selected, 0, 0, 0 };
            Assert.Equal((ServiceResult.Expected, banner), ConnectionCheck.Recognize(RemoteProtocol.Rdp, reply));
        }

        [Fact]
        public void DlugiBanerJestSkracany()
            => Assert.Equal(101, ConnectionCheck.Recognize(RemoteProtocol.Ftp, Encoding.ASCII.GetBytes("220 " + new string('x', 500))).Item2.Length);

        // server = null: przyjmuje połączenie i milczy do końca sprawdzania. Tylko wtedy limit czasu jest krótki, bo obciążona maszyna CI się spóźnia.
        private static async Task<ConnectionCheck> Check(RemoteProtocol protocol, Func<Socket, Task> server)
        {
            var done = new TaskCompletionSource();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = Task.Run(async () => { using var s = await listener.AcceptSocketAsync(); await (server?.Invoke(s) ?? done.Task); });
            var check = new ConnectionCheck("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, protocol, timeout: TimeSpan.FromSeconds(server == null ? 0.7 : 20));
            await check.RunAsync(null);
            done.SetResult();
            listener.Stop();
            await accept;
            return check;
        }

        [Fact]
        public async Task DzialajacySerwer()
        {
            // Powitanie w dwóch kawałkach, jak przez wolne łącze.
            var c = await Check(RemoteProtocol.Ssh, async s => { await s.SendAsync(Encoding.ASCII.GetBytes("SSH-2.0-")); await Task.Delay(50); await s.SendAsync(Encoding.ASCII.GetBytes("Test\r\n")); await Task.Delay(50); });
            Assert.Equal(CheckVerdict.Works, c.Verdict);
            Assert.Equal("SSH-2.0-Test", c.Banner);
            Assert.True(c.HostIsIp);
            Assert.Equal(CheckState.Ok, c.State(CheckStep.Service));
        }

        [Fact]
        public async Task OdRazuZamyka() => Assert.Equal(CheckVerdict.ServiceClosed, (await Check(RemoteProtocol.Ssh, _ => Task.CompletedTask)).Verdict);

        [Theory]
        [InlineData(RemoteProtocol.Ssh, CheckVerdict.ServiceSilent)]
        [InlineData(RemoteProtocol.Telnet, CheckVerdict.Works)]
        public async Task CiszaNaOtwartymPorcie(RemoteProtocol protocol, CheckVerdict verdict)
            => Assert.Equal(verdict, (await Check(protocol, null)).Verdict);

        [Fact]
        public async Task ZamknietyPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            // Windows ponawia odrzucone połączenie do lokalnego portu przez ok. 2 s, zanim zgłosi odmowę.
            var c = new ConnectionCheck("127.0.0.1", port, RemoteProtocol.Rdp);
            await c.RunAsync(null);
            Assert.Equal(CheckVerdict.PortClosed, c.Verdict);
            Assert.Equal(CheckState.Skipped, c.State(CheckStep.Service));
        }

        [Fact]
        public async Task NieznanaNazwaKonczySprawdzanie()
        {
            var steps = new List<CheckState>();
            var c = new ConnectionCheck("nie-ma-takiego.invalid", 22, RemoteProtocol.Ssh);
            await c.RunAsync(() => steps.Add(c.State(CheckStep.Name)));
            Assert.Equal(CheckVerdict.NameUnknown, c.Verdict);
            Assert.Equal(new[] { CheckState.Running, CheckState.Failed }, steps);
            Assert.Equal(CheckState.Skipped, c.State(CheckStep.Port));
        }
    }
}
