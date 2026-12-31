using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RdpManager.Models;

namespace RdpManager.Core
{
    /// <summary>
    /// Import serwerów z pliku ~/.ssh/config (OpenSSH): Host, HostName, User, Port, IdentityFile, ProxyJump, LocalForward, Include,
    /// także z wzorcami („Host *") i zasadą, że wygrywa pierwsza znaleziona wartość. Odpowiednik na Macu: SshConfig.swift.
    /// </summary>
    public sealed class SshConfig
    {
        /// <summary>Dostęp do plików, podstawiany w testach.</summary>
        public interface IFiles
        {
            string Home { get; }
            /// <summary>null = nie ma takiego pliku albo nie da się go odczytać.</summary>
            string Read(string path);
            bool Exists(string path);
            /// <summary>Pliki pasujące do wzorca z Include, alfabetycznie.</summary>
            IEnumerable<string> Glob(string pattern);
        }

        public sealed class Result
        {
            /// <summary>Nowe serwery (bez tych, które już są na liście), pośrednie przed korzystającymi z nich.</summary>
            public List<ServerInfo> Servers { get; } = new List<ServerInfo>();
            public int AlreadyOnList { get; set; }
            /// <summary>Wpisy do Gita (User git): to nie są serwery do logowania.</summary>
            public int Git { get; set; }
            /// <summary>Wpisy z ProxyCommand, którego nie da się zamienić na serwer pośredni.</summary>
            public List<string> ProxyCommands { get; } = new List<string>();
        }

        private sealed record Line(IReadOnlyList<Func<string, bool>> When, string Key, List<string> Args, string Raw);

        private readonly IFiles _files;
        private readonly bool _defaultKeys;
        private readonly List<Line> _lines = new List<Line>();
        private readonly List<string> _aliases = new List<string>();

        /// <param name="defaultKeys">Bez IdentityFile wskaż domyślny klucz (~/.ssh/id_ed25519…). Na Macu robi to samo ssh.</param>
        private SshConfig(IFiles files, bool defaultKeys) { _files = files; _defaultKeys = defaultKeys; }

        /// <summary>null = pliku nie ma.</summary>
        public static Result Import(IFiles files, string path, IEnumerable<ServerInfo> existing, bool defaultKeys)
        {
            string text = files.Read(path);
            if (text == null) return null;
            var c = new SshConfig(files, defaultKeys);
            c.Parse(text, Array.Empty<Func<string, bool>>(), 0);
            return c.Build(existing.ToList());
        }

        // ---------- Czytanie ----------

        private void Parse(string text, IReadOnlyList<Func<string, bool>> outer, int depth)
        {
            var when = outer;
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int end = line.IndexOfAny(new[] { ' ', '\t', '=' });
                if (end <= 0) continue;
                string key = line.Substring(0, end).ToLowerInvariant();
                string rest = line.Substring(end).TrimStart(' ', '\t');
                if (rest.StartsWith('=')) rest = rest.Substring(1).TrimStart(' ', '\t');
                var args = Split(rest);
                if (args.Count == 0) continue;
                switch (key)
                {
                    case "host":
                        when = outer.Append(alias => Matches(args, alias)).ToList();
                        foreach (var a in args)
                            if (a.IndexOfAny(new[] { '*', '?', '!' }) < 0 && !_aliases.Contains(a) && outer.All(w => w(a))) _aliases.Add(a);
                        break;
                    case "match":
                        when = outer.Append(MatchCondition(args)).ToList();
                        break;
                    case "include" when depth < 8:
                        foreach (var pattern in args)
                            foreach (var file in _files.Glob(Rooted(pattern)))
                                if (_files.Read(file) is { } included) Parse(included, when, depth + 1);
                        break;
                    default:
                        _lines.Add(new Line(when, key, args, rest));
                        break;
                }
            }
        }

        /// <summary>Podział na słowa z cudzysłowami; „#" zaczyna komentarz.</summary>
        private static List<string> Split(string s)
        {
            var list = new List<string>();
            var word = new StringBuilder();
            bool quoted = false, any = false;
            foreach (char c in s)
            {
                if (c == '"') { quoted = !quoted; any = true; continue; }
                if (!quoted && (c == ' ' || c == '\t'))
                {
                    if (any) { list.Add(word.ToString()); word.Clear(); any = false; }
                    continue;
                }
                if (!quoted && !any && c == '#') break;
                word.Append(c);
                any = true;
            }
            if (any) list.Add(word.ToString());
            return list;
        }

