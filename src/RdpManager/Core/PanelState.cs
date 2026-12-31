using RdpManager.Models;

namespace RdpManager.Core
{
    /// <summary>
    /// Czy panel boczny jest zwinięty do wąskiego paska. Przy pulpicie zdalnym zwija się sam, bo tam liczy się
    /// szerokość obrazu; ręczna zmiana wygrywa i dotyczy osobno pulpitów zdalnych, a osobno reszty aplikacji.
    /// </summary>
    public sealed class PanelState
    {
        /// <summary>Zwinięty ręcznie poza pulpitami zdalnymi (zapamiętywane w ustawieniach).</summary>
        public bool UserCollapsed { get; private set; }

        private bool? _remoteChoice;   // decyzja użytkownika przy pulpicie zdalnym, do zamknięcia aplikacji

        public PanelState(bool userCollapsed) => UserCollapsed = userCollapsed;

        public bool IsCollapsed(bool remoteScreen, bool autoCollapse)
            => remoteScreen && autoCollapse ? _remoteChoice ?? true : UserCollapsed;

        public void Set(bool collapsed, bool remoteScreen, bool autoCollapse)
        {
            if (remoteScreen && autoCollapse) _remoteChoice = collapsed;
            else UserCollapsed = collapsed;
        }

        /// <summary>Sesje, które pokazują ekran innego komputera.</summary>
        public static bool IsRemoteScreen(RemoteProtocol p)
            => p == RemoteProtocol.Rdp || p == RemoteProtocol.Vnc || p == RemoteProtocol.Glass;
    }

    /// <summary>Krótki stan po prawej stronie wiersza serwera: „offline", opóźnienie albo nic (działa).</summary>
    public static class RowStatus
    {
        public enum Kind { None, Offline, Latency }

        /// <param name="probed">Czy ten serwer był już sprawdzony. Bez tego świeżo uruchomiona aplikacja
        /// pokazywałaby „offline" przy każdym serwerze.</param>
        public static Kind For(ServerInfo s, bool probed, bool showLatency)
        {
            if (!s.IsProbeable || !probed) return Kind.None;
            if (s.Status == ServerStatus.Offline) return Kind.Offline;
            return showLatency && s.LatencyMs >= 0 ? Kind.Latency : Kind.None;
        }
    }
}
