using System.Collections.Generic;
using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    public class TranscriptTextTests
    {
        // Te same przypadki są w TranscriptTextTests.swift: oba systemy mają dawać ten sam plik.
        [Theory]
        [InlineData("jeden\r\ndwa\r\n", "jeden|dwa")]
        [InlineData("\u001b[32mzielony\u001b[0m tekst\r\n", "zielony tekst")]
        [InlineData("\u001b]0;tytuł okna\u0007$ ls\r\n", "$ ls")]
        [InlineData("\u001b]8;;https://x\u001b\\link\u001b]8;;\u001b\\\r\n", "link")]
        [InlineData("lss\b \b -la\r\n", "ls -la")]
        [InlineData("10%\r50%\r100%\r\n", "100%")]
        [InlineData("długi wiersz\rnowy\u001b[K\r\n", "nowy")]
        [InlineData("a\tb\r\n", "a       b")]
        [InlineData("abc\u001b[2Dx\r\n", "axc")]
        [InlineData("abcdef\u001b[4D\u001b[2P\r\n", "abef")]
        [InlineData("\u001b(B\u001b[mtekst\r\n", "tekst")]
        [InlineData("przed\r\n\u001b[?1049h~\r\n~\u001b[5;5Hvim\u001b[?1049lpo\r\n", "przed|[program]|po")]
        [InlineData("\u001b[1;1Hpierwszy\u001b[2;1Hdrugi\u001b[2;1HDRUGI\r\n", "pierwszy|DRUGI")]
        [InlineData("bez końca", "bez końca")]
        [InlineData("spacje na końcu   \r\n\r\nx\r\n", "spacje na końcu||x")]
        public void CzytelnyTekst(string stream, string lines)
        {
            Assert.Equal(lines, Convert(stream, stream.Length));
            Assert.Equal(lines, Convert(stream, 1));   // porcje z sieci tną sekwencje w dowolnym miejscu
        }

        private static string Convert(string stream, int chunk)
        {
            var lines = new List<string>();
            var t = new TranscriptText(lines.Add, "[program]");
            for (int i = 0; i < stream.Length; i += chunk) t.Append(stream.Substring(i, System.Math.Min(chunk, stream.Length - i)));
            t.Finish();
            return string.Join("|", lines);
        }

        [Fact]
        public void WierszBezKoncaNieRosnieBezGranic()
        {
            var lines = new List<string>();
            var t = new TranscriptText(lines.Add, "");
            t.Append(new string('x', 100_000));
            Assert.True(lines.Count >= 6);
        }

        [Theory]
        [InlineData("\u001b[999Cx\r\n")]
        [InlineData("\u001b[99999999999Cx\r\n")]
        [InlineData("\u001b[1;9999Hx\r\n")]
        public void SkokDoPrawejKrawedziNieDajeTysiecySpacji(string stream) => Assert.InRange(Convert(stream, 5).Length, 2, 301);
    }
}
