using System.Collections.Generic;
using System.Linq;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Zgłoszenia #284 (ponowne łączenie po restarcie serwera), #285 (paleta po aktualizacji)
    /// i #286 (sortowanie listy serwerów).</summary>
    public class Issues284to286Tests
    {
        [Theory]
        [InlineData(2055)]   // złe hasło
        [InlineData(3335)]   // konto zablokowane
        [InlineData(3847)]   // hasło wygasło
        public void OdrzuconePoswiadczeniaToBladLogowania(int reason)
            => Assert.True(RdpLogonFailure.IsCredentialError(reason));

        [Theory]
        [InlineData(1)]      // rozłączono lokalnie
        [InlineData(3)]      // rozłączone przez serwer
        [InlineData(264)]    // przekroczony czas
        [InlineData(516)]    // nie można połączyć gniazda (serwer się restartuje)
        [InlineData(2308)]   // gniazdo zamknięte
        public void BladSieciNieWymagaHasla(int reason)
            => Assert.False(RdpLogonFailure.IsCredentialError(reason));

        [Fact]
        public void WygladPorownywanyPoPresecie()
        {
            var a = new AppSettings { ThemeVariantDark = "ClaudeDark" };
            var b = new AppSettings();
            Assert.False(AppSettings.SameAppearance(a, b));
            Assert.True(AppSettings.SameAppearance(b, new AppSettings()));
            Assert.False(AppSettings.SameAppearance(null, b));   // odczyt w App się nie udał — nałóż ponownie
            b.ThemeVariantDark = "ClaudeDark";
            Assert.True(AppSettings.SameAppearance(a, b));
            b.Language = "en";
            Assert.False(AppSettings.SameAppearance(a, b));
        }

        private static ServerInfo S(string id, string name, string host = "h") => new ServerInfo { Id = id, Name = name, Host = host };

        [Fact]
        public void SortowanieAlfabetyczneNaturalne()
        {
            var list = new[] { S("1", "srv10"), S("2", "SRV2"), S("3", "alpha"), S("4", "", "beta.local") };
            var sorted = ServerSort.Apply(list, ServerSort.Name, null).Select(x => x.Id).ToArray();
            Assert.Equal(new[] { "3", "4", "2", "1" }, sorted);
        }

        [Fact]
        public void SortowanieOstatnioUzywane()
        {
            var list = new[] { S("a", "A"), S("b", "B"), S("c", "C"), S("d", "D") };
            var sorted = ServerSort.Apply(list, ServerSort.Recent, new List<string> { "c", "x", "a" }).Select(x => x.Id).ToArray();
            Assert.Equal(new[] { "c", "a", "b", "d" }, sorted);   // nieużywane w kolejności ręcznej
        }

        [Fact]
        public void SortowanieReczneZostawiaKolejnosc()
        {
            var list = new[] { S("b", "B"), S("a", "A") };
            Assert.Equal(new[] { "b", "a" }, ServerSort.Apply(list, ServerSort.Manual, null).Select(x => x.Id).ToArray());
            Assert.Equal(new[] { "b", "a" }, ServerSort.Apply(list, null, null).Select(x => x.Id).ToArray());
        }
    }
}
