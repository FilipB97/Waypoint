using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    public class SshAgentTests
    {
        private sealed class FakeAgent : ISshAgentTransport
        {
            public readonly List<byte[]> Requests = new List<byte[]>();
            public Func<byte[], byte[]> Reply;
            public byte[] Exchange(byte[] request) { Requests.Add(request); return Reply(request); }
        }

        private static byte[] Bytes(params object[] parts)
        {
            var m = new MemoryStream();
            foreach (var p in parts)
                switch (p)
                {
                    case byte b: m.WriteByte(b); break;
                    case int n: m.Write(new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n }); break;
                    case string s: m.Write(Bytes(Encoding.UTF8.GetBytes(s))); break;
                    case byte[] a: m.Write(Bytes(a.Length)); m.Write(a); break;
                }
            return m.ToArray();
        }

        private static FakeAgent WithKeys(params string[] types)
            => new FakeAgent { Reply = _ => Bytes(new object[] { (byte)12, types.Length }.Concat(types.SelectMany(t => new object[] { Bytes(t, "dane"), "klucz " + t })).ToArray()) };

        [Fact]
        public void ListaKluczyZNazwami()
        {
            var agent = WithKeys("ssh-ed25519", "ssh-rsa");
            var keys = SshAgent.LoadKeys(new[] { agent });
            Assert.Equal(new[] { "klucz ssh-ed25519", "klucz ssh-rsa" }, keys.Select(k => k.Comment));
            Assert.Equal(new byte[] { 11 }, agent.Requests.Single());
        }

        [Fact]
        public void RsaNajpierwSha2_PotemStaryWariant()
        {
            var rsa = SshAgent.LoadKeys(new[] { WithKeys("ssh-rsa") }).Single();
            Assert.Equal(new[] { "rsa-sha2-512", "ssh-rsa" }, rsa.HostKeyAlgorithms.Select(a => a.Name));
        }

        [Theory]
        [InlineData("ssh-rsa", 4)]
        [InlineData("ssh-ed25519", 0)]
        public void PodpisIdzieDoAgentaZWlasciwaFlaga(string type, int flags)
        {
            var agent = WithKeys(type);
            var key = SshAgent.LoadKeys(new[] { agent }).Single();
            agent.Reply = _ => Bytes((byte)14, new byte[] { 7, 8, 9 });
            Assert.Equal(new byte[] { 7, 8, 9 }, key.HostKeyAlgorithms.First().Sign(new byte[] { 1, 2 }));
            Assert.Equal(Bytes((byte)13, Bytes(type, "dane"), new byte[] { 1, 2 }, flags), agent.Requests.Last());
        }

        [Fact]
        public void TenSamKluczZDwochAgentowLiczySieRaz()
            => Assert.Single(SshAgent.LoadKeys(new[] { WithKeys("ssh-ed25519"), WithKeys("ssh-ed25519") }));

        [Fact]
        public void NieczynnyAgentNiePrzeszkadzaDrugiemu()
        {
            var dead = new FakeAgent { Reply = _ => throw new TimeoutException() };
            Assert.Single(SshAgent.LoadKeys(new[] { dead, WithKeys("ssh-ed25519") }));
        }

        [Fact]
        public void BrakAgentaToCoInnegoNizBrakKluczy()
        {
            var dead = new FakeAgent { Reply = _ => throw new IOException() };
            Assert.False(Assert.Throws<SshAgentException>(() => SshAgent.LoadKeys(new[] { dead })).Empty);
            Assert.True(Assert.Throws<SshAgentException>(() => SshAgent.LoadKeys(new[] { dead, WithKeys() })).Empty);
        }

        [Theory]
        [InlineData(new byte[] { })]
        [InlineData(new byte[] { 5 })]                                  // odmowa
        [InlineData(new byte[] { 12, 0, 0, 0, 2, 0, 0, 0, 9, 1 })]      // ucięta lista
        [InlineData(new byte[] { 12, 0, 0, 0, 1, 255, 255, 255, 255 })] // absurdalna długość
        public void ZepsutaOdpowiedzToBrakAgenta(byte[] reply)
            => Assert.Throws<SshAgentException>(() => SshAgent.LoadKeys(new[] { new FakeAgent { Reply = _ => reply } }));

        [Theory]
        [InlineData(RemoteProtocol.Ssh, "x", true)]
        [InlineData(RemoteProtocol.Sftp, "x", true)]
        [InlineData(RemoteProtocol.Vnc, "x", true)]
        [InlineData(RemoteProtocol.Rdp, "x", false)]
        [InlineData(RemoteProtocol.Ssh, "", false)]
        [InlineData(RemoteProtocol.Rdp, "", false)]
        public void PrzezInnySerwerTylkoTamGdzieToDziala(RemoteProtocol protocol, string via, bool over)
        {
            var s = new ServerInfo { Protocol = protocol, SshServerId = via };
            Assert.Equal(over, s.IsOverSsh);
            Assert.Equal(!over, s.IsProbeable);   // adres za serwerem pośrednim nie jest „offline", tylko niewidoczny stąd
        }
    }
}
