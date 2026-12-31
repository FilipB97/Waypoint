using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RdpManager.Core
{
    /// <summary>Wpis wspólnej listy: czas zmiany i treść; brak treści = usunięty.</summary>
    public sealed record SyncEntry(long Time, JsonObject Data)
    {
        public bool Deleted => Data == null;
        private string _canonical;
        /// <summary>Zapis niezależny od kolejności pól; po nim poznajemy, czy coś się zmieniło.</summary>
        public string Canonical => _canonical ??= Data == null ? "" : ListSync.Canonical(Data);
    }

    /// <summary>Zawartość pliku waypoint-sync.json i lokalnego stanu (docs/specs/sync.md).</summary>
    public sealed class SyncDocument
    {
        public const string Format = "waypoint-sync";
        public const int Version = 1;

        public Dictionary<string, SyncEntry> Servers { get; } = new Dictionary<string, SyncEntry>(StringComparer.Ordinal);
        public Dictionary<string, SyncEntry> Profiles { get; } = new Dictionary<string, SyncEntry>(StringComparer.Ordinal);
        public long OrderTime { get; set; }
        public List<string> Order { get; set; } = new List<string>();

        /// <summary>Rzuca <see cref="SyncFormatException"/>, gdy to nie jest nasz plik, jest uszkodzony albo z nowszej wersji.</summary>
        public static SyncDocument Parse(string json)
        {
            try
            {
                var root = JsonNode.Parse(json) as JsonObject;
                if (root == null || (string)root["format"] != Format) throw new SyncFormatException(newer: false);
                if ((int)root["version"] > Version) throw new SyncFormatException(newer: true);
                var doc = new SyncDocument();
                Read(root["servers"] as JsonObject, doc.Servers);
                Read(root["profiles"] as JsonObject, doc.Profiles);
                if (root["order"] is JsonObject order)
                {
                    doc.OrderTime = (long)order["t"];
                    doc.Order = (order["ids"] as JsonArray)?.Select(x => (string)x).Where(x => x != null).ToList() ?? new List<string>();
                }
                return doc;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentNullException or OverflowException)
            {
                throw new SyncFormatException(newer: false);
            }
        }

        private static void Read(JsonObject from, Dictionary<string, SyncEntry> to)
        {
            foreach (var (id, node) in from ?? new JsonObject())
            {
                var data = node["data"] as JsonObject;
                if (data == null && (bool?)node["deleted"] != true) throw new SyncFormatException(newer: false);
                to[id] = new SyncEntry((long)node["t"], data == null ? null : (JsonObject)data.DeepClone());
            }
        }

        /// <summary>Zapis powtarzalny: te same dane dają zawsze ten sam tekst, więc wiadomo, czy jest co zapisywać.</summary>
        public string Serialize()
        {
            var root = new JsonObject
            {
                ["format"] = Format, ["version"] = Version, ["servers"] = Write(Servers), ["profiles"] = Write(Profiles),
                ["order"] = new JsonObject { ["t"] = OrderTime, ["ids"] = new JsonArray(Order.Select(x => (JsonNode)x).ToArray()) }
            };
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        private static JsonObject Write(Dictionary<string, SyncEntry> from)
        {
            var o = new JsonObject();
            foreach (var (id, e) in from.OrderBy(x => x.Key, StringComparer.Ordinal))
                o[id] = e.Deleted ? new JsonObject { ["t"] = e.Time, ["deleted"] = true } : new JsonObject { ["t"] = e.Time, ["data"] = JsonNode.Parse(e.Canonical) };
            return o;
        }
    }

    public sealed class SyncFormatException : Exception
    {
        public bool Newer { get; }
        public SyncFormatException(bool newer) : base(newer ? "Plik z nowszej wersji." : "To nie jest plik wspólnej listy.") { Newer = newer; }
    }

    public sealed class SyncResult
    {
        public SyncDocument Document { get; init; }
        /// <summary>Lista po scaleniu, w kolejności do pokazania: pełne obiekty z polami lokalnymi.</summary>
        public List<JsonObject> Servers { get; init; }
        public List<JsonObject> Profiles { get; init; }
        /// <summary>Id usunięte przez inny komputer (do usunięcia haseł).</summary>
        public List<string> RemovedServers { get; init; }
        public List<string> RemovedProfiles { get; init; }
        /// <summary>Pierwsze dołączenie: lokalne Id zastąpione Id ze wspólnej listy (stare → nowe), do przeniesienia haseł.</summary>
        public Dictionary<string, string> ServerIds { get; init; }
        public Dictionary<string, string> ProfileIds { get; init; }
        public bool LocalChanged { get; init; }
        /// <summary>Ile serwerów doszło z innych komputerów.</summary>
        public int Added { get; init; }
    }

    /// <summary>
    /// Scalanie listy serwerów między komputerami: dla każdego wpisu wygrywa nowsza zmiana. Czysta logika na JSON-ie, żeby pola
    /// nieznane tej wersji (albo używane tylko na Macu) przechodziły bez zmian. Zasady: docs/specs/sync.md.
    /// </summary>
    public static class ListSync
    {
        private const long TombstoneMs = 180L * 24 * 3600 * 1000;

        /// <summary>Pola, które należą do komputera, a nie do listy.</summary>
        private static readonly HashSet<string> LocalFields = new HashSet<string>(StringComparer.Ordinal) { "Id", "SchemaVersion", "Status", "Initials", "PrivateKeyPath", "SavePassword" };

        /// <summary>Wartości domyślne: Windows zapisuje je zawsze, Mac wcale, a znaczą to samo co brak pola.</summary>
        private static readonly Dictionary<string, string> Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["UseWindowsAccount"] = "false", ["FtpEncryption"] = "0", ["FtpAnonymous"] = "false", ["Pinned"] = "false", ["RedirectClipboard"] = "true",
            ["RedirectDrives"] = "false", ["RedirectPrinters"] = "false", ["AudioMode"] = "0", ["KeyboardHookMode"] = "-1", ["AuthenticationLevel"] = "2",
            ["UseAllMonitors"] = "false", ["AdminSession"] = "false", ["GatewayUsageMethod"] = "0", ["SshAgent"] = "false"
        };

        private static readonly HashSet<string> LocalProtocols = new HashSet<string>(StringComparer.Ordinal) { "Rest", "Serial" };

        /// <param name="servers">Lokalna lista (elementy servers.json).</param>
        /// <param name="state">Stan po ostatnim scaleniu; null = pierwsze dołączenie.</param>
        /// <param name="remote">Wspólny plik i ewentualne kopie konfliktowe.</param>
        /// <param name="now">Czas w ms (UTC).</param>
        public static SyncResult Merge(IReadOnlyList<JsonObject> servers, IReadOnlyList<JsonObject> profiles, SyncDocument state, IReadOnlyList<SyncDocument> remote, long now)
        {
            var serverIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var profileIds = new Dictionary<string, string>(StringComparer.Ordinal);
            if (state == null && remote.Count > 0)
            {
                profileIds = MatchIds(profiles, remote.Select(r => r.Profiles), o => Key(o, "Name", "Domain", "Username"));
                profiles = Rename(profiles, profileIds, null, null);
                serverIds = MatchIds(servers.Where(IsShared).ToList(), remote.Select(r => r.Servers), o => Key(o, "Protocol", "Host", "Port", "Username", "Name"));
                servers = Rename(servers, serverIds, serverIds, profileIds);
            }

            var doc = new SyncDocument();
            var shared = servers.Where(IsShared).ToList();
            MergeKind(shared, state?.Servers, remote.Select(r => r.Servers), state == null, now, doc.Servers);
            MergeKind(profiles, state?.Profiles, remote.Select(r => r.Profiles), state == null, now, doc.Profiles);
            MergeOrder(shared.Select(Id).ToList(), state, remote, now, doc);

            var newServers = Apply(shared, doc.Servers, doc.Order);
            var position = profiles.Select((p, i) => (Id(p), i)).ToDictionary(x => x.Item1, x => x.i);
            var newProfiles = Apply(profiles, doc.Profiles, doc.Profiles.Where(x => !x.Value.Deleted).Select(x => x.Key)
                .OrderBy(id => position.TryGetValue(id, out int i) ? i : int.MaxValue).ThenBy(id => id, StringComparer.Ordinal).ToList());

            // Wpisy, które zostają na tym komputerze (REST, COM), wracają na swoje miejsca: za tym samym sąsiadem co dotąd.
            for (int i = 0; i < servers.Count; i++)
            {
                if (IsShared(servers[i])) continue;
                int after = i == 0 ? -1 : newServers.FindIndex(x => Id(x) == Id(servers[i - 1]));
                newServers.Insert(i == 0 ? 0 : after < 0 ? newServers.Count : after + 1, servers[i]);
            }

            bool Same(IReadOnlyList<JsonObject> a, IReadOnlyList<JsonObject> b) => a.Count == b.Count && !a.Where((x, i) => Id(x) != Id(b[i]) || Canonical(Clean(x)) != Canonical(Clean(b[i]))).Any();
            var had = new HashSet<string>(servers.Select(Id));
            return new SyncResult
            {
                Document = doc, Servers = newServers, Profiles = newProfiles, ServerIds = serverIds, ProfileIds = profileIds,
                RemovedServers = shared.Select(Id).Where(id => doc.Servers[id].Deleted).ToList(),
                RemovedProfiles = profiles.Select(Id).Where(id => doc.Profiles[id].Deleted).ToList(),
                Added = newServers.Count(x => !had.Contains(Id(x))),
                LocalChanged = serverIds.Count > 0 || profileIds.Count > 0 || !Same(servers, newServers) || !Same(profiles, newProfiles)
            };
        }

        /// <summary>
        /// Odcisk listy, którą aplikacja sama zapisała. Inny przy starcie = plik zmieniło coś z zewnątrz (uszkodzenie, cofnięcie
        /// przez antywirus, odtworzenie kopii). Brakujących serwerów nie wolno wtedy uznać za usunięte przez użytkownika.
        /// </summary>
        public static string Fingerprint(IEnumerable<JsonObject> servers, IEnumerable<JsonObject> profiles)
        {
            var sb = new StringBuilder();
            foreach (var list in new[] { servers, profiles })
            {
                foreach (var o in list) sb.Append(Id(o)).Append('=').Append(Canonical(Clean(o))).Append('\n');
                sb.Append("--\n");
            }
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
        }

        private static bool IsShared(JsonObject server) => !LocalProtocols.Contains(Text(server, "Protocol"));
        private static string Id(JsonObject o) => Text(o, "Id");
        private static string Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue(out string s) ? s : o[key]?.ToJsonString() ?? "";

        private static void MergeKind(IReadOnlyList<JsonObject> local, Dictionary<string, SyncEntry> state, IEnumerable<Dictionary<string, SyncEntry>> remotes, bool first, long now, Dictionary<string, SyncEntry> to)
        {
            remotes = remotes.ToList();
            // 1. Co zmieniło się na tym komputerze od ostatniego scalenia.
            foreach (var item in local)
            {
                string id = Id(item);
                var entry = new SyncEntry(0, Clean(item));
                if (state != null && state.TryGetValue(id, out var known))
                    to[id] = !known.Deleted && known.Canonical == entry.Canonical ? known : entry with { Time = Math.Max(now, known.Time + 1) };
                else
                    // Przy dołączaniu ten sam serwer bierzemy ze wspólnego pliku, dlatego nasz dostaje najstarszy czas. Usunięty
                    // tam, a obecny u nas, wraca: dołączenie nie może niczego skasować.
                    to[id] = entry with { Time = first && remotes.Any(r => r.TryGetValue(id, out var e) && !e.Deleted) ? 1 : now };
            }
            foreach (var (id, known) in state ?? new Dictionary<string, SyncEntry>())
                if (!to.ContainsKey(id)) to[id] = known.Deleted ? known : new SyncEntry(Math.Max(now, known.Time + 1), null);

            // 2. Nowsza zmiana wygrywa.
            foreach (var remote in remotes)
                foreach (var (id, theirs) in remote)
                    if (!to.TryGetValue(id, out var ours) || Newer(theirs, ours)) to[id] = theirs;

            // Ślad po usunięciu trzymamy, dopóki jakiś komputer mógł go nie widzieć; ten, który dotyczy naszego wpisu, zawsze.
            var mine = new HashSet<string>(local.Select(Id));
            foreach (var id in to.Where(x => x.Value.Deleted && x.Value.Time < now - TombstoneMs && !mine.Contains(x.Key)).Select(x => x.Key).ToList()) to.Remove(id);
        }

        private static bool Newer(SyncEntry a, SyncEntry b)
            => a.Time != b.Time ? a.Time > b.Time : a.Deleted != b.Deleted ? b.Deleted : string.CompareOrdinal(a.Canonical, b.Canonical) > 0;

        private static void MergeOrder(List<string> local, SyncDocument state, IReadOnlyList<SyncDocument> remote, long now, SyncDocument doc)
        {
            var ids = local;
            long time = now;
            if (state != null)
            {
                // Dodanie albo usunięcie serwera to nie przestawienie: liczy się wzajemna kolejność tych, które były i są.
                bool moved = !state.Order.Where(local.Contains).SequenceEqual(local.Where(state.Order.Contains));
                time = moved ? Math.Max(now, state.OrderTime + 1) : state.OrderTime;
                if (!moved) ids = state.Order;
            }
            else if (remote.Count > 0) time = 0;   // dołączanie: kolejność wspólna

            // Remis rozstrzygamy na listach sprowadzonych do tych samych, istniejących serwerów. Inaczej wynik zależałby od tego,
            // co dany komputer widział wcześniej, i komputery nie doszłyby do jednej kolejności.
            var live = doc.Servers.Where(x => !x.Value.Deleted).OrderBy(x => x.Value.Time).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key).ToList();
            List<string> Complete(IEnumerable<string> list)
            {
                var kept = list.Where(id => doc.Servers.TryGetValue(id, out var e) && !e.Deleted).Distinct().ToList();
                var known = new HashSet<string>(kept);
                kept.AddRange(live.Where(id => !known.Contains(id)));   // nowe na końcu, od najstarszego
                return kept;
            }
            ids = Complete(ids);
            foreach (var r in remote)
            {
                if (r.OrderTime < time) continue;
                var theirs = Complete(r.Order);
                if (r.OrderTime > time || string.CompareOrdinal(string.Join("\n", theirs), string.Join("\n", ids)) > 0) { ids = theirs; time = r.OrderTime; }
            }
            doc.Order = ids;
            doc.OrderTime = time;
        }

        private static List<JsonObject> Apply(IReadOnlyList<JsonObject> local, Dictionary<string, SyncEntry> merged, IReadOnlyList<string> order)
        {
            var mine = local.ToDictionary(Id);
            return order.Select(id =>
            {
                var o = new JsonObject { ["Id"] = id };
                foreach (var (k, v) in merged[id].Data) o[k] = v?.DeepClone();
                if (mine.TryGetValue(id, out var old))
                    foreach (var (k, v) in old)
                        if (k != "Id" && LocalFields.Contains(k)) o[k] = v?.DeepClone();
                return o;
            }).ToList();
        }

        // ---------- Pierwsze dołączenie: ten sam serwer pod innym Id ----------

        private static string Key(JsonObject o, params string[] fields) => string.Join("\n", fields.Select(f => Text(o, f).Trim().ToLowerInvariant()));

        private static Dictionary<string, string> MatchIds(IReadOnlyList<JsonObject> local, IEnumerable<Dictionary<string, SyncEntry>> remotes, Func<JsonObject, string> key)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var theirs = new Dictionary<string, string>(StringComparer.Ordinal);
            var ids = new HashSet<string>(local.Select(Id));
            foreach (var r in remotes)
                foreach (var (id, e) in r.OrderBy(x => x.Key, StringComparer.Ordinal))
                    if (!e.Deleted && !ids.Contains(id)) theirs.TryAdd(key(e.Data), id);
            foreach (var o in local)
                if (theirs.Remove(key(Clean(o)), out string id)) map[Id(o)] = id;
            // Serwer, którego Id jest już we wspólnym pliku, zostaje przy swoim.
            foreach (var r in remotes) foreach (var id in r.Keys) map.Remove(id);
            return map;
        }

        private static List<JsonObject> Rename(IReadOnlyList<JsonObject> list, Dictionary<string, string> own, Dictionary<string, string> servers, Dictionary<string, string> profiles)
        {
            void Map(JsonObject o, string field, Dictionary<string, string> ids) { if (ids != null && ids.TryGetValue(Text(o, field), out string id)) o[field] = id; }
            return list.Select(o =>
            {
                var c = (JsonObject)o.DeepClone();
                Map(c, "Id", own);
                Map(c, "SshServerId", servers);
                Map(c, "CredentialProfileId", profiles);
                return c;
            }).ToList();
        }

        // ---------- Postać kanoniczna ----------

        /// <summary>Treść wpisu do wspólnego pliku: bez pól lokalnych, pustych i domyślnych.</summary>
        public static JsonObject Clean(JsonObject o)
        {
            var c = new JsonObject();
            foreach (var (k, v) in o)
            {
                if (LocalFields.Contains(k) || v == null || v is JsonArray { Count: 0 }) continue;
                if (v is JsonValue s && s.TryGetValue(out string text) && text.Length == 0) continue;
                if (Defaults.TryGetValue(k, out string def) && Canonical(v) == def) continue;
                c[k] = v.DeepClone();
            }
            return c;
        }

        public static string Canonical(JsonNode node)
        {
            var sb = new StringBuilder();
            Write(node, sb);
            return sb.ToString();
        }

        private static void Write(JsonNode node, StringBuilder sb)
        {
            switch (node)
            {
                case null: sb.Append("null"); break;
                case JsonObject o:
                    sb.Append('{');
                    foreach (var (k, v) in o.OrderBy(x => x.Key, StringComparer.Ordinal))
                    {
                        if (sb[^1] != '{') sb.Append(',');
                        Quote(k, sb);
                        sb.Append(':');
                        Write(v, sb);
                    }
                    sb.Append('}');
                    break;
                case JsonArray a:
                    sb.Append('[');
                    for (int i = 0; i < a.Count; i++) { if (i > 0) sb.Append(','); Write(a[i], sb); }
                    sb.Append(']');
                    break;
                default:
                    switch (node.GetValueKind())
                    {
                        case JsonValueKind.String: Quote(node.GetValue<string>(), sb); break;
                        case JsonValueKind.Number:
                            // Mac trzyma liczby jako Double: 2 i 2.0 to ta sama wartość.
                            double d = double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);
                            sb.Append(d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture));
                            break;
                        default: sb.Append(node.ToJsonString()); break;   // true, false
                    }
                    break;
            }
        }

        // Ucieczki tylko tam, gdzie wymaga ich JSON; tak samo robi Mac, a tekst służy też do rozstrzygania remisów.
        private static void Quote(string s, StringBuilder sb)
        {
            sb.Append('"');
            foreach (char c in s)
                if (c is '"' or '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            sb.Append('"');
        }
    }
}
