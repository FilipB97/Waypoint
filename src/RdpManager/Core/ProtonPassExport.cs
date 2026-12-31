using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RdpManager.Models;

namespace RdpManager.Core
{
    /// <summary>
    /// Hasła z pliku eksportu Proton Pass (ZIP bez szyfrowania, JSON z tego ZIP-a albo CSV) i ich dopasowanie do serwerów i profili.
    /// Odpowiednik na Macu: ProtonPassExport.swift, wspólne przypadki: tests/shared/proton-pass-cases.json.
    /// </summary>
    public static class ProtonPassExport
    {
        /// <summary>Plik zaszyfrowany (PGP) albo w ogóle nie z Proton Pass.</summary>
        public sealed class UnreadableException : Exception
        {
            public bool Encrypted { get; }
            public UnreadableException(bool encrypted) : base(encrypted ? "encrypted" : "unrecognized") => Encrypted = encrypted;
        }

        /// <param name="Hosts">Adresy z wpisu sprowadzone do samej nazwy komputera.</param>
        public sealed record Login(string Title, string Vault, string User, string Email, string Password, IReadOnlyList<string> Hosts)
        {
            public string Name => User.Length > 0 ? User : Email;
        }

        /// <summary>Serwer albo profil („profile:id"), który może dostać hasło. Profil nie ma adresu.</summary>
        public sealed record Target(string Id, string Name, string Host, string User, string Domain);

        /// <param name="Logins">Pasujące wpisy, najlepsze pierwsze.</param>
        /// <param name="Selected">Wpis pewny na tyle, żeby go zaznaczyć; -1 = decyduje użytkownik.</param>
        public sealed record Match(Target Target, IReadOnlyList<Login> Logins, int Selected);

        private const long MaxSize = 256L * 1024 * 1024;

        // ---------- Plik ----------

        public static List<Login> Read(byte[] file, string fileName)
        {
            if (fileName.EndsWith(".pgp", StringComparison.OrdinalIgnoreCase)) throw new UnreadableException(true);
            if (file.Length < 4 || file[0] != 'P' || file[1] != 'K') return Parse(Decode(new MemoryStream(file)));
            try
            {
                using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
                var data = zip.Entries.FirstOrDefault(e => e.Name.Equals("data.json", StringComparison.OrdinalIgnoreCase)) ?? zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                if (data == null || data.Length > MaxSize) throw new UnreadableException(zip.Entries.Any(e => e.Name.EndsWith(".pgp", StringComparison.OrdinalIgnoreCase)));
                using var stream = data.Open();
                return Parse(Decode(stream));
            }
            catch (InvalidDataException) { throw new UnreadableException(false); }
        }

        private static string Decode(Stream s) { using var r = new StreamReader(s, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true); return r.ReadToEnd(); }

        public static List<Login> Parse(string text)
        {
            string t = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (t.StartsWith("-----BEGIN PGP", StringComparison.Ordinal)) throw new UnreadableException(true);
            return t.StartsWith('{') ? FromJson(t) : FromCsv(t);
        }

