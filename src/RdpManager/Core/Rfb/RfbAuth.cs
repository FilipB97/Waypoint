using System;
using System.Security.Cryptography;
using System.Text;

namespace RdpManager.Core.Rfb
{
    /// <summary>Klasyczne hasło VNC: DES z odwróconą kolejnością bitów w kluczu, hasło ucięte do 8 znaków.</summary>
    internal static class RfbAuth
    {
        public static byte[] Response(byte[] challenge, string password)
        {
            var key = new byte[8];
            byte[] pw = Encoding.Latin1.GetBytes(password ?? "");
            for (int i = 0; i < Math.Min(8, pw.Length); i++)
            {
                int b = pw[i], r = 0;
                for (int bit = 0; bit < 8; bit++) if ((b & (1 << bit)) != 0) r |= 0x80 >> bit;
                key[i] = (byte)r;
            }
            try
            {
                using var des = DES.Create();
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                des.Key = key;
                using var enc = des.CreateEncryptor();
                return enc.TransformFinalBlock(challenge, 0, 16);
            }
            catch (CryptographicException ex)
            {
                // .NET odrzuca „słabe" klucze DES, w tym puste hasło.
                throw new RfbException(RfbError.Auth, "Puste albo nieobsługiwane hasło VNC.", ex);
            }
        }
    }
}
