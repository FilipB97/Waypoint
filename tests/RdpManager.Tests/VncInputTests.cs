using System.Windows;
using System.Windows.Input;
using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Wejście VNC: keysymy jak w TightVNC (znak, nie kod klawisza), mysz na pikselach ekranu zdalnego.</summary>
    public class VncInputTests
    {
        [Theory]
        [InlineData("mac.local", "MAC.local", "127.0.0.1")]   // VNC na tym samym komputerze co SSH
        [InlineData("localhost", "mac.local", "127.0.0.1")]
        [InlineData("10.0.0.7", "mac.local", "10.0.0.7")]     // inny komputer za serwerem SSH
        public void AdresVncWidzianyZSerweraSsh(string vnc, string ssh, string target) => Assert.Equal(target, VncInput.TunnelTarget(vnc, ssh));

        [Theory]
        [InlineData('a', 0x61)]
        [InlineData('A', 0x41)]      // wielka litera jako własny keysym, nie „a” + Shift
        [InlineData('!', 0x21)]      // znak specjalny jako on sam, nie „1” + Shift
        [InlineData('1', 0x31)]
        [InlineData(' ', 0x20)]
        [InlineData('@', 0x40)]
        [InlineData('é', 0xE9)]      // Latin-1 wprost
        [InlineData('ą', 0x01000105)] // poza Latin-1: 0x01000000 + Unicode
        [InlineData('€', 0x010020AC)]
        public void ZnakToKeysymZnaku(char c, int keysym) => Assert.Equal(keysym, VncInput.CharKeysym(c));

        [Theory]
        [InlineData('\r')]
        [InlineData('\b')]
        [InlineData('\t')]
        [InlineData('\u001b')]
        [InlineData('\u007f')]
        [InlineData('\uD83D')]   // połowa pary surogatów (emoji)
        public void ZnakiSterujacePomijane(char c) => Assert.Null(VncInput.CharKeysym(c));

        [Theory]
        [InlineData(Key.Enter, 0xFF0D)]
        [InlineData(Key.Back, 0xFF08)]
        [InlineData(Key.Tab, 0xFF09)]
        [InlineData(Key.Escape, 0xFF1B)]
        [InlineData(Key.Delete, 0xFFFF)]
        [InlineData(Key.Insert, 0xFF63)]
        [InlineData(Key.Home, 0xFF50)]
        [InlineData(Key.End, 0xFF57)]
        [InlineData(Key.PageUp, 0xFF55)]
        [InlineData(Key.PageDown, 0xFF56)]
        [InlineData(Key.Left, 0xFF51)]
        [InlineData(Key.Up, 0xFF52)]
        [InlineData(Key.Right, 0xFF53)]
        [InlineData(Key.Down, 0xFF54)]
        [InlineData(Key.F1, 0xFFBE)]
        [InlineData(Key.F12, 0xFFC9)]
        [InlineData(Key.LeftShift, 0xFFE1)]
        [InlineData(Key.RightShift, 0xFFE2)]
        [InlineData(Key.LeftCtrl, 0xFFE3)]
        [InlineData(Key.RightCtrl, 0xFFE4)]
        [InlineData(Key.LeftAlt, 0xFFE9)]
        [InlineData(Key.RightAlt, 0xFFEA)]
        [InlineData(Key.LWin, 0xFFEB)]   // Super = Command na Macu
        [InlineData(Key.RWin, 0xFFEC)]
        public void KlawiszSpecjalny(Key key, int keysym) => Assert.Equal(keysym, VncInput.SpecialKeysym(key));

        [Theory]
        [InlineData(Key.A)]
        [InlineData(Key.D1)]
        [InlineData(Key.Space)]          // spacja przychodzi jako znak
        [InlineData(Key.CapsLock)]       // znaki mają już właściwą wielkość liter
        [InlineData(Key.OemComma)]
        public void ZwyklyKlawiszNieJestSpecjalny(Key key) => Assert.Null(VncInput.SpecialKeysym(key));

        [Theory]
        [InlineData(Key.A, 0x61)]
        [InlineData(Key.C, 0x63)]
        [InlineData(Key.Z, 0x7A)]
        [InlineData(Key.D0, 0x30)]
        [InlineData(Key.D9, 0x39)]
        public void SkrotZLitera(Key key, int keysym) => Assert.Equal(keysym, VncInput.ShortcutKeysym(key));

        [Theory]
        [InlineData(Key.Enter)]
        [InlineData(Key.OemPeriod)]
        [InlineData(Key.NumPad1)]
        public void SkrotTylkoLiteraICyfra(Key key) => Assert.Null(VncInput.ShortcutKeysym(key));

        [Fact]
        public void PozycjaMyszyPrzeliczanaNaEkranZdalny()
        {
            // obraz 1920×1200 pokazany jako 960×600
            Assert.Equal((0, 0), VncInput.ToRemote(0, 0, 960, 600, 1920, 1200));
            Assert.Equal((960, 600), VncInput.ToRemote(480, 300, 960, 600, 1920, 1200));
            Assert.Equal((1919, 1199), VncInput.ToRemote(959.9, 599.9, 960, 600, 1920, 1200));
        }

        [Fact]
        public void PozycjaMyszyPrzycinanaDoEkranu()
        {
            Assert.Equal((0, 0), VncInput.ToRemote(-5, -1, 960, 600, 1920, 1200));
            Assert.Equal((1919, 1199), VncInput.ToRemote(2000, 900, 960, 600, 1920, 1200));
        }

        [Fact]
        public void PozycjaMyszyBezObrazu() => Assert.Equal((0, 0), VncInput.ToRemote(10, 10, 0, 0, 1920, 1200));

        [Theory]
        [InlineData(false, false, false, 0)]
        [InlineData(true, false, false, 1)]
        [InlineData(false, true, false, 2)]
        [InlineData(false, false, true, 4)]
        [InlineData(true, false, true, 5)]
        public void MaskaPrzyciskow(bool left, bool middle, bool right, int mask)
            => Assert.Equal(mask, VncInput.ButtonMask(left, middle, right));

        [Fact]
        public void ZmienioneObszarySumowane()
        {
            var a = new Int32Rect(10, 10, 20, 20);
            Assert.Equal(a, VncInput.Union(Int32Rect.Empty, a));
            Assert.Equal(new Int32Rect(5, 10, 25, 40), VncInput.Union(a, new Int32Rect(5, 40, 5, 10)));
        }

        [Fact]
        public void ObszarPrzycinanyDoEkranu()
        {
            Assert.Equal(new Int32Rect(1900, 1100, 20, 100), VncInput.Clip(new Int32Rect(1900, 1100, 50, 300), 1920, 1200));
            Assert.True(VncInput.Clip(new Int32Rect(2000, 0, 10, 10), 1920, 1200).IsEmpty);
        }

        [Fact]
        public void KolkoMyszy()
        {
            Assert.Equal(8, VncInput.WheelButton(120));
            Assert.Equal(16, VncInput.WheelButton(-120));
        }
    }
}
