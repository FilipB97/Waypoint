using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Adres Glass: sekrety z linku nie mogą trafić do servers.json.</summary>
    public class GlassAddressTests
    {
        [Theory]
        [InlineData("mac.tail1.ts.net", "https://mac.tail1.ts.net/", "")]
        [InlineData("http://192.168.1.5:8080", "http://192.168.1.5:8080/", "")]
        [InlineData("https://mac.ts.net/#t=abc123", "https://mac.ts.net/", "t=abc123")]
        [InlineData("https://glassdesk.dev/app/#r=KLUCZ&l=raz", "https://glassdesk.dev/app/#r=KLUCZ", "l=raz")]
        [InlineData("https://mac.ts.net/?display=2#a=com.figma&p=x&e=9", "https://mac.ts.net/?display=2#a=com.figma", "p=x&e=9")]
        [InlineData("web+glass://mac.ts.net", "https://mac.ts.net/", "")]
        public void RozdzielaAdresISekret(string raw, string address, string secret)
        {
            Assert.True(GlassAddress.TryParse(raw, out var a, out var s));
            Assert.Equal(address, a);
            Assert.Equal(secret, s);
        }

        [Theory]
        [InlineData("")]
        [InlineData("file:///c:/x")]
        [InlineData("javascript:alert(1)")]
        [InlineData("https://jan:haslo@mac.ts.net")]
        public void OdrzucaInneAdresy(string raw) => Assert.False(GlassAddress.TryParse(raw, out _, out _));

        [Theory]
        [InlineData("https://mac.ts.net/", "", "https://mac.ts.net/")]
        [InlineData("https://mac.ts.net/", "abc", "https://mac.ts.net/#t=abc")]       // token wpisany ręcznie
        [InlineData("https://mac.ts.net/", "a&b=c", "https://mac.ts.net/#t=a%26b%3Dc")]
        [InlineData("https://glassdesk.dev/app/#r=K", "l=raz", "https://glassdesk.dev/app/#r=K&l=raz")]
        public void SkladaAdresDoOtwarcia(string address, string secret, string url)
        {
            Assert.True(GlassAddress.TryBuildUrl(address, secret, out var u));
            Assert.Equal(url, u);
        }

        [Fact]
        public void KodJednorazowyITaSamaStrona()
        {
            Assert.True(GlassAddress.IsOneTime("l=abc"));
            Assert.False(GlassAddress.IsOneTime("t=abc"));
            Assert.True(GlassAddress.SameOrigin("https://mac.ts.net/x", "https://MAC.ts.net/#r=1"));
            Assert.False(GlassAddress.SameOrigin("https://mac.ts.net", "https://mac.ts.net.evil.com"));
            Assert.False(GlassAddress.SameOrigin("http://mac.ts.net", "https://mac.ts.net"));
        }
    }
}
