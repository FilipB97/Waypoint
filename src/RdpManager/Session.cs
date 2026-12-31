using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Forms.Integration;
using AxMSTSCLib;
using RdpManager.Models;

namespace RdpManager
{
    /// <summary>
    /// Jedna otwarta sesja RDP. Trzyma własną kontrolkę ActiveX i host WPF.
    /// Kontrolki wszystkich sesji żyją równolegle w kontenerze — przełączanie
    /// zakładek to zmiana Visibility (bez reparentowania HWND, żeby nie zrywać sesji).
    /// </summary>
    public class Session
    {
        public ServerInfo Server { get; }
        public AxMsRdpClient11NotSafeForScripting Rdp { get; }
        public WindowsFormsHost Host { get; }

        /// <summary>Terminal tekstowy (SSH/Telnet/Serial na xterm) — null dla sesji RDP.</summary>
        public XtermControl Term { get; }
        public bool IsTerm => Term != null;

        /// <summary>Widok VNC (WPF, protokół w Core/Rfb) — null dla pozostałych protokołów.</summary>
        public VncView Vnc { get; }
        public bool IsVnc => Vnc != null;

        /// <summary>Hasła do serwerów pośrednich (wg Id), gdy nie są zapisane. Tylko w pamięci tej karty.</summary>
        public Dictionary<string, string> JumpPasswords { get; } = new Dictionary<string, string>();

        /// <summary>Serwer pośredni bieżącego połączenia; zamykany z kartą.</summary>
        public SshConnectionFactory Jump { get; set; }

        /// <summary>Podgląd Glass (WebView2) — null dla pozostałych protokołów.</summary>
        public GlassView Glass { get; }
        public bool IsGlass => Glass != null;

        /// <summary>Terminal SSH, jeśli to sesja SSH (skrót dla ścieżek SSH-owych: SFTP, tunele).</summary>
        public SshTerminalControl Ssh => Term as SshTerminalControl;
        public bool IsSsh => Term is SshTerminalControl;

        /// <summary>Widok plików (SFTP/FTP): dwupanelowy lokalny↔zdalny — null dla pozostałych protokołów.</summary>
        public DualFilePanel Files { get; }
        public bool IsFiles => Files != null;

        /// <summary>Konektor sesji plikowej: poświadczenia + fabryka <see cref="IRemoteFs"/> (null poza SFTP/FTP).</summary>
        public IFileConnector FilesConn { get; }

        /// <summary>Konsola HTTP/REST — null poza protokołem Rest.</summary>
        public RestConsole Rest { get; }
        public bool IsRest => Rest != null;

        /// <summary>Element wizualny sesji w kontenerze (host RDP, widok VNC, terminal, panel plików albo konsola REST).</summary>
        public FrameworkElement View => IsTerm ? (FrameworkElement)Term
                                      : IsFiles ? (FrameworkElement)Files
                                      : IsRest ? (FrameworkElement)Rest
                                      : IsVnc ? (FrameworkElement)Vnc
                                      : IsGlass ? (FrameworkElement)Glass
                                      : Host;

        public FrameworkElement TabButton { get; set; }
        public bool Connected { get; set; }

        /// <summary>Czy sesja doszła do pełnego zalogowania (odróżnia błąd połączenia od zwykłego rozłączenia).</summary>
        public bool LoggedIn { get; set; }

        /// <summary>Ostatnie połączenie odrzuciło poświadczenia (złe albo zmienione hasło, konto zablokowane).
        /// Błąd sieci przed zalogowaniem (serwer jeszcze się restartuje) się nie liczy (#284).</summary>
        public bool LoginFailed { get; private set; }

        /// <summary>Czy ta karta była już połączona (terminal ma wtedy treść, której nie zasłaniamy).</summary>
        public bool EverConnected { get; private set; }

        /// <summary>Czy ostatnia próba doszła do działającej sesji: „przerwane" zamiast „nie udało się".</summary>
        public bool Dropped { get; private set; }

        /// <summary>Kiedy skończyło się ostatnie połączenie albo próba; null = jeszcze nie łączono.</summary>
        public DateTime? EndedAt { get; private set; }

        /// <summary>Powód rozłączenia i wskazówka, bez przedrostka „Rozłączono:".</summary>
        public string EndReason { get; set; }
        public string EndHint { get; set; }

        /// <summary>Rozłączył użytkownik, więc nie ma błędu do pokazania.</summary>
        public bool ClosedByUser { get; set; }

