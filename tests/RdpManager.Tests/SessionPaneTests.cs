using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    public class SessionPaneTests
    {
        private static SessionPane For(bool connected = false, bool connecting = false, bool ask = false, bool ever = false, bool textual = false, bool own = false)
            => SessionPaneRule.For(connected, connecting, ask, ever, textual, own);

        [Fact]
        public void PolaczonaSesjaZaslaniaWszystkoOproczPytaniaOLogin()
        {
            Assert.Equal(SessionPane.None, For(connected: true));
            Assert.Equal(SessionPane.Login, For(connected: true, ask: true));   // „Połącz jako…"
        }

        [Fact]
        public void LaczenieMaWlasnyEkranTylkoTamGdzieWidokNicNiePokazuje()
        {
            Assert.Equal(SessionPane.Connecting, For(connecting: true));
            Assert.Equal(SessionPane.None, For(connecting: true, own: true));
        }

        [Theory]
        [InlineData(516, true, false)]
        [InlineData(260, true, false)]
        [InlineData(2055, false, true)]
        public void BladSieciNieJestBledemLogowania(int code, bool network, bool credentials)
        {
            Assert.Equal(network, RdpLogonFailure.IsNetworkError(code));
            Assert.Equal(credentials, RdpLogonFailure.IsCredentialError(code));
        }

        [Theory]
        [InlineData(12, true)]
        [InlineData(11, true)]
        [InlineData(0, false)]
        [InlineData(5, false)]
        public void WylogowaniePoTamtejStronieNieJestAwaria(long extended, bool ended) => Assert.Equal(ended, RdpLogonFailure.EndedOnServer(extended));

        [Fact]
        public void RozlaczonyTerminalZostajeCzytelny()
        {
            Assert.Equal(SessionPane.Bar, For(ever: true, textual: true, own: true));
            Assert.Equal(SessionPane.Ended, For(textual: true, own: true));      // nie połączył się ani razu: nie ma czego czytać
            Assert.Equal(SessionPane.Ended, For(ever: true));                    // pulpit zdalny
        }
    }
}
