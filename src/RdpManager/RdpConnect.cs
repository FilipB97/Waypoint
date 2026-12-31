using System;
using AxMSTSCLib;
using MSTSCLib;
using RdpManager.Core;
using RdpManager.Models;

namespace RdpManager
{
    /// <summary>
    /// Wspólna konfiguracja kontrolki RDP tuż PRZED <c>Connect()</c> — jedna prawda dla sesji w karcie
    /// (MainWindow) i w osobnym oknie (SessionWindow). Kolejność operacji 1:1 jak w oryginale. RemoteApp
    /// NIE jest tu ustawiany — ma go tylko MainWindow i robi to po Apply. Login/domena/hasło przychodzą
    /// z zewnątrz jako EFEKTYWNE (MainWindow rozwiązuje profil poświadczeń, SessionWindow ma je gotowe).
    /// </summary>
    internal static class RdpConnect
    {
        private static bool _cursorScalingDisabled;

        public static void Apply(AxMsRdpClient11NotSafeForScripting rdp, ServerInfo server, AppSettings settings,
                                 string user, string domain, string password)
        {
            IMsRdpClientAdvancedSettings8 adv = rdp.AdvancedSettings9;
            adv.RDPPort = server.Port;
            // Weryfikacja tożsamości serwera (domyślnie 2 = ostrzegaj) — chroni przed MITM.
            adv.AuthenticationLevel = RdpConfigurator.ClampAuthLevel(server.AuthenticationLevel);
            adv.EnableCredSspSupport = true;
            adv.ConnectToAdministerServer = server.AdminSession;   // sesja konsolowa (mstsc /admin)
            // Wartość wyjściowa; ostateczną ustala RdpDynamicResolution.ApplyPreConnect wg ustawień
            // (stała rozdzielczość => SmartSizing, „dopasuj do okna" => dynamiczna rozdzielczość).
            adv.SmartSizing = false;
            adv.EnableAutoReconnect = settings.AutoReconnect;
            rdp.ColorDepth = settings.ColorDepth;
            adv.RedirectClipboard = server.RedirectClipboard;
            adv.RedirectDrives = server.RedirectDrives;
            adv.RedirectPrinters = server.RedirectPrinters;
            adv.AudioRedirectionMode = RdpConfigurator.ClampAudioMode(server.AudioMode);
            // Skróty Windows (Win, Alt+Tab) lokalnie albo w sesji; da się ustawić tylko przed połączeniem.
            try { rdp.SecuredSettings2.KeyboardHookMode = RdpConfigurator.KeyboardHookMode(server.KeyboardHookMode, settings.RdpKeyboardHookMode); } catch { }

            // UseMultimon = false: pełny ekran kontrolki (FullScreen + UseMultimon) crashuje w WindowsFormsHost
            // (SEH w DispatchMessage). Multi-monitor realizujemy rozpięciem NASZEGO okna, nie kontrolki.
            try { ((IMsRdpClientNonScriptable5)rdp.GetOcx()).UseMultimon = false; } catch { }

            // Kursor z sesji: serwer przysyła go już w skali swojego DPI — bez tego kontrolka powiększała go
            // jeszcze raz wg DPI lokalnego monitora (przy 200% kursor wychodził ogromny, #241). Ustawienie
            // dotyczy całego procesu, więc raz; starsze systemy nie znają metody — wtedy nic się nie zmienia.
            if (!_cursorScalingDisabled)
            {
                _cursorScalingDisabled = true;
                try { ((IMsRdpClientNonScriptable8)rdp.GetOcx()).DisableDpiCursorScalingForProcess(); } catch { }
            }

            // Przy odrzuconym haśle kontrolka pokazywała systemowe okno Windows, a Waypoint o niczym nie wiedział. Bez pytań
            // rozłącza się z kodem błędu i hasło poprawia się w karcie. Pytania zostają tam, gdzie są potrzebne: konto Windows,
            // brama (własny login) i puste hasło (wtedy Windows proponuje kartę inteligentną albo Windows Hello).
            bool mayAsk = server.UseWindowsAccount || string.IsNullOrEmpty(password) || !string.IsNullOrWhiteSpace(server.GatewayHostname);
            try { ((IMsRdpClientNonScriptable5)rdp.GetOcx()).AllowPromptingForCredentials = mayAsk; } catch { }

            ApplyGateway(rdp, server);

            rdp.Server = server.Host;
            if (server.UseWindowsAccount)
            {
                rdp.UserName = ""; rdp.Domain = ""; adv.ClearTextPassword = "";
            }
            else
            {
                rdp.UserName = user; rdp.Domain = domain; adv.ClearTextPassword = password;
            }
        }

        /// <summary>Konfiguruje bramę RD Gateway / jump-host, jeśli serwer ją ma. Bezpieczne dla starszych kontrolek.</summary>
        public static void ApplyGateway(AxMsRdpClient11NotSafeForScripting rdp, ServerInfo server)
        {
            try
            {
                var ts = rdp.TransportSettings;
                if (string.IsNullOrWhiteSpace(server.GatewayHostname))
                {
                    ts.GatewayUsageMethod = 0; // brak bramy
                    return;
                }
                ts.GatewayHostname = server.GatewayHostname;
                ts.GatewayUsageMethod = RdpConfigurator.GatewayUsageMethod(server.GatewayHostname, server.GatewayUsageMethod);
                ts.GatewayProfileUsageMethod = 1; // 1 = jawnie z ustawień połączenia
                ts.GatewayCredsSource = 0;        // 0 = login/hasło (TSC_PROXY_CREDS_MODE_USERPASS)
            }
            catch (Exception) { /* kontrolka bez obsługi bramy — pomijamy */ }
        }
    }
}