        /// <summary>Trwa rozłączanie starej sesji RDP, a zaraz po nim ma ruszyć nowe połączenie.</summary>
        public bool ConnectWhenClosed { get; set; }

        /// <summary>Trwa odczyt hasła z menedżera haseł; anulowanie kończy próbę połączenia.</summary>
        public System.Threading.CancellationTokenSource PasswordFetch { get; set; }

        /// <summary>Karta pokazuje formularz logowania; <see cref="LoginNote"/> mówi dlaczego.</summary>
        public bool AskLogin { get; set; }
        public string LoginNote { get; set; }

        /// <summary>„Połącz jako…": wpisane dane zastępują profil poświadczeń, a nie tylko uzupełniają hasło.</summary>
        public bool LoginReplacesProfile { get; set; }

        /// <summary>Nieprzesłany formularz. Trzymany przy karcie, żeby przełączenie na inną (np. po hasło) go nie czyściło.</summary>
        public LoginDraft Draft { get; set; }

        public string Status { get; set; } = LocalizationManager.S("S.st.disconnectedShort");
        public StatusKind StatusKind { get; set; } = StatusKind.Info;

        /// <summary>Hasło — wyłącznie w pamięci, na czas życia sesji. Nigdzie nie zapisywane.</summary>
        public string Password { get; set; } = "";

        /// <summary>Utrzymuje rozdzielczość sesji = rozmiar kontrolki (pełny ekran/resize).</summary>
        public RdpDynamicResolution Resizer { get; set; }

        public Session(ServerInfo server, AxMsRdpClient11NotSafeForScripting rdp, WindowsFormsHost host)
        {
            Server = server;
            Rdp = rdp;
            Host = host;
        }

        /// <summary>Sesja terminalowa (SSH/Telnet/Serial) — zamiast kontrolki RDP żyje terminal.</summary>
        public Session(ServerInfo server, XtermControl term)
        {
            Server = server;
            Term = term;
        }

        /// <summary>Sesja VNC — widok WPF zamiast hosta WinForms.</summary>
        public Session(ServerInfo server, VncView vnc)
        {
            Server = server;
            Vnc = vnc;
        }

        /// <summary>Sesja Glass — strona zdalnego komputera w WebView2.</summary>
        public Session(ServerInfo server, GlassView glass)
        {
            Server = server;
            Glass = glass;
        }

        /// <summary>Sesja plikowa (SFTP/FTP) — panel plików zamiast kontrolki/terminala; łączy się leniwie.</summary>
        public Session(ServerInfo server, DualFilePanel files, IFileConnector conn)
        {
            Server = server;
            Files = files;
            FilesConn = conn;
        }

        /// <summary>Sesja REST — konsola HTTP zamiast kontrolki/terminala; brak cyklu łączenia (gotowa od razu).</summary>
        public Session(ServerInfo server, RestConsole rest)
        {
            Server = server;
            Rest = rest;
        }

        /// <summary>Wspólny stan „połączono" (dedup B3/B4): ustaw flagę + wpis do dziennika połączeń.
        /// Woła zarówno SessionManager (karta), jak i SessionWindow (osobne okno).</summary>
        public void MarkConnected()
        {
            Connected = true;
            EverConnected = true;
            ConnectionLog.Append("CONNECTED", Server);
        }

        /// <summary>Wspólny stan „rozłączono" (dedup B3/B4): wyzeruj flagi, zaloguj DISCONNECTED/FAILED wg
        /// tego, czy zdążono się zalogować, i wyczyść hasło z pamięci, gdy nie jest zapisane w Credential
        /// Managerze (ponowne łączenie wymusi jego wpisanie).</summary>
        public void MarkDisconnected(bool wasLoggedIn, bool credentialError = false)
        {
            Connected = false;
            LoggedIn = false;
            LoginFailed = !wasLoggedIn && credentialError;
            Dropped = wasLoggedIn;
            EndedAt = DateTime.Now;
            ConnectionLog.Append(wasLoggedIn ? "DISCONNECTED" : "FAILED", Server);
            if (!Server.SavePassword) Password = "";
        }
    }

    public sealed record LoginDraft(string User, string Domain, string Password, bool Save, bool WindowsAccount);

    /// <summary>Rodzaj komunikatu statusu.</summary>
    public enum StatusKind
    {
        Info,
        Connecting,
        Ok,
        Error
    }
}
