using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace RdpManager.Core.Rfb
{
    /// <summary>
    /// Tekst schowka w RFB. Zwykły komunikat jest z definicji w Latin-1 (bez polskich liter), rozszerzony schowek
    /// (TigerVNC, noVNC) niesie UTF-8. Serwery bez rozszerzenia często i tak używają UTF-8, więc to próbujemy najpierw.
    /// </summary>
    public static class RfbClipboard
    {
        public const int Encoding = unchecked((int)0xC0A1E5CE);
        internal const uint Text = 1u, Caps = 1u << 24, Request = 1u << 25, Peek = 1u << 26, Notify = 1u << 27, Provide = 1u << 28;

        /// <summary>Górna granica przyjmowanego tekstu; większy jest pomijany.</summary>
        internal const int MaxBytes = 16 * 1024 * 1024;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static string DecodePlain(byte[] data)
        {
            string text;
            try { text = StrictUtf8.GetString(data); }
            catch (DecoderFallbackException) { text = System.Text.Encoding.Latin1.GetString(data); }
            return ToWindows(text);
        }

        /// <summary>Latin-1, gdy tekst się w nim mieści (zgodnie z protokołem), inaczej UTF-8.</summary>
        public static byte[] EncodePlain(string text)
        {
            text = ToUnix(text);
            return text.All(c => c <= 0xFF) ? System.Text.Encoding.Latin1.GetBytes(text) : System.Text.Encoding.UTF8.GetBytes(text);
        }

        /// <summary>Zawartość komunikatu „provide": skompresowane [długość][tekst UTF-8 z kończącym zerem].</summary>
        internal static byte[] EncodeProvide(string text)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(ToUnix(text).Replace("\n", "\r\n") + "\0");
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
            {
                var len = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(len, (uint)utf8.Length);
                z.Write(len);
                z.Write(utf8);
            }
            return ms.ToArray();
        }

        internal static string DecodeProvide(byte[] data, int offset)
        {
            using var z = new ZLibStream(new MemoryStream(data, offset, data.Length - offset), CompressionMode.Decompress);
            var len = new byte[4];
            z.ReadExactly(len);
            uint n = BinaryPrimitives.ReadUInt32BigEndian(len);
            if (n > MaxBytes) return null;
            var utf8 = new byte[n];
            z.ReadExactly(utf8);
            return ToWindows(System.Text.Encoding.UTF8.GetString(utf8).TrimEnd('\0'));
        }

        private static string ToUnix(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');
        private static string ToWindows(string s) => ToUnix(s).Replace("\n", "\r\n");
    }
}
