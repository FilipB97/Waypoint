using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Forms.Integration;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AxMSTSCLib;
using MSTSCLib;
using RdpManager.Core;
using RdpManager.Core.Rfb;
using RdpManager.Models;
using RdpManager.ViewModels;

namespace RdpManager.Controllers
{
    /// <summary>
    /// Cykl życia sesji 8 protokołów: fabryka (OpenServer/LaunchServer/OpenUrl), łączenie i rozłączanie
    /// (BeginConnect/ConnectSession/ConnectVnc/ConnectTerm/ConnectFiles + Wire*Events), podgląd/kanwa/toolbar,
    /// podział ekranu, wyciąganie do okna i status. Wyniesione 1:1 z MainWindow (PR 6 planu
    /// docs/REFACTOR-MAINWINDOW.md, wzorzec „back-reference move-method"). Współdzielony rdzeń
    /// (_owner._sessions/_owner._active/_owner._paneLeft/_owner._paneRight/_owner._splitDropSession/_owner._sessionWindows/_owner._settings/_vm) ZOSTAJE
    /// w MainWindow (dostęp przez _owner.), więc odwołania w pozostałych kontrolerach się nie zmieniają.
    /// Jedyny zamierzony nie-mechaniczny fragment (B3/B4): RefreshIfActive + Session.MarkConnected/
    /// MarkDisconnected (współdzielone z SessionWindow.WireEvents).
    /// </summary>
    internal sealed class SessionManager
    {
        private readonly MainWindow _owner;

        private static string L(string key) => LocalizationManager.S(key);

        public SessionManager(MainWindow owner) => _owner = owner;

        // Zwija powtórzony epilog handlerów (~5×): po zdarzeniu sesji odśwież toolbar+kanwę, jeśli to aktywna.
        private void RefreshIfActive(Session s)
        {
            if (s == _owner._active) { UpdateToolbarMode(); UpdateCanvas(); }
        }

        internal void LaunchServer(ServerInfo server, bool autoConnect, bool forceNew = false)
        {
            // Terminale zawsze jako karta — osobne okno sesji (SessionWindow) jest RDP-owe.
            if (_owner._settings.OpenInNewWindowByDefault && server.Protocol == RemoteProtocol.Rdp) OpenInNewWindow(server);
            else OpenServer(server, autoConnect, forceNew);
        }

        // Wpis WWW: nie ma sesji — otwieramy panel webowy w domyślnej przeglądarce. Tylko http/https,
        // zob. Core.UrlValidation.
        private void OpenUrl(ServerInfo server)
        {
            string raw = (server.Host ?? "").Trim();
            if (raw.Length == 0) return;
            if (!Core.UrlValidation.TryNormalizeWebUrl(raw, out var uri))
            {
                _owner.SetStatus(string.Format(L("S.st.badurl"), raw), StatusKind.Error);
                return;
            }
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                _owner.RecordRecent(server);
            }
            catch (Exception ex) { _owner.SetStatus(string.Format(L("S.st.exception"), ex.Message), StatusKind.Error); }
        }

        internal void OpenServer(ServerInfo server, bool autoConnect = false, bool forceNew = false)
        {
            if (server.Protocol == RemoteProtocol.Http) { OpenUrl(server); return; }

            // Kontrolka (RDP/konsola) musi powstać przy widocznym kontenerze sesji. Widoki „Sessions" i „Rest"
            // dzielą ten sam _owner.SessionContainer, więc gdy już jesteśmy w którymś z nich — nie przełączaj (inaczej
            // otwarcie żądania REST wyrzucałoby z modułu REST na listę serwerów). Z innych widoków → sesje.
            if (_owner._currentView != "Sessions" && _owner._currentView != "Rest") _owner.ShowView("Sessions");
            if (!forceNew)
            {
                var existing = _owner._sessions.Find(x => x.Server == server);
                if (existing != null)
                {
                    Activate(existing);
                    if (autoConnect && !existing.Connected) BeginConnect(existing);
                    return;
                }
            }

            Session session;
            if (server.Protocol == RemoteProtocol.Telnet)
            {
                var term = new TelnetTerminalControl();
                _owner.SessionContainer.Children.Add(term);
                session = new Session(server, term);
                WireTermEvents(session);
            }
            else if (server.Protocol == RemoteProtocol.Serial)
            {
                var term = new SerialTerminalControl();
                _owner.SessionContainer.Children.Add(term);
                session = new Session(server, term);
                WireTermEvents(session);
            }
            else if (server.Protocol == RemoteProtocol.Ssh)
            {
                // SSH: terminal (WebView2 + xterm.js) zamiast kontrolki RDP; reszta cyklu życia wspólna.
                var term = new SshTerminalControl();
                term.TrustHostKey = AskTrustHostKey;              // TOFU klucza hosta (dialog na wątku UI)
                term.RequestKeyPassphrase = AskKeyPassphrase;     // zaszyfrowany klucz → prompt o passphrase
                _owner.SessionContainer.Children.Add(term);
                session = new Session(server, term);
                WireTermEvents(session);
            }
            else if (server.Protocol == RemoteProtocol.Sftp)
            {
                // SFTP jako osobny protokół: panel plików = widok sesji; łączy się leniwie (jak terminal).
                var conn = new SshConnectionFactory
                {
                    TrustHostKey = AskTrustHostKey,
                    RequestKeyPassphrase = AskKeyPassphrase
                };
                var panel = new DualFilePanel(() => conn.NewFs());
                _owner.SessionContainer.Children.Add(panel);
                session = new Session(server, panel, conn);
                WireFilesEvents(session);
            }
            else if (server.Protocol == RemoteProtocol.Ftp)
            {
                // FTP/FTPS jako osobny protokół: ten sam panel plików (IRemoteFs), konektor FluentFTP.
                var conn = new FtpConnector { TrustCertificate = AskTrustFtpsCert };   // TOFU certyfikatu (dialog na wątku UI)
                var panel = new DualFilePanel(() => conn.NewFs());
                _owner.SessionContainer.Children.Add(panel);
                session = new Session(server, panel, conn);
                WireFilesEvents(session);
            }
            else if (server.Protocol == RemoteProtocol.Rest)
            {
                // REST: konsola HTTP jako widok sesji. Narzędzie bez cyklu łączenia — gotowe od razu.
                var console = new RestConsole(server);
                // Konsola utrwaliła zmianę kolekcji (nazwa/metoda/struktura) → moduł w railu przebudowuje drzewo.
                console.CollectionChanged += () => { if (_owner._restMode) _owner.BuildRestModule(); };
                _owner.SessionContainer.Children.Add(console);
                session = new Session(server, console);
                session.Connected = true;
                _owner.RecordRecent(server);
            }
            else if (server.Protocol == RemoteProtocol.Vnc)
            {
                // VNC — widok WPF (protokół w Core/Rfb). Klienta podpinamy przy połączeniu.
                var vnc = new VncView();
                _owner.SessionContainer.Children.Add(vnc);
                session = new Session(server, vnc);
                var vncSession = session;
                vnc.DrawFailed += ex => SetSessionStatus(vncSession, string.Format(L("S.vnc.err.draw"), ex.Message), StatusKind.Error);
            }
            else if (server.Protocol == RemoteProtocol.Glass)
            {
                var glass = new GlassView();
                _owner.SessionContainer.Children.Add(glass);
                session = new Session(server, glass);
                WireGlassEvents(session);
            }
            else
            {
                var rdp = new AxMsRdpClient11NotSafeForScripting();
                var host = new WindowsFormsHost();

                ((ISupportInitialize)rdp).BeginInit();
                rdp.Dock = System.Windows.Forms.DockStyle.Fill;
                host.Child = rdp;
                ((ISupportInitialize)rdp).EndInit();

                _owner.SessionContainer.Children.Add(host);
                host.UpdateLayout();
                try { ((System.Windows.Forms.Control)rdp).CreateControl(); } catch { }  // wymuś utworzenie kontrolki ActiveX

                session = new Session(server, rdp, host);
                session.Resizer = new RdpDynamicResolution(session, host, _owner._settings);
                WireEvents(session);
                // W podziale: klik w panel (RDP przejmuje fokus klawiatury) czyni go aktywnym — karta i toolbar podążają.
                var focusTarget = session;
                host.GotKeyboardFocus += (s, e) => OnPaneFocused(focusTarget);
            }
            LoadSavedPassword(session);

            _owner._sessions.Add(session);
            session.TabButton = _owner._tabs.BuildTab(session);
            if (_owner._tabs.GroupOf(session) != null) _owner.RebuildTabStrip();   // serwer w grupie → renderuj w jej kontenerze
            else { _owner.TabStrip.Children.Add(session.TabButton); _owner.RefreshTabTitles(); }
            if (session.IsRest) _owner.SetTabStatus(session, SessionState.Connected);   // narzędzie: gotowe od razu

            if (!autoConnect && !session.IsRest) _owner.SetTabStatus(session, SessionState.Disconnected);

            Activate(session);
            if (autoConnect) BeginConnect(session);
            _owner.PersistOpenSessions();
        }

        private bool CanAuto(Session s)
        {
            switch (s.Server.Protocol)
            {
                case RemoteProtocol.Telnet:
                case RemoteProtocol.Serial:
                case RemoteProtocol.Glass:
                    return true;   // logowanie (jeśli jest) dzieje się w terminalu
                case RemoteProtocol.Ssh:
                case RemoteProtocol.Sftp:
                    return !string.IsNullOrWhiteSpace(_owner.EffUser(s.Server))
                           && (!string.IsNullOrEmpty(s.Password) || !string.IsNullOrWhiteSpace(s.Server.PrivateKeyPath) || s.Server.SshAgent);
                case RemoteProtocol.Ftp:
                    return s.Server.FtpAnonymous
                           || (!string.IsNullOrWhiteSpace(_owner.EffUser(s.Server)) && !string.IsNullOrEmpty(s.Password));
                default:
                    return s.Server.UseWindowsAccount || !string.IsNullOrEmpty(s.Password);
            }
        }

