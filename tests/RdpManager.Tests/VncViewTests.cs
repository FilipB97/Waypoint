using RemoteViewing.Windows.Forms;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Widok VNC: obraz dopasowany do okna i widoczny kursor (np. udostępnianie ekranu macOS).</summary>
    public class VncViewTests
    {
        [Fact]
        public void ObrazDopasowanyDoOknaZZachowaniemProporcji()
        {
            using var vnc = VncView.Create();
            Assert.Equal(VncControlSizeMode.Zoom, vnc.SizeMode);
        }

        [Fact]
        public void KursorWindowsNieJestUkrywany()
        {
            using var vnc = VncView.Create();
            Assert.False(vnc.AllowRemoteCursor);
        }

        [Fact]
        public void SterowanieWlaczone()
        {
            using var vnc = VncView.Create();
            Assert.True(vnc.AllowInput);
        }
    }
}
