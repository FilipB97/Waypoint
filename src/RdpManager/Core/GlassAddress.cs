using System;
using System.Collections.Generic;
using System.Linq;

namespace RdpManager.Core
{
    /// <summary>
    /// Adres komputera z Glass (github.com/Ntarasiuk/glass): podgląd to strona wystawiana przez ten komputer.
    /// Link z Glass niesie po „#" także sekrety (token <c>t</c>, jednorazowy kod <c>l</c>, przepustkę <c>p</c>).
    /// Oddzielamy je od adresu, bo adres leży w servers.json, a sekret ma trafić do Menedżera poświadczeń.
    /// </summary>
    public static class GlassAddress
    {
        private static readonly string[] SecretKeys = { "t", "l", "p", "e" };

        /// <summary>Adres bez sekretów i osobno sekret („t=…", „l=…"; pusty, gdy go nie ma).</summary>
        public static bool TryParse(string raw, out string address, out string secret)
        {
            address = ""; secret = "";
            string text = (raw ?? "").Trim();
            if (text.StartsWith("web+glass:", StringComparison.OrdinalIgnoreCase))
                text = text.Substring("web+glass:".Length).TrimStart('/');
            if (!UrlValidation.TryNormalizeWebUrl(text, out var uri) || uri.Host.Length == 0 || uri.UserInfo.Length > 0) return false;

            var parts = uri.Fragment.TrimStart('#').Split('&', StringSplitOptions.RemoveEmptyEntries);
            var keep = parts.Where(p => !IsSecret(p)).ToList();
            secret = string.Join("&", parts.Where(IsSecret));
            address = uri.GetLeftPart(UriPartial.Query) + (keep.Count > 0 ? "#" + string.Join("&", keep) : "");
            return true;
        }

        /// <summary>Pełny adres do otwarcia. Sekret bez klucza to token wpisany ręcznie.</summary>
        public static bool TryBuildUrl(string address, string secret, out string url)
        {
            url = "";
            if (!TryParse(address, out string clean, out string inAddress)) return false;
            string s = (secret ?? "").Trim();
            if (s.Length == 0) s = inAddress;
            else if (!s.Split('&').All(IsSecret)) s = "t=" + Uri.EscapeDataString(s);
            url = s.Length == 0 ? clean : clean + (clean.Contains('#') ? "&" : "#") + s;
            return true;
        }

        /// <summary>Kod z „glass link" działa raz; potem Glass trzyma własną przepustkę w przeglądarce.</summary>
        public static bool IsOneTime(string secret)
            => (secret ?? "").Trim().Split('&').Any(p => p.StartsWith("l=", StringComparison.Ordinal));

        /// <summary>Czy oba adresy to ta sama strona (schemat, host, port) — tylko jej ufamy ze schowkiem.</summary>
        public static bool SameOrigin(string a, string b)
            => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
               && Uri.Compare(x, y, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

        private static bool IsSecret(string pair)
        {
            int eq = pair.IndexOf('=');
            return eq > 0 && SecretKeys.Contains(pair.Substring(0, eq));
        }
    }
}
