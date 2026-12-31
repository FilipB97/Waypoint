using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Panel boczny: samoczynne zwijanie przy pulpicie zdalnym i ręczne decyzje; stan w wierszu serwera.</summary>
    public class PanelStateTests
    {
        [Fact]
        public void ZwijaSieSamTylkoPrzyPulpicieZdalnym()
        {
            var p = new PanelState(false);
            Assert.False(p.IsCollapsed(remoteScreen: false, autoCollapse: true));
            Assert.True(p.IsCollapsed(remoteScreen: true, autoCollapse: true));
            Assert.False(p.IsCollapsed(remoteScreen: true, autoCollapse: false));
        }

        [Fact]
        public void RecznaZmianaPrzyPulpicieZdalnymNieRuszaReszty()
        {
            var p = new PanelState(false);
            p.Set(false, remoteScreen: true, autoCollapse: true);   // rozwinięty przy RDP
            Assert.False(p.IsCollapsed(true, true));
            Assert.False(p.UserCollapsed);

            p.Set(true, remoteScreen: false, autoCollapse: true);   // zwinięty przy terminalu
            Assert.True(p.IsCollapsed(false, true));
            Assert.False(p.IsCollapsed(true, true));                // decyzja przy RDP zostaje
        }

        [Theory]
        [InlineData(RemoteProtocol.Rdp, true)]
        [InlineData(RemoteProtocol.Vnc, true)]
        [InlineData(RemoteProtocol.Glass, true)]
        [InlineData(RemoteProtocol.Ssh, false)]
        [InlineData(RemoteProtocol.Sftp, false)]
        [InlineData(RemoteProtocol.Rest, false)]
        public void PulpityZdalne(RemoteProtocol p, bool expected) => Assert.Equal(expected, PanelState.IsRemoteScreen(p));

        [Theory]
        [InlineData(RemoteProtocol.Ssh, ServerStatus.Offline, -1, true, true, RowStatus.Kind.Offline)]
        [InlineData(RemoteProtocol.Ssh, ServerStatus.Offline, -1, false, true, RowStatus.Kind.None)]     // jeszcze nie sprawdzony
        [InlineData(RemoteProtocol.Serial, ServerStatus.Offline, -1, true, true, RowStatus.Kind.None)]   // portu COM się nie sonduje
        [InlineData(RemoteProtocol.Rdp, ServerStatus.Online, 12, true, true, RowStatus.Kind.Latency)]
        [InlineData(RemoteProtocol.Rdp, ServerStatus.Online, 12, true, false, RowStatus.Kind.None)]      // działa: cisza
        public void StanWiersza(RemoteProtocol p, ServerStatus status, int ms, bool probed, bool latency, RowStatus.Kind expected)
            => Assert.Equal(expected, RowStatus.For(new ServerInfo { Protocol = p, Status = status, LatencyMs = ms }, probed, latency));

        [Fact]
        public void VncPrzezSshNieJestSondowany()
            => Assert.False(new ServerInfo { Protocol = RemoteProtocol.Vnc, SshServerId = "x" }.IsProbeable);
    }
}