        internal void Activate(Session session)
        {
            _owner._fs.HideFocusPeek();   // aktywacja sesji (np. klik z wysuniętego panelu) chowa peek (i przenosi panel z powrotem)
            _owner._active = session;
            // W podziale: aktywacja karty NIEbędącej panelem kończy podział (pokaż tę sesję pojedynczo).
            // Klik w kartę panelu tylko przenosi fokus (podział zostaje).
            if ((_owner._paneLeft != null || _owner._paneRight != null) && session != _owner._paneLeft && session != _owner._paneRight)
            { _owner._paneLeft = null; _owner._paneRight = null; }
            // Zwinięta grupa pokazuje aktywną kartę — po zmianie aktywnej trzeba przebudować pasek.
            if (_owner._tabs.HasCollapsedGroups) _owner.RebuildTabStrip();
            _owner.RefreshTabStyles();
            _owner._tabs.ScrollToActive();
            _owner.UpdateActiveRows();
            UpdateToolbarMode();
            UpdateCanvas();
            _owner.FsName.Text = session.Server.Name + " · " + session.Server.Host;
            _owner.UpdateImmersive();
            // Klik w kartę zostawiał fokus na jej przycisku — pisanie wymagało jeszcze kliknięcia w sesję (#273).
            // Po układzie (Input), bo kontrolka RDP dopiero co stała się widoczna.
            if (session.Server.Protocol == RemoteProtocol.Rdp && session.LoggedIn)
                _owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (_owner._active != session || !_owner.IsActive) return;   // nie wyciągaj managera nad inne okno
                    try { session.Host?.Focus(); session.Rdp.Focus(); } catch { /* kontrolka w trakcie zamykania */ }
                }));
            else if (session.IsVnc && session.Connected)
                _owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (_owner._active == session && _owner.IsActive) session.Vnc.Focus();
                }));
            else if (session.IsGlass && session.Connected)
                _owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (_owner._active == session && _owner.IsActive) session.Glass.FocusPage();
                }));
        }

        // ---------- Podział ekranu (split-screen) ----------

        /// <summary>Wchodzi w podział: sesja `right` w prawym panelu, aktywna (lub pierwsza inna) RDP w lewym.
        /// Tylko RDP; wymaga dwóch różnych sesji RDP.</summary>
        internal void EnterSplit(Session right)
        {
            if (right == null || right.Server.Protocol != RemoteProtocol.Rdp) return;
            Session left = (_owner._active != null && _owner._active != right && _owner._active.Server.Protocol == RemoteProtocol.Rdp)
                ? _owner._active
                : _owner._sessions.FirstOrDefault(s => s != right && s.Server.Protocol == RemoteProtocol.Rdp);
            if (left == null) return;   // potrzebne dwie sesje RDP
            _owner._paneLeft = left;
            _owner._paneRight = right;
            Activate(right);            // fokus na nowy panel; Activate odświeży pasek/toolbar/status + UpdateCanvas (podział)
        }

        /// <summary>Kończy podział — pozostaje pojedynczy widok aktywnej sesji.</summary>
        internal void ExitSplit()
        {
            if (_owner._paneLeft == null && _owner._paneRight == null) return;
            _owner._paneLeft = null;
            _owner._paneRight = null;
            UpdateCanvas();
        }

        /// <summary>Klik w panel podziału (RDP przejął fokus klawiatury) → uczyń go aktywnym: podświetlenie
        /// karty i toolbar podążają za panelem, w którym pracujesz.</summary>
        private void OnPaneFocused(Session s)
        {
            if (_owner._paneLeft == null && _owner._paneRight == null) return;   // działa tylko w podziale
            if ((s != _owner._paneLeft && s != _owner._paneRight) || _owner._active == s) return;
            _owner._active = s;
            _owner.RefreshTabStyles();
            UpdateToolbarMode();
        }

        /// <summary>Pokazuje strefę upuszczenia podziału na czas przeciągania karty (tylko RDP, ≥2 sesje RDP,
        /// bez aktywnego podziału, gdy jest gdzie ją położyć). Zwraca true, jeśli pokazano.</summary>
        internal bool ShowSplitDropZone(Session dragged)
        {
            if (dragged == null || dragged.Server.Protocol != RemoteProtocol.Rdp) return false;
            if (_owner._paneLeft != null || _owner._paneRight != null) return false;                 // już podzielone
            if (_owner._sessions.Count(x => x.Server.Protocol == RemoteProtocol.Rdp) < 2) return false;
            if (_owner.SessionContainer.ActualWidth < 100 || _owner.SessionContainer.ActualHeight < 100) return false;
            _owner.SplitDropBorder.Width = _owner.SessionContainer.ActualWidth;    // dopasuj do obszaru sesji (host renderuje 1:1)
            _owner.SplitDropBorder.Height = _owner.SessionContainer.ActualHeight;
            _owner._splitDropSession = dragged;
            _owner.SplitDropZone.IsOpen = true;
            return true;
        }

        internal void HideSplitDropZone()
        {
            _owner.SplitDropZone.IsOpen = false;
            _owner._splitDropSession = null;
        }

        /// <summary>
        /// Steruje kanwą: aktywna kontrolka RDP widoczna tylko gdy połączona; w przeciwnym razie
        /// nakładka (spinner „Łączenie…" albo „Rozłączono" + przycisk ponownego połączenia).
        /// </summary>
        private void UpdateCanvas()
        {
            bool has = _owner._active != null;
            _owner.RestEmptyHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;

            // Tryb podziału: dwie sesje RDP widoczne naraz (lewy panel = kol.0, prawy = kol.2, splitter w kol.1).
            if (_owner._paneLeft != null && _owner._paneRight != null)
            {
                foreach (var s in _owner._sessions)
                {
                    bool inSplit = s == _owner._paneLeft || s == _owner._paneRight;
                    if (inSplit) Grid.SetColumn(s.View, s == _owner._paneRight ? 2 : 0);
                    if (s.Resizer != null) s.Resizer.FitToWindow = inSplit;   // panele skalują pulpit do swojej połówki (zawsze się mieści)
                    s.View.Visibility = (inSplit && s.Connected) ? Visibility.Visible : Visibility.Collapsed;
                }
                if (_owner.PaneColRight.Width.GridUnitType != GridUnitType.Star)   // wejście w podział = 50/50; drag splittera zachowany
                    _owner.PaneColRight.Width = new GridLength(1, GridUnitType.Star);
                _owner.PaneSplitter.Visibility = Visibility.Visible;
                _owner.SessionOverlay.Visibility = Visibility.Collapsed;
                // Rozłączona połowa jest pusta, więc o niej mówi pasek nad podziałem.
                ShowBar(new[] { _owner._paneLeft, _owner._paneRight }.FirstOrDefault(p => PaneOf(p) != SessionPane.None && PaneOf(p) != SessionPane.Connecting));
                return;
            }

            // Bez podziału: pojedynczy widok w kol.0 (przywróć pełną szerokość po ewentualnym dragu splittera).
            _owner.PaneColLeft.Width = new GridLength(1, GridUnitType.Star);
            _owner.PaneColRight.Width = new GridLength(0);
            _owner.PaneSplitter.Visibility = Visibility.Collapsed;

            foreach (var s in _owner._sessions)
            {
                Grid.SetColumn(s.View, 0);
                if (s.Resizer != null) s.Resizer.FitToWindow = false;   // pojedynczy widok = natywna, ostra rozdzielczość
                // Tło terminala to tło obszaru treści, więc odstęp jest niewidoczny, a tekst nie wchodzi w zaokrąglony róg.
                if (s.IsTerm) s.View.Margin = new Thickness(10, 8, 0, 0);
                var p = PaneOf(s);
                s.View.Visibility = s == _owner._active && (p == SessionPane.None || p == SessionPane.Bar) ? Visibility.Visible : Visibility.Collapsed;
            }

            var pane = has ? PaneOf(_owner._active) : SessionPane.None;
            ShowBar(pane == SessionPane.Bar ? _owner._active : null);
            ShowPane(_owner._active, pane);
        }

        // ---------- Logowanie, łączenie i rozłączenie w miejscu sesji ----------

        private static SessionPane PaneOf(Session s) => s.IsRest ? SessionPane.None : SessionPaneRule.For(s.Connected, s.StatusKind == StatusKind.Connecting,
            s.AskLogin, s.EverConnected, textual: s.IsTerm || s.IsFiles, ownProgress: (s.IsTerm || s.IsFiles || s.IsGlass) && s.PasswordFetch == null);

        private Session _barSession;   // której sesji dotyczy pasek (w podziale nie musi to być aktywna)
        private Session _loginFor;     // czyje dane są teraz w formularzu

        private void ShowBar(Session s)
        {
            _barSession = s;
            _owner.SessionToolbar.Visibility = s != null && !_owner._isFullscreen ? Visibility.Visible : Visibility.Collapsed;
            if (s == null) return;
            bool idle = s.EndedAt == null && s.StatusKind != StatusKind.Error && s.LoginNote == null;   // karta jeszcze się nie łączyła
            string text = s.AskLogin ? s.LoginNote ?? L("S.st.ready") : EndTitle(s) + (s.ClosedByUser || idle ? "" : ": " + (s.EndReason ?? s.Status));
            _owner.BarText.Text = _owner._paneLeft != null ? s.Server.Name + ". " + text : text;
            _owner.BarText.ToolTip = _owner.BarText.Text;
            _owner.BarIcon.Foreground = _owner.Res(s.ClosedByUser || idle ? "TextSec" : "Danger");
            _owner.BarReconnect.Content = L(idle ? "S.connect" : "S.reconnect");
        }

        private static string EndTitle(Session s)
            => L(s.EndedAt == null && s.StatusKind != StatusKind.Error ? "S.st.ready" : s.ClosedByUser ? "S.st.disconnectedShort" : s.Dropped ? "S.end.dropped" : "S.end.failed");

        private void ShowPane(Session s, SessionPane pane)
        {
            bool show = pane == SessionPane.Login || pane == SessionPane.Connecting || pane == SessionPane.Ended;
            if (pane != SessionPane.Login) LeaveLogin();
            _owner.SessionOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;

            Visibility On(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
            _owner.LoginPane.Visibility = On(pane == SessionPane.Login);
            _owner.PaneSpinner.Visibility = _owner.ConnectCancel.Visibility = On(pane == SessionPane.Connecting);
            _owner.PaneIcon.Visibility = On(pane != SessionPane.Connecting);
            _owner.EndedPane.Visibility = On(pane == SessionPane.Ended);

            var srv = s.Server;
            string name = string.IsNullOrWhiteSpace(srv.Name) ? srv.Host : srv.Name;
            bool error = pane == SessionPane.Ended && !s.ClosedByUser && (s.EndedAt != null || s.StatusKind == StatusKind.Error);
            _owner.PaneIcon.Symbol = error ? Wpf.Ui.Controls.SymbolRegular.PlugDisconnected24 : MainWindow.ProtocolSymbol(srv.Protocol);
            _owner.PaneIcon.Foreground = error ? _owner.Res("Danger") : _owner.ServerIconBrush(srv);

            if (pane != SessionPane.Ended)
            {
                _owner.PaneTitle.Text = name;
                _owner.PaneSub.Text = pane == SessionPane.Connecting && s.PasswordFetch != null ? s.Status   // „Czekam na hasło z …"
                    : pane == SessionPane.Connecting ? string.Format(L("S.st.connecting"), srv.Host)
                    : MainWindow.ProtocolLabel(srv.Protocol) + ", " + srv.Host + (srv.Port > 0 ? ":" + srv.Port : "");
                if (pane == SessionPane.Login) EnterLogin(s);
                return;
            }

            bool saved = _owner._vm.Servers.Contains(srv);
            _owner.PaneTitle.Text = EndTitle(s);
            _owner.PaneSub.Text = s.EndedAt is { } at ? name + ", " + at.ToString("t", LocalizationManager.Culture) : name;
            _owner.EndReconnect.Content = L(s.EndedAt == null ? "S.connect" : "S.reconnect");
            _owner.EndDiagnose.Visibility = On(error && srv.IsProbeable);
            _owner.EndLogin.Visibility = On(error && TakesUser(srv) && !srv.FtpAnonymous);
            _owner.EndEdit.Visibility = On(saved);
            _owner.EndDetails.Visibility = On(error);
            _owner.EndReason.Text = s.EndReason ?? s.Status;
            _owner.EndHint.Text = s.EndHint ?? "";
            _owner.EndHint.Visibility = On(!string.IsNullOrEmpty(s.EndHint));
        }

        // Połączenie loguje się nazwą użytkownika; VNC i Glass mają samo hasło.
        private static bool TakesUser(ServerInfo s) => s.Protocol == RemoteProtocol.Rdp || s.Protocol == RemoteProtocol.Ssh
            || s.Protocol == RemoteProtocol.Sftp || s.Protocol == RemoteProtocol.Ftp;

        private void EnterLogin(Session s)
        {
            if (_loginFor == s) return;   // formularz już stoi: odświeżenie widoku nie może kasować wpisanego tekstu
            LeaveLogin();
            _loginFor = s;

            var srv = s.Server;
            bool rdp = srv.Protocol == RemoteProtocol.Rdp, user = TakesUser(srv);
            bool profile = _owner.HasProfile(srv) && !s.LoginReplacesProfile;
            bool saved = _owner._vm.Servers.Contains(srv);
            LoadSavedPassword(s);
            var d = s.Draft ?? new LoginDraft(profile ? _owner.EffUser(srv) : srv.Username, profile ? _owner.EffDomain(srv) : srv.Domain,
                s.Password, srv.SavePassword, srv.UseWindowsAccount);

            Visibility On(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
            _owner.LoginNote.Text = s.LoginNote ?? "";
            _owner.LoginNote.Visibility = On(!string.IsNullOrEmpty(s.LoginNote));
            _owner.LoginUserRow.Visibility = On(user);
            _owner.LoginDomainRow.Visibility = On(rdp);
            _owner.LoginUser.IsEnabled = _owner.LoginDomain.IsEnabled = !profile;   // login pochodzi z profilu, brakuje tylko hasła
            _owner.LoginUser.Text = d.User ?? "";
            _owner.LoginDomain.Text = d.Domain ?? "";
            _owner.LoginPass.Password = d.Password ?? "";
            _owner.LoginSave.IsChecked = d.Save;
            _owner.LoginSave.Visibility = On(saved && !profile && _owner.EffPasswordRef(srv).Length == 0);   // serwer spoza listy zostawiłby hasło bez właściciela
            _owner.LoginWinAuth.Visibility = On(rdp);
            _owner.LoginWinAuth.IsChecked = rdp && d.WindowsAccount;
            _owner.LoginError.Visibility = Visibility.Collapsed;
            _owner.LoginCancel.Visibility = On(s.Connected);
            _owner.LoginProfile.Visibility = On(user && saved && _owner._credProfiles.Count > 0);
            _owner.LoginEdit.Visibility = On(saved);
            LoginWinAuthChanged();
            FocusLogin();
        }

        private void LeaveLogin()
        {
            var s = _loginFor;
            _loginFor = null;
            if (s == null) return;
            if (s.AskLogin && _owner._sessions.Contains(s))
                s.Draft = new LoginDraft(_owner.LoginUser.Text, _owner.LoginDomain.Text, _owner.LoginPass.Password,
                    _owner.LoginSave.IsChecked == true, _owner.LoginWinAuth.IsChecked == true);
            _owner.LoginPass.Password = "";
        }

        private void FocusLogin() => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_owner.LoginPane.IsVisible) return;
            if (_owner.LoginWinAuth.IsChecked == true) _owner.LoginBtn.Focus();
            else if (_owner.LoginUserRow.IsVisible && _owner.LoginUser.IsEnabled && _owner.LoginUser.Text.Length == 0) _owner.LoginUser.Focus();
            else { _owner.LoginPass.Focus(); _owner.LoginPass.SelectAll(); }
        }));

        internal void LoginWinAuthChanged()
            => _owner.LoginFields.Visibility = _owner.LoginWinAuth.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;

        internal void SubmitLogin()
        {
            var s = _loginFor;
            if (s == null) return;
            var srv = s.Server;
            bool windows = _owner.LoginWinAuth.IsChecked == true;
            bool profile = _owner.HasProfile(srv) && !s.LoginReplacesProfile;
            string user = _owner.LoginUser.Text.Trim();
            if (!windows && !profile && TakesUser(srv) && user.Length == 0)
            {
                _owner.LoginError.Text = L("S.cp.needuser");
                _owner.LoginError.Visibility = Visibility.Visible;
                _owner.LoginUser.Focus();
                return;
            }

            if (srv.Protocol == RemoteProtocol.Rdp) srv.UseWindowsAccount = windows;
            if (!windows)
            {
                s.Password = _owner.LoginPass.Password;
                if (!profile)
                {
                    srv.CredentialProfileId = "";
                    // Inny login z wpisanym hasłem: wpis w menedżerze haseł należał do poprzedniego użytkownika.
                    if (s.Password.Length > 0 && TakesUser(srv) && !string.Equals(srv.Username ?? "", user, StringComparison.OrdinalIgnoreCase)) srv.PasswordRef = "";
                    if (TakesUser(srv)) srv.Username = user;
                    if (srv.Protocol == RemoteProtocol.Rdp) srv.Domain = _owner.LoginDomain.Text.Trim();
                    if (_owner._vm.Servers.Contains(srv))
                    {
                        srv.SavePassword = _owner.LoginSave.IsChecked == true;
                        _owner.SaveCredential(srv, s.Password);   // odznaczone „zapamiętaj" usuwa też stary wpis
                    }
                }
            }
            CloseLogin(s);
            _owner.PersistServers();
            ConnectSession(s);
        }

        private void CloseLogin(Session s)
        {
            s.AskLogin = s.LoginReplacesProfile = false;
            s.LoginNote = null;
            s.Draft = null;
            if (_loginFor == s) LeaveLogin();
        }

        internal void CancelLogin()
        {
            if (_loginFor == null) return;
            CloseLogin(_loginFor);
            UpdateCanvas();
        }

        internal void UseProfile(string profileId)
        {
            var s = _loginFor;
            if (s == null) return;
            s.Server.CredentialProfileId = profileId;
            s.Server.UseWindowsAccount = false;
            s.Password = "";
            CloseLogin(s);
            _owner.PersistServers();
            BeginConnect(s);
        }

        /// <summary>Edycja serwera mogła zmienić login, adres albo nazwę widoczne w karcie.</summary>
        internal void ServerEdited(ServerInfo server)
        {
            foreach (var s in _owner._sessions.Where(x => x.Server == server)) s.Draft = null;
            if (_loginFor?.Server == server) _loginFor = null;   // formularz wypełni się od nowa z definicji serwera
            UpdateCanvas();
        }

        internal void Reconnect_Click(object sender, RoutedEventArgs e)
        {
            var s = _barSession ?? _owner._active;
            if (s == null) return;
            if (s.AskLogin)   // połowa podziału czeka na hasło: formularz potrzebuje całego miejsca
            {
                _owner._paneLeft = _owner._paneRight = null;
                Activate(s);
                return;
            }
            BeginConnect(s);
        }

        /// <summary>Wysyła jedną komendę (z Enterem) do wszystkich połączonych sesji SSH naraz.</summary>
        internal void BroadcastToSsh()
        {
            var targets = _owner._sessions.Where(s => s.IsSsh && s.Connected).ToList();
            if (targets.Count == 0)
            {
                AppMessage.Show(L("S.bc.none"), L("S.m.broadcast"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new InputDialog(L("S.m.broadcast"), string.Format(L("S.bc.prompt"), targets.Count), "") { Owner = _owner };
            if (dlg.ShowDialog() != true) return;
            string cmd = dlg.Value;
            if (string.IsNullOrEmpty(cmd)) return;

            int sent = 0;
            foreach (var s in targets)
            {
                try { s.Ssh.SendText(cmd + "\n"); sent++; } catch { /* sesja właśnie padła — pomiń */ }
            }
            _owner.SetStatus(string.Format(L("S.bc.sent"), sent), StatusKind.Ok);
        }

        internal void CloseOtherSessions(Session keep)
        {
            var others = _owner._sessions.Where(s => s != keep).ToList();
            int connected = others.Count(s => s.Connected);
            // Jedno zbiorcze potwierdzenie zamiast dialogu per sesja.
            if (connected > 0 && _owner._settings.ConfirmCloseConnected &&
                !AppMessage.Ask(string.Format(L("S.msg.closeothers"), connected), L("S.m.closeothers"), L("S.m.close")))
                return;
            foreach (var s in others) CloseSession(s);
        }

        /// <summary>Otwiera drugą, niezależną sesję do tego samego serwera (osobna zakładka).</summary>
        internal void DuplicateSession(Session s) => OpenServer(s.Server, autoConnect: true, forceNew: true);

        internal void RequestCloseSession(Session session)
        {
            if (session.Connected && _owner._settings.ConfirmCloseConnected &&
                !AppMessage.Ask(string.Format(L("S.msg.closesession"), session.Server.Name), L("S.msg.closesession.title"), L("S.m.close")))
                return;
            CloseSession(session);
        }

        internal void CloseSession(Session session)
        {
            if (session.IsTerm)
            {
                try { session.Term.DisposeTerminal(); } catch { }
                _owner.SessionContainer.Children.Remove(session.Term);
            }
            else if (session.IsVnc)
            {
                // Wyzeruj Client PRZED Close/Dispose — zakolejkowany OnVncEnded (Closed z wątku
                // roboczego) zobaczy null i stanie się no-opem, zamiast dotykać zniszczonej kontrolki.
                var vc = session.Vnc.Client;
                session.Vnc.Client = null;
                try { vc?.Close(); } catch { }
                _owner.SessionContainer.Children.Remove(session.Vnc);
            }
            else if (session.IsGlass)
            {
                _owner.SessionContainer.Children.Remove(session.Glass);
                session.Glass.DisposeView();
            }
            else if (session.IsFiles)
            {
                try { session.Files.DisposePanel(); } catch { }
                _owner.SessionContainer.Children.Remove(session.Files);
            }
            else if (session.IsRest)
            {
                try { session.Rest.DisposeConsole(); } catch { }
                _owner.SessionContainer.Children.Remove(session.Rest);
            }
            else
            {
                try { session.Rdp.Disconnect(); } catch { /* nie połączona */ }
                session.Resizer?.Dispose();

                _owner.SessionContainer.Children.Remove(session.Host);
                try { session.Host.Dispose(); } catch { }   // zwalnia hosta i kontrolkę ActiveX (HWND)
            }
            session.PasswordFetch?.Cancel();
            session.Jump?.Dispose();
            _owner._tabs.OnSessionClosed(session);   // odłącz kartę od paska/grupy + wyczyść wpisy elementów karty
            if (_loginFor == session) LeaveLogin();
            _owner._sessions.Remove(session);
            _owner._tree.BuildRailServers();        // wąski pasek pokazuje serwery z otwartą kartą
            _owner.RebuildTabStrip();               // przebuduj pasek (kontenery grup + tytuły)
            _owner.PersistOpenSessions();

            // Zamknięcie panelu podziału → zakończ podział i pokaż drugi panel pojedynczo.
            Session survivingPane = session == _owner._paneLeft ? _owner._paneRight : (session == _owner._paneRight ? _owner._paneLeft : null);
            if (survivingPane != null)
            {
                _owner._paneLeft = null; _owner._paneRight = null;
                if (_owner._sessions.Contains(survivingPane)) { _owner._active = null; Activate(survivingPane); return; }
            }

            if (_owner._active == session)
            {
                _owner._active = null;
                if (_owner._sessions.Count > 0) Activate(_owner._sessions[_owner._sessions.Count - 1]);
                else
                {
                    _owner.UpdateActiveRows();
                    UpdateToolbarMode();
                    UpdateCanvas();
                    if (_owner._currentView == "Sessions") _owner.ShowView("Dashboard");   // nie ma już czego pokazać
                }
            }
            _owner.UpdateImmersive();
        }

        // ---------- Połączenie ----------

        /// <summary>Hasło zapisane w Credential Managerze (serwera albo jego profilu poświadczeń). Przy otwarciu
        /// karty i przy ponownym łączeniu: MarkDisconnected czyści hasło serwerów bez SavePassword, także tych,
        /// które biorą je z profilu — „Połącz ponownie" pytało wtedy o hasło (#274).</summary>
        private void LoadSavedPassword(Session s)
        {
            if (string.IsNullOrEmpty(s.Password) && _owner.EffSavedPw(s.Server)
                && CredentialStore.TryRead(_owner.EffCredTarget(s.Server), out var saved))
                s.Password = saved;
        }

        /// <summary>Łączy sesję; gdy brak poświadczeń (i nie konto Windows) — pyta o nie promptem.</summary>
        internal void BeginConnect(Session s)
        {
            if (s.IsRest) return;   // REST: narzędzie bez cyklu łączenia (wysyłka per żądanie w konsoli)
            LoadSavedPassword(s);
            if (!PasswordsReady(s, () => BeginConnect(s))) return;
            if (CanAuto(s)) ConnectSession(s);
            else PromptAndConnect(s, null);
        }

        // ---------- Hasła z menedżera haseł ----------

        private static bool NeedsPassword(ServerInfo s) => s.Protocol switch
        {
            RemoteProtocol.Rdp => !s.UseWindowsAccount,
            RemoteProtocol.Ftp => !s.FtpAnonymous,
            RemoteProtocol.Ssh or RemoteProtocol.Sftp or RemoteProtocol.Vnc => true,
            _ => false
        };

        /// <summary>
        /// Czy hasła trzymane w menedżerze haseł są już odczytane: do tego serwera i do pośrednich. Jeśli nie, odczytuje je w tle
        /// (program może czekać na odcisk palca) i woła <paramref name="retry"/>.
        /// </summary>
        private bool PasswordsReady(Session s, Action retry)
        {
            if (s.PasswordFetch != null) return false;   // już czekamy
            var missing = new List<(ServerInfo Server, string Reference)>();
            if (string.IsNullOrEmpty(s.Password) && NeedsPassword(s.Server) && _owner.EffPasswordRef(s.Server).Length > 0) missing.Add((s.Server, _owner.EffPasswordRef(s.Server)));
            var visited = new HashSet<string> { s.Server.Id };
            for (var hop = s.Server; hop != null && hop.IsOverSsh && visited.Add(hop.SshServerId);)
            {
                hop = _owner._vm.Servers.FirstOrDefault(x => x.Id == hop.SshServerId);
                if (hop != null && !s.JumpPasswords.ContainsKey(hop.Id) && _owner.EffPasswordRef(hop).Length > 0) missing.Add((hop, _owner.EffPasswordRef(hop)));
            }
            if (missing.Count == 0) return true;
            FetchPasswords(s, missing, retry);
            return false;
        }

        private async void FetchPasswords(Session s, List<(ServerInfo Server, string Reference)> missing, Action retry)
        {
            using var cts = new System.Threading.CancellationTokenSource();
            s.PasswordFetch = cts;
            _owner.SetTabStatus(s, SessionState.Connecting);
            SetSessionStatus(s, string.Format(L("S.pm.waiting"), string.Join(", ", missing.Select(m => Core.PasswordRef.Parse(m.Reference)).Where(r => r != null).Select(r => Core.PasswordRef.DisplayName(r.Kind)).Distinct())), StatusKind.Connecting);
            RefreshIfActive(s);
            string error = null;
            bool own = false;
            try
            {
                foreach (var (server, reference) in missing)
                {
                    own = server == s.Server;
                    string password = await _owner.Passwords.ReadAsync(reference, cancel: cts.Token);
                    if (own) s.Password = password; else s.JumpPasswords[server.Id] = password;
                }
            }
            catch (OperationCanceledException) { s.ClosedByUser = true; }
            catch (Core.PasswordManagerException ex) { error = Services.PasswordManagerService.Describe(ex); }
            finally { s.PasswordFetch = null; }

            if (_owner._closing || !_owner._sessions.Contains(s)) return;
            if (s.ClosedByUser || error != null)
            {
                s.MarkDisconnected(false);
                _owner.SetTabStatus(s, SessionState.Disconnected);
                if (error != null && own) PromptAndConnect(s, error);   // hasło można jeszcze wpisać ręcznie
                else SetEnded(s, error);
                return;
            }
            retry();
        }

        /// <summary>Pokazuje w karcie formularz logowania; po zatwierdzeniu łączy (SubmitLogin).</summary>
        /// <param name="replaceProfile">„Połącz jako…": wpisane dane zastąpią profil poświadczeń serwera.</param>
        internal void PromptAndConnect(Session s, string note, bool replaceProfile = false)
        {
            s.AskLogin = true;
            s.LoginNote = note;
            s.LoginReplacesProfile = replaceProfile;
            s.Draft = null;
            if (_loginFor == s) _loginFor = null;
            if (!s.Connected)
            {
                s.StatusKind = StatusKind.Info;
                _owner.SetTabStatus(s, SessionState.Disconnected);
            }
            RefreshIfActive(s);
        }

        /// <summary>Łączy sesję na podstawie jej modelu (bez odczytu z formularza) — używane też z flyoutu.</summary>
        private void ConnectSession(Session s)
        {
            if (s.IsRest) return;   // REST: brak łączenia; wysyłka odbywa się w konsoli
            s.ClosedByUser = false;
            s.EndReason = s.EndHint = null;
            if (!PasswordsReady(s, () => ConnectSession(s))) return;
            if (s.IsTerm) { ConnectTerm(s); return; }
            if (s.IsVnc) { ConnectVnc(s); return; }
            if (s.IsGlass) { ConnectGlass(s); return; }
            if (s.IsFiles) { ConnectFiles(s); return; }

            // Kontrolka rozłącza się asynchronicznie: Connect zaraz po Disconnect ginął razem ze starą sesją („Połącz jako…"
            // kończyło się błędem 1). Łączymy dopiero, gdy OnDisconnected potwierdzi koniec.
            bool busy = false;
            try { busy = s.Rdp.Connected != 0; } catch { /* kontrolka jeszcze niegotowa */ }
            if (busy)
            {
                s.ConnectWhenClosed = true;
                SetSessionStatus(s, string.Format(L("S.st.connecting"), s.Server.Host), StatusKind.Connecting);
                s.Connected = false;
                _owner.SetTabStatus(s, SessionState.Connecting);
                RefreshIfActive(s);
                try { s.Rdp.Disconnect(); return; }
                catch { s.ConnectWhenClosed = false; }
            }
            s.LoggedIn = false;

            try
            {
                RdpConnect.Apply(s.Rdp, s.Server, _owner._settings, _owner.EffUser(s.Server), _owner.EffDomain(s.Server), s.Password);

                // RemoteApp: program/alias zamiast pełnego pulpitu (ustawiane PRZED Connect).
                try
                {
                    var rp = s.Rdp.RemoteProgram2;
                    bool useApp = !string.IsNullOrWhiteSpace(s.Server.RemoteAppProgram);
                    rp.RemoteProgramMode = useApp;
                    if (useApp)
                    {
                        rp.RemoteApplicationName = string.IsNullOrWhiteSpace(s.Server.Name)
                            ? s.Server.RemoteAppProgram.Trim() : s.Server.Name.Trim();
                        rp.RemoteApplicationProgram = s.Server.RemoteAppProgram.Trim();
                        rp.RemoteApplicationArgs = s.Server.RemoteAppArgs ?? "";
                    }
                }
                catch { /* starsza kontrolka bez RemoteProgram2 — łączymy jako pełny pulpit */ }

                // Rozdzielczość + skala DPI z ustawień — żeby pierwsza klatka sesji była już poprawna.
                s.Resizer?.ApplyPreConnect();

                s.Rdp.Connect();
                SetSessionStatus(s, string.Format(L("S.st.connecting"), s.Server.Host), StatusKind.Connecting);
            }
            catch (Exception ex)
            {
                SetSessionStatus(s, string.Format(L("S.st.exception"), ex.Message), StatusKind.Error);
            }
        }

        /// <summary>Jednorazowe (per instalacja) ostrzeżenie o braku szyfrowania: Telnet / klasyczne VNC.</summary>
        private void WarnUnencrypted(RemoteProtocol proto)
        {
            bool already = proto == RemoteProtocol.Telnet ? _owner._settings.TelnetWarned
                         : proto == RemoteProtocol.Vnc ? _owner._settings.VncWarned
                         : proto == RemoteProtocol.Ftp ? _owner._settings.FtpWarned : true;
            if (already) return;

            if (proto == RemoteProtocol.Telnet) _owner._settings.TelnetWarned = true;
            else if (proto == RemoteProtocol.Vnc) _owner._settings.VncWarned = true;
            else _owner._settings.FtpWarned = true;
            SettingsStore.Save(_owner._settings);

            string k = proto == RemoteProtocol.Telnet ? "telnet" : proto == RemoteProtocol.Vnc ? "vnc" : "ftp";
            AppMessage.Show(L("S.warn." + k), L("S.warn." + k + ".title"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // ---------- VNC (Core/Rfb) ----------

        /// <summary>Łączy sesję VNC: nowy RfbClient, zdarzenia na wątek UI, handshake w tle (blokuje).</summary>
        private void ConnectVnc(Session s)
        {
            if (!PrepareJump(s)) return;
            var jump = s.Jump;
            if (jump == null) WarnUnencrypted(RemoteProtocol.Vnc);
            try
            {
                var client = new RfbClient();
                client.Closed += (o, error) => _owner.Dispatcher.BeginInvoke(new Action(() => OnVncEnded(s, client, error)));
                client.StalledChanged += (o, stalled) => _owner.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ReferenceEquals(s.Vnc.Client, client)) return;
                    if (stalled) SetSessionStatus(s, L("S.vnc.stalled"), StatusKind.Error);
                    else SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
                }));
                try { s.Vnc.Client?.Close(); } catch { }
                s.Vnc.Client = client;
                s.Vnc.ShareClipboard = s.Server.RedirectClipboard;
                s.Vnc.ActualSize = _owner._settings.VncActualSize;
                s.LoggedIn = false;

                _owner.SetTabStatus(s, SessionState.Connecting);
                SetSessionStatus(s, string.Format(L("S.st.connecting"), s.Server.Host), StatusKind.Connecting);
                if (s == _owner._active) UpdateCanvas();

                string host = s.Server.Host, password = s.Password ?? "";
                int port = s.Server.Port > 0 ? s.Server.Port : 5900;
                System.Threading.Tasks.Task.Run(() =>
                {
                    Exception error = null;
                    try
                    {
                        if (jump != null)
                        {
                            client.AttachTransport(jump);   // tunel żyje tyle, co połączenie VNC
                            port = jump.OpenForward(Core.VncInput.TunnelTarget(host, jump.Server.Host), port);
                            host = "127.0.0.1";
                        }
                        client.Connect(host, port, password);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                        // Tunel działa, ale uzgadnianie VNC się urwało: SSH.NET nie zgłasza, że serwer SSH nie dosięga celu.
                        if (jump != null && (ex as RfbException)?.Error == RfbError.Network)
                            error = new Exception(string.Format(L("S.vnc.err.sshforward"), jump.Server.Name, s.Server.Host, s.Server.Port > 0 ? s.Server.Port : 5900), ex);
                    }
                    _owner.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (error != null) { OnVncEnded(s, client, error); return; }
                        if (!ReferenceEquals(s.Vnc.Client, client)) { client.Close(); return; }   // karta zamknięta w trakcie łączenia
                        OnVncConnected(s);
                        client.Start();
                    }));
                });
            }
            catch (Exception ex)
            {
                SetSessionStatus(s, string.Format(L("S.st.exception"), ex.Message), StatusKind.Error);
            }
        }

        // ---------- Połączenie przez inny serwer SSH ----------

        /// <summary>Przygotowuje serwer pośredni sesji (<see cref="Session.Jump"/>; null, gdy łączymy bezpośrednio). false = nie da się
        /// albo użytkownik anulował pytanie o hasło. Usunięty serwer to odmowa: po cichu łącząc bezpośrednio, wysłalibyśmy
        /// hasło nie tam, gdzie trzeba, a VNC poszłoby bez szyfrowania.</summary>
        private bool PrepareJump(Session s)
        {
            s.Jump?.Dispose();
            s.Jump = null;
            if (!s.Server.IsOverSsh) return true;
            if (!TryBuildJump(s, s.Server.SshServerId, new HashSet<string> { s.Server.Id }, out var jump, out string error))
            {
                if (error == null) { _owner.SetTabStatus(s, SessionState.Disconnected); SetSessionStatus(s, L("S.st.ready")); }
                else
                {
                    _owner.SetTabStatus(s, SessionState.Failed);
                    s.MarkDisconnected(false);
                    SetEnded(s, error);
                }
                RefreshIfActive(s);
                return false;
            }
            s.Jump = jump;
            return true;
        }

        private bool TryBuildJump(Session s, string id, HashSet<string> visited, out SshConnectionFactory jump, out string error)
        {
            jump = null;
            var ssh = _owner._vm.Servers.FirstOrDefault(x => x.Id == id && x.Protocol == RemoteProtocol.Ssh);
            error = ssh == null ? L("S.vnc.err.nossh")
                : string.IsNullOrWhiteSpace(_owner.EffUser(ssh)) ? string.Format(L("S.jump.nouser"), ssh.Name)
                : !visited.Add(id) ? string.Format(L("S.jump.loop"), ssh.Name) : null;
            if (error != null) return false;

            SshConnectionFactory next = null;
            if (ssh.IsOverSsh && !TryBuildJump(s, ssh.SshServerId, visited, out next, out error)) return false;
            if (!AskJumpPassword(s, ssh, out string password)) return false;
            jump = new SshConnectionFactory { TrustHostKey = AskTrustHostKey, RequestKeyPassphrase = AskKeyPassphrase, Via = next };
            jump.SetIdentity(_owner.ConnectIdentity(ssh), password);
            return true;
        }

        // Hasło SSH: zapisane przy serwerze albo profilu, a gdy go nie ma (ani klucza, ani agenta) — pytanie, do końca życia karty.
        private bool AskJumpPassword(Session s, ServerInfo ssh, out string password)
        {
            if (s.JumpPasswords.TryGetValue(ssh.Id, out password)) return true;
            if (_owner.EffSavedPw(ssh) && CredentialStore.TryRead(_owner.EffCredTarget(ssh), out password) && !string.IsNullOrEmpty(password)) return true;
            password = "";
            if (!string.IsNullOrWhiteSpace(ssh.PrivateKeyPath) || ssh.SshAgent) return true;
            var dlg = new InputDialog(L("S.vnc.ssh.pass.title"), string.Format(L("S.vnc.ssh.pass"), _owner.EffUser(ssh), ssh.Host), "", masked: true) { Owner = _owner };
            if (dlg.ShowDialog() != true) return false;
            s.JumpPasswords[ssh.Id] = password = dlg.Value;
            return true;
        }

        // Serwer pośredni odrzucił hasło wpisane przez użytkownika: następna próba ma o nie zapytać.
        private static void ForgetJumpPassword(Session s, Exception error)
        {
            if (error is SshJumpException { Rejected: true } je) s.JumpPasswords.Remove(je.Server.Id);
        }

        private void OnVncConnected(Session s)
        {
            s.MarkConnected();
            s.LoggedIn = true;
            _owner.RecordRecent(s.Server);
            _owner.SetTabStatus(s, SessionState.Connected);
            SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
            if (s == _owner._active) { UpdateToolbarMode(); UpdateCanvas(); try { s.Vnc.Activate(); } catch { } }
        }

        // Strażnik po tożsamości klienta: spóźnione zdarzenie poprzedniego połączenia nie rusza nowego.
        private void OnVncEnded(Session s, RfbClient client, Exception error)
        {
            if (s.Vnc == null || !ReferenceEquals(s.Vnc.Client, client)) return;
            s.Vnc.Client = null;
            ForgetJumpPassword(s, error);
            bool was = s.Connected;
            // Odrzucone hasło: „Połącz ponownie" o nie zapyta, zamiast próbować w kółko tego samego.
            s.MarkDisconnected(was, (error as RfbException)?.Error == RfbError.Auth);
            _owner.SetTabStatus(s, was ? SessionState.Disconnected : SessionState.Failed);
            string reason = (error as RfbException)?.Error switch
            {
                RfbError.Auth => L("S.vnc.err.auth"),
                RfbError.NoSupportedAuth => L("S.vnc.err.noauth"),
                _ => error?.Message ?? "VNC"
            };
            SetEnded(s, reason);
        }

        // Przyciski sesji VNC/Glass na pasku kart.
        internal void RemoteRefresh_Click(object sender, RoutedEventArgs e)
        {
            var s = _owner._active;
            if (s == null) return;
            if (s.IsVnc) { s.Vnc.Client?.Refresh(); s.Vnc.Focus(); }
            else if (s.IsGlass) { s.Glass.Reload(); s.Glass.FocusPage(); }
        }

        internal void VncActualSize_Click(object sender, RoutedEventArgs e)
        {
            _owner._settings.VncActualSize = !_owner._settings.VncActualSize;
            foreach (var s in _owner._sessions) if (s.IsVnc) s.Vnc.ActualSize = _owner._settings.VncActualSize;
            _owner.QueueSettingsSave();
            UpdateToolbarMode();
            _owner._active?.Vnc?.Focus();
        }

        // ---------- Glass (strona zdalnego komputera w WebView2) ----------

        private async void ConnectGlass(Session s)
        {
            if (!Core.GlassAddress.TryParse(s.Server.Host, out string address, out _)
                || !Core.GlassAddress.TryBuildUrl(s.Server.Host, s.Password, out string url))
            {
                SetSessionStatus(s, string.Format(L("S.st.badurl"), s.Server.Host), StatusKind.Error);
                RefreshIfActive(s);
                return;
            }
            s.Connected = false;
            _owner.SetTabStatus(s, SessionState.Connecting);
            SetSessionStatus(s, string.Format(L("S.st.connecting"), s.Server.Name), StatusKind.Connecting);
            RefreshIfActive(s);
            await s.Glass.OpenAsync(address, url);
        }

        private void WireGlassEvents(Session s)
        {
            s.Glass.Opened += () =>
            {
                if (s.Connected || s.StatusKind != StatusKind.Connecting) return;   // kolejne strony tej samej sesji
                s.MarkConnected();
                _owner.RecordRecent(s.Server);
                _owner.SetTabStatus(s, SessionState.Connected);
                SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
                if (Core.GlassAddress.IsOneTime(s.Password))
                {
                    // Kod jednorazowy jest już zużyty; Glass trzyma teraz własną przepustkę w katalogu WebView2.
                    s.Password = "";
                    s.Server.SavePassword = false;
                    CredentialStore.Delete(s.Server.CredTarget);
                    _owner.PersistServers();
                }
                RefreshIfActive(s);
                if (s == _owner._active) s.Glass.FocusPage();
            };
            s.Glass.Failed += reason =>
            {
                if (!_owner._sessions.Contains(s)) return;
                bool was = s.Connected;
                s.MarkDisconnected(was);
                _owner.SetTabStatus(s, was ? SessionState.Disconnected : SessionState.Failed);
                SetEnded(s, reason);
            };
            s.Glass.FullscreenChanged += on =>
            {
                if (s == _owner._active && on != _owner._isFullscreen) _owner._fs.ToggleFullscreen();
            };
        }

        private void StopGlass(Session s)
        {
            s.Glass.Stop();
            bool was = s.Connected;
            s.MarkDisconnected(was);
            _owner.SetTabStatus(s, SessionState.Disconnected);
            SetSessionStatus(s, L("S.st.disconnectedShort"), StatusKind.Info);
            RefreshIfActive(s);
        }

        // Panel plików SFTP przy aktywnej sesji SSH (przycisk folderu na pasku stanu).
        internal void Files_Click(object sender, RoutedEventArgs e)
        {
            if (_owner._active?.IsSsh == true) _owner._active.Ssh.ToggleFiles();
        }

        internal void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            if (_owner._active == null) return;
            if (_owner._active.IsRest) return;   // REST: brak połączenia do zerwania
            _owner._active.ClosedByUser = true;
            if (_owner._active.PasswordFetch is { } fetch) { fetch.Cancel(); return; }
            // Anulowanie w chwili, gdy stara sesja RDP dopiero się zamyka: rozłączanie już trwa, tylko nie łącz potem na nowo.
            if (_owner._active.ConnectWhenClosed) { _owner._active.ConnectWhenClosed = false; return; }
            if (_owner._active.IsTerm) { _owner._active.Term.Disconnect(); return; }
            if (_owner._active.IsVnc) { try { _owner._active.Vnc.Client?.Close(); } catch { } return; }
            if (_owner._active.IsGlass) { StopGlass(_owner._active); return; }
            try { _owner._active.Rdp.Disconnect(); } catch (Exception ex) { SetSessionStatus(_owner._active, string.Format(L("S.st.disconnecting"), ex.Message), StatusKind.Error); }
        }

        internal void SendCtrlAltDel_Click(object sender, RoutedEventArgs e) => SendCtrlAltDel(_owner._active);

        // Wysyła zdalne Ctrl+Alt+Del. OCX RDP nie ma na to scriptowalnej metody, więc — jak w mstsc — dajemy
        // klientowi Ctrl+Alt+End, który z fokusem na kontrolce tłumaczy je na zdalną sekwencję SAS.
        internal void SendCtrlAltDel(Session s)
        {
            if (s == null || s.Server.Protocol != RemoteProtocol.Rdp || !s.Connected) return;
            if (s != _owner._active && s != _owner._paneLeft && s != _owner._paneRight) Activate(s);   // sesja musi być widoczna
            // Fokus MUSI trafić na kontrolkę OCX, nie na przycisk WPF — inaczej globalny MainWindow.keybd_event poszedłby
            // w próżnię. WindowsFormsHost.Focus() + WinForms Focus() nie zawsze przenoszą fokus za granicę hosta.
            try { s.Host?.Focus(); s.Rdp.Focus(); } catch { }
            // Po przetworzeniu fokusu (Input) wstrzykujemy Ctrl↓ Alt↓ End↓ End↑ Alt↑ Ctrl↑.
            _owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                // MainWindow.keybd_event jest globalny — wyślij TYLKO gdy nasze okno jest na pierwszym planie, inaczej
                // klawisze trafiłyby do aplikacji, na którą użytkownik zdążył przełączyć (iniekcja jest odroczona).
                if (MainWindow.GetForegroundWindow() != new WindowInteropHelper(_owner).Handle) return;
                // Natywne MainWindow.SetFocus na uchwyt OCX tuż przed iniekcją — najpewniejszy sposób, by klawisze
                // trafiły do sesji RDP (nasze okno jest na pierwszym planie, więc MainWindow.SetFocus na dziecko działa).
                try { MainWindow.SetFocus(s.Rdp.Handle); } catch { }
                // End = klawisz ROZSZERZONY; bez MainWindow.KEYEVENTF_EXTENDEDKEY bywa mylony z numpad-1 (zależnie od NumLock),
                // przez co OCX nie rozpoznaje Ctrl+Alt+End jako zdalnego SAS.
                MainWindow.keybd_event(MainWindow.VK_CONTROL, 0, 0, UIntPtr.Zero);
                MainWindow.keybd_event(MainWindow.VK_MENU, 0, 0, UIntPtr.Zero);
                MainWindow.keybd_event(MainWindow.VK_END, 0, MainWindow.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                MainWindow.keybd_event(MainWindow.VK_END, 0, MainWindow.KEYEVENTF_EXTENDEDKEY | MainWindow.KEYEVENTF_KEYUP, UIntPtr.Zero);
                MainWindow.keybd_event(MainWindow.VK_MENU, 0, MainWindow.KEYEVENTF_KEYUP, UIntPtr.Zero);
                MainWindow.keybd_event(MainWindow.VK_CONTROL, 0, MainWindow.KEYEVENTF_KEYUP, UIntPtr.Zero);
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        // ---------- SSH ----------

        /// <summary>Łączy sesję terminalową (SSH/Telnet/Serial): inicjalizuje xterm i transport w tle.</summary>
        private async void ConnectTerm(Session s)
        {
            // SSH wymaga loginu (nie ma odpowiednika konta Windows) — dopytaj, jeśli brak.
            if (s.IsSsh && string.IsNullOrWhiteSpace(_owner.EffUser(s.Server))) { PromptAndConnect(s, null); return; }
            if (s.Server.Protocol == RemoteProtocol.Telnet) WarnUnencrypted(RemoteProtocol.Telnet);
            if (s.IsSsh && !PrepareJump(s)) return;
            try
            {
                _owner.SetTabStatus(s, SessionState.Connecting);
                SetSessionStatus(s, string.Format(L("S.st.connecting"), s.Server.Host), StatusKind.Connecting);
                if (s == _owner._active) UpdateCanvas();

                var (cols, rows) = await s.Term.InitAsync();
                string target = s.IsSsh
                    ? _owner.EffUser(s.Server) + "@" + s.Server.Host + ":" + s.Server.Port
                    : s.Server.Host + (s.Server.Protocol == RemoteProtocol.Serial ? " @" + s.Server.Port : ":" + s.Server.Port);
                StartTranscript(s, target);
                if (s.IsSsh && s.Jump != null) target += " " + string.Format(L("S.jump.via"), s.Jump.Server.Name);
                s.Term.WriteLocal("\x1b[90m" + string.Format(L("S.st.connecting"), target) + "\x1b[0m\r\n");

                switch (s.Server.Protocol)
                {
                    case RemoteProtocol.Telnet:
                        await ((TelnetTerminalControl)s.Term).ConnectAsync(s.Server.Host, s.Server.Port);
                        break;
                    case RemoteProtocol.Serial:
                        await ((SerialTerminalControl)s.Term).ConnectAsync(s.Server.Host, s.Server.Port);
                        break;
                    default:
                        s.Ssh.Via = s.Jump;
                        await s.Ssh.ConnectAsync(_owner.ConnectIdentity(s.Server), s.Password, cols, rows);
                        break;
                }
            }
            catch (Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException)
            {
                _owner.SetTabStatus(s, SessionState.Failed);
                SetSessionStatus(s, L("S.ssh.nowebview"), StatusKind.Error);
                RefreshIfActive(s);
            }
            catch (Renci.SshNet.Common.SshAuthenticationException ex)
            {
                _owner.SetTabStatus(s, SessionState.Failed);
                s.Term.WriteLocal("\r\n\x1b[91m" + ex.Message + "\x1b[0m\r\n");
                s.MarkDisconnected(false, credentialError: true);
                SetEnded(s, ex.Message);
            }
            catch (Exception ex)
            {
                ForgetJumpPassword(s, ex);
                _owner.SetTabStatus(s, SessionState.Failed);
                s.Term.WriteLocal("\r\n\x1b[91m" + ex.Message + "\x1b[0m\r\n");
                s.MarkDisconnected(false);
                // SSH.NET nie mówi, że serwer pośredni nie dosięga celu; widać tylko urwane połączenie.
                if (s.IsSsh && s.Jump != null && ex is not SshJumpException and not Core.SshAgentException) s.EndHint = string.Format(L("S.jump.hint"), s.Jump.Server.Name, s.Server.Host, s.Server.Port);
                SetEnded(s, ex.Message);
            }
        }

        // Zapis sesji do pliku (Ustawienia → Zachowanie). Ruszamy przed łączeniem, żeby zmieściło się powitanie serwera.
        private void StartTranscript(Session s, string address)
        {
            s.Term.Transcript = null;
            if (!_owner._settings.TermLogEnabled) return;
            string folder = string.IsNullOrWhiteSpace(_owner._settings.TermLogFolder) ? SessionTranscript.DefaultFolder : _owner._settings.TermLogFolder;
            var log = new SessionTranscript(folder, string.IsNullOrWhiteSpace(s.Server.Name) ? s.Server.Host : s.Server.Name, address, DateTime.Now);
            log.Failed += error => _owner.Dispatcher.BeginInvoke(new Action(() =>
                s.Term.WriteLocal("\r\n\x1b[93m" + string.Format(L("S.term.log.failed"), error) + "\x1b[0m\r\n")));
            s.Term.Transcript = log;
            s.Term.WriteLocal("\x1b[90m" + string.Format(L("S.term.log.on"), log.FilePath) + "\x1b[0m\r\n");
        }

        /// <summary>Zdarzenia terminala (SSH/Telnet/Serial) → stan sesji/karty (marshalowane na wątek UI).</summary>
        private void WireTermEvents(Session s)
        {
            s.Term.Connected += () => _owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                s.MarkConnected();   // Connected = true + wpis „CONNECTED" (dedup B3/B4)
                _owner.RecordRecent(s.Server);
                _owner.SetTabStatus(s, SessionState.Connected);
                SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
                if (s == _owner._active) { UpdateToolbarMode(); UpdateCanvas(); s.Term.FocusTerminal(); }
            }));
            // Snippety: skróty w terminalu łapie jego strona (WebView2 to osobne okno — klawisze nie
            // docierają do WPF) i odsyła je tutaj jako zdarzenia.
            s.Term.SnippetPickerRequested += () => _owner.OpenSnippets(s);
            s.Term.SnippetRequested += n => _owner.SendSnippetByNumber(n, s);

            if (s.Ssh != null)
                s.Ssh.TunnelStatus += (spec, ok, err) => _owner.Dispatcher.BeginInvoke(new Action(() =>
                    s.Term.WriteLocal(ok
                        ? "\x1b[92m" + string.Format(L("S.ssh.tunnel.up"), spec) + "\x1b[0m\r\n"
                        : "\x1b[91m" + string.Format(L("S.ssh.tunnel.fail"), spec, err) + "\x1b[0m\r\n")));
            s.Term.Disconnected += reason => _owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                bool was = s.Connected;
                s.Term.Transcript = null;   // domyka plik; ponowne połączenie zacznie nowy
                s.MarkDisconnected(was);   // Connected/LoggedIn=false + log + wyczyść hasło (dedup B3/B4)
                _owner.SetTabStatus(s, was ? SessionState.Disconnected : SessionState.Failed);

                // Zwykły koniec (exit) szaro i bez powodu, awaria na czerwono.
                bool plain = string.IsNullOrWhiteSpace(reason);
                string msg = !plain ? string.Format(L("S.st.disconnected"), reason) : L(was ? "S.st.disconnectedShort" : "S.end.failed");
                s.Term.WriteLocal("\r\n\x1b[" + (plain && was ? "90" : "91") + "m" + msg + "\x1b[0m\r\n");
                if (was && string.IsNullOrWhiteSpace(reason)) s.ClosedByUser = true;   // „exit" w powłoce to nie awaria
                SetEnded(s, string.IsNullOrWhiteSpace(reason) ? null : reason);
            }));
        }

        // Wspólne prompty klucza hosta (TOFU) i passphrase — używane przez sesje SSH i SFTP.
        private bool AskTrustHostKey(string hostPort, string fp, bool changed) => (bool)_owner.Dispatcher.Invoke(new Func<bool>(() =>
            AskTrust("S.ssh.hostkey", hostPort, fp, changed)));

        // Zmieniony klucz albo certyfikat może oznaczać podszywanie się pod serwer, więc domyślną odpowiedzią jest „nie".
        private bool AskTrust(string key, string hostPort, string fingerprint, bool changed)
            => AppMessage.Ask(string.Format(L(key + (changed ? ".changed" : ".new")), hostPort), L(key + (changed ? ".changed.title" : ".title")),
                L(changed ? "S.trust.replace" : "S.trust.connect"), danger: changed, code: fingerprint,
                image: changed ? MessageBoxImage.Warning : MessageBoxImage.Question, owner: _owner);

        private string AskKeyPassphrase(string path) => (string)_owner.Dispatcher.Invoke(new Func<string>(() =>
        {
            var dlg = new InputDialog(L("S.ssh.keypass.title"),
                string.Format(L("S.ssh.keypass.label"), System.IO.Path.GetFileName(path)),
                "", masked: true) { Owner = _owner };
            return dlg.ShowDialog() == true ? dlg.Value : null;
        }));

        // TOFU certyfikatu FTPS — ten sam wzorzec co AskTrustHostKey (SSH), inny magazyn (FtpsCertPinning).
        private bool AskTrustFtpsCert(string hostPort, string fp, bool changed) => (bool)_owner.Dispatcher.Invoke(new Func<bool>(() =>
            AskTrust("S.ftps.cert", hostPort, fp, changed)));

        // SFTP jako osobny protokół: panel łączy się leniwie; identyczność (login z profilu) + hasło ustawiamy tutaj.
        private void ConnectFiles(Session s)
        {
            bool anon = s.Server.Protocol == RemoteProtocol.Ftp && s.Server.FtpAnonymous;
            if (!anon && string.IsNullOrWhiteSpace(_owner.EffUser(s.Server))) { PromptAndConnect(s, null); return; }
            if (s.Server.Protocol == RemoteProtocol.Ftp && s.Server.FtpEncryption == 2) WarnUnencrypted(RemoteProtocol.Ftp);
            if (!PrepareJump(s)) return;
            if (s.FilesConn is SshConnectionFactory ssh) ssh.Via = s.Jump;
            _owner.SetTabStatus(s, SessionState.Connecting);
            SetSessionStatus(s, string.Format(L("S.st.connecting"), s.Server.Host), StatusKind.Connecting);
            if (s == _owner._active) UpdateCanvas();
            s.FilesConn.SetIdentity(_owner.ConnectIdentity(s.Server), s.Password);
            s.Files.RefreshAsync();   // łączy leniwie; Connected/Failed aktualizują kartę i status
        }

        /// <summary>Zdarzenia panelu plików (SFTP/FTP) → stan sesji/karty (marshalowane na wątek UI).</summary>
        private void WireFilesEvents(Session s)
        {
            s.Files.Connected += () => _owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                s.MarkConnected();   // Connected = true + wpis „CONNECTED" (dedup B3/B4)
                _owner.RecordRecent(s.Server);
                _owner.SetTabStatus(s, SessionState.Connected);
                SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
                RefreshIfActive(s);
            }));
            s.Files.Failed += reason => _owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                bool was = s.Connected;
                if (!was) s.JumpPasswords.Clear();   // tu znamy tylko opis błędu, więc przy następnej próbie pytamy od nowa
                s.MarkDisconnected(was);   // Connected/LoggedIn=false + log + wyczyść hasło (dedup B3/B4)
                _owner.SetTabStatus(s, was ? SessionState.Disconnected : SessionState.Failed);
                SetEnded(s, string.IsNullOrWhiteSpace(reason) ? null : reason);
            }));
        }

        private void WireEvents(Session s)
        {
            s.Rdp.OnConnecting += (o, a) =>
            {
                SetSessionStatus(s, L("S.st.connectingShort"), StatusKind.Connecting);
                _owner.SetTabStatus(s, SessionState.Connecting);
                if (s == _owner._active) UpdateCanvas();
            };
            s.Rdp.OnConnected += (o, a) =>
            {
                s.MarkConnected();   // Connected = true + wpis „CONNECTED" (dedup B3/B4)
                _owner.RecordRecent(s.Server);
                _owner.SetTabStatus(s, SessionState.Connected);
                SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
                RefreshIfActive(s);
            };
            s.Rdp.OnLoginComplete += (o, a) =>
            {
                s.LoggedIn = true;
                s.Resizer?.ApplyInitial();
                // Odśwież kanwę także dla panelu podziału (nie tylko aktywnej sesji), by po zalogowaniu stał się widoczny.
                if (s == _owner._active || s == _owner._paneLeft || s == _owner._paneRight) { UpdateToolbarMode(); UpdateCanvas(); try { s.Rdp.Focus(); } catch { } }
            };
            s.Rdp.OnDisconnected += (o, a) =>
            {
                if (_owner._closing) return;   // zamykanie aplikacji — UI zamykanego okna nie jest już przebudowywane (#238)
                bool wasLoggedIn = s.LoggedIn;
                if (s.ConnectWhenClosed)
                {
                    s.ConnectWhenClosed = false;
                    string password = s.Password;   // MarkDisconnected czyści niezapisane hasło, a to jest już nowe
                    s.MarkDisconnected(wasLoggedIn);
                    s.Password = password;
                    _owner.Dispatcher.BeginInvoke(new Action(() => { if (_owner._sessions.Contains(s)) ConnectSession(s); }));
                    return;
                }
                // dedup B3/B4: Connected/LoggedIn=false + log DISCONNECTED/FAILED + wyczyść hasło (gdy nie zapisane w CredMan)
                s.MarkDisconnected(wasLoggedIn, Core.RdpLogonFailure.IsCredentialError(a.discReason));
                _owner.SetTabStatus(s, wasLoggedIn ? SessionState.Disconnected : SessionState.Failed);

                long extended = 0;
                try { extended = (long)s.Rdp.ExtendedDisconnectReason; } catch { }
                if (wasLoggedIn && Core.RdpLogonFailure.EndedOnServer(extended)) s.ClosedByUser = true;
                if (!wasLoggedIn && s.Server.UseWindowsAccount && !Core.RdpLogonFailure.IsNetworkError(a.discReason)) s.EndHint = L("S.st.hint.winauth");
                SetEnded(s, DescribeDisconnect(s.Rdp, a.discReason));
            };
            s.Rdp.OnFatalError += (o, a) =>
            {
                if (_owner._closing) return;
                s.Connected = false;
                _owner.SetTabStatus(s, SessionState.Failed);
                SetSessionStatus(s, string.Format(L("S.st.fatal"), a.errorCode), StatusKind.Error);
                RefreshIfActive(s);
            };
            // Fullscreen kontrolki (ścieżka multimon) — tylko komunikaty statusu.
            s.Rdp.OnEnterFullScreenMode += (o, a) =>
                SetSessionStatus(s, L("S.st.multimon"), StatusKind.Info);
            s.Rdp.OnLeaveFullScreenMode += (o, a) =>
                SetSessionStatus(s, L("S.connected"), StatusKind.Ok);
        }
        // ---------- Akcje sesji w pasku tytułu ----------

        internal void UpdateToolbarMode()
        {
            // W pełnym ekranie widocznością paska/zakładek steruje Enter/ExitFullscreen — nie dotykamy jej tutaj.
            if (!_owner._isFullscreen)
            {
                bool has = _owner._active != null;
                bool conn = has && _owner._active.Connected;
                _owner.SessionActions.Visibility = has && _owner.SessionsView.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
                _owner.DisconnectBtn.Visibility = conn ? Visibility.Visible : Visibility.Collapsed;
            }
            if (_owner._active == null) return;

            bool live = _owner._active.Connected;   // przed połączeniem zostają tylko tryb skupienia i pełny ekran
            _owner.FilesBtn.Visibility = live && _owner._active.IsSsh ? Visibility.Visible : Visibility.Collapsed;   // SFTP tylko dla SSH
            _owner.CadBtn.Visibility = live && _owner._active.Server.Protocol == RemoteProtocol.Rdp ? Visibility.Visible : Visibility.Collapsed;   // Ctrl+Alt+Del tylko dla RDP
            bool vncActive = live && _owner._active.IsVnc;
            _owner.RemoteRefreshBtn.Visibility = vncActive || (live && _owner._active.IsGlass) ? Visibility.Visible : Visibility.Collapsed;
            _owner.VncSizeBtn.Visibility = vncActive ? Visibility.Visible : Visibility.Collapsed;
            string sizeTip = L(_owner._settings.VncActualSize ? "S.vnc.fit" : "S.vnc.actual");
            _owner.VncSizeBtn.ToolTip = sizeTip;
            System.Windows.Automation.AutomationProperties.SetName(_owner.VncSizeBtn, sizeTip);
            _owner._tabs.RefreshTitleIcons();
        }

        internal async void OpenInNewWindow(ServerInfo server, string password = null)
        {
            if (server == null) return;
            _owner.RecordRecent(server);
            string pw = password ?? "";
            if (string.IsNullOrEmpty(pw) && _owner.EffSavedPw(server)) CredentialStore.TryRead(_owner.EffCredTarget(server), out pw);
            if (string.IsNullOrEmpty(pw) && NeedsPassword(server) && _owner.EffPasswordRef(server).Length > 0)
            {
                _owner.SetStatus(string.Format(L("S.pm.waiting"), Core.PasswordRef.Parse(_owner.EffPasswordRef(server)) is { } r ? Core.PasswordRef.DisplayName(r.Kind) : ""), StatusKind.Connecting);
                try { pw = await _owner.Passwords.ReadAsync(_owner.EffPasswordRef(server)); }
                catch (Core.PasswordManagerException ex) { AppMessage.Show(Services.PasswordManagerService.Describe(ex), server.Name, MessageBoxButton.OK, MessageBoxImage.Warning); }
                _owner.HideToast();
                if (_owner._closing) return;
            }
            var win = new SessionWindow(server, _owner._settings, pw, _owner.EffUser(server), _owner.EffDomain(server), _owner.PersistServers, DockSessionFromWindow);
            _owner._sessionWindows.Add(win);
            win.Closed += (s, e) => _owner._sessionWindows.Remove(win);
            win.Show();
            win.Activate();
        }

        /// <summary>„Wyciąga" zakładkę do osobnego okna: zamyka kartę i otwiera okno sesji tego serwera
        /// (RDP łączy ponownie — wraca do tej samej sesji po stronie serwera). Przenosi hasło z pamięci.</summary>
        internal void TearOffToWindow(Session s)
        {
            if (s == null) return;
            var server = s.Server;
            var pw = s.Password;
            CloseSession(s);
            OpenInNewWindow(server, pw);
        }

        /// <summary>„Dokuje" okno sesji z powrotem jako kartę w managerze (callback wołany z SessionWindow):
        /// otwiera nową kartę tego serwera i łączy (reconnect wznawia sesję serwera). Hasło przeniesione z okna.</summary>
        private void DockSessionFromWindow(ServerInfo server, string password)
        {
            OpenServer(server, autoConnect: false, forceNew: true);
            if (_owner._active != null && _owner._active.Server == server)
            {
                _owner._active.Password = password;
                ConnectSession(_owner._active);
            }
            if (_owner.WindowState == WindowState.Minimized) _owner.WindowState = WindowState.Normal;
            _owner.Activate();   // Window.Activate — wysuń manager na wierzch
        }

        private static string DescribeDisconnect(AxMsRdpClient11NotSafeForScripting rdp, int reason)
        {
            uint ext = 0;
            try { ext = (uint)rdp.ExtendedDisconnectReason; } catch { }
            string d = null;
            try { d = rdp.GetErrorDescription((uint)reason, ext); } catch { }
            return RdpUtils.FormatDisconnectReason(d, reason, ext);
        }

        /// <summary>Koniec połączenia albo nieudana próba. Odrzucone hasło od razu wraca do formularza; zwykłe rozłączenie i błąd
        /// sieci pokazują powód, a „Połącz ponownie" używa zapisanego hasła (#274, #284).</summary>
        private void SetEnded(Session s, string reason)
        {
            s.EndReason = reason ?? L("S.st.disconnectedShort");
            SetSessionStatus(s, reason == null ? s.EndReason : string.Format(L("S.st.disconnected"), reason), StatusKind.Error);
            if (s.LoginFailed && !s.ClosedByUser) PromptAndConnect(s, L("S.login.failed"));
            RefreshIfActive(s);
        }

        private void SetSessionStatus(Session s, string text, StatusKind kind = StatusKind.Info)
        {
            s.Status = text;
            s.StatusKind = kind;
            // Błąd kończy łączenie, więc karta ma od razu pokazać powód, także tam, gdzie nikt nie woła RefreshIfActive.
            if (kind == StatusKind.Error) RefreshIfActive(s);
        }
    }
}