        private static bool Matches(IEnumerable<string> patterns, string alias)
        {
            bool hit = false;
            foreach (var p in patterns)
            {
                bool not = p.StartsWith('!');
                if (!Glob(not ? p.Substring(1) : p, alias)) continue;
                if (not) return false;
                hit = true;
            }
            return hit;
        }

        private static bool Glob(string pattern, string text)
            => Regex.IsMatch(text, "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Warunki inne niż nazwa (exec, user, final…) zależą od chwili łączenia, więc takie bloki pomijamy.
        private static Func<string, bool> MatchCondition(List<string> args)
        {
            if (args.Count == 1 && args[0].Equals("all", StringComparison.OrdinalIgnoreCase)) return _ => true;
            if (args.Count == 2 && args[0].ToLowerInvariant() is "host" or "originalhost" && args.Count == 2) return alias => Matches(args[1].Split(','), alias);
            return _ => false;
        }

        private string Rooted(string path)
        {
            string p = Tilde(path);
            return p.StartsWith('/') || p.StartsWith('\\') || p.Length > 1 && p[1] == ':' ? p : _files.Home + "/.ssh/" + p;
        }

        private string Tilde(string path) => path == "~" ? _files.Home : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) ? _files.Home + path.Substring(1) : path;

        // ---------- Wartości dla jednego hosta ----------

        private IEnumerable<Line> For(string alias, string key) => _lines.Where(l => l.Key == key && l.When.All(w => w(alias)));
        private string First(string alias, string key) => For(alias, key).Select(l => l.Args[0]).FirstOrDefault() ?? "";

