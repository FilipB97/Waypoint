using System;
using System.Linq;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    public class ConnectionHistoryTests
    {
        private static readonly ServerInfo Web = new ServerInfo { Name = "web (stary)", Host = "10.0.0.1", Port = 22, Username = "a" };
        private static readonly DateTime T = new DateTime(2026, 5, 4, 9, 0, 0);
        private static string Line(int min, string ev, ServerInfo s) => RdpUtils.FormatConnectionLog(T.AddMinutes(min), ev, s);

        [Fact]
        public void LiczyCzasIUkladaOdNajnowszego()
        {
            var h = ConnectionHistory.For(Web, new[]
            {
                Line(0, "CONNECTED", Web), Line(47, "DISCONNECTED", Web),
                Line(60, "FAILED", Web),
                Line(90, "CONNECTED", Web)
            }, 5);
            Assert.Equal(2, h.Count);
            Assert.Equal(T.AddMinutes(90), h[0].Start);
            Assert.Null(h[0].Length);
            Assert.Equal(TimeSpan.FromMinutes(47), h[1].Length);
        }

        [Fact]
        public void PomijaInneSerweryIUszkodzoneLinie()
        {
            var inny = new ServerInfo { Name = "web (stary)", Host = "10.0.0.1", Port = 2222 };
            var dluzszy = new ServerInfo { Name = "web (stary) 2", Host = "10.0.0.1", Port = 22 };
            var h = ConnectionHistory.For(Web, new[] { null, "", "śmieci", Line(0, "CONNECTED", inny), Line(1, "CONNECTED", dluzszy) }, 5);
            Assert.Empty(h);
        }

        [Fact]
        public void ZmianaLoginuNieGubiHistorii()
        {
            var potem = new ServerInfo { Name = Web.Name, Host = Web.Host, Port = Web.Port, Username = "root", Domain = "D" };
            Assert.Single(ConnectionHistory.For(potem, new[] { Line(0, "CONNECTED", Web) }, 5));
        }

        [Fact]
        public void OstatnieUzycieLiczyTylkoUdanePolaczenia()
        {
            var inny = new ServerInfo { Name = "inny", Host = "h", Port = 1 };
            var used = ConnectionHistory.LastUsed(new[] { Web, inny }, new[] { null, "śmieci", Line(0, "CONNECTED", Web), Line(5, "CONNECTED", Web), Line(9, "FAILED", Web), Line(9, "FAILED", inny) });
            Assert.Equal(T.AddMinutes(5), Assert.Single(used).Value);
        }

        [Fact]
        public void OgraniczaLiczbeWpisow()
            => Assert.Equal(3, ConnectionHistory.For(Web, Enumerable.Range(0, 9).Select(i => Line(i, "CONNECTED", Web)), 3).Count);

        private static ServerInfo S(string name, string group, RemoteProtocol p = RemoteProtocol.Ssh, bool pinned = false)
            => new ServerInfo { Name = name, Group = group, Protocol = p, Pinned = pinned, Status = ServerStatus.Offline };

        [Fact]
        public void ZestawToGrupaOdDwochDoDziesieciuSerwerow()
        {
            var all = new[] { S("a", "Dwa"), S("b", "Dwa"), S("c", "Jeden"), S("d", "Rest"), S("e", "Rest", RemoteProtocol.Rest), S("f", null), S("g", null) }
                .Concat(Enumerable.Range(0, HomeModel.MaxSet + 1).Select(i => S("x" + i, "Duza")));
            var set = Assert.Single(HomeModel.Sets(all));
            Assert.Equal("Dwa", set.Name);
            Assert.Equal(2, set.Servers.Count);
        }

        [Fact]
        public void DoSprawdzeniaTylkoPrzypieteIOstatnie()
        {
            var pinned = S("p", "G", pinned: true);
            var recent = S("r", "G");
            var other = S("o", "G");
            var com = S("c", "G", RemoteProtocol.Serial, pinned: true);
            var all = new[] { pinned, recent, other, com };
            Assert.Equal(new[] { pinned, recent }, HomeModel.Unreachable(all, new[] { recent }, _ => true));
            Assert.Empty(HomeModel.Unreachable(all, new[] { recent }, _ => false));   // przed pierwszym sprawdzeniem
        }
    }
}
