using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RdpManager.Models;

namespace RdpManager.Core
{
    /// <summary>Połączenia z jednym serwerem, odczytane z connections.log (format: RdpUtils.FormatConnectionLog).</summary>
    public static class ConnectionHistory
    {
        /// <param name="Length">Czas trwania; null, gdy dziennik nie ma wpisu o rozłączeniu.</param>
        public sealed record Entry(DateTime Start, TimeSpan? Length);

        private const int NameAt = 19 + 2 + 12 + 1;   // znacznik czasu, dwie spacje, zdarzenie, spacja

        // Wzorzec z tej samej funkcji, która pisze dziennik: czyszczenie nazw musi być identyczne.
        private static string KeyOf(ServerInfo server) => KeyIn(RdpUtils.FormatConnectionLog(default, "X", server));

        /// <summary>„nazwa (adres:port)" z linii dziennika, bez loginu; null dla linii uszkodzonej.</summary>
        private static string KeyIn(string line)
        {
            int end = line == null || line.Length < NameAt ? -1 : line.LastIndexOf(" user=", StringComparison.Ordinal);
            return end > NameAt ? line.Substring(NameAt, end - NameAt) : null;
        }

        private static string Event(string line) => line.Substring(21, 12).TrimEnd();

        private static bool TryTime(string line, out DateTime at)
            => DateTime.TryParseExact(line.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out at);

        /// <summary>Kiedy ostatnio połączono się z każdym z serwerów (bez wpisu = nie ma go w dzienniku).</summary>
        public static Dictionary<ServerInfo, DateTime> LastUsed(IEnumerable<ServerInfo> servers, IEnumerable<string> lines)
        {
            var byKey = servers.ToLookup(KeyOf);
            var result = new Dictionary<ServerInfo, DateTime>();
            foreach (var line in lines ?? Enumerable.Empty<string>())
            {
                var key = KeyIn(line);
                if (key == null || !byKey.Contains(key) || Event(line) != "CONNECTED" || !TryTime(line, out var at)) continue;
                foreach (var s in byKey[key]) result[s] = at;   // dziennik jest chronologiczny
            }
            return result;
        }

        /// <summary>Ostatnie połączenia, od najnowszego. Serwer rozpoznajemy po nazwie, adresie i porcie, bo dziennik nie ma Id.</summary>
        public static List<Entry> For(ServerInfo server, IEnumerable<string> lines, int max)
        {
            string key = KeyOf(server);
            var found = new List<Entry>();
            foreach (var line in lines ?? Enumerable.Empty<string>())
            {
                if (KeyIn(line) != key || !TryTime(line, out var at)) continue;
                string ev = Event(line);
                if (ev == "CONNECTED") found.Add(new Entry(at, null));
                else if (ev == "DISCONNECTED" && found.Count > 0 && found[^1].Length == null && at >= found[^1].Start)
                    found[^1] = found[^1] with { Length = at - found[^1].Start };
            }
            found.Reverse();
            return found.Take(max).ToList();
        }
    }

    /// <summary>Co pokazać na Pulpicie.</summary>
    public static class HomeModel
    {
        public const int MaxSet = 10;

        /// <summary>Grupy, które da się rozsądnie otworzyć naraz: od 2 do 10 serwerów, bez kolekcji REST.</summary>
        public static List<(string Name, List<ServerInfo> Servers)> Sets(IEnumerable<ServerInfo> servers)
            => servers.Where(s => s.Protocol != RemoteProtocol.Rest && !string.IsNullOrWhiteSpace(s.Group))
                .GroupBy(s => s.Group.Trim(), StringComparer.CurrentCultureIgnoreCase)
                .Where(g => g.Count() >= 2 && g.Count() <= MaxSet)
                .Select(g => (g.Key, g.ToList())).ToList();

        /// <summary>Serwery, które nie odpowiadają i na których użytkownikowi zależy: przypięte albo niedawno używane.
        /// Bez tego ograniczenia lista wyłączonych maszyn zasłaniałaby resztę Pulpitu.</summary>
        public static List<ServerInfo> Unreachable(IEnumerable<ServerInfo> servers, IEnumerable<ServerInfo> recent, Func<ServerInfo, bool> probed)
        {
            var care = recent.ToHashSet();
            return servers.Where(s => (s.Pinned || care.Contains(s)) && RowStatus.For(s, probed(s), false) == RowStatus.Kind.Offline).ToList();
        }
    }
}