        private static List<Login> FromJson(string text)
        {
            try
            {
                var root = JsonNode.Parse(text) as JsonObject;
                if (root?["vaults"] is not JsonObject vaults) throw new UnreadableException(root?["encrypted"] is JsonValue v && v.TryGetValue(out bool e) && e);
                var list = new List<Login>();
                foreach (var vault in vaults.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value).OfType<JsonObject>())
                    foreach (var item in (vault["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        if (item["data"] is not JsonObject data || !Text(data, "type").Equals("login", StringComparison.OrdinalIgnoreCase) || data["content"] is not JsonObject c) continue;
                        if (item["state"] is JsonValue s && s.TryGetValue(out int state) && state == 2) continue;   // kosz
                        string user = Text(c, "itemUsername");
                        Add(list, Text(data["metadata"] as JsonObject, "name"), Text(vault, "name"), user.Length > 0 ? user : Text(c, "username"), Text(c, "itemEmail"), Text(c, "password"),
                            (c["urls"] as JsonArray ?? new JsonArray()).OfType<JsonValue>().Select(u => u.TryGetValue(out string x) ? x : ""));
                    }
                return list;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException) { throw new UnreadableException(false); }   // ArgumentException: powtórzony klucz
        }

        private static string Text(JsonObject o, string key) => o?[key] is JsonValue v && v.TryGetValue(out string s) ? s : "";

        private static List<Login> FromCsv(string text)
        {
            var rows = CsvRows(text);
            var head = rows.Count > 0 ? rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList() : new List<string>();
            if (!head.Contains("name") || !head.Contains("password")) throw new UnreadableException(false);
            var list = new List<Login>();
            foreach (var row in rows.Skip(1))
            {
                string Cell(string name) { int i = head.IndexOf(name); return i >= 0 && i < row.Count ? row[i] : ""; }
                if (head.Contains("type") && !Cell("type").Equals("login", StringComparison.OrdinalIgnoreCase)) continue;
                Add(list, Cell("name"), Cell("vault"), Cell("username"), Cell("email"), Cell("password"), Cell("url").Split(','));
            }
            return list;
        }

        private static List<List<string>> CsvRows(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            void EndRow() { row.Add(cell.ToString()); cell.Clear(); if (row.Count > 1 || row[0].Length > 0) rows.Add(row); row = new List<string>(); }
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c != '"') cell.Append(c);
                    else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = false;
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
                else if (c == '\n') EndRow();
                else if (c != '\r') cell.Append(c);
            }
            EndRow();
            return rows;
        }

        private static void Add(List<Login> list, string title, string vault, string user, string email, string password, IEnumerable<string> urls)
        {
            if (password.Length == 0) return;
            list.Add(new Login(title.Trim(), vault.Trim(), user.Trim(), email.Trim(), password, urls.Select(HostOf).Where(h => h.Length > 0).Distinct().ToList()));
        }

        // ---------- Dopasowanie ----------

        /// <summary>Kto może dostać hasło: serwery logujące się własnym hasłem i profile. Bez tych z kluczem SSH albo wpisem w menedżerze haseł.</summary>
        public static List<Target> Targets(IEnumerable<ServerInfo> servers, IReadOnlyCollection<CredentialProfile> profiles)
        {
            bool OwnPassword(ServerInfo s) => s.Protocol switch
            {
                RemoteProtocol.Rdp => !s.UseWindowsAccount,
                RemoteProtocol.Ssh or RemoteProtocol.Sftp => string.IsNullOrWhiteSpace(s.PrivateKeyPath) && !s.SshAgent,
                RemoteProtocol.Ftp => !s.FtpAnonymous,
                RemoteProtocol.Vnc => true,
                _ => false
            } && PasswordRef.Parse(s.PasswordRef) == null && !profiles.Any(p => p.Id == s.CredentialProfileId);
            return servers.Where(OwnPassword).Select(s => new Target(s.Id, s.Name ?? "", s.Host ?? "", s.Username ?? "", s.Domain ?? ""))
                .Concat(profiles.Where(p => PasswordRef.Parse(p.PasswordRef) == null).Select(p => new Target("profile:" + p.Id, p.Name ?? "", "", p.Username ?? "", p.Domain ?? ""))).ToList();
        }

        public static List<Match> FindMatches(IEnumerable<Target> targets, IReadOnlyList<Login> logins)
        {
            var result = new List<Match>();
            foreach (var t in targets)
            {
                var found = logins.Select(l => (Login: l, Where: WhereScore(t, l), User: UserScore(t, l))).Where(x => x.Where > 0 && x.User >= 0)
                    .OrderByDescending(x => x.Where * 10 + x.User).ToList();
                if (found.Count == 0) continue;
                int best = found[0].Where * 10 + found[0].User;
                // Sam fragment nazwy to za mało, żeby zaznaczyć; dwa równie dobre wpisy z różnymi hasłami też.
                bool sure = found[0].Where >= 2 && found.Where(x => x.Where * 10 + x.User == best).Select(x => x.Login.Password).Distinct().Count() == 1;
                var list = new List<Login>();
                foreach (var x in found) if (!list.Any(l => l.Title == x.Login.Title && l.Name == x.Login.Name && l.Password == x.Login.Password)) list.Add(x.Login);
                result.Add(new Match(t, list, sure ? 0 : -1));
            }
            return result;
        }

