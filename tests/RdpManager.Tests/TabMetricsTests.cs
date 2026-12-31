using System.Collections.Generic;
using System.Linq;
using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Wymiary kart w pasku tytułu. Kontroler buduje kontrolki WPF, więc sprawdzamy same liczby.</summary>
    public class TabMetricsTests
    {
        private static TabMetrics M(TabStyle s, bool min = false, bool focus = false) => TabMetrics.For(s, min, focus);

        private static IEnumerable<TabMetrics> All()
            => from s in new[] { TabStyle.Default, TabStyle.Block, TabStyle.Marker }
               from min in new[] { false, true }
               from focus in new[] { false, true }
               select M(s, min, focus);

        [Theory]
        [InlineData("Block", TabStyle.Block)]
        [InlineData("block", TabStyle.Block)]
        [InlineData("Marker", TabStyle.Marker)]
        [InlineData("Default", TabStyle.Default)]
        [InlineData("", TabStyle.Default)]
        [InlineData(null, TabStyle.Default)]
        [InlineData("cokolwiek", TabStyle.Default)]
        public void NieznanaWartoscZUstawienDajeStylDomyslny(string value, TabStyle expected)
            => Assert.Equal(expected, TabMetrics.Parse(value));

        [Fact]
        public void KartaIPrzyciskiMieszczaSieWPasku()
        {
            foreach (var m in All())
            {
                Assert.True(m.TabHeight <= m.StripHeight);
                Assert.True(m.ButtonSize <= m.StripHeight);
                Assert.True(m.StripHeight >= TabMetrics.StripMin);
                Assert.True(m.TabHeight >= 24, "Wiersz nazwy ma ok. 16 px i potrzebuje oddechu");
            }
        }

        [Fact]
        public void ZmianaStyluNieZmieniaWysokosciPaska()
        {
            // Inaczej samo przełączenie stylu przesuwałoby sesję, czyli zmieniało rozdzielczość pulpitu zdalnego.
            foreach (var min in new[] { false, true })
                Assert.Single(new[] { TabStyle.Default, TabStyle.Block, TabStyle.Marker }.Select(s => M(s, min).StripHeight).Distinct());
        }

        [Fact]
        public void KazdyStylWyroznaAktywnaKarteInaczej()
        {
            Assert.Equal(TabMark.None, M(TabStyle.Default).Mark);
            Assert.Equal(TabMark.Top, M(TabStyle.Block).Mark);
            Assert.Equal(TabMark.Left, M(TabStyle.Marker).Mark);
        }

        [Fact]
        public void KartaDomyslnaStoiNaTresciINieMaDolnejKrawedzi()
        {
            var m = M(TabStyle.Default);
            Assert.True(m.AtBottom);
            Assert.Equal(0, m.Border.Bottom);
            Assert.Equal(0, m.Corners.BottomLeft);
            Assert.True(m.Corners.TopLeft > 0);
        }

        [Fact]
        public void KartaBlokowaWypelniaPasekIStykaSieZSasiednia()
        {
            var m = M(TabStyle.Block);
            Assert.Equal(m.StripHeight, m.TabHeight);
            Assert.Equal(0, m.Gap);
            Assert.True(m.BorderAlways);
            Assert.Equal(1, m.Border.Right);
        }

        [Fact]
        public void WTrybieSkupieniaPasekBlokowyJestNajnizszy()
        {
            Assert.Equal(TabMetrics.StripMin, M(TabStyle.Block, focus: true).StripHeight);
            Assert.True(M(TabStyle.Block, focus: true).HideIcon);
            Assert.True(M(TabStyle.Block).StripHeight > TabMetrics.StripMin);
        }

        [Fact]
        public void PasekZnacznikaMiesciSieWLewymMarginesie()
        {
            var m = M(TabStyle.Marker);
            Assert.True(4 + m.MarkSize <= m.Padding.Left);
        }
    }
}
