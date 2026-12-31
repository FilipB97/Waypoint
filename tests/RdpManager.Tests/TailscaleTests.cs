using System;
using System.IO;
using System.Linq;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    public class TailscaleTests
    {
        private static TailscaleStatus Sample() => TailscaleStatus.Parse(File.ReadAllText(SharedFile.Path("tailscale-status.json")));

        [Fact]
        public void TylkoKomputeryDoKtorychMoznaSiePolaczyc()
        {
            var s = Sample();
            Assert.True(s.Running);
            // Bez telefonu, wyjść Mullvad, cudzych komputerów i węzłów technicznych; najpierw włączone.
            Assert.Equal(new[] { "BIURO-PC", "Mac Studio", "nas-kolegi", "serwer" }, s.Devices.Select(d => d.Name));
            Assert.Equal(new[] { true, true, true, false }, s.Devices.Select(d => d.Online));
        }

        [Fact]
        public void AdresCzasIProtokol()
        {
            var d = Sample().Find("serwer.tail1234.ts.net");
            Assert.Equal(("serwer.tail1234.ts.net", "100.64.0.3", RemoteProtocol.Ssh), (d.Host, d.Ip, d.SuggestedProtocol));
            Assert.Equal(new DateTime(2026, 12, 30, 18, 5, 0, DateTimeKind.Utc), d.LastSeen);
            Assert.Equal(RemoteProtocol.Rdp, Sample().Find("100.64.0.4").SuggestedProtocol);
            Assert.Null(Sample().Find("mac-studio").LastSeen);   // zerowa data = włączony
        }

        [Theory]
        [InlineData("mac-studio", true)]
        [InlineData("MAC-STUDIO.tail1234.ts.net.", true)]
        [InlineData("100.64.0.2", true)]
        [InlineData("https://mac-studio.tail1234.ts.net/?x=1", true)]
        [InlineData("mac", false)]
        [InlineData("", false)]
        public void RozpoznajeSerwerZListy(string host, bool found) => Assert.Equal(found, Sample().Find(host)?.Name == "Mac Studio");

        [Theory]
        [InlineData("x.tail1234.ts.net", true)]
        [InlineData("100.64.0.1", true)]
        [InlineData("100.127.255.254", true)]
        [InlineData("100.128.0.1", false)]
        [InlineData("fd7a:115c:a1e0::5", true)]
        [InlineData("fd00::5", false)]
        [InlineData("example.com", false)]
        public void AdresyTailscale(string host, bool expected) => Assert.Equal(expected, TailscaleStatus.IsTailscaleHost(host));

        [Theory]
        [InlineData("{\"BackendState\":\"Stopped\"}", false, false)]
        [InlineData("{\"BackendState\":\"NeedsLogin\",\"Peer\":null}", false, true)]
        public void WylaczonyAlboNiezalogowany(string json, bool running, bool login)
        {
            var s = TailscaleStatus.Parse(json);
            Assert.Equal((running, login, 0), (s.Running, s.NeedsLogin, s.Devices.Count));
        }

        [Theory]
        [InlineData("example.com", TailscaleAdvice.None)]
        [InlineData("serwer", TailscaleAdvice.DeviceOffline)]
        [InlineData("100.64.0.4", TailscaleAdvice.DeviceOnline)]
        [InlineData("literowka.tail1234.ts.net", TailscaleAdvice.UnknownDevice)]
        public void PodpowiedzDlaDzialajacegoTailscale(string host, TailscaleAdvice advice) => Assert.Equal(advice, TailscaleStatus.Advise(host, Sample()));

        [Fact]
        public void PodpowiedzGdyTailscaleNieDziala()
        {
            const string host = "serwer.tail1234.ts.net";
            Assert.Equal(TailscaleAdvice.NotInstalled, TailscaleStatus.Advise(host, null));
            Assert.Equal(TailscaleAdvice.TurnedOff, TailscaleStatus.Advise(host, TailscaleStatus.Stopped));
            Assert.Equal(TailscaleAdvice.NeedsLogin, TailscaleStatus.Advise(host, TailscaleStatus.Parse("{\"BackendState\":\"NeedsLogin\"}")));
            Assert.Equal(TailscaleAdvice.None, TailscaleStatus.Advise("example.com", null));
        }

        [Theory]
        [InlineData("")]
        [InlineData("failed to connect to local tailscaled")]
        [InlineData("[]")]
        [InlineData("{\"BackendState\":5}")]
        public void ToNieJestOdpowiedzTailscale(string text) => Assert.Null(TailscaleStatus.Parse(text));
    }

    /// <summary>Pliki wspólne z testami Maca (tests/shared).</summary>
    internal static class SharedFile
    {
        public static string Path(string name)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string p = System.IO.Path.Combine(dir.FullName, "tests", "shared", name);
                if (File.Exists(p)) return p;
            }
            return System.IO.Path.Combine(Environment.GetEnvironmentVariable("WAYPOINT_REPO") ?? "", "tests", "shared", name);
        }
    }
}