        /// <summary>3 = ten sam adres, 2 = wpis nazywa się jak serwer, 1 = nazwa serwera jest częścią nazwy wpisu albo zgadza się krótka nazwa komputera.</summary>
        private static int WhereScore(Target t, Login l)
        {
            string host = HostOf(t.Host), name = t.Name.Trim().ToLowerInvariant(), title = l.Title.ToLowerInvariant();
            if (host.Length > 0 && l.Hosts.Contains(host)) return 3;
            if (title.Length > 0 && (title == name || title == host)) return 2;
            if (HasWord(title, name) || HasWord(title, host)) return 1;
            return host.Length > 0 && l.Hosts.Append(title).Any(h => SameShortName(h, host)) ? 1 : 0;
        }

        // „srv01" i „srv01.firma.local" to zwykle ten sam komputer; dwie pełne nazwy albo adresy IP już niekoniecznie.
        private static bool SameShortName(string a, string b) => a.Contains('.') != b.Contains('.') && a.Length > 0 && a.Split('.')[0] == b.Split('.')[0] && !a.Split('.')[0].All(char.IsDigit);

        private static bool HasWord(string text, string word)
        {
            if (word.Length < 3) return false;
            for (int i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + 1, StringComparison.Ordinal))
                if ((i == 0 || !char.IsLetterOrDigit(text[i - 1])) && (i + word.Length == text.Length || !char.IsLetterOrDigit(text[i + word.Length]))) return true;
            return false;
        }

        /// <summary>2 = ten sam użytkownik, 1 = nie wiadomo (serwer albo wpis bez loginu, „jan" i „jan@firma.pl"), -1 = ktoś inny.</summary>
        private static int UserScore(Target t, Login l)
        {
            var (domain, user) = SplitUser(t.User);
            if (t.Domain.Trim().Length > 0) domain = t.Domain.Trim().ToLowerInvariant();
            var names = new[] { l.User, l.Email }.Where(n => n.Length > 0).ToList();
            if (user.Length == 0 || names.Count == 0) return 1;
            int best = -1;
            foreach (var n in names)
            {
                var (d, u) = SplitUser(n);
                if (d.Length > 0 && domain.Length > 0 && d.Split('.')[0] != domain.Split('.')[0]) continue;
                if (u == user) return 2;
                if (u.Contains('@') != user.Contains('@') && u.Split('@')[0] == user.Split('@')[0]) best = 1;
            }
            return best;
        }

        private static (string Domain, string User) SplitUser(string s)
        {
            string t = s.Trim().ToLowerInvariant();
            int i = t.LastIndexOf('\\');
            return i < 0 ? ("", t) : (t[..i], t[(i + 1)..]);
        }

        /// <summary>„ssh://jan@Serwer.pl:22/x" → „serwer.pl".</summary>
        public static string HostOf(string url)
        {
            string s = url.Trim().ToLowerInvariant();
            int i = s.IndexOf("://", StringComparison.Ordinal);
            if (i >= 0) s = s[(i + 3)..];
            i = s.IndexOfAny(new[] { '/', '?', '#' });
            if (i >= 0) s = s[..i];
            s = s[(s.LastIndexOf('@') + 1)..];
            if (s.StartsWith('[')) { i = s.IndexOf(']'); return i > 0 ? s[1..i] : ""; }
            if (s.Count(c => c == ':') == 1) s = s[..s.IndexOf(':')];
            return s.TrimEnd('.');
        }
    }
}
