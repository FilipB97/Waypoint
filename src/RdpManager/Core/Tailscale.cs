using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using RdpManager.Models;

namespace RdpManager.Core
{
    /// <summary>Komputer w sieci Tailscale użytkownika.</summary>
    /// <param name="Host">Pełna nazwa MagicDNS bez kropki na końcu, np. „mac-studio.tail1234.ts.net".</param>
    /// <param name="Ip">Adres IPv4 w Tailscale; działa także bez MagicDNS.</param>
    public sealed record TailscaleDevice(string Name, string Host, string Ip, string Os, bool Online, DateTime? LastSeen)
    {
        /// <summary>Najczęstszy sposób łączenia z takim systemem; użytkownik może go zmienić przy dodawaniu.</summary>
        public RemoteProtocol SuggestedProtocol => Os.ToLowerInvariant() switch
        {
            "windows" => RemoteProtocol.Rdp,
            "macos" => RemoteProtocol.Vnc,
            _ => RemoteProtocol.Ssh
        };

        /// <summary>Czy wpis z listy serwerów prowadzi do tego komputera (pełna nazwa, krótka nazwa albo adres).</summary>
        public bool Matches(string host)
        {
            string h = (host ?? "").Trim().TrimEnd('.');
            if (Uri.TryCreate(h, UriKind.Absolute, out var url) && url.Host.Length > 0) h = url.Host;   // Glass i WWW mają pełny adres
            return h.Length > 0 && (h.Equals(Host, StringComparison.OrdinalIgnoreCase) || h.Equals(Host.Split('.')[0], StringComparison.OrdinalIgnoreCase) || h == Ip);
        }
    }

    /// <summary>Podpowiedź do „Sprawdź połączenie", gdy adres należy do Tailscale.</summary>
    public enum TailscaleAdvice { None, NotInstalled, NeedsLogin, TurnedOff, UnknownDevice, DeviceOffline, DeviceOnline }

    /// <summary>
    /// Stan Tailscale na tym komputerze z polecenia „tailscale status --json". Bez konta i klucza API: pytamy tylko program, który
    /// i tak tu działa. Tailscale zastrzega, że format może się zmienić, więc brakujące pola nie są błędem.
    /// </summary>
    public sealed class TailscaleStatus
    {
        public bool Running { get; private init; }
        /// <summary>Trzeba się zalogować w programie Tailscale.</summary>
        public bool NeedsLogin { get; private init; }
        public IReadOnlyList<TailscaleDevice> Devices { get; private init; } = Array.Empty<TailscaleDevice>();

        /// <summary>Program jest, ale jego usługa nie działa albo nie odpowiada.</summary>
        public static readonly TailscaleStatus Stopped = new TailscaleStatus();

        // Telefony i telewizory są w sieci, ale nie ma się do nich czym połączyć.
        private static readonly HashSet<string> NoRemoteAccess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "iOS", "android", "tvOS", "watchOS" };

        /// <summary>null = to nie jest odpowiedź Tailscale.</summary>
        public static TailscaleStatus Parse(string json)
        {
            JsonObject root;
            try { root = JsonNode.Parse(json) as JsonObject; }
            catch (JsonException) { return null; }
            string state = Text(root, "BackendState");
            if (state.Length == 0) return null;

            var devices = new List<TailscaleDevice>();
            foreach (var (_, node) in root["Peer"] as JsonObject ?? new JsonObject())
            {
                if (node is not JsonObject p) continue;
                string dns = Text(p, "DNSName").TrimEnd('.'), os = Text(p, "OS");
                // Bez nazwy: węzły techniczne Tailscale. Mullvad: wyjścia VPN. Sharee: cudze komputery, którym tylko coś udostępniliśmy.
                if (dns.Length == 0 || dns.EndsWith(".mullvad.ts.net", StringComparison.OrdinalIgnoreCase) || Flag(p, "ShareeNode") || NoRemoteAccess.Contains(os)) continue;
                var ips = (p["TailscaleIPs"] as JsonArray)?.Select(x => x is JsonValue v && v.TryGetValue(out string s) ? s : "").ToList() ?? new List<string>();
                string label = dns.Split('.')[0], host = Text(p, "HostName");
                // Nazwa nadana komputerowi ładniej wygląda („Mac Studio"), ale bywa ogólna, wtedy zostaje ta z Tailscale.
                string name = host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? label : host;
                DateTime? seen = DateTime.TryParse(Text(p, "LastSeen"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) && d.Year > 2000 ? d : null;
                devices.Add(new TailscaleDevice(name, dns, ips.FirstOrDefault(i => i.Contains('.')) ?? ips.FirstOrDefault() ?? "", os, Flag(p, "Online"), seen));
            }
            return new TailscaleStatus
            {
                Running = state == "Running",
                NeedsLogin = state is "NeedsLogin" or "NeedsMachineAuth",
                Devices = devices.OrderByDescending(d => d.Online).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList()
            };
        }

        public TailscaleDevice Find(string host) => Devices.FirstOrDefault(d => d.Matches(host));

        /// <summary>Czy adres działa tylko przez Tailscale: nazwa *.ts.net albo adres z jego puli.</summary>
        public static bool IsTailscaleHost(string host)
        {
            string h = (host ?? "").Trim().Trim('[', ']').TrimEnd('.');
            if (h.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)) return true;
            if (!IPAddress.TryParse(h, out var ip)) return false;
            var b = ip.GetAddressBytes();
            return b.Length == 4 ? b[0] == 100 && (b[1] & 0xC0) == 64 : b[0] == 0xFD && b[1] == 0x7A && b[2] == 0x11 && b[3] == 0x5C && b[4] == 0xA1 && b[5] == 0xE0;
        }

        /// <summary>Co podpowiedzieć, gdy komputer z tym adresem nie odpowiada. <paramref name="status"/> null = Tailscale nie jest tu zainstalowany.</summary>
        public static TailscaleAdvice Advise(string host, TailscaleStatus status)
        {
            var device = status?.Find(host);
            if (device == null && !IsTailscaleHost(host)) return TailscaleAdvice.None;
            if (status == null) return TailscaleAdvice.NotInstalled;
            if (status.NeedsLogin) return TailscaleAdvice.NeedsLogin;
            if (!status.Running) return TailscaleAdvice.TurnedOff;
            return device == null ? TailscaleAdvice.UnknownDevice : device.Online ? TailscaleAdvice.DeviceOnline : TailscaleAdvice.DeviceOffline;
        }

        private static string Text(JsonObject o, string key) => o?[key] is JsonValue v && v.TryGetValue(out string s) ? s : "";
        private static bool Flag(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue(out bool b) && b;
    }
}