        private Result Build(List<ServerInfo> existing)
        {
            var result = new Result();
            var made = new Dictionary<string, ServerInfo>(StringComparer.OrdinalIgnoreCase);
            var known = new Dictionary<string, ServerInfo>();
            foreach (var s in existing.Where(s => s.Protocol == RemoteProtocol.Ssh)) known.TryAdd(DuplicateKey(s), s);
            foreach (var alias in _aliases)
            {
                if (First(alias, "user") == "git") { result.Git++; continue; }
                int before = result.Servers.Count;
                var server = Ensure(alias, "", 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), made, known, result);
                if (server != null && result.Servers.Count == before && existing.Contains(server)) result.AlreadyOnList++;
            }
            return result;
        }

        private static string DuplicateKey(ServerInfo s) => (s.Host + ":" + s.Port + ":" + s.Username + "|" + s.SshServerId).ToLowerInvariant();

        /// <summary>Serwer dla nazwy z konfiguracji: już zrobiony, istniejący na liście albo nowy. null = nazwa prowadzi w kółko.</summary>
        private ServerInfo Ensure(string alias, string user, int port, HashSet<string> path, Dictionary<string, ServerInfo> made, Dictionary<string, ServerInfo> known, Result result)
        {
            string id = user + "@" + alias + ":" + port;
            if (made.TryGetValue(id, out var done)) return done;
            if (!path.Add(alias)) return null;

            string hostName = First(alias, "hostname");
            string host = hostName.Length == 0 ? alias : Expand(hostName, alias, "", "");
            var s = new ServerInfo { Name = alias, Host = host, Protocol = RemoteProtocol.Ssh, Group = "SSH", Status = ServerStatus.Offline };
            s.Username = user.Length > 0 ? user : First(alias, "user");
            s.Port = port > 0 ? port : int.TryParse(First(alias, "port"), out int p) && p is > 0 and < 65536 ? p : 22;

            var via = Jump(alias, path, made, known, result);
            if (via != null) s.SshServerId = via.Id;
            path.Remove(alias);

            Keys(s, alias);
            foreach (var l in For(alias, "localforward")) if (Tunnel(l.Args) is { } t && !s.Tunnels.Contains(t)) s.Tunnels.Add(t);

            // Drugi alias tego samego serwera („Host web web.example.com") i serwer, który już jest na liście.
            if (known.TryGetValue(DuplicateKey(s), out var same)) return made[id] = same;
            known[DuplicateKey(s)] = made[id] = s;
            result.Servers.Add(s);
            return s;
        }

        private void Keys(ServerInfo s, string alias)
        {
            string agent = First(alias, "identityagent"), add = First(alias, "addkeystoagent").ToLowerInvariant();
            s.SshAgent = agent.Length > 0 && !agent.Equals("none", StringComparison.OrdinalIgnoreCase) || add is "yes" or "ask" or "confirm";
            var files = For(alias, "identityfile").Select(l => l.Args[0]).Where(f => !f.Equals("none", StringComparison.OrdinalIgnoreCase))
                .Select(f => Expand(Tilde(f), s.Host, s.Username, alias)).ToList();
            // Klucz publiczny w IdentityFile (np. 1Password) znaczy: prywatny trzyma agent.
            if (files.RemoveAll(f => f.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) > 0) s.SshAgent = true;
            if (files.Count == 0 && _defaultKeys && !s.SshAgent)
                files = new[] { "id_ed25519", "id_ecdsa", "id_rsa" }.Select(n => _files.Home + "/.ssh/" + n).Where(_files.Exists).ToList();
            s.PrivateKeyPath = files.FirstOrDefault(_files.Exists) ?? files.FirstOrDefault() ?? "";
        }

        private string Expand(string text, string host, string user, string alias)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '%' || i + 1 == text.Length) { sb.Append(text[i]); continue; }
                char c = text[++i];
                sb.Append(c switch { '%' => "%", 'h' => host, 'd' => _files.Home, 'r' => user, 'n' => alias, _ => "%" + c });
            }
            return sb.ToString();
        }

        // ---------- Serwer pośredni ----------

        // Dawny zapis ProxyJump: „ssh -W %h:%p brama" albo „ssh brama -W %h:%p", ewentualnie z „nc %h %p".
        private static readonly Regex OldJump = new Regex(@"^\S*ssh(?:\.exe)?\s+(?:-q\s+)?(?:-W\s+\S+\s+(?<h>[^\s-]\S*)|(?<h>[^\s-]\S*)\s+(?:-W\s+\S+|(?:exec\s+)?nc\s+(?:-\S+\s+)*%h\s+%p))\s*$", RegexOptions.IgnoreCase);

        private ServerInfo Jump(string alias, HashSet<string> path, Dictionary<string, ServerInfo> made, Dictionary<string, ServerInfo> known, Result result)
        {
            // ProxyJump i ProxyCommand wykluczają się; liczy się to, co w pliku jest pierwsze.
            var line = _lines.FirstOrDefault(l => l.Key is "proxyjump" or "proxycommand" && l.When.All(w => w(alias)));
            if (line == null || line.Args[0].Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
            string spec = line.Args[0];
            if (line.Key == "proxycommand")
            {
                var m = OldJump.Match(line.Raw.Trim().Trim('"'));
                if (!m.Success) { if (!result.ProxyCommands.Contains(alias)) result.ProxyCommands.Add(alias); return null; }
                spec = m.Groups["h"].Value;
            }

            // „a,b": najpierw a, potem przez niego b, a cel przez b.
            ServerInfo via = null;
            foreach (var hop in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string h = hop.Trim(), user = "";
                if (h.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)) h = h.Substring(6).TrimEnd('/');
                int at = h.LastIndexOf('@');
                if (at >= 0) { user = h.Substring(0, at); h = h.Substring(at + 1); }
                int port = 0, colon = h.LastIndexOf(':');
                if (colon > 0 && (h.IndexOf(':') == colon || h.StartsWith('[')) && int.TryParse(h.Substring(colon + 1), out port)) h = h.Substring(0, colon);
                var s = Ensure(h.Trim('[', ']'), user, port, path, made, known, result);
                if (s == null) return via;
                if (via != null && s.SshServerId.Length == 0 && s != via && result.Servers.Contains(s))
                {
                    known.Remove(DuplicateKey(s));
                    s.SshServerId = via.Id;
                    known[DuplicateKey(s)] = s;
                }
                via = s;
            }
            return via;
        }

        /// <summary>„8080 localhost:80" → „8080:localhost:80". Adres nasłuchu pomijamy: Waypoint słucha tylko na tym komputerze.</summary>
        private static string Tunnel(List<string> args)
        {
            if (args.Count < 2) return null;
            string local = args[0].Substring(args[0].LastIndexOf(':') + 1);
            string spec = local + ":" + args[1];
            return TunnelSpec.TryParse(spec, out _, out _, out _) ? spec : null;
        }
    }
}
