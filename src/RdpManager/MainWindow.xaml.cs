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
using RdpManager.Models;
using RdpManager.ViewModels;

namespace RdpManager
{
    public partial class MainWindow
    {
        internal readonly List<Session> _sessions = new List<Session>();
        internal Session _active;
        // Podział ekranu (split-screen): dwie sesje RDP obok siebie. null/null = brak podziału.
        // _active wskazuje panel z fokusem (podświetlenie karty / toolbar).
        internal Session _paneLeft, _paneRight;
        internal Session _splitDropSession;   // sesja przeciągana nad strefę upuszczenia podziału (fallback dla Drop)

        // Drzewo serwerów (render + drag&drop + multiselect + menu) — logika w Controllers/ServerTreeController (PR 3).
        // Wiersze/kropki/opóźnienia/filtr protokołów żyją TAM; Reachability aktualizuje je przez _tree.SetRowStatus.
        // Pasek kart + grupy (elementy karty per sesja, grupy „jak w Vivaldi") — logika w Controllers/TabStripController (PR 4).
        // Kropkę statusu karty aktualizuje _tabs.SetTabStatus; sprzątanie przy zamknięciu sesji — _tabs.OnSessionClosed.
        // internal: czytany też przez serwisy wyniesione z tej klasy (Services/ReachabilityService — PR 2 refaktoru).
        internal readonly MainViewModel _vm = new MainViewModel();

        // internal: czytany też przez serwisy wyniesione z tej klasy (Services/UpdateService — PR 1 refaktoru).
        internal AppSettings _settings = new AppSettings();

        // Osiągalność serwerów w tle (sonda TCP → kropki statusu) — logika w Services/ReachabilityService (PR 2).
        private Services.ReachabilityService _reach;

        // Drzewo serwerów (render/drag&drop/multiselect/menu) — logika w Controllers/ServerTreeController (PR 3).
        // internal: ReachabilityService woła _owner._tree.SetRowStatus po sondzie.
        internal Controllers.ServerTreeController _tree;

        // Pasek kart + grupy (build/wire/rebuild/grupy/drag&drop) — logika w Controllers/TabStripController (PR 4).
        internal Controllers.TabStripController _tabs;

        // Stabilne, odrębne kolory awatarów dla dowolnych (także własnych) grup.
        private readonly Dictionary<string, LinearGradientBrush> _avatarCache = new Dictionary<string, LinearGradientBrush>();
        private static readonly string[][] GroupPalette =
        {
            // Slot 0 był #7C6CFB — ten sam kolor co akcent (ΔE 4.1), więc grupa hashująca się tutaj
            // dostawała kropkę nie do odróżnienia od zaznaczenia. Magenta jak GdProd: ΔE 37.9.
            new[]{"#D06BD8","#8E3AA0"}, new[]{"#FFB454","#D98F2E"}, new[]{"#36C4CF","#1F8B94"},
            new[]{"#3DDC97","#1F9E6B"}, new[]{"#FB6C9C","#D13F6E"}, new[]{"#6C9CFB","#3F5FD1"},
            // Slot 7 był DRUGIM bursztynem obok slotu 1 (#FFB454): ΔE 12.3, czyli dwie grupy dostawały
            // praktycznie ten sam kolor. Ceglany jest jedynym ciepłym odcieniem, którego w zestawie nie
            // było — najbliższy sąsiad oddalony o ΔE 33, a białe inicjały mają na nim najlepszy kontrast
            // w całej palecie (4.44).
            new[]{"#C06CFB","#7A3FD1"}, new[]{"#E85C3A","#B83A1E"}
        };

        // Pełny ekran + tryb skupienia (maszyny stanu) — logika w Controllers/FullscreenController (PR 5).
        // _isFullscreen ZOSTAJE tu (flaga czytana w wielu miejscach: IsImmersive, zasobnik, skróty, status sesji);
        // kontroler czyta/pisze ją przez _owner._isFullscreen.
        internal Controllers.FullscreenController _fs;
        internal bool _isFullscreen;
        /// <summary>Aplikacja się zamyka — zdarzenia RDP (OnDisconnected itp.) nie dotykają już UI (#238).</summary>
        internal bool _closing;

        // Cykl życia sesji 8 protokołów (fabryka/łączenie/rozłączanie/kanwa/toolbar/split/tear-off/status)
        // — logika w Controllers/SessionManager (PR 6). Współdzielony rdzeń (_sessions/_active/panele) ZOSTAJE tu.
        private Controllers.SessionManager _sm;

        // Współdzielone profile poświadczeń (login/domena + hasło w Credential Manager), wskazywane przez serwery.
        internal List<CredentialProfile> _credProfiles = new List<CredentialProfile>();

        // Skrót do lokalizowanego tekstu (dla UI budowanego w kodzie: menu, komunikaty).
        private static string L(string key) => LocalizationManager.S(key);

        /// <summary>Skrót do pędzla z zasobów motywu; null gdy brak (te same semantyki co dotychczasowy rzut).
        /// internal: używany też przez serwisy wyniesione z tej klasy (Services/UpdateService).</summary>
        internal Brush Res(string key) => TryFindResource(key) as Brush;

        // Otwarte, samodzielne okna sesji (model wielookienny).
        internal readonly System.Collections.Generic.List<SessionWindow> _sessionWindows = new System.Collections.Generic.List<SessionWindow>();

        private Services.UpdateService _update;   // aktualizacje + karta „O aplikacji" (PR 1 refaktoru), tworzony w Window_Loaded

        public MainWindow()
        {
            InitializeComponent();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            _settings = SettingsStore.Load();
            _settings = SettingsStore.ConsumeUpdateSnapshot(_settings);   // po aktualizacji: przywróć stan sprzed update (migawka)
            // Wygląd nałożono w App przed powstaniem okna, z settings.json. Po aktualizacji ustawienia mogły właśnie
            // wrócić z migawki z innym presetem palety (albo odczyt w App się nie udał) — nałóż je jeszcze raz (#285).
            if (!AppSettings.SameAppearance(App.StartupAppearance, _settings))
            {
                WindowBorder.SetSpec(_settings.WindowBorderColor);
                ThemeManager.Apply(_settings.Theme, _settings.AccentColor, _settings.ThemeVariantDark, _settings.ThemeVariantLight);
                LocalizationManager.Apply(_settings.Language);
            }
            ConnectionLog.Enabled = _settings.ConnectionLogEnabled;
            _tree = new Controllers.ServerTreeController(this);   // drzewo serwerów (PR 3); przed _reach — SetRowStatus
            _pages = new Controllers.PagesController(this);
            _tabs = new Controllers.TabStripController(this);   // pasek kart + grupy (PR 4)
            _fs = new Controllers.FullscreenController(this);   // pełny ekran + tryb skupienia (PR 5)
            _sm = new Controllers.SessionManager(this);   // cykl życia sesji 8 protokołów (PR 6)
            _reach = new Services.ReachabilityService(this);   // sonda osiągalności (limit czasu ustawia w Start()/ApplySettings)
            // Serwis aktualizacji dostaje wersję sprzed tego startu, ZANIM niżej nadpiszemy LastRunVersion.
            _update = new Services.UpdateService(this, _settings.LastRunVersion ?? "");
            var curVer = Services.UpdateService.CurrentVersion().ToString();
            if (_settings.LastRunVersion != curVer) { _settings.LastRunVersion = curVer; SettingsStore.Save(_settings); }
            _credProfiles = CredentialProfileRepository.Load();
            _vm.UseRecentIds(_settings.RecentIds);   // współdziel listę „ostatnich" z ustawieniami
            _tabs.LoadTabGroups();                    // grupy kart z poprzedniej sesji (przypisanie po Id serwera)
            ApplyUiScale(_settings.UiScale);
            if (_settings.SidebarWidth == AppSettings.SidebarWidthOldDefault) _settings.SidebarWidth = AppSettings.SidebarWidthDefault;   // nieruszana szerokość sprzed zmiany
            Sidebar.Width = AppSettings.ClampSidebarWidth(_settings.SidebarWidth);
            _panel = new Core.PanelState(_settings.PanelCollapsed);

            _fs.Init();   // pasek pełnoekranowy (opóźnienie + polling) + peek trybu skupienia (PR 5)

            _tree.BuildServerTree();
            _tree.WireTreeFileDrop();   // import .rdp: upuść pliki z Eksploratora na drzewo serwerów
            _tabs.ApplyTabStripStyle();   // margines paska / rozmiar ikon wg stylu (Domyślny/Minimal) — zanim wejdą karty
            UpdateToolbarMode();

            DecorateSettingRows();
            _appliedDisplay = (_settings.RdpDesktopWidth, _settings.RdpDesktopHeight, _settings.RdpScalePercent, _settings.UiScale);
            _reach.Start();   // sonda osiągalności: interwał + limit czasu z ustawień, pierwsza sonda gdy włączone

            ShowView("Dashboard");
            Core.KnownHosts.Load(SettingsStore.Dir);   // wykryj/oddziel uszkodzony known_hosts.json ZANIM opróżnimy notki
            ShowHealthNotices();   // nieblokujący sygnał, jeśli przy ładowaniu zadziałała samonaprawa/kwarantanna

            InitTray();
            ApplyHotkey();   // hook WndProc instalujemy już w OnSourceInitialized (patrz niżej) — przed pierwszą klatką
            // Podświetlanie ikon paska kart (patrz StartTabStripRepaintPulse): przy ruchu
            // myszy nad paskiem wymuszamy przerysowanie, bo WPF sam go tam nie maluje.
            AppTitleBar.MouseMove += (_, __) => _fs.StartTabStripRepaintPulse();
            // Karty i akcje skalują się z interfejsem, przyciski systemowe nie.
            TabStripHost.LayoutTransform = SessionActions.LayoutTransform = RootScale;
            Sidebar.SizeChanged += (_, __) => UpdateTitleBarLayout();
            ContentHost.SizeChanged += (_, __) => ClipContent();
            TabScroller.SizeChanged += (_, __) => _tabs.ScrollToActive();   // węższe okno albo nowe przyciski akcji
            // Pasek tytułu WPF-UI pokazuje na prawy klik menu systemowe okna, także nad kartą. Przejmujemy klik,
            // ale „obsłużony" blokuje też menu kontekstowe WPF, więc menu karty otwieramy sami.
            TabStripHost.MouseRightButtonUp += OpenTitleBarMenu;
            SessionActions.MouseRightButtonUp += OpenTitleBarMenu;
            // Strefa upuszczenia podziału ekranu (pokazywana przy przeciąganiu karty w obszar sesji).
            SplitDropBorder.DragOver += (s, e) => { e.Effects = DragDropEffects.Move; e.Handled = true; };
            SplitDropBorder.Drop += (s, e) =>
            {
                e.Handled = true;
                var dragged = (e.Data.GetData(typeof(Session)) as Session) ?? _splitDropSession;
                HideSplitDropZone();
                if (dragged != null) EnterSplit(dragged);
            };

            Tailscale.Changed += () => _pages.OnProbed();   // odśwież Pulpit, jeśli jest na ekranie
            _sync = new Services.SyncService(this);
            _sync.StatusChanged += ShowSyncState;
            _sync.Start();     // wspólna lista serwerów, jeśli włączona
            _update.Start();   // sprawdzenie aktualizacji przy starcie + cykliczny timer (co 6 h)
            // Po wyrenderowaniu okna (modal przywracania potrzebuje widocznego właściciela).
            Dispatcher.BeginInvoke(new Action(StartupConnect), DispatcherPriority.Loaded);
        }

        // Nieblokujący sygnał, że przy ładowaniu zadziałała samonaprawa konfiguracji (przywrócenie z kopii
        // .bak / z migawki sprzed aktualizacji / kwarantanna uszkodzonego pliku jako .corrupt). Dotąd trafiało
        // to WYŁĄCZNIE do persist.log — użytkownik nic nie widział. Pokazujemy raz, w InfoBar w stopce panelu:
        // Success = przywrócono dane, Warning = wykryto uszkodzony plik. [[waypoint-persistence-version-mixing]]
        private void ShowHealthNotices()
        {
            var notices = Core.HealthNotices.Drain();
            if (notices.Count == 0) return;

            bool anyCorrupt = notices.Any(n => n.Kind == Core.HealthNoticeKind.FileQuarantined);
            var lines = new List<string>();
            foreach (var n in notices)
            {
                switch (n.Kind)
                {
                    case Core.HealthNoticeKind.SettingsRestored:            lines.Add(L("S.heal.settingsRestored")); break;
                    case Core.HealthNoticeKind.ServersRestored:             lines.Add(L("S.heal.serversRestored")); break;
                    case Core.HealthNoticeKind.FileQuarantined:             lines.Add(string.Format(L("S.heal.quarantined"), n.Detail)); break;
                }
            }

            HealthInfoBar.Severity = anyCorrupt
                ? Wpf.Ui.Controls.InfoBarSeverity.Warning
                : Wpf.Ui.Controls.InfoBarSeverity.Success;
            HealthInfoBar.Title = L(anyCorrupt ? "S.heal.title.warn" : "S.heal.title.ok");
            HealthInfoBar.Message = string.Join("\n", lines);
            HealthInfoBar.IsOpen = true;
        }

        // Start: zdefiniowane serwery „Połącz na starcie" mają priorytet — łączymy z nimi i pomijamy
        // popup przywracania. Gdy ich brak, wraca stare zachowanie (popup ostatniej sesji).
        private void StartupConnect()
        {
            var ids = _settings.AutoConnectServerIds;
            if (ids != null && ids.Count > 0)
            {
                var toOpen = ids
                    .Select(id => _vm.Servers.FirstOrDefault(v => v.Id == id))
                    .Where(s => s != null).Distinct().ToList();
                if (toOpen.Count > 0)
                {
                    foreach (var s in toOpen) OpenServer(s, autoConnect: true);
                    return;
                }
            }
            PromptRestoreLastSession();
        }

        // Na starcie: zaproponuj otwarcie połączeń, które były aktywne przy ostatnim zamknięciu.
        private void PromptRestoreLastSession()
        {
            if (!_settings.RestorePrompt) return;
            var ids = _settings.LastOpenServerIds;
            if (ids == null || ids.Count == 0) return;

            var servers = new List<ServerInfo>();
            foreach (var id in ids)
            {
                var s = _vm.Servers.FirstOrDefault(v => v.Id == id);
                if (s != null) servers.Add(s);
            }
            if (servers.Count == 0) return;

            var dlg = new SessionRestoreWindow(servers) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            if (dlg.DontAskAgain) { _settings.RestorePrompt = false; SettingsStore.Save(_settings); }
            foreach (var s in dlg.SelectedServers) OpenServer(s, autoConnect: true);
        }

        // Zapisz aktualnie otwarte karty (tylko zapisane serwery — nie Quick Connect) do przywrócenia na starcie.
        // Wołane przy każdym otwarciu/zamknięciu karty, więc lista przetrwa też ubicie procesu, nie tylko czyste zamknięcie.
        internal void PersistOpenSessions()
        {
            _settings.LastOpenServerIds = _sessions
                .Select(s => s.Server.Id)
                .Where(id => _vm.Servers.Any(v => v.Id == id))
                .Distinct().ToList();
            SettingsStore.Save(_settings);
        }

        // ---------- Aktualizacje (logika w Services/UpdateService — PR 1 refaktoru) ----------
        // Tu zostają wyłącznie 1-linijkowe shimy dla handlerów podpiętych w MainWindow.xaml
        // (zero edycji XAML — patrz docs/REFACTOR-MAINWINDOW.md).

        private void CheckUpdatesNow_Click(object sender, RoutedEventArgs e) => _update?.CheckUpdatesNow_Click(sender, e);

        private void Update_Click(object sender, RoutedEventArgs e) => _update?.Update_Click(sender, e);

        private void AboutWhatsNew_Click(object sender, RoutedEventArgs e) => _update?.AboutWhatsNew_Click(sender, e);

        // ---------- Nawigacja (rail) ----------

        internal string _currentView = "Dashboard";

        // ---------- Panel boczny: pełny albo zwinięty do wąskiego paska ----------

        private Core.PanelState _panel = new Core.PanelState(false);

        private bool RemoteScreenActive => _currentView == "Sessions" && _active != null && Core.PanelState.IsRemoteScreen(_active.Server.Protocol);
        // W Ustawieniach panel niesie kategorie, więc nie może być zwinięty.
        internal bool PanelCollapsed => _currentView != "Settings" && _panel.IsCollapsed(RemoteScreenActive, _settings?.PanelAutoCollapse ?? true);

        private string _beforeSettings = "Dashboard";   // dokąd wraca strzałka w Ustawieniach

        private void SettingsBack_Click(object sender, RoutedEventArgs e)
            => ShowView(_beforeSettings == "Sessions" && _active == null ? "Dashboard" : _beforeSettings);

        /// <summary>Jedyne miejsce, które pokazuje i chowa panel (poza wysunięciem w trybie skupienia).</summary>
        internal void ApplyPanelVisibility(bool hidden)
        {
            bool collapsed = PanelCollapsed;
            Rail.Visibility = !hidden && collapsed ? Visibility.Visible : Visibility.Collapsed;
            Sidebar.Visibility = !hidden && !collapsed ? Visibility.Visible : Visibility.Collapsed;
            UpdateTitleBarLayout();
        }

        /// <summary>Wysokość paska tytułu i miejsce, w którym zaczynają się karty: równo z treścią, za panelem.</summary>
        internal void UpdateTitleBarLayout()
        {
            const double iconArea = 50;   // znak aplikacji z marginesami szablonu WPF-UI
            double scale = RootScale.ScaleX;
            bool full = Sidebar.Visibility == Visibility.Visible && !IsFocusPeeking;
            double panel = full ? Sidebar.Width : Rail.Visibility == Visibility.Visible ? Rail.Width : 0;
            TitleSpacer.Width = Math.Max(4, panel * scale - iconArea);
            TitleName.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
            PanelToggleBtn.Visibility = full && _currentView != "Settings" ? Visibility.Visible : Visibility.Collapsed;
            AppTitleBar.Height = Math.Max(Core.TabMetrics.StripMin, _tabs.StripHeight * scale);
            UpdateContentLayer(panel > 0);
        }

        /// <summary>Zaokrąglony róg i linia oddzielają treść od panelu. Pulpit zdalny ma własne okno (HWND), którego nie da się
        /// przyciąć, więc dostaje cały prostokąt; tak samo treść bez panelu obok.</summary>
        private void UpdateContentLayer(bool besidePanel)
        {
            bool rounded = besidePanel && !RemoteScreenActive;
            ContentLayer.CornerRadius = rounded ? new CornerRadius(10, 0, 0, 0) : new CornerRadius(0);
            ContentLayer.BorderThickness = rounded ? new Thickness(1, 1, 0, 0) : new Thickness(0);
            ClipContent();
        }

        // Border zaokrągla tylko swoje tło. Prostokąt wystaje poza prawą i dolną krawędź, więc widać jeden zaokrąglony róg.
        private void ClipContent()
        {
            double r = Math.Max(0, ContentLayer.CornerRadius.TopLeft - 1);
            ContentHost.Clip = r == 0 ? null
                : new RectangleGeometry(new Rect(0, 0, ContentHost.ActualWidth + 2 * r, ContentHost.ActualHeight + 2 * r), r, r);
        }

        private void OpenTitleBarMenu(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            for (var d = e.OriginalSource as DependencyObject; d != null && d != sender; d = VisualTreeHelper.GetParent(d))
                if (d is FrameworkElement { ContextMenu: { } menu } fe)
                {
                    menu.PlacementTarget = fe;
                    menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                    menu.IsOpen = true;
                    return;
                }
        }

        private void SetPanelCollapsed(bool collapsed)
        {
            _panel.Set(collapsed, RemoteScreenActive, _settings.PanelAutoCollapse);
            if (_settings.PanelCollapsed != _panel.UserCollapsed) { _settings.PanelCollapsed = _panel.UserCollapsed; QueueSettingsSave(); }
            UpdateImmersive();
        }

        private void TogglePanel_Click(object sender, RoutedEventArgs e) => SetPanelCollapsed(!PanelCollapsed);

        internal Controllers.PagesController _pages;   // Pulpit i strona serwera

        private void HomeTab_Click(object sender, RoutedEventArgs e) => BuildDashboard();
        private void HomeQuick_Click(object sender, RoutedEventArgs e) => HomeQuick();
        private void HomeQuick_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { HomeQuick(); e.Handled = true; }
        }

        // Nazwa zapisanego serwera otwiera ten serwer; wszystko inne to adres do szybkiego połączenia.
        private void HomeQuick()
        {
            string text = HomeQuickBox.Text.Trim();
            if (text.Length == 0) return;
            HomeQuickBox.Text = "";
            var saved = _vm.Servers.FirstOrDefault(s => s.Protocol != RemoteProtocol.Rest && string.Equals(s.Name, text, StringComparison.CurrentCultureIgnoreCase));
            if (saved != null) LaunchServer(saved, true); else QuickConnectFromText(text);
        }

        // Pole szukania jest w panelu tylko wtedy, gdy panel pokazuje listę serwerów.
        private void FocusServerSearch()
        {
            if (_currentView == "Rest" || _currentView == "Settings") ShowView(_active != null ? "Sessions" : "Dashboard");
            if (PanelCollapsed) SetPanelCollapsed(false);
            SearchBox.Focus();
        }

        private void Filter_Click(object sender, RoutedEventArgs e) => FilterPopup.IsOpen = true;

        internal bool IsAutoConnect(ServerInfo s) => _settings.AutoConnectServerIds?.Contains(s.Id) == true;

        internal void SetAutoConnect(ServerInfo s, bool on)
        {
            var ids = _settings.AutoConnectServerIds ??= new List<string>();
            ids.Remove(s.Id);
            if (on) ids.Add(s.Id);
            QueueSettingsSave();
        }

        private void PanelMore_Click(object sender, RoutedEventArgs e)
        {
            var menu = ((Button)sender).ContextMenu;
            menu.PlacementTarget = (Button)sender;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            menu.IsOpen = true;
        }


        private void Nav_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button b) || !(b.Tag is string v)) return;
            if (v == _currentView) { if (PanelCollapsed) SetPanelCollapsed(false); }   // ta sama ikona w wąskim pasku → rozwiń panel
            else ShowView(v);
        }

        // „Rest" to PEŁNOPRAWNY widok (jak Pulpit/Ostatnie/Ustawienia), a nie osobna flaga obok _currentView —
        // dlatego stan nie może się rozjechać (dawniej _restMode zostawał włączony po przejściu na inny widok,
        // a klik „Połączenia" cicho wracał do listy serwerów). Treść REST to karty-konsole w kontenerze sesji,
        // więc widok „Rest" pokazuje ten sam SessionsView co „Połączenia" — różni je wyłącznie sidebar.
        internal void ShowView(string view)
        {
            bool wasRest = _currentView == "Rest";
            if (view == "Settings" && _currentView != "Settings") _beforeSettings = _currentView;
            _currentView = view;
            bool rest = view == "Rest";
            _restMode = rest;

            // REST i „Połączenia" dzielą kontener sesji (konsole = karty sesji); reszta widoków ma własne panele.
            SessionsView.Visibility = (view == "Sessions" || rest) ? Visibility.Visible : Visibility.Collapsed;
            DashboardView.Visibility = view == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
            ServerView.Visibility = view == "Server" ? Visibility.Visible : Visibility.Collapsed;
            SettingsView.Visibility = view == "Settings" ? Visibility.Visible : Visibility.Collapsed;

            // Panel ma trzy treści: serwery, kolekcje REST i kategorie ustawień. Lista serwerów jest trwała między widokami.
            bool settings = view == "Settings", servers = !rest && !settings;
            Visibility On(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
            PanelNav.Visibility = PanelFooter.Visibility = On(!settings);
            SettingsModule.Visibility = On(settings);
            RestModule.Visibility = On(rest);
            if (servers != (ServerListHost.Visibility == Visibility.Visible))
            {
                SearchRow.Visibility = ServerListHost.Visibility = On(servers);
                TreeEmptyHint.Visibility = Visibility.Collapsed;
                if (servers) RenderTree(SearchBox.Text);
            }
            if (rest && !wasRest) BuildRestModule();

            SetNav(NavDashboard, IcoDashboard, view == "Dashboard");
            SetNav(NavRest, IcoRest, rest);
            SetNav(NavSettings, IcoSettings, view == "Settings");
            SetNav(PanelDashboard, PanelIcoDashboard, view == "Dashboard");
            SetNav(PanelRest, PanelIcoRest, rest);
            SetNav(PanelSettings, PanelIcoSettings, view == "Settings");

            if (view == "Dashboard") BuildDashboard();
            else if (view == "Server") _pages.BuildServer();
            else if (view == "Settings") { LoadSettingsForm(); SettingsSearch.Text = ""; }   // wejście = wyczyść filtr (pokaż wszystkie karty)

            FadeInView(view);
            RefreshTabStyles();   // poza widokiem sesji żadna karta nie jest „tą na ekranie"
            UpdateImmersive();
        }

        // Krótkie wejście widoku (opacity 0→1). Tylko dla widoków CZYSTO WPF-owych: „Sesje"/„REST" trzymają
        // kontrolki z własnym HWND (RDP przez WindowsFormsHost, terminal przez WebView2), a animowanie
        // przezroczystości kontenera z takim dzieckiem daje artefakty airspace — tam zostaje twarde przełączenie.
        private void FadeInView(string view)
        {
            UIElement target = view == "Dashboard" ? (UIElement)DashboardView
                             : view == "Server" ? ServerView
                             : view == "Settings" ? SettingsView : null;
            if (target == null) return;

            target.BeginAnimation(OpacityProperty, null);   // ubij poprzednią, gdy ktoś klika szybko
            target.Opacity = 0;
            // 180 ms = MotionBase ze skali ruchu w Themes/Metrics.xaml (pojawienie się elementu).
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        private void Window_StateChanged(object sender, System.EventArgs e)
        {
            // Powrót do okna (un-maximize) kasuje ręczny override — następna maksymalizacja wg ustawienia.
            if (WindowState == WindowState.Normal) _fs.OnWindowRestored();
            // Minimalizacja do zasobnika (opcjonalna): chowamy okno; powrót przez ikonę/skrót.
            if (WindowState == WindowState.Minimized && _settings != null
                && _settings.MinimizeToTray && !_isFullscreen)
            {
                Hide();
                return;
            }
            UpdateImmersive();
        }

        // ---------- Zasobnik + globalny skrót ----------

        private System.Windows.Forms.NotifyIcon _tray;

        private void InitTray()
        {
            _tray = new System.Windows.Forms.NotifyIcon { Text = "Waypoint", Visible = true };
            using (var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream)
                _tray.Icon = new System.Drawing.Icon(s);
            _tray.MouseClick += (o, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left) RestoreFromTray();
            };
            BuildTrayMenu();
        }

        // Osobno, bo etykiety zależą od języka — przebudowywane też po zmianie ustawień.
        private void BuildTrayMenu()
        {
            if (_tray == null) return;
            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add(L("S.tray.show"), null, (o, e) => RestoreFromTray());
            menu.Items.Add(L("S.quickConnect"), null, (o, e) => { RestoreFromTray(); QuickConnect_Click(this, null); });
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(L("S.tray.exit"), null, (o, e) => Close());
            _tray.ContextMenuStrip = menu;
        }

        internal void RestoreFromTray()   // internal: woła też App (druga instancja przez nazwany potok)
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        private const int WM_HOTKEY = 0x0312;
        private const int WM_NCACTIVATE = 0x0086;   // krawędź (non-client) jest przemalowywana przy (de)aktywacji
        private const int HotkeyId = 0x5751;   // 'WQ'
        private const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002;

        // Globalny skrót Ctrl+Alt+Q → Szybkie połączenie (opt-in; rejestracja może się nie udać,
        // gdy inny program zajął kombinację — wtedy po prostu nie działa, bez błędu).
        private void ApplyHotkey()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            UnregisterHotKey(hwnd, HotkeyId);
            if (_settings.QuickConnectHotkey)
                RegisterHotKey(hwnd, HotkeyId, MOD_CONTROL | MOD_ALT, (uint)'Q');
        }

        // Hook WndProc + obwódkę zakładamy tu (hwnd już istnieje, okno JESZCZE niepokazane), a nie w Loaded —
        // dzięki temu wybrana obwódka („brak"/kolor) obowiązuje od PIERWSZEJ klatki i nie widać błysku akcentu
        // (kobalt), którym WPF-UI/DWM maluje krawędź, zanim Loaded zdążyłby ją nadpisać.
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndHook);
            WindowBorder.Apply(this);
        }

        private IntPtr WndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                RestoreFromTray();
                QuickConnect_Click(this, null);
                handled = true;
            }
            else if (msg == WM_NCACTIVATE)
            {
                // Windows/WPF-UI przemalowują krawędź okna przy (de)aktywacji — od razu przywróć wybraną obwódkę.
                WindowBorder.Apply(this);
            }
            return IntPtr.Zero;
        }

        // Czy tryb skupienia jest aktywny: zmaksymalizowane okno + aktywna sesja w widoku Połączenia.
        internal bool IsImmersive()
        {
            return _settings != null && !_isFullscreen
                   && (_fs.FocusOverride ?? _settings.ImmersiveOnMaximize)
                   && WindowState == WindowState.Maximized
                   && _active != null
                   && SessionsView.Visibility == Visibility.Visible;
        }

        /// <summary>Czy panel boczny jest chwilowo wysunięty (peek) — dla sondy diagnostycznej.</summary>
        internal bool IsFocusPeeking => _fs != null && _fs.Peeking;

        // Tryb skupienia: po zmaksymalizowaniu chowa panel boczny i zostaje sam pasek tytułu z kartami
        // + pulpit. Przywrócenie okna (un-maximize) = pełny UI. W pełnym ekranie nie działa.
        // UWAGA: widocznością SessionToolbar rządzi WYŁĄCZNIE UpdateToolbarMode (stan pusty +
        // skupienie) — tu jej nie dotykamy, żeby nie wskrzeszać paska bez aktywnej sesji.
        internal void UpdateImmersive()
        {
            if (_settings == null || _isFullscreen) return;

            // Minimalizacja NIE JEST zmianą układu. IsImmersive() wymaga WindowState == Maximized, więc
            // przy zminimalizowanym oknie zwraca false — przeliczenie pokazałoby wtedy panel boczny, czyli ZWĘZIŁO panel sesji. Przy sesji RDP to realna zmiana rozmiaru
            // kontrolki, więc leci renegocjacja rozdzielczości do serwera; po przywróceniu okna wszystko
            // wraca i leci druga. Efekt: każdy cykl minimalizuj/przywróć przemalowuje sesję dwa razy,
            // a układ i tak kończy identyczny jak przed minimalizacją. Ten sam warunek stoi już przy
            // pollingu peeku i paska pełnoekranowego (FullscreenController, SessionWindow).
            if (WindowState == WindowState.Minimized) return;
            bool immersive = IsImmersive();
            if (!immersive) _fs.HideFocusPeek();   // wyjście ze skupienia: zwiń peek (przenosi Rail/Sidebar z powrotem)
            // Panel boczny ukryty w skupieniu — chyba że chwilowo wysunięty (wtedy żyje w FocusPeekPopup, nie tu).
            if (!_fs.Peeking)
            {
                ApplyPanelVisibility(hidden: immersive);
            }
            // Styl blokowy ma w skupieniu niższy pasek. Aktualizacja w miejscu, bez odbudowy kart.
            _tabs.ApplyTabStripStyle();
            _fs.SetPeekPolling(immersive);   // wł/wył polling krawędzi peeku wg trybu skupienia
            UpdateToolbarMode();
            // Po kliknięciu trybu skupienia mysz stoi nad przyciskiem i podświetlenie musi się od razu odmalować.
            _fs.StartTabStripRepaintPulse();

            // Akcje sesji pojawiają się i znikają pod nieruchomym kursorem, a WPF nie powtarza wtedy hit-testu.
            // Priorytet Loaded: po przeliczeniu układu.
            Dispatcher.BeginInvoke(new Action(() => Mouse.Synchronize()), DispatcherPriority.Loaded);
        }

        // Przyciski systemowe paska tytułu WPF-UI. Szablon realizuje się raz, więc trzymamy je w cache;
        // pusta tablica oznacza „szablon jeszcze nierozwinięty" i próbujemy ponownie przy kolejnym wywołaniu.
        private Wpf.Ui.Controls.TitleBarButton[] _titleBarButtons;

        /// <summary>
        /// Wł/wył udział paska tytułu w hit-teście okna; wyłączany na czas pełnego ekranu. WPF-UI sprawdza tylko
        /// RenderSize i IsHitTestVisible, a zwinięty element zachowuje ostatni RenderSize. Ukryty pasek dalej
        /// zgłaszałby więc przyciski systemowe i uchwyt okna na górze ekranu, a treść pod spodem nie dostawałaby myszy.
        /// </summary>
        internal void SetTitleBarChromeHitTest(bool enabled)
        {
            AppTitleBar.IsHitTestVisible = enabled;
            if (_titleBarButtons == null || _titleBarButtons.Length == 0)
            {
                AppTitleBar.ApplyTemplate();
                _titleBarButtons = Descendants<Wpf.Ui.Controls.TitleBarButton>(AppTitleBar).ToArray();
            }
            foreach (var b in _titleBarButtons) b.IsHitTestVisible = enabled;
        }

        private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                if (c is T t) yield return t;
                foreach (var d in Descendants<T>(c)) yield return d;
            }
        }

        // Przełącznik trybu skupienia (przycisk na pasku) — logika w FullscreenController (PR 5).
        private void ToggleFocus_Click(object sender, RoutedEventArgs e) => _fs.ToggleFocus();


        private void SetNav(Button b, Wpf.Ui.Controls.SymbolIcon ico, bool active)
        {
            b.Background = active ? Res("AccentSoft") : Brushes.Transparent;
            ico.Foreground = active ? Res("Accent") : Res("TextTer");

            // Pigułka akcentu przy krawędzi raila (szablon RailBtn). Sam odcień tła bywał ledwo czytelny,
            // zwłaszcza na jasnym motywie. Tag przycisku niesie nazwę widoku (Nav_Click), więc stanu nie da
            // się przekazać triggerem — sięgamy do części szablonu. ApplyTemplate, bo pierwsze wywołanie
            // przychodzi ze startu okna, zanim szablon zdąży się rozwinąć.
            b.ApplyTemplate();
            if (b.Template?.FindName("ActivePill", b) is FrameworkElement pill)
                pill.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---------- Moduł REST (rail „REST" przełącza sidebar na kolekcje; Compass §4.4) ----------

        internal bool _restMode;

        // REST to PEŁNOPRAWNY, oddzielny widok: klik wchodzi w moduł (sidebar = kolekcje, treść = karty-konsole);
        // ponowny klik w wąskim pasku rozwija panel (konwencja pozostałych ikon). Wyjście = dowolna inna
        // ikona raila (zwykłe przełączenie widoku przez ShowView — bez cichego powrotu do listy serwerów).
        private void NavRest_Click(object sender, RoutedEventArgs e)
        {
            // Drugi klik wraca do listy serwerów, a w wąskim pasku najpierw rozwija panel.
            if (_currentView == "Rest") { if (PanelCollapsed) SetPanelCollapsed(false); else ShowView(_active != null ? "Sessions" : "Dashboard"); }
            else ShowView("Rest");
        }

        // Rozwinięte węzły modułu (Id wpisu-kolekcji / Id folderu). Sesyjne; domyślnie wszystko ZWINIĘTE —
        // przy wielu kolekcjach z dziesiątkami żądań lista pozostaje kompaktowa (feedback użytkownika).
        private readonly HashSet<string> _restExpanded = new HashSet<string>();
        private string _restSearch = "";   // filtr „Szukaj żądania…" w sidebarze modułu REST

        private void ToggleRestNode(string id)
        {
            if (!_restExpanded.Remove(id)) _restExpanded.Add(id);
            BuildRestModule();
        }

        private void RestSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            _restSearch = RestSearchBox.Text ?? "";
            if (_restMode) BuildRestModule();
        }

        // ---------- Środowisko modułu REST (globalne, chip w sidebarze — jak w Postmanie) ----------

        private void RefreshRestEnvChip()
        {
            if (RestEnvChipText == null) return;
            var active = EnvironmentStore.Load().FirstOrDefault(x => x.Id == EnvironmentStore.GetActiveId());
            RestEnvChipText.Text = L("S.rest.env.label") + ": " + (active?.Name ?? L("S.rest.env.none"));
        }

        // Klik chipa środowiska: menu wyboru aktywnego środowiska (globalne) + „Zarządzaj środowiskami".
        private void RestEnvChip_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var menu = new ContextMenu();
            string activeId = EnvironmentStore.GetActiveId();
            var none = new MenuItem { Header = L("S.rest.env.none"), IsCheckable = true, IsChecked = string.IsNullOrEmpty(activeId) };
            none.Click += (s, a) => SetActiveEnv("");
            menu.Items.Add(none);
            foreach (var env in EnvironmentStore.Load())
            {
                string id = env.Id;
                var mi = new MenuItem { Header = env.Name, IsCheckable = true, IsChecked = id == activeId };
                mi.Click += (s, a) => SetActiveEnv(id);
                menu.Items.Add(mi);
            }
            menu.Items.Add(new Separator());
            var manage = new MenuItem { Header = L("S.rest.env.manage") };
            manage.Click += (s, a) => { new RestEnvWindow { Owner = this }.ShowDialog(); RefreshOpenRestConsoles(); RefreshRestEnvChip(); };
            menu.Items.Add(manage);
            menu.PlacementTarget = RestEnvChip;
            menu.IsOpen = true;
        }

        private void SetActiveEnv(string id)
        {
            EnvironmentStore.SetActiveId(id);
            RefreshOpenRestConsoles();
            RefreshRestEnvChip();
        }

        // Środowisko jest globalne — po zmianie każda otwarta konsola przelicza kolory {{zmiennych}}.
        private void RefreshOpenRestConsoles()
        {
            foreach (var s in _sessions) s.Rest?.RefreshActiveEnv();
        }

        // Każdy wpis REST = kolekcja → foldery → żądania (dane z RestStore.For per serwer).
        // Klik kolekcji/folderu = zwiń/rozwiń; klik żądania = otwórz. To JEDYNE drzewo kolekcji
        // (konsola nie ma już swojego panelu) — więc PPM obsługuje pełną strukturę: na kolekcji
        // wariant REST z BuildServerContextMenu (+ nowe żądanie/folder), na folderze i żądaniu
        // menu z BuildRestFolderMenu/BuildRestReqMenu (nowe/zmień nazwę/usuń).
        internal void BuildRestModule()
        {
            RefreshRestEnvChip();
            RestModuleTree.Children.Clear();
            var rest = _vm.Servers.Where(s => s.Protocol == RemoteProtocol.Rest)
                                  .OrderByDescending(s => s.Pinned)   // przypięte kolekcje na górze
                                  .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
            string q = (_restSearch ?? "").Trim();
            bool searching = q.Length > 0;
            int total = 0;
            foreach (var srv in rest)
            {
                var s = srv;
                var coll = RestStore.For(srv.Id);
                total += coll.Requests.Count;

                if (searching)
                {
                    // Tryb szukania: płaska lista pasujących żądań pod nagłówkiem kolekcji (jak w Postmanie).
                    var hits = coll.Requests
                        .Where(r => (r.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    if (hits.Count == 0) continue;
                    RestModuleTree.Children.Add(RestModuleRow(RestCollHeaderContent(s, true), 0, null));   // nagłówek bez zwijania
                    foreach (var r in hits)
                    {
                        var rr = r;
                        var reqRow = RestModuleRow(RestReqContent(rr), 1, () => OpenRestRequest(s, rr.Id));
                        reqRow.ContextMenu = BuildRestReqMenu(s, rr);
                        RestModuleTree.Children.Add(reqRow);
                    }
                    continue;
                }

                bool open = _restExpanded.Contains(s.Id);
                var row = RestModuleRow(RestCollHeaderContent(s, open), 0, () => ToggleRestNode(s.Id));
                row.ContextMenu = BuildServerContextMenu(s);
                RestModuleTree.Children.Add(row);
                if (open)
                {
                    foreach (var f in coll.Folders.Where(x => string.IsNullOrEmpty(x.ParentId)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                        AddRestFolder(s, coll, f, 1, new HashSet<string>());
                    foreach (var r in coll.Requests.Where(x => string.IsNullOrEmpty(x.FolderId)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var rr = r;
                        var reqRow = RestModuleRow(RestReqContent(rr), 1, () => OpenRestRequest(s, rr.Id));
                        reqRow.ContextMenu = BuildRestReqMenu(s, rr);
                        RestModuleTree.Children.Add(reqRow);
                    }
                }
            }
            RestModuleCount.Text = total.ToString();
            if (rest.Count == 0)
                RestModuleTree.Children.Add(new TextBlock { Text = L("S.rest.module.empty"), Foreground = Res("TextTer"),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 12, 10, 0) });
            else if (searching && RestModuleTree.Children.Count == 0)
                RestModuleTree.Children.Add(new TextBlock { Text = string.Format(L("S.tree.noresults"), q), Foreground = Res("TextTer"),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 12, 10, 0) });
        }

        private void AddRestFolder(ServerInfo srv, RestCollection coll, RestFolder f, int depth, HashSet<string> seen)
        {
            if (depth > 8 || !seen.Add(f.Id)) return;   // broń przed cyklem ParentId (A9)
            bool open = _restExpanded.Contains(f.Id);
            var frow = RestModuleRow(RestFolderContent(f.Name, open), depth, () => ToggleRestNode(f.Id));
            frow.ContextMenu = BuildRestFolderMenu(srv, f);
            RestModuleTree.Children.Add(frow);
            if (!open) return;
            foreach (var sub in coll.Folders.Where(x => x.ParentId == f.Id).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                AddRestFolder(srv, coll, sub, depth + 1, seen);
            foreach (var r in coll.Requests.Where(x => x.FolderId == f.Id).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var rr = r;
                var reqRow = RestModuleRow(RestReqContent(rr), depth + 1, () => OpenRestRequest(srv, rr.Id));
                reqRow.ContextMenu = BuildRestReqMenu(srv, rr);
                RestModuleTree.Children.Add(reqRow);
            }
        }

        // ---------- Menu kontekstowe modułu REST (struktura kolekcji edytowana wyłącznie tutaj) ----------
        // Operacje idą przez otwartą konsolę wpisu (EnsureRestConsole): jej kopia kolekcji to jedyne
        // źródło prawdy, a każdą utrwaloną zmianę zgłasza CollectionChanged → przebudowa modułu.

        private ContextMenu BuildRestFolderMenu(ServerInfo srv, RestFolder f)
        {
            var menu = new ContextMenu();
            var newReq = new MenuItem { Header = L("S.rest.newreq") };
            newReq.Click += (s, e) => AddRestRequestCmd(srv, f.Id);
            var newFolder = new MenuItem { Header = L("S.rest.newfolder") };
            newFolder.Click += (s, e) => AddRestFolderCmd(srv, f.Id);
            var rename = new MenuItem { Header = L("S.rest.rename") };
            rename.Click += (s, e) => RenameRestNodeCmd(f.Name, name => EnsureRestConsole(srv)?.RenameFolder(f.Id, name));
            var del = new MenuItem { Header = L("S.rest.delete") };
            del.Click += (s, e) => DeleteRestNodeCmd(f.Name, () => EnsureRestConsole(srv)?.DeleteFolderById(f.Id));
            menu.Items.Add(newReq);
            menu.Items.Add(newFolder);
            menu.Items.Add(new Separator());
            menu.Items.Add(rename);
            menu.Items.Add(new Separator());
            menu.Items.Add(del);
            return menu;
        }

        private ContextMenu BuildRestReqMenu(ServerInfo srv, RestRequest r)
        {
            var menu = new ContextMenu();
            var open = new MenuItem { Header = L("S.rest.openreq") };
            open.Click += (s, e) => OpenRestRequest(srv, r.Id);
            var rename = new MenuItem { Header = L("S.rest.rename") };
            rename.Click += (s, e) => RenameRestNodeCmd(r.Name, name => EnsureRestConsole(srv)?.RenameRequest(r.Id, name));
            var del = new MenuItem { Header = L("S.rest.delete") };
            del.Click += (s, e) => DeleteRestNodeCmd(r.Name, () => EnsureRestConsole(srv)?.DeleteRequestById(r.Id));
            menu.Items.Add(open);
            menu.Items.Add(new Separator());
            menu.Items.Add(rename);
            menu.Items.Add(new Separator());
            menu.Items.Add(del);
            return menu;
        }

        // Rozwija węzły, w których pojawi się nowy element (rodzice są już rozwinięci — menu było na widocznym wierszu).
        internal void AddRestRequestCmd(ServerInfo srv, string folderId)
        {
            _restExpanded.Add(srv.Id);
            if (!string.IsNullOrEmpty(folderId)) _restExpanded.Add(folderId);
            EnsureRestConsole(srv)?.NewRequest(folderId);
        }

        internal void AddRestFolderCmd(ServerInfo srv, string parentId)
        {
            var dlg = new InputDialog(L("S.rest.newfolder"), L("S.rest.newfolder.label"), "") { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Value.Trim().Length == 0) return;
            _restExpanded.Add(srv.Id);
            if (!string.IsNullOrEmpty(parentId)) _restExpanded.Add(parentId);
            EnsureRestConsole(srv)?.NewFolder(parentId, dlg.Value.Trim());
        }

        private void RenameRestNodeCmd(string current, Action<string> apply)
        {
            var dlg = new InputDialog(L("S.rest.rename"), L("S.rest.rename.label"), current) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Value.Trim().Length == 0) return;
            apply(dlg.Value.Trim());
        }

        private void DeleteRestNodeCmd(string name, Action apply)
        {
            if (!AppMessage.Ask(L("S.rest.delete.note"), string.Format(L("S.rest.delete.confirm"), name), L("S.rest.delete"), danger: true)) return;
            apply();
        }

        // Wiersz modułu: wcięcie wg głębokości, hover, opcjonalny klik (folder = bez klika).
        private FrameworkElement RestModuleRow(FrameworkElement content, int depth, Action onClick)
        {
            var bd = new Border
            {
                Padding = new Thickness(8 + depth * 14, 5, 8, 5),
                CornerRadius = Radii.Sm,
                Background = Brushes.Transparent,
                Cursor = onClick != null ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
                Child = content
            };
            if (onClick != null)
            {
                bd.MouseEnter += (s, e) => bd.Background = Res("Panel");
                bd.MouseLeave += (s, e) => bd.Background = Brushes.Transparent;
                bd.MouseLeftButtonUp += (s, e) => onClick();
            }
            return bd;
        }

        private FrameworkElement RestChevron(bool open) => new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = open ? Wpf.Ui.Controls.SymbolRegular.ChevronDown16 : Wpf.Ui.Controls.SymbolRegular.ChevronRight16,
            FontSize = (double)TryFindResource("IconXs"), Foreground = Res("TextTer"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
        };

        private FrameworkElement RestCollHeaderContent(ServerInfo srv, bool open)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(RestChevron(open));
            sp.Children.Add(new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.Folder24, FontSize = (double)TryFindResource("IconSm"), Foreground = Res("Accent"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            sp.Children.Add(new TextBlock { Text = srv.Name, Foreground = Res("TextPrim"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            if (srv.Pinned)
                sp.Children.Add(new TextBlock { Text = "★", Foreground = Res("Idle"), FontSize = (double)TryFindResource("FontCaption"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
            return sp;
        }

        private FrameworkElement RestFolderContent(string name, bool open)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(RestChevron(open));
            sp.Children.Add(new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.Folder24, FontSize = (double)TryFindResource("IconXs"), Foreground = Res("TextTer"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            sp.Children.Add(new TextBlock { Text = name, Foreground = Res("TextTer"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            return sp;
        }

        private FrameworkElement RestReqContent(RestRequest r)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            string method = (r.Method ?? "GET").ToUpperInvariant();
            sp.Children.Add(new Border
            {
                Background = RestConsole.MethodBadgeBg(method), CornerRadius = Radii.Xs,
                Padding = new Thickness(5, 1, 5, 1), MinWidth = 38, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock { Text = method, Foreground = RestConsole.MethodBrush(method), FontFamily = (FontFamily)TryFindResource("Mono"), FontWeight = FontWeights.Bold, FontSize = (double)TryFindResource("FontCaption"), TextAlignment = TextAlignment.Center }
            });
            sp.Children.Add(new TextBlock { Text = r.Name, Foreground = Res("TextSec"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            return sp;
        }

        // Otwiera (lub uaktywnia) konsolę REST danego wpisu i zaznacza żądanie po Id.
        private void OpenRestRequest(ServerInfo srv, string reqId)
            => EnsureRestConsole(srv)?.SelectRequestById(reqId);

        // Otwiera (lub uaktywnia) sesję-konsolę wpisu REST i ją zwraca — wspólna brama dla nawigacji
        // i operacji na strukturze z modułu (mutuje zawsze konsola, nigdy moduł bezpośrednio).
        private RestConsole EnsureRestConsole(ServerInfo srv)
        {
            LaunchServer(srv, autoConnect: true);
            return _sessions.Find(x => x.Server == srv)?.Rest;
        }

        // „+" w nagłówku modułu: nowa kolekcja REST (wpisy REST nie żyją na liście serwerów,
        // więc moduł potrzebuje własnego wejścia do tworzenia).
        private void AddRestCollection_Click(object sender, RoutedEventArgs e)
        {
            var server = new ServerInfo { Group = "HTTP", Status = ServerStatus.Offline, Protocol = RemoteProtocol.Rest };
            var dlg = new ServerEditWindow(server, "", _credProfiles, _vm.Servers) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            _vm.Add(server);
            PersistServers();
            SaveCredential(server, dlg.EnteredPassword);
            BuildRestModule();
        }

        private PasswordGeneratorWindow _genWindow;

        // Generator haseł/tokenów/GUID — niemodalny, jedno okno (drugie kliknięcie aktywuje istniejące).
        private void OpenPasswordGen_Click(object sender, RoutedEventArgs e)
        {
            if (_genWindow == null)
            {
                _genWindow = new PasswordGeneratorWindow { Owner = this };
                _genWindow.Closed += (s, a) => _genWindow = null;
                _genWindow.Show();
            }
            else
            {
                if (_genWindow.WindowState == WindowState.Minimized) _genWindow.WindowState = WindowState.Normal;
                _genWindow.Activate();
            }
        }

        // Karta aktualizacji + historia zmian w „O aplikacji" — logika w Services/UpdateService (PR 1 refaktoru);
        // tu zostają tylko linki repo/licencja/zgłoszenia i wspólny OpenUrl.
        private static readonly string RepoUrl = "https://github.com/FilipB97/Waypoint";
        private void AboutRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(RepoUrl);
        private void AboutLicense_Click(object sender, RoutedEventArgs e) => OpenUrl(RepoUrl + "/blob/master/LICENSE");
        private void AboutReportIssue_Click(object sender, RoutedEventArgs e) => OpenUrl(RepoUrl + "/issues/new");

        // internal: używany też przez Services/UpdateService („Co nowego" bez sieci → strona wydań).
        internal static void OpenUrl(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* brak przeglądarki — ignoruj */ }
        }

        // ---------- Zoom interfejsu (Ctrl + kółko / Ctrl +/- / Ctrl 0) ----------

        // Skala UI (zoom): powiększa/pomniejsza CHROME Waypointa. Widok sesji jest kontr-skalowany
        // (SessionScale = 1/scale), żeby RDP/terminal/VNC renderowały się 1:1 niezależnie od zoomu — inaczej
        // przy <100% rozdzielczość liczona z ActualWidth hosta wychodziła za duża i obraz nie mieścił się w oknie.
        private void ApplyUiScale(double scale)
        {
            scale = Math.Clamp(scale, 0.7, 1.8);
            RootScale.ScaleX = RootScale.ScaleY = scale;
            SessionScale.ScaleX = SessionScale.ScaleY = 1.0 / scale;
            UpdateTitleBarLayout();
        }

        private void ZoomTo(double scale)
        {
            scale = Math.Round(Math.Clamp(scale, 0.7, 1.8), 2);
            _settings.UiScale = scale;
            ApplyUiScale(scale);
            if (SettingsView.Visibility == Visibility.Visible)
                SetUiScale.Text = ((int)Math.Round(scale * 100)).ToString();
            QueueSettingsSave();   // kółko myszy potrafi sypnąć dziesiątkami zdarzeń — nie pisz pliku co tick
        }

        private DispatcherTimer _settingsSaveTimer;

        internal void QueueSettingsSave()
        {
            if (_settingsSaveTimer == null)
            {
                _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
                _settingsSaveTimer.Tick += (s, e) => { _settingsSaveTimer.Stop(); SettingsStore.Save(_settings); };
            }
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
        }

        // Próbnik akcentu (Compass §4.7): „Domyślny" (per motyw) + kilka gotowych kolorów. Klik = zastosuj
        // od razu (podgląd na żywo) i zapisz (debounce). Wybór nadpisuje rodzinę Accent* w ThemeManager.
        private static readonly (string key, string hex)[] AccentOptions = new[]
        {
            ("S.accent.default", ""),
            // Był tu „Fiolet" #7C6CFB — po zmianie akcentu na #6C6DFF dzieliło je ΔE 4.1, więc próbka
            // nie robiła NIC widocznego: użytkownik klikał inny kolor i dostawał ten sam. Kobalt to
            // dawny akcent Waypointa, oddany jako świadomy wybór, i jedyny odcień w zestawie
            // (zieleń / bursztyn / róż) oddalony od domyślnego o więcej niż ΔE 20.
            ("S.accent.cobalt",  "#2F6BE0"),
            ("S.accent.green",   "#22B07D"),
            ("S.accent.amber",   "#E0872E"),
            ("S.accent.rose",    "#E8556B"),
        };

        private void BuildAccentSwatches()
        {
            AccentSwatches.Children.Clear();
            string cur = _settings.AccentColor ?? "";
            foreach (var (key, hex) in AccentOptions)
            {
                bool selected = string.Equals(cur, hex, StringComparison.OrdinalIgnoreCase);
                // „Domyślny" pokazuje akcent, jaki faktycznie obowiązuje bez własnego koloru — czyli akcent
                // aktywnego presetu (§4.9), a nie tylko domyślny motywu.
                var color = hex.Length == 0
                    ? DefaultAccentColor()
                    : (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
                var dot = new Button
                {
                    Style = (Style)FindResource("PanelIconBtn"), Margin = new Thickness(2, 0, 0, 0), ToolTip = L(key),
                    Content = new Border
                    {
                        Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Padding = new Thickness(2), BorderThickness = new Thickness(2),
                        BorderBrush = selected ? Res("Accent") : Brushes.Transparent, Child = new Ellipse { Fill = new SolidColorBrush(color) }
                    }
                };
                System.Windows.Automation.AutomationProperties.SetName(dot, L(key));
                string h = hex;
                dot.Click += (s, e) =>
                {
                    _settings.AccentColor = h;
                    ThemeManager.Apply(_settings.Theme, h, _settings.ThemeVariantDark, _settings.ThemeVariantLight);   // podgląd na żywo (akcent na wierzchu presetu)
                    RefreshThemedViews();
                    QueueSettingsSave();
                    BuildAccentSwatches();                    // odśwież zaznaczenie (obwódka)
                };
                AccentSwatches.Children.Add(dot);
            }
        }

        // Akcent obowiązujący przy „Domyślnym" wyborze — czyli ten, który zobaczysz po wyczyszczeniu
        // własnego koloru. Źródłem jest ŻYWY zasób „Accent”: to on faktycznie maluje interfejs, więc próbka
        // nie może go zgadywać z drugiego miejsca.
        //
        // Stały tu wpisane #2657D6 / #4C86FF — akcenty SPRZED rebrandingu. I nie był to martwy kod:
        // ThemePresets.Find zwraca null dla presetu domyślnego („Waypoint”/pusty), czyli w zwykłym
        // przypadku, więc próbka „Domyślny” w Ustawieniach pokazywała stary kobalt obok interfejsu
        // pomalowanego na nowe indygo. Fallback zostaje wyłącznie na wypadek braku zasobu (projektant,
        // testy) i trzyma te same wartości co Palette.*.
        private System.Windows.Media.Color DefaultAccentColor()
        {
            bool light = ThemeManager.IsLight;
            var p = ThemePresets.Find(light ? _settings.ThemeVariantLight : _settings.ThemeVariantDark, light);
            if (p != null) return p.Accent;
            if (TryFindResource("Accent") is SolidColorBrush b) return b.Color;
            return light ? System.Windows.Media.Color.FromRgb(0x5B, 0x4B, 0xD6)
                         : System.Windows.Media.Color.FromRgb(0x6C, 0x6D, 0xFF);
        }

        // Siatka presetów motywu (Compass §4.9) — karty z podglądem palety, dla bieżącego trybu (ciemny/jasny).
        // Klik = ustaw preset dla tego trybu, zastosuj na żywo, zapisz (debounce).
        private void BuildThemePresets()
        {
            ThemePresetGrid.Children.Clear();
            bool light = ThemeManager.IsLight;
            string cur = light ? _settings.ThemeVariantLight : _settings.ThemeVariantDark;
            foreach (var p in ThemePresets.For(light))
            {
                bool selected = string.Equals(cur, p.Id, StringComparison.OrdinalIgnoreCase);

                // Miniatura: tło palety, na nim powierzchnia i akcent.
                var sample = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                sample.Children.Add(new Border { Width = 32, Height = 14, CornerRadius = Radii.Xs, Background = new SolidColorBrush(p.Panel), BorderBrush = Res("Border"), BorderThickness = new Thickness(1) });
                sample.Children.Add(new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(p.Accent), Margin = new Thickness(6, 0, 0, 0) });
                var sp = new StackPanel();
                sp.Children.Add(new Border { Height = 38, CornerRadius = Radii.Xs, Background = new SolidColorBrush(p.Canvas), BorderBrush = Res("Border"), BorderThickness = new Thickness(1), Child = sample });
                sp.Children.Add(new TextBlock
                {
                    Text = p.Name.Replace(" Dark", "").Replace(" Light", ""), Foreground = Res(selected ? "TextPrim" : "TextSec"), FontSize = (double)TryFindResource("FontSmall"),
                    FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal, HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 5, 0, 1)
                });
                var card = new Button
                {
                    Style = (Style)FindResource("PanelBtn"), Height = double.NaN, Padding = new Thickness(0), Margin = new Thickness(2), ToolTip = p.Name,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new Border { Padding = new Thickness(4), CornerRadius = Radii.Sm, BorderThickness = new Thickness(2), BorderBrush = selected ? Res("Accent") : Brushes.Transparent, Child = sp }
                };
                System.Windows.Automation.AutomationProperties.SetName(card, p.Name);
                string id = p.Id;
                card.Click += (s, e) =>
                {
                    if (light) _settings.ThemeVariantLight = id; else _settings.ThemeVariantDark = id;
                    ThemeManager.Apply(_settings.Theme, _settings.AccentColor, _settings.ThemeVariantDark, _settings.ThemeVariantLight);
                    RefreshThemedViews();
                    QueueSettingsSave();
                    BuildThemePresets();
                    BuildAccentSwatches();   // „Domyślny" akcent zależy od presetu
                };
                ThemePresetGrid.Children.Add(card);
            }
        }

        private void Window_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || _isFullscreen) return;
            ZoomTo(_settings.UiScale + (e.Delta > 0 ? 0.1 : -0.1));
            e.Handled = true;
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!(_update?.IsUpdating ?? false) && _settings.ConfirmCloseConnected &&
                (_sessions.Any(s => s.Connected) || _sessionWindows.Any(w => w.IsConnected)) &&
                !AppMessage.Ask(L("S.msg.closeapp"), L("S.msg.closeapp.title"), L("S.m.close"), owner: this))
            {
                e.Cancel = true;
                return;
            }

            // Edytory plików są osobnymi oknami (bez Owner) — same nie zamknęłyby się z aplikacją,
            // a niezapisane zmiany przepadłyby bez pytania.
            if (!(_update?.IsUpdating ?? false) && !FileEditorWindow.CloseAllForShutdown(this))
            {
                e.Cancel = true;
                return;
            }

            // Zapamiętaj otwarte karty + dograj odroczony zapis ustawień (debounce zoomu), zanim aplikacja zniknie.
            _settingsSaveTimer?.Stop();
            PersistOpenSessions();
            _sync?.Stop();
            _reach?.Stop();   // sondy osiągalności w tle — koniec, bez aktualizacji listy po zamknięciu

            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            try { UnregisterHotKey(new WindowInteropHelper(this).Handle, HotkeyId); } catch { }

            _closing = true;
            foreach (var s in _sessions)
            {
                if (s.IsTerm) { try { s.Term.DisposeTerminal(); } catch { } continue; }
                if (s.IsGlass) { s.Glass.DisposeView(); continue; }
                if (s.IsVnc) { var vc = s.Vnc.Client; s.Vnc.Client = null; try { vc?.Close(); } catch { } continue; }
                try { s.Resizer?.Dispose(); } catch { }
                RdpShutdown.Release(s.Rdp);
            }
            foreach (var w in _sessionWindows.ToList())
            {
                try { w.CloseForShutdown(); } catch { }
            }
        }

        // ---------- Ustawienia ----------

        // Blokada zdarzeń SelectionChanged podczas wypełniania formularza — inaczej ustawianie SelectedIndex
        // w LoadSettingsForm od razu „stosowałoby" ustawienia i pisało plik.
        private bool _loadingSettings;

        private void LoadSettingsForm()
        {
            _loadingSettings = true;
            if (SettingsCats.SelectedIndex < 0) SettingsCats.SelectedIndex = 0;   // potem zostaje ostatnio oglądana kategoria
            WireSettingsAutoSave();
            SetUiScale.Text = ((int)Math.Round(_settings.UiScale * 100)).ToString();
            SetBarDelay.Text = _settings.FullscreenBarDelayMs.ToString();
            SetFocusPeekOpacity.Text = _settings.FocusPeekOpacity.ToString();
            SetTermFontSize.Text = _settings.TerminalFontSize.ToString();
            SegSet(ThemeSeg, _settings.Theme);
            SegSet(BorderSeg, _settings.WindowBorderColor ?? "");
            SetLanguage.SelectedIndex = _settings.Language == "en" ? 1 : 0;
            SegSet(ListStyleSeg, _settings.ListStyle);
            SegSet(GroupLayoutSeg, _settings.GroupLayout);
            SegSet(ServerSortSeg, _settings.ServerSort);
            SegSet(TabStyleSeg, _settings.TabStyle);
            SetShowLatency.IsChecked = _settings.ShowLatency;
            SetPanelAuto.IsChecked = _settings.PanelAutoCollapse;
            BuildThemePresets();
            BuildAccentSwatches();
            SetDefaultPort.Text = _settings.DefaultPort.ToString();
            ComboSelectTag(SetRdpResolution, RdpDisplay.FormatResolution(_settings.RdpDesktopWidth, _settings.RdpDesktopHeight));
            ComboSelectTag(SetRdpScale, _settings.RdpScalePercent > 0 ? _settings.RdpScalePercent.ToString() : "");
            SelectColorDepthSeg(_settings.ColorDepth);
            SetRedirClip.IsChecked = _settings.DefaultRedirectClipboard;
            SetRedirDrives.IsChecked = _settings.DefaultRedirectDrives;
            SetKeyboardHook.SelectedIndex = _settings.RdpKeyboardHookMode == 1 ? 1 : 0;
            SetProbeTimeout.Text = _settings.ProbeTimeoutSeconds.ToString();
            SetAutoReconnect.IsChecked = _settings.AutoReconnect;
            SetReachEnabled.IsChecked = _settings.ReachabilityEnabled;
            SetReachInterval.Text = _settings.ReachabilityIntervalSec.ToString();
            SetConfirmClose.IsChecked = _settings.ConfirmCloseConnected;
            SetConnLog.IsChecked = _settings.ConnectionLogEnabled;
            SetTermLog.IsChecked = _settings.TermLogEnabled;
            SetTailscale.IsChecked = _settings.TailscaleOnHome;
            TailscaleRow.Visibility = Tailscale.Installed ? Visibility.Visible : Visibility.Collapsed;
            ShowTermLogFolder();
            ShowSyncState();
            SetOpenNewWindow.IsChecked = _settings.OpenInNewWindowByDefault;
            SetImmersive.IsChecked = _settings.ImmersiveOnMaximize;
            SetCheckUpdates.IsChecked = _settings.CheckUpdates;
            SetMinimizeToTray.IsChecked = _settings.MinimizeToTray;
            SetHotkey.IsChecked = _settings.QuickConnectHotkey;
            SetRestorePrompt.IsChecked = _settings.RestorePrompt;
            BuildAutoConnectList();
            BuildProfilesList();
            SetDataPath.Text = SettingsStore.Dir;
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            string verStr = ver.Major + "." + ver.Minor + "." + Math.Max(ver.Build, 0);
            AboutVersion.Text = string.Format(L("S.about.installedver"), verStr);
            AboutDataPath.Text = L("S.msg.about.datafolder") + " " + SettingsStore.Dir;
            _update?.RefreshAboutCard();   // karta aktualizacji + historia zmian (fallback od razu, GitHub w tle)
            _loadingSettings = false;
        }

        // Lista serwerów do „Połącz na starcie": checkbox = auto-połączenie, przeciąganie (uchwyt ⠿) ustala
        // KOLEJNOŚĆ uruchamiania. Serwery pogrupowane wg protokołu (nagłówki); w grupie: zapisana kolejność → nazwa.
        private void BuildAutoConnectList()
        {
            AutoConnectList.Children.Clear();
            var servers = _vm.Servers.ToList();
            if (servers.Count == 0)
            {
                AutoConnectList.Children.Add(new TextBlock
                {
                    Text = L("S.set.autoconnect.empty"),
                    Foreground = Res("TextTer"), FontSize = (double)TryFindResource("FontSmall")
                });
                return;
            }

            var ids = _settings.AutoConnectServerIds ?? new List<string>();
            var selected = new HashSet<string>(ids);
            int SavedOrder(ServerInfo s) { int i = ids.IndexOf(s.Id); return i < 0 ? int.MaxValue : i; }

            foreach (var grp in servers.GroupBy(s => s.Protocol).OrderBy(g => ProtocolOrder(g.Key)))
            {
                AutoConnectList.Children.Add(MakeAcHeader(ProtocolLabel(grp.Key), grp.Count()));
                foreach (var s in grp.OrderBy(SavedOrder).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                    AutoConnectList.Children.Add(BuildAutoConnectRow(s, selected.Contains(s.Id)));
            }
        }

        // Nagłówek grupy protokołu na liście autostartu (nieprzeciągalny — zapis pomija: OfType<Border>()).
        private FrameworkElement MakeAcHeader(string label, int count) => new TextBlock
        {
            Text = label + "  ·  " + count,
            Foreground = Res("TextTer"), FontSize = (double)TryFindResource("FontCaption"), FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 8, 0, 3)
        };

        private static int ProtocolOrder(RemoteProtocol p) => p switch
        {
            RemoteProtocol.Rdp => 0,
            RemoteProtocol.Ssh => 1,
            RemoteProtocol.Sftp => 2,
            RemoteProtocol.Ftp => 3,
            RemoteProtocol.Vnc => 4,
            RemoteProtocol.Telnet => 5,
            RemoteProtocol.Serial => 6,
            RemoteProtocol.Http => 7,
            RemoteProtocol.Rest => 8,
            RemoteProtocol.Glass => 4,
            _ => 9
        };

        // ---------- Profile poświadczeń (lista w Ustawieniach) ----------
        // Profile poświadczeń renderowane w DWÓCH miejscach: dedykowana kategoria (ProfilesList) oraz
        // inline w „Połączenie" wg mockupu (ConnProfilesList). BuildProfileRow tworzy świeże elementy, więc
        // wołamy per panel.
        private void BuildProfilesList()
        {
            FillProfiles(ProfilesList);
            if (ConnProfilesList != null) FillProfiles(ConnProfilesList);
        }

        private void FillProfiles(Panel panel)
        {
            panel.Children.Clear();
            if (_credProfiles.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = L("S.prof.empty"), Foreground = Res("TextTer"), FontSize = (double)TryFindResource("FontSmall") });
                return;
            }
            foreach (var pr in _credProfiles)
                panel.Children.Add(BuildProfileRow(pr));
        }

        private FrameworkElement BuildProfileRow(CredentialProfile profile)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string login = string.IsNullOrWhiteSpace(profile.Domain) ? profile.Username : profile.Domain + "\\" + profile.Username;
            var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = profile.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            info.Children.Add(new TextBlock { Text = "   " + login, Foreground = Res("TextTer"), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(info);

            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            Grid.SetColumn(btns, 1);
            var edit = new Wpf.Ui.Controls.Button { Content = L("S.prof.edit"), Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary };
            edit.Click += (s, e) => EditProfile(profile);
            var del = new Wpf.Ui.Controls.Button { Content = L("S.prof.delete"), Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary, Margin = new Thickness(8, 0, 0, 0) };
            del.Click += (s, e) => DeleteProfile(profile);
            btns.Children.Add(edit);
            btns.Children.Add(del);
            row.Children.Add(btns);
            return row;
        }

        private void AddProfile_Click(object sender, RoutedEventArgs e)
        {
            var profile = new CredentialProfile();
            var dlg = new CredentialProfileWindow(profile, "") { Owner = this };
            if (dlg.ShowDialog() != true) return;
            _credProfiles.Add(profile);
            PersistProfiles();
            SaveProfilePassword(profile, dlg.EnteredPassword);
            BuildProfilesList();
        }

        private void EditProfile(CredentialProfile profile)
        {
            CredentialStore.TryRead(profile.CredTarget, out var cur);
            var dlg = new CredentialProfileWindow(profile, cur ?? "") { Owner = this };
            if (dlg.ShowDialog() != true) return;
            PersistProfiles();
            SaveProfilePassword(profile, dlg.EnteredPassword);
            BuildProfilesList();
        }

        private void DeleteProfile(CredentialProfile profile)
        {
            if (!AppMessage.Ask(L("S.prof.deletenote"), string.Format(L("S.prof.deleteconfirm"), profile.Name), L("S.prof.delete"), danger: true))
                return;
            _credProfiles.Remove(profile);
            PersistProfiles();
            CredentialStore.Delete(profile.CredTarget);
            // Serwery używające tego profilu wracają do własnego (pustego) loginu — wyczyść odnośnik.
            bool changed = false;
            foreach (var s in _vm.Servers)
                if (s.CredentialProfileId == profile.Id) { s.CredentialProfileId = ""; changed = true; }
            if (changed) PersistServers();
            BuildProfilesList();
        }

        // Ostrzeżenie o nieudanym zapisie hasła do sejfu (CredWrite odmówił). Dotąd wyjątek połykał globalny
        // handler i użytkownik nie wiedział, że hasło nie zostało zapisane.
        private static void WarnCredSaveFailed()
            => AppMessage.Show(L("S.cred.saveFailed"), L("S.cred.saveFailed.title"), MessageBoxButton.OK, MessageBoxImage.Warning);

        private static void SaveProfilePassword(CredentialProfile profile, string password)
        {
            if (string.IsNullOrEmpty(password)) CredentialStore.Delete(profile.CredTarget);
            else if (!CredentialStore.TrySave(profile.CredTarget, profile.Username, password)) WarnCredSaveFailed();
        }

        private Point _acDragStart;
        private Border _acDragRow;
        private Border _acDropRow;

        private FrameworkElement BuildAutoConnectRow(ServerInfo server, bool isChecked)
        {
            var row = new Border
            {
                Tag = server.Id, CornerRadius = Radii.Sm, Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 1, 2, 1), Margin = new Thickness(0, 1, 0, 1), AllowDrop = true
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock
            {
                Text = "⠿", Foreground = Res("TextTer"), FontSize = (double)TryFindResource("FontBody"), Cursor = Cursors.SizeAll,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0)
            });
            sp.Children.Add(new CheckBox
            {
                Content = (string.IsNullOrWhiteSpace(server.Name) ? server.Host : server.Name) + "  —  " + DisplayHost(server),
                Tag = server.Id, IsChecked = isChecked,
                Foreground = Res("TextPrim"), VerticalAlignment = VerticalAlignment.Center
            });
            row.Child = sp;

            // Przeciąganie startuje po ruchu (klik w checkbox bez ruchu nadal przełącza zaznaczenie).
            row.PreviewMouseLeftButtonDown += (s, e) => { _acDragStart = e.GetPosition(null); _acDragRow = row; };
            row.PreviewMouseMove += (s, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _acDragRow != row) return;
                var pos = e.GetPosition(null);
                if (Math.Abs(pos.X - _acDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(pos.Y - _acDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                row.Opacity = 0.5;
                try { DragDrop.DoDragDrop(row, row, DragDropEffects.Move); }
                catch { }
                finally { row.Opacity = 1.0; _acDragRow = null; ClearAcDropIndicator(); }
            };
            row.DragOver += (s, e) =>
            {
                if (!(e.Data.GetData(typeof(Border)) is Border dragged) || dragged == row) { e.Effects = DragDropEffects.None; return; }
                e.Effects = DragDropEffects.Move; e.Handled = true;
                ShowAcDropIndicator(row, e.GetPosition(row).Y > row.ActualHeight / 2);
            };
            row.DragLeave += (s, e) => ClearAcDropIndicator();
            row.Drop += (s, e) =>
            {
                ClearAcDropIndicator();
                if (!(e.Data.GetData(typeof(Border)) is Border dragged) || dragged == row) return;
                bool bottom = e.GetPosition(row).Y > row.ActualHeight / 2;
                AutoConnectList.Children.Remove(dragged);
                int target = AutoConnectList.Children.IndexOf(row);
                AutoConnectList.Children.Insert(bottom ? target + 1 : target, dragged);
                e.Handled = true;
                SaveSettingsForm();   // kolejność na liście to kolejność łączenia
            };
            return row;
        }

        private void ShowAcDropIndicator(Border row, bool bottom)
        {
            if (_acDropRow != null && _acDropRow != row) _acDropRow.BorderThickness = new Thickness(0);
            _acDropRow = row;
            row.BorderBrush = Res("Accent");
            row.BorderThickness = bottom ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0);
        }

        private void ClearAcDropIndicator()
        {
            if (_acDropRow != null) { _acDropRow.BorderThickness = new Thickness(0); _acDropRow = null; }
        }

        private bool _settingsWired;

        // Każda zmiana zapisuje się od razu: przełącznik i lista po wyborze, pole liczbowe po wyjściu z niego albo Enterze.
        private void WireSettingsAutoSave()
        {
            if (_settingsWired) return;
            _settingsWired = true;
            SettingsCards.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
            {
                // Segmenty wyglądu mają własną ścieżkę (SegSetting_Changed), więc nie stosujemy ich drugi raz.
                if (e.OriginalSource is RadioButton seg ? seg.Parent == ColorDepthSeg : e.OriginalSource is System.Windows.Controls.Primitives.ToggleButton) SaveSettingsForm();
            }));
            SettingsCards.AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
            {
                if (e.OriginalSource is ComboBox box && box != SetLanguage) SaveSettingsForm();
            }));
            SettingsCards.AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
            {
                if (e.OriginalSource is System.Windows.Controls.TextBox) SaveSettingsForm();
            }));
            SettingsCards.AddHandler(KeyDownEvent, new System.Windows.Input.KeyEventHandler((_, e) =>
            {
                if (e.Key == Key.Enter && e.OriginalSource is System.Windows.Controls.TextBox) SaveSettingsForm();
            }));
        }

        private void ScaleDown_Click(object sender, RoutedEventArgs e) => ZoomTo(_settings.UiScale - 0.1);
        private void ScaleUp_Click(object sender, RoutedEventArgs e) => ZoomTo(_settings.UiScale + 0.1);

        /// <summary>Dokłada ikonę przed treścią karty ustawienia (nazwa ikony w Tag).</summary>
        private void DecorateSettingRows()
        {
            foreach (var page in SettingsCards.Children.OfType<Border>())
                foreach (var row in ((page.Child as Panel)?.Children.OfType<Border>() ?? Enumerable.Empty<Border>()).ToList())
                {
                    if (!(row.Tag is string name) || !Enum.TryParse<Wpf.Ui.Controls.SymbolRegular>(name, out var symbol)) continue;
                    var content = row.Child;
                    row.Child = null;
                    var icon = new Wpf.Ui.Controls.SymbolIcon
                    {
                        Symbol = symbol, FontSize = (double)FindResource("IconLg"), Margin = new Thickness(0, 0, 14, 0),
                        VerticalAlignment = content is StackPanel ? VerticalAlignment.Top : VerticalAlignment.Center
                    };
                    icon.SetResourceReference(Wpf.Ui.Controls.IconElement.ForegroundProperty, "TextSec");
                    var dock = new DockPanel();
                    dock.Children.Add(icon);
                    dock.Children.Add(content);
                    row.Child = dock;
                }
        }

        private void SaveSettingsForm()
        {
            if (_loadingSettings || _settings == null) return;
            if (int.TryParse(SetUiScale.Text.Trim(), out var us)) _settings.UiScale = Math.Clamp(us / 100.0, 0.7, 1.8);
            _settings.FullscreenBarDelayMs = int.TryParse(SetBarDelay.Text.Trim(), out var d) ? Math.Clamp(d, 0, 3000) : 450;
            _settings.FocusPeekOpacity = int.TryParse(SetFocusPeekOpacity.Text.Trim(), out var fpo) ? Math.Clamp(fpo, 0, 100) : 92;
            _settings.TerminalFontSize = int.TryParse(SetTermFontSize.Text.Trim(), out var tfs) ? Math.Clamp(tfs, 8, 24) : 14;
            _settings.DefaultPort = int.TryParse(SetDefaultPort.Text.Trim(), out var p) ? Math.Clamp(p, 1, 65535) : 3389;
            _settings.ColorDepth = ParseColorDepth();
            var (rdpW, rdpH) = RdpDisplay.ParseResolution(ComboTag(SetRdpResolution));
            _settings.RdpDesktopWidth = rdpW;
            _settings.RdpDesktopHeight = rdpH;
            _settings.RdpScalePercent = RdpDisplay.ParseScale(ComboTag(SetRdpScale));
            _settings.DefaultRedirectClipboard = SetRedirClip.IsChecked == true;
            _settings.DefaultRedirectDrives = SetRedirDrives.IsChecked == true;
            _settings.RdpKeyboardHookMode = SetKeyboardHook.SelectedIndex == 1 ? 1 : 0;
            _settings.ProbeTimeoutSeconds = int.TryParse(SetProbeTimeout.Text.Trim(), out var pt) ? Math.Clamp(pt, 1, 60) : 2;
            _settings.AutoReconnect = SetAutoReconnect.IsChecked == true;
            _settings.ReachabilityEnabled = SetReachEnabled.IsChecked == true;
            _settings.ReachabilityIntervalSec = int.TryParse(SetReachInterval.Text.Trim(), out var r) ? Math.Clamp(r, 5, 3600) : 30;
            _settings.ConfirmCloseConnected = SetConfirmClose.IsChecked == true;
            _settings.ConnectionLogEnabled = SetConnLog.IsChecked == true;
            _settings.TermLogEnabled = SetTermLog.IsChecked == true;
            _settings.TailscaleOnHome = SetTailscale.IsChecked == true;
            ShowTermLogFolder();
            _settings.OpenInNewWindowByDefault = SetOpenNewWindow.IsChecked == true;
            _settings.ImmersiveOnMaximize = SetImmersive.IsChecked == true;
            _settings.CheckUpdates = SetCheckUpdates.IsChecked == true;
            _settings.MinimizeToTray = SetMinimizeToTray.IsChecked == true;
            _settings.QuickConnectHotkey = SetHotkey.IsChecked == true;
            _settings.RestorePrompt = SetRestorePrompt.IsChecked == true;
            // Kolejność wierszy (po przeciąganiu) = kolejność uruchamiania na starcie.
            _settings.AutoConnectServerIds = AutoConnectList.Children.OfType<Border>()
                .Select(b => (b.Child as StackPanel)?.Children.OfType<CheckBox>().FirstOrDefault())
                .Where(cb => cb != null && cb.IsChecked == true)
                .Select(cb => cb.Tag as string)
                .Where(id => !string.IsNullOrEmpty(id)).ToList();
            _settings.Theme = SegTag(ThemeSeg) ?? "Dark";
            _settings.Language = (SetLanguage.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pl";
            _settings.ListStyle = SegTag(ListStyleSeg) ?? "Default";
            _settings.GroupLayout = SegTag(GroupLayoutSeg) ?? "Indent";
            _settings.ServerSort = SegTag(ServerSortSeg) ?? "Manual";
            _settings.TabStyle = SegTag(TabStyleSeg) ?? "Default";
            _settings.WindowBorderColor = SegTag(BorderSeg) ?? "";
            _settings.ShowLatency = SetShowLatency.IsChecked == true;
            _settings.PanelAutoCollapse = SetPanelAuto.IsChecked == true;

            // Pokaż to, co naprawdę zapisano: liczby spoza zakresu są przycinane.
            SetUiScale.Text = ((int)Math.Round(_settings.UiScale * 100)).ToString();
            SetBarDelay.Text = _settings.FullscreenBarDelayMs.ToString();
            SetFocusPeekOpacity.Text = _settings.FocusPeekOpacity.ToString();
            SetTermFontSize.Text = _settings.TerminalFontSize.ToString();
            SetDefaultPort.Text = _settings.DefaultPort.ToString();
            SetProbeTimeout.Text = _settings.ProbeTimeoutSeconds.ToString();
            SetReachInterval.Text = _settings.ReachabilityIntervalSec.ToString();

            SettingsStore.Save(_settings);
            ApplySettings();
        }

        private int ParseColorDepth() => RdpUtils.ParseColorDepth(SegTag(ColorDepthSeg));

        // Listy rozwijane z wartością w Tagu (rozdzielczość i skalowanie RDP) — odpowiednik SegTag/SegSet
        // dla ComboBoxa. Brak dopasowania → pierwsza pozycja (u nas: „auto").
        private static string ComboTag(ComboBox combo) => (combo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        private static void ComboSelectTag(ComboBox combo, string tag)
        {
            if (combo == null) return;
            foreach (var item in combo.Items.OfType<ComboBoxItem>())
                if ((item.Tag as string ?? "") == (tag ?? "")) { combo.SelectedItem = item; return; }
            combo.SelectedIndex = 0;
        }

        // Zaznacza segment głębi kolorów (16/24/32) wg wartości z ustawień.
        private void SelectColorDepthSeg(int depth)
        {
            string tag = depth == 16 ? "16" : depth == 24 ? "24" : "32";
            foreach (var rb in ColorDepthSeg.Children.OfType<RadioButton>())
                rb.IsChecked = (rb.Tag as string) == tag;
        }

        private (int, int, int, double) _appliedDisplay;

        private void ApplySettings()
        {
            ConnectionLog.Enabled = _settings.ConnectionLogEnabled;
            ApplyUiScale(_settings.UiScale);
            // Clampy także tutaj — ustawienia mogą przyjść z importu profilu (plik zewnętrzny).
            _fs.ApplyBarDelay();   // opóźnienie paska pełnoekranowego + peeku wg ustawień (PR 5)
            _reach?.ApplySettings();   // limit czasu sondy + interwał + wł/wył cyklu wg ustawień

            // Rozdzielczość / skalowanie RDP: renegocjuj w już otwartych sesjach (karty i osobne okna),
            // żeby zmiana działała od razu, bez ponownego łączenia. Tylko gdy to one się zmieniły: ustawienia zapisują się
            // po każdym kliknięciu, a renegocjacja przemalowuje pulpit zdalny.
            var display = (_settings.RdpDesktopWidth, _settings.RdpDesktopHeight, _settings.RdpScalePercent, _settings.UiScale);
            if (display != _appliedDisplay)
            {
                _appliedDisplay = display;
                foreach (var s in _sessions) s.Resizer?.ApplyDisplaySettings();
                foreach (var w in _sessionWindows) w.ApplyDisplaySettings();
            }

            // Cykliczne sprawdzanie aktualizacji wg tego samego przełącznika co start.
            _update?.ApplyCheckUpdatesSetting();

            ThemeManager.Apply(_settings.Theme, _settings.AccentColor, _settings.ThemeVariantDark, _settings.ThemeVariantLight);
            LocalizationManager.Apply(_settings.Language);
            BuildTrayMenu();   // etykiety menu zasobnika w nowym języku
            ApplyHotkey();
            UpdateImmersive();
            // Styl widoku (Domyślny/Minimalny) i motyw zmieniają wygląd wierszy/kart — przerysuj oba na żywo.
            RenderTree(SearchBox.Text);
            RebuildTabStrip();
            RefreshThemedViews();
        }

        // Pulpit i „Ostatnie" budują karty/wiersze z MIGAWKAMI kolorów (Res(...) w chwili budowy), więc nie
        // reagują na zmianę motywu/presetu „na żywo" — trzeba przebudować aktywny widok. Wołane po każdym
        // ThemeManager.Apply (ApplySettings, klik presetu, akcent, przełącz motyw).
        private void RefreshThemedViews()
        {
            if (_currentView == "Dashboard") BuildDashboard();
            else if (_currentView == "Server") _pages.BuildServer();

            // Terminale nie widzą DynamicResource (WebView2 to osobny dokument), więc zmiana motywu,
            // presetu albo akcentu musi do nich dojść wiadomością. Bez tego przemalowywały się dopiero
            // nowo otwierane sesje, a już otwarte zostawały na palecie sprzed zmiany.
            foreach (var s in _sessions) s.Term?.ApplyTheme();
            FileEditorWindow.ApplyThemeAll();
        }

        // Filtr Ustawień: chowa karty, których zagregowany (zlokalizowany) tekst nie zawiera zapytania.
        // Tekst czytamy z drzewa LOGICZNEGO (działa bez rozwijania list i bez renderu; łapie etykiety,
        // treści checkboxów i pozycje list rozwijanych). Kilka kart — koszt pomijalny, bez cache.
        private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            string q = (SettingsSearch.Text ?? "").Trim().ToLowerInvariant();
            if (q.Length == 0) { ShowSettingsCategory(SettingsCats.SelectedIndex); return; }   // pusto → tryb kategorii
            foreach (var child in SettingsCards.Children)   // wyszukiwanie: tryb wyników — pasujące karty ze wszystkich kategorii
            {
                if (!(child is Border card)) continue;
                var sb = new System.Text.StringBuilder();
                CollectSettingsText(card, sb);
                card.Visibility = sb.ToString().ToLowerInvariant().Contains(q) ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        // Lewa nawigacja Ustawień: klik kategorii wychodzi z ewentualnego wyszukiwania i pokazuje jej kartę.
        private void SettingsCat_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (SettingsSearch == null || SettingsCards == null) return;   // może zostać wywołane w trakcie inicjalizacji
            if (!string.IsNullOrEmpty(SettingsSearch.Text)) { SettingsSearch.Text = ""; return; }   // TextChanged pokaże kategorię
            ShowSettingsCategory(SettingsCats.SelectedIndex);
        }

        // Pokazuje jedną kartę: kolejność kart w SettingsCards = kolejność pozycji w SettingsCats.
        private void ShowSettingsCategory(int index)
        {
            if (SettingsCards == null) return;
            SettingsScroll.ScrollToTop();
            if (index < 0) index = 0;
            int i = 0;
            foreach (var child in SettingsCards.Children)
            {
                if (!(child is Border card)) continue;
                card.Visibility = (i == index) ? Visibility.Visible : Visibility.Collapsed;
                i++;
            }
        }

        private static void CollectSettingsText(object node, System.Text.StringBuilder sb)
        {
            if (node is string s) sb.Append(s).Append(' ');
            else if (node is TextBlock tb) sb.Append(tb.Text).Append(' ');
            if (node is DependencyObject d)
                foreach (var kid in LogicalTreeHelper.GetChildren(d))
                    CollectSettingsText(kid, sb);
        }

        // Ustawienia interfejsu (motyw / język / styl listy / obwódka) działają OD RAZU po zmianie — bez
        // scrollowania do „Zapisz". Zapis pliku jest odroczony (debounce). Reszta zatwierdza przycisk Zapisz.
        // Combo (Język) → SelectionChanged; segmenty (Motyw/Styl/Obwódka) → Checked (SegSetting_Changed).
        private void InterfaceSetting_Changed(object sender, SelectionChangedEventArgs e) => ApplyInterfaceLive();
        private void SegSetting_Changed(object sender, RoutedEventArgs e) => ApplyInterfaceLive();

        private void ApplyInterfaceLive()
        {
            if (_loadingSettings || _settings == null) return;
            _settings.Theme = SegTag(ThemeSeg) ?? "Dark";
            _settings.Language = (SetLanguage.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pl";
            _settings.ListStyle = SegTag(ListStyleSeg) ?? "Default";
            _settings.GroupLayout = SegTag(GroupLayoutSeg) ?? "Indent";
            _settings.ServerSort = SegTag(ServerSortSeg) ?? "Manual";
            _settings.TabStyle = SegTag(TabStyleSeg) ?? "Default";
            _settings.WindowBorderColor = SegTag(BorderSeg) ?? "";
            WindowBorder.SetSpec(_settings.WindowBorderColor);
            ApplySettings();
            // Zmiana motywu może przełączyć tryb (ciemny/jasny) → odśwież siatkę presetów i próbnik akcentu.
            BuildThemePresets();
            BuildAccentSwatches();
            QueueSettingsSave();
        }

        // Kontrolka segmentowa = grupa RadioButtonów (Tag = wartość) w jednym StackPanelu. Odczyt/zapis po Tagu.
        private static string SegTag(Panel seg)
            => seg.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

        private static void SegSet(Panel seg, string tag)
        {
            foreach (var r in seg.Children.OfType<RadioButton>())
                r.IsChecked = string.Equals(r.Tag as string ?? "", tag ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(SettingsStore.Dir);

        private void OpenFolder(string dir)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception ex) { SetStatus(ex.Message, StatusKind.Error); }
        }

        // ---------- Zapis sesji terminala ----------

        private string TermLogFolder => string.IsNullOrWhiteSpace(_settings.TermLogFolder) ? SessionTranscript.DefaultFolder : _settings.TermLogFolder;

        private void ShowTermLogFolder()
        {
            TermLogFolderRow.Visibility = _settings.TermLogEnabled ? Visibility.Visible : Visibility.Collapsed;
            SetTermLogPath.Text = TermLogFolder;
        }

        private void TermLogOpen_Click(object sender, RoutedEventArgs e) => OpenFolder(TermLogFolder);

        private void TermLogFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L("S.set.termlog.folder"), InitialDirectory = System.IO.Directory.Exists(TermLogFolder) ? TermLogFolder : "" };
            if (dlg.ShowDialog(this) != true) return;
            _settings.TermLogFolder = dlg.FolderName;
            SettingsStore.Save(_settings);
            ShowTermLogFolder();
        }

        private void ExportProfile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("S.dlg.exportprofile.title"),
                Filter = L("S.dlg.profile.filter"),
                FileName = "rdpmanager-profil.json"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                System.IO.File.WriteAllText(dlg.FileName, ProfileBackup.Serialize(_settings, _vm.Servers));
                SetStatus(L("S.st.exportedProfile"), StatusKind.Ok);
            }
            catch (Exception ex)
            {
                AppMessage.Show(L("S.msg.exportprofile.fail") + "\n" + ex.Message,
                    L("S.msg.exportprofile.title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>Hasła serwerów i profili poświadczeń do zaszyfrowanego pliku — do importu na Macu.</summary>
        private void ExportPasswords_Click(object sender, RoutedEventArgs e)
        {
            string title = L("S.msg.exportpw.title");
            var passwords = PasswordExport.Collect(_vm.Servers, _credProfiles,
                target => CredentialStore.TryRead(target, out var pw) ? pw : null);
            if (passwords.Count == 0)
            {
                AppMessage.Show(L("S.msg.exportpw.none"), title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var first = new InputDialog(title, L("S.msg.exportpw.pass"), "", masked: true) { Owner = this };
            if (first.ShowDialog() != true) return;
            var second = new InputDialog(title, L("S.msg.exportpw.repeat"), "", masked: true) { Owner = this };
            if (second.ShowDialog() != true) return;
            if (first.Value.Length < 8 || first.Value != second.Value)
            {
                AppMessage.Show(L(first.Value.Length < 8 ? "S.msg.exportpw.short" : "S.msg.exportpw.mismatch"), title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = title,
                Filter = L("S.dlg.passwords.filter"),
                FileName = $"waypoint-hasla-{DateTime.Now:yyyy-MM-dd}.json"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                System.IO.File.WriteAllText(dlg.FileName, PasswordExport.Encrypt(passwords, first.Value));
                SetStatus(string.Format(L("S.st.exportedPasswords"), passwords.Count), StatusKind.Ok);
            }
            catch (Exception ex)
            {
                AppMessage.Show(L("S.msg.exportpw.fail") + "\n" + ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ImportProfile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = L("S.dlg.importprofile.title"),
                Filter = L("S.dlg.profile.filterAll")
            };
            if (dlg.ShowDialog(this) != true) return;

            ProfileData data;
            try { data = ProfileBackup.Parse(System.IO.File.ReadAllText(dlg.FileName)); }
            catch (Exception ex)
            {
                AppMessage.Show(L("S.msg.importprofile.bad") + "\n" + ex.Message,
                    L("S.msg.importprofile.title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (data == null)
            {
                AppMessage.Show(L("S.msg.importprofile.empty"), L("S.msg.importprofile.title"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string prompt = string.Format(L("S.msg.importprofile.confirm"), data.Servers.Count);
            if (_sessions.Count > 0)
                prompt += "\n" + string.Format(L("S.msg.importprofile.confirmSessions"), _sessions.Count);
            if (_sync?.Enabled == true) prompt += "\n" + L("S.sync.importnote");
            if (AppMessage.Show(prompt, L("S.msg.importprofile.title"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            // Zamknij sesje przed podmianą listy — inaczej trzymałyby osierocone ServerInfo.
            foreach (var s in _sessions.ToList())
                CloseSession(s);

            if (data.Settings != null)
            {
                data.Settings.KeePassDatabase = _settings.KeePassDatabase;
                data.Settings.SyncFolder = _settings.SyncFolder;   // folder należy do tego komputera, nie do profilu
                _settings = data.Settings;
                SettingsStore.Save(_settings);
                _vm.UseRecentIds(_settings.RecentIds);
                ApplySettings();
                LoadSettingsForm();
            }
            _vm.LoadServers(data.Servers);
            PersistServers();
            RenderTree(SearchBox.Text);
            CheckReachabilityAsync();
            SetStatus(L("S.st.importedProfile"), StatusKind.Ok);
        }

        // ---------- Ostatnie / Pulpit ----------

        internal void RecordRecent(ServerInfo server)
        {
            if (string.IsNullOrEmpty(server?.Id)) return;
            bool moved = _vm.RecentIds.Count == 0 || _vm.RecentIds[0] != server.Id;
            _vm.RecordRecent(server.Id);
            SettingsStore.Save(_settings);   // RecentIds jest współdzielone z _settings
            // Lista sortowana „Ostatnio używane": serwer, z którym właśnie się połączono, idzie na górę grupy (#286).
            if (moved && _settings.ServerSort == Core.ServerSort.Recent) RenderTree(SearchBox.Text);
        }

        private void BuildDashboard()
        {
            bool stats14 = StatsTab.IsChecked == true;
            HomeView.Visibility = stats14 ? Visibility.Collapsed : Visibility.Visible;
            DashboardPanel.Visibility = stats14 ? Visibility.Visible : Visibility.Collapsed;
            if (!stats14) { _pages.BuildHome(); return; }

            var stats = LoadConnectionStats(14);
            var model = Core.DashboardModel.Build(
                _vm.Servers,
                (_reach?.LatencySamples ?? new List<double>()).Select(v => (int)Math.Round(v)),
                stats.PerWeekday,
                _sessions.Count + _sessionWindows.Count,
                L("S.group.serversdefault"));

            DashboardPanel.Render(model, DashboardStrings());
        }

        // Teksty pulpitu w jednym miejscu: strona jest bezjęzykowa, wszystkie napisy przychodzą stąd.
        private Dictionary<string, object> DashboardStrings() => new Dictionary<string, object>
        {
            ["servers"] = L("S.dash.servers"),
            ["online"] = L("S.dash.online"),
            ["idle"] = L("S.status.idle"),
            ["offline"] = L("S.status.offline"),
            ["sessions"] = L("S.dash.sessions"),
            ["avgLatency"] = L("S.dash.avglatency"),
            ["groups"] = L("S.dash.groups"),
            ["latency"] = L("S.dash.latency24h"),
            ["availability"] = L("S.dash.availability"),
            ["week"] = L("S.dash.connweek"),
            ["protocols"] = L("S.dash.protocols"),
            ["noLatency"] = L("S.dash.nolatency"),
            ["noData"] = L("S.dash.nodata"),
            ["avg"] = L("S.dash.avg"),
            ["tableView"] = L("S.dash.table"),
            ["metric"] = L("S.dash.metric"),
            ["value"] = L("S.dash.value"),
            ["weekdays"] = L("S.dash.weekdays").Split(','),
            ["aria"] = new Dictionary<string, string>
            {
                ["lat"] = L("S.dash.latency24h"),
                ["week"] = L("S.dash.connweek")
            }
        };

        private Core.ConnectionStats LoadConnectionStats(int days)
        {
            try
            {
                string path = System.IO.Path.Combine(SettingsStore.Dir, "connections.log");
                if (System.IO.File.Exists(path))
                    return Core.ConnectionStats.Compute(System.IO.File.ReadLines(path), DateTime.Now, days);
            }
            catch { /* dziennik best-effort */ }
            return Core.ConnectionStats.Compute(null, DateTime.Now, days);
        }

        private FrameworkElement DashSection(string text) => new TextBlock
        {
            Text = text, Foreground = Res("TextSec"),
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 8)
        };

        private FrameworkElement DashCard(FrameworkElement content) => new Border
        {
            Background = Res("Panel"), BorderBrush = Res("Border"),
            BorderThickness = new Thickness(1), CornerRadius = Radii.Md,
            Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 0, 0, 22), Child = content
        };

        private FrameworkElement DashHint(string text) => new TextBlock
        {
            Text = text, Foreground = Res("TextTer"), Margin = new Thickness(2, 0, 0, 22)
        };

        // Wykres słupkowy „połączenia / dzień" — rysowany prostokątami (bez zależności od bibliotek).
        private FrameworkElement BuildBarChart(int[] values, DateTime endDate)
        {
            int max = Math.Max(1, values.Max());
            var row = new StackPanel { Orientation = Orientation.Horizontal, Height = 108,
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left };
            var accent = Res("Accent");
            var dim = Res("Elevated");
            for (int i = 0; i < values.Length; i++)
            {
                var date = endDate.Date.AddDays(-(values.Length - 1 - i));
                row.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 18, Height = Math.Max(3, 92.0 * values[i] / max), RadiusX = 3, RadiusY = 3,
                    Fill = values[i] > 0 ? accent : dim, Margin = new Thickness(3, 0, 3, 0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    ToolTip = date.ToString("dd.MM") + " — " + values[i]
                });
            }
            return row;
        }

        // Poziome słupki: nazwa | pasek (proporcjonalny) | liczba.
        private FrameworkElement BuildTopServers(List<KeyValuePair<string, int>> top)
        {
            int max = Math.Max(1, top.Max(t => t.Value));
            var accent = Res("Accent");
            var track = Res("Elevated");
            var panel = new StackPanel();
            foreach (var kv in top)
            {
                var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = new TextBlock { Text = kv.Key, Foreground = Res("TextPrim"),
                    FontSize = (double)TryFindResource("FontSmall"), VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(name, 0); grid.Children.Add(name);

                var barGrid = new Grid { Width = 200, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0) };
                barGrid.Children.Add(new Border { Height = 8, Background = track, CornerRadius = Radii.Xs, HorizontalAlignment = HorizontalAlignment.Stretch });
                barGrid.Children.Add(new Border { Height = 8, Width = 200.0 * kv.Value / max, Background = accent,
                    CornerRadius = Radii.Xs, HorizontalAlignment = HorizontalAlignment.Left });
                Grid.SetColumn(barGrid, 1); grid.Children.Add(barGrid);

                var count = new TextBlock { Text = kv.Value.ToString(), Foreground = Res("TextSec"),
                    FontSize = (double)TryFindResource("FontSmall"), VerticalAlignment = VerticalAlignment.Center, MinWidth = 24, TextAlignment = TextAlignment.Right };
                Grid.SetColumn(count, 2); grid.Children.Add(count);

                panel.Children.Add(grid);
            }
            return panel;
        }

        internal static string ProtocolLabel(RemoteProtocol p) => p switch
        {
            RemoteProtocol.Rdp => "RDP",
            RemoteProtocol.Ssh => "SSH",
            RemoteProtocol.Telnet => "Telnet",
            RemoteProtocol.Serial => "Serial (COM)",
            RemoteProtocol.Http => "WWW",
            RemoteProtocol.Vnc => "VNC",
            RemoteProtocol.Sftp => "SFTP",
            RemoteProtocol.Ftp => "FTP",
            RemoteProtocol.Rest => "REST",
            RemoteProtocol.Glass => "Glass",
            _ => p.ToString()
        };

        // Krótki znacznik protokołu do etykiety w wierszu (kolumna wąska; „Serial (COM)" → „COM").
        internal static string ProtocolShort(RemoteProtocol p) => p switch
        {
            RemoteProtocol.Telnet => "TEL",
            RemoteProtocol.Serial => "COM",
            RemoteProtocol.Http => "WWW",
            _ => ProtocolLabel(p)
        };

        /// <summary>
        /// Ikona protokołu do wiersza listy. Grupowanie jak w <see cref="ProtocolBrush"/>: pulpit zdalny
        /// (RDP/VNC), terminal (SSH/Telnet/Serial), pliki (SFTP/FTP). Ikona mówi CO to za połączenie —
        /// w liście mieszanej protokołowo to realna informacja, a nie dekoracja.
        /// </summary>
        internal static Wpf.Ui.Controls.SymbolRegular ProtocolSymbol(RemoteProtocol p) => p switch
        {
            RemoteProtocol.Rdp => Wpf.Ui.Controls.SymbolRegular.Desktop24,
            RemoteProtocol.Vnc => Wpf.Ui.Controls.SymbolRegular.Desktop24,
            RemoteProtocol.Glass => Wpf.Ui.Controls.SymbolRegular.Desktop24,
            RemoteProtocol.Ssh => Wpf.Ui.Controls.SymbolRegular.WindowConsole20,
            RemoteProtocol.Telnet => Wpf.Ui.Controls.SymbolRegular.WindowConsole20,
            RemoteProtocol.Serial => Wpf.Ui.Controls.SymbolRegular.UsbPlug24,
            RemoteProtocol.Sftp => Wpf.Ui.Controls.SymbolRegular.Folder24,
            RemoteProtocol.Ftp => Wpf.Ui.Controls.SymbolRegular.Folder24,
            RemoteProtocol.Rest => Wpf.Ui.Controls.SymbolRegular.Braces24,
            RemoteProtocol.Http => Wpf.Ui.Controls.SymbolRegular.Globe24,
            _ => Wpf.Ui.Controls.SymbolRegular.Server24
        };

        // Kolor etykiety protokołu (Compass §2). VNC dzieli kolor z RDP (pulpit zdalny), FTP z SFTP
        // (transfer plików), Serial z Telnet (terminal) — brak osobnych kluczy dla tych trzech.
        internal Brush ProtocolBrush(RemoteProtocol p) => Res(ProtocolBrushKey(p));

        internal static string ProtocolBrushKey(RemoteProtocol p) => p switch
        {
            RemoteProtocol.Rdp => "ProtoRdp",
            RemoteProtocol.Vnc => "ProtoRdp",
            RemoteProtocol.Glass => "ProtoRdp",
            RemoteProtocol.Ssh => "ProtoSsh",
            RemoteProtocol.Sftp => "ProtoSftp",
            RemoteProtocol.Ftp => "ProtoSftp",
            RemoteProtocol.Rest => "ProtoRest",
            RemoteProtocol.Http => "ProtoWeb",
            RemoteProtocol.Telnet => "ProtoTelnet",
            RemoteProtocol.Serial => "ProtoTelnet",
            _ => "TextSec"
        };


        private FrameworkElement StatCard(string label, string value)
        {
            var card = new Border
            {
                Background = Res("Panel"), BorderBrush = Res("Border"), BorderThickness = new Thickness(1),
                CornerRadius = Radii.Md, Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 12, 0), MinWidth = 130
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = value, Foreground = Res("Accent"), FontSize = (double)TryFindResource("FontStat"), FontWeight = FontWeights.Bold });
            sp.Children.Add(new TextBlock { Text = label, Foreground = Res("TextSec"), FontSize = (double)TryFindResource("FontSmall") });
            card.Child = sp;
            return card;
        }

        private void FsBarThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) => _fs.OnBarThumbDragDelta(e);

        // Szerokość panelu bocznego (issue #268). Zapis dopiero po puszczeniu myszy, nie co ruch.
        private void SidebarResize_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
            Sidebar.Width = AppSettings.ClampSidebarWidth(Sidebar.Width + e.HorizontalChange);

        private void SidebarResize_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            _settings.SidebarWidth = Sidebar.Width;
            QueueSettingsSave();
        }



        // Przyklejony nagłówek grupy (układ „Płaskie sekcje") — nakładka nad listą, aktualizowana
        // przy przewijaniu. Szczegóły: ServerTreeController.UpdateStickyHeader.
        private void ServerScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => _tree?.UpdateStickyHeader();

        // ---------- Drzewo serwerów → Controllers/ServerTreeController (PR 3 refaktoru) ----------
        // Cienkie shimy: RenderTree wołane z ~14 miejsc, UpdateActiveRows z Activate, BuildServerContextMenu
        // z modułu REST; SearchBox_TextChanged to handler podpięty w XAML.
        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _tree.RenderTree(SearchBox.Text);
        private void RenderTree(string filter = null) => _tree.RenderTree(filter);
        internal void UpdateActiveRows() => _tree.UpdateActiveRows();
        private ContextMenu BuildServerContextMenu(ServerInfo server) => _tree.BuildServerContextMenu(server);

        // ---------- Otwieranie / przełączanie sesji ----------

        // Klik „otwórz serwer" (drzewo / ostatnie / pulpit / szybkie połączenie): karta w managerze
        // albo od razu osobne okno — zależnie od ustawienia OpenInNewWindowByDefault.
        /// <summary>Adres do wyświetlenia — z prefiksem protokołu, żeby odróżnić na pierwszy rzut oka.</summary>
        internal static string DisplayHost(ServerInfo s)
        {
            switch (s.Protocol)
            {
                case RemoteProtocol.Ssh: return "ssh://" + s.Host;
                case RemoteProtocol.Telnet: return "telnet://" + s.Host;
                case RemoteProtocol.Vnc: return "vnc://" + s.Host;
                case RemoteProtocol.Sftp: return "sftp://" + s.Host;
                case RemoteProtocol.Ftp: return "ftp://" + s.Host;
                case RemoteProtocol.Serial: return s.Host + " @" + s.Port;   // COM3 @115200
                default: return s.Host;
            }
        }

        // ---------- Pasek zakładek: delegacje do TabStripController (PR 4) ----------
        // Wołane z wielu miejsc cyklu życia sesji/motywu — cienki shim zamiast edycji każdego wywołania.
        internal void RebuildTabStrip() => _tabs.RebuildTabStrip();
        internal void RefreshTabStyles() => _tabs.RefreshTabStyles();
        internal void RefreshTabTitles() => _tabs.RefreshTabTitles();
        internal void SetTabStatus(Session s, SessionState state) => _tabs.SetTabStatus(s, state);

        // ---------- Cykl życia sesji: delegacje do SessionManager (PR 6) ----------
        // Handlery XAML + metody wołane z innych kontrolerów/miejsc — cienki shim zamiast edycji każdego wołania.
        private void Files_Click(object sender, RoutedEventArgs e) => _sm.Files_Click(sender, e);
        private void Disconnect_Click(object sender, RoutedEventArgs e) => _sm.Disconnect_Click(sender, e);
        private void RemoteRefresh_Click(object sender, RoutedEventArgs e) => _sm.RemoteRefresh_Click(sender, e);
        private void VncActualSize_Click(object sender, RoutedEventArgs e) => _sm.VncActualSize_Click(sender, e);
        private void SendCtrlAltDel_Click(object sender, RoutedEventArgs e) => _sm.SendCtrlAltDel_Click(sender, e);
        internal void OpenServer(ServerInfo server, bool autoConnect = false, bool forceNew = false) => _sm.OpenServer(server, autoConnect, forceNew);
        internal void LaunchServer(ServerInfo server, bool autoConnect, bool forceNew = false) => _sm.LaunchServer(server, autoConnect, forceNew);
        internal void OpenInNewWindow(ServerInfo server, string password = null) => _sm.OpenInNewWindow(server, password);
        // Wejście użytkownika (karta, Alt+1, Ctrl+K…): karty widać z każdego widoku, więc najpierw wracamy do sesji.
        // SessionManager przy zamykaniu karty woła własne Activate i widoku nie zmienia.
        internal void Activate(Session session)
        {
            // Kolekcje REST zostają w panelu tylko przy kartach REST.
            if (SessionsView.Visibility != Visibility.Visible || (_currentView == "Rest" && !session.IsRest)) ShowView("Sessions");
            _sm.Activate(session);
        }
        internal void RequestCloseSession(Session session) => _sm.RequestCloseSession(session);
        internal void CloseOtherSessions(Session keep) => _sm.CloseOtherSessions(keep);
        internal void DuplicateSession(Session s) => _sm.DuplicateSession(s);
        internal void BroadcastToSsh() => _sm.BroadcastToSsh();
        internal void SendCtrlAltDel(Session s) => _sm.SendCtrlAltDel(s);
        internal void TearOffToWindow(Session s) => _sm.TearOffToWindow(s);
        internal void EnterSplit(Session right) => _sm.EnterSplit(right);
        internal void ExitSplit() => _sm.ExitSplit();
        internal bool ShowSplitDropZone(Session dragged) => _sm.ShowSplitDropZone(dragged);
        internal void HideSplitDropZone() => _sm.HideSplitDropZone();
        internal void PromptAndConnect(Session s, string note, bool replaceProfile = false) => _sm.PromptAndConnect(s, note, replaceProfile);

        // Formularz i przyciski w miejscu sesji (SessionManager.ShowPane)
        private void Login_Click(object sender, RoutedEventArgs e) => _sm.SubmitLogin();
        private void Login_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { _sm.SubmitLogin(); e.Handled = true; }
        }
        private void LoginWinAuth_Click(object sender, RoutedEventArgs e) => _sm.LoginWinAuthChanged();
        private void LoginCancel_Click(object sender, RoutedEventArgs e) => _sm.CancelLogin();
        private void Reconnect_Click(object sender, RoutedEventArgs e) => _sm.Reconnect_Click(sender, e);
        private void PaneEdit_Click(object sender, RoutedEventArgs e) { if (_active != null) EditServer(_active.Server); }
        private void PaneDiagnose_Click(object sender, RoutedEventArgs e) { if (_active != null) DiagnoseServer(_active.Server); }
        private void PaneLogin_Click(object sender, RoutedEventArgs e) { if (_active != null) _sm.PromptAndConnect(_active, null, replaceProfile: true); }
        private void PaneCopy_Click(object sender, RoutedEventArgs e) => CopyToClipboard((EndReason.Text + "\n" + EndHint.Text).Trim());

        private void LoginProfile_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var p in _credProfiles)
            {
                var item = new MenuItem { Header = p.Name };
                item.Click += (_, __) => _sm.UseProfile(p.Id);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private DispatcherTimer _toastTimer;

        /// <summary>Krótka informacja na dole okna („Skopiowano", „Zaimportowano 3 serwery"). Znika sama.</summary>
        internal void SetStatus(string text, StatusKind kind = StatusKind.Info)
        {
            if (_toastTimer == null)
            {
                _toastTimer = new DispatcherTimer();
                _toastTimer.Tick += (_, __) => HideToast();
                Deactivated += (_, __) => HideToast();   // Popup zostałby nad oknami innych programów
                ToastPopup.CustomPopupPlacementCallback = (popup, target, _) => new[]
                {
                    new System.Windows.Controls.Primitives.CustomPopupPlacement(
                        new Point((target.Width - popup.Width) / 2, target.Height - popup.Height), System.Windows.Controls.Primitives.PopupPrimaryAxis.None)
                };
            }
            HideToast();
            if (string.IsNullOrEmpty(text) || WindowState == WindowState.Minimized) return;

            var (symbol, color) = kind switch
            {
                StatusKind.Ok => (Wpf.Ui.Controls.SymbolRegular.CheckmarkCircle24, "Online"),
                StatusKind.Error => (Wpf.Ui.Controls.SymbolRegular.ErrorCircle24, "Danger"),
                _ => (Wpf.Ui.Controls.SymbolRegular.Info24, "Accent")
            };
            ToastIcon.Symbol = symbol;
            ToastIcon.Foreground = Res(color);
            ToastText.Text = text;
            ToastPopup.IsOpen = true;
            _toastTimer.Interval = TimeSpan.FromSeconds(kind == StatusKind.Error ? 7 : 3.5);
            _toastTimer.Start();
        }

        internal void HideToast()
        {
            _toastTimer?.Stop();
            ToastPopup.IsOpen = false;
        }
        private void BeginConnect(Session s) => _sm.BeginConnect(s);
        private void CloseSession(Session session) => _sm.CloseSession(session);
        private void UpdateToolbarMode() => _sm.UpdateToolbarMode();


        // ---------- Konto Windows ----------


        // ---------- Pełny ekran ----------

        // Otwiera serwer w OSOBNYM oknie sesji (model jak mstsc — kontrolka żyje w tym oknie na stałe).
        // Domyślne otwieranie idzie do zakładki w oknie głównym; to jest opcja na drugi monitor.
        // password != null → przenosimy hasło z zakładki przy „wyciąganiu" (bez ponownego pytania).
        private void Fullscreen_Click(object sender, RoutedEventArgs e) => _fs.ToggleFullscreen();

        internal const int MONITOR_DEFAULTTONEAREST = 0x2;
        internal const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77,
                          SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

        internal const uint SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll")]
        internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, int dwFlags);

        [DllImport("user32.dll")]
        internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        internal static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        internal const byte VK_CONTROL = 0x11, VK_MENU = 0x12, VK_END = 0x23;
        internal const uint KEYEVENTF_KEYUP = 0x0002;
        internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;

        [DllImport("user32.dll")]
        internal static extern IntPtr SetFocus(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            FsPopup.IsOpen = false;
            WindowState = WindowState.Minimized;   // po przywróceniu wraca do pełnego ekranu (granice zachowane)
        }

        private void FsPopup_MouseLeave(object sender, MouseEventArgs e) => _fs.OnFsPopupMouseLeave();

        // ---------- Flyout "inne połączenia" (krok 7) ----------

        private void ToggleFlyout_Click(object sender, RoutedEventArgs e)
        {
            if (FsFlyout.Visibility == Visibility.Visible) { CollapseFlyout(); return; }
            FsFlyoutSearch.Text = "";
            BuildFlyoutLists("");
            FsFlyout.Visibility = Visibility.Visible;
            InnyBtn.Content = L("S.fs.others.up");
            // Fokus na szukajkę zaraz po wyrenderowaniu popupu (dostępność klawiaturowa).
            FsFlyoutSearch.Dispatcher.BeginInvoke(
                new Action(() => FsFlyoutSearch.Focus()), DispatcherPriority.Input);
        }

        private void TogglePin_Click(object sender, RoutedEventArgs e) => _fs.TogglePin();

        private void TabScroller_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) return;   // Ctrl+kółko = zoom
            if (sender is ScrollViewer sv)
            {
                sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
                e.Handled = true;
            }
        }

        internal void CollapseFlyout()
        {
            FsFlyout.Visibility = Visibility.Collapsed;
            InnyBtn.Content = L("S.fs.others");
        }

        private void FsFlyoutSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            BuildFlyoutLists(FsFlyoutSearch.Text);
        }

        // ---------- Szybkie przełączanie z paska kart (tryb skupienia) ----------


        // Szukaj i uruchom (Ctrl+K): płaska lista wierszy do nawigacji klawiaturą (Góra/Dół) + indeks zaznaczenia.
        private readonly List<(Border row, Action go)> _paletteFlat = new List<(Border, Action)>();
        private int _paletteSel = -1;

        // Wspólne wejście do palety poleceń: z przycisku na pasku (tryb skupienia) i z Ctrl+K (tryb zwykły).
        private void QuickSwitch_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

        private void OpenCommandPalette()
        {
            QuickSwitchSearch.Text = "";
            BuildQuickSwitchLists("");
            QuickSwitchPopup.IsOpen = true;
            QuickSwitchSearch.Dispatcher.BeginInvoke(new Action(() => QuickSwitchSearch.Focus()), DispatcherPriority.Input);
        }

        private void QuickSwitchSearch_TextChanged(object sender, TextChangedEventArgs e)
            => BuildQuickSwitchLists(QuickSwitchSearch.Text);

        private void QuickSwitchSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Down) { MovePaletteSel(1); e.Handled = true; }
            else if (e.Key == Key.Up) { MovePaletteSel(-1); e.Handled = true; }
            else if (e.Key == Key.Enter)
            {
                var go = _paletteFlat.Count == 0 ? null : _paletteFlat[Math.Max(0, _paletteSel)].go;
                if (go != null) { go(); e.Handled = true; }
            }
            else if (e.Key == Key.Escape) { QuickSwitchPopup.IsOpen = false; e.Handled = true; }
        }

        private void BuildQuickSwitchLists(string filter)
        {
            string f = (filter ?? "").Trim().ToLowerInvariant();
            QsSessions.Children.Clear();
            QsServers.Children.Clear();
            QsActions.Children.Clear();
            _paletteFlat.Clear();
            _paletteSel = -1;

            foreach (var s in RankServers(_sessions, x => x.Server, f))
            {
                var session = s;
                Action go = () => { QuickSwitchPopup.IsOpen = false; Activate(session); };
                if (s == _active) continue;   // ta karta jest już na ekranie
                AddPaletteRow(QsSessions, PaletteRow(_pages.ServerIcon(s.Server, 20), s.Server.Name, DisplayHost(s.Server), L("S.cmd.opentab"), go), go);
            }

            // Bez wpisów REST — kolekcje żyją w module REST, nie na liście serwerów (otwarte konsole
            // dalej są w sekcji sesji powyżej).
            foreach (var server in RankServers(_vm.Servers.Where(x => x.Protocol != RemoteProtocol.Rest), x => x, f))
            {
                var srv = server;
                Action go = () => { QuickSwitchPopup.IsOpen = false; LaunchServer(srv, true); };
                AddPaletteRow(QsServers, PaletteRow(_pages.ServerIcon(srv, 20), srv.Name, DisplayHost(srv), ProtocolLabel(srv.Protocol), go), go);
            }

            foreach (var item in RankActions(f))
            {
                var act = item.act;
                Action go = () => { QuickSwitchPopup.IsOpen = false; act(); };
                AddPaletteRow(QsActions, PaletteRow(PaletteIcon(item.icon), item.label, item.sub, null, go), go);
            }

            if (f.Length > 0) MovePaletteSel(1);   // Enter uruchamia pierwszy wynik, więc ma być widać który

            // Chowaj nagłówek pustej grupy (mniej szumu przy filtrowaniu).
            QsSessionsHeader.Visibility = QsSessions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            QsServersHeader.Visibility = QsServers.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            QsActionsHeader.Visibility = QsActions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // Gating po nazwie/hoście/#tag (MatchesFilter) + ranking po Score (dokładne>prefiks>granica>podciąg).
        private IEnumerable<T> RankServers<T>(IEnumerable<T> items, Func<T, ServerInfo> sel, string filter)
        {
            var matched = new List<(T item, int score)>();
            foreach (var it in items)
            {
                var srv = sel(it);
                if (!RdpUtils.MatchesFilter(srv, filter)) continue;
                int score = Math.Max(Core.CommandPalette.Score(srv.Name ?? "", filter),
                                     Core.CommandPalette.Score(srv.Host ?? "", filter));
                matched.Add((it, score));
            }
            return matched.OrderByDescending(m => m.score).Select(m => m.item);
        }

        // Akcje palety: nawigacja + dodaj/szybkie/import + motyw, oraz akcje aktywnego serwera (gdy jest).
        private IEnumerable<PaletteAction> RankActions(string filter)
        {
            var all = new List<PaletteAction>
            {
                new(L("S.nav.dashboard"),   Wpf.Ui.Controls.SymbolRegular.Home24,         () => ShowView("Dashboard")),
                new(L("S.nav.rest"),        Wpf.Ui.Controls.SymbolRegular.Braces24,       () => ShowView("Rest")),
                new(L("S.nav.settings"),    Wpf.Ui.Controls.SymbolRegular.Settings24,     () => ShowView("Settings")),
                new(L("S.quickConnect"),    Wpf.Ui.Controls.SymbolRegular.Flash24,        () => QuickConnect_Click(this, null)),
                new(L("S.panel.add"),       Wpf.Ui.Controls.SymbolRegular.Add24,          () => AddServer_Click(this, null)),
                new(L("S.importRdp"),       Wpf.Ui.Controls.SymbolRegular.ArrowImport24,  () => ImportRdp_Click(this, null)),
                new(L("S.nav.tools"),       Wpf.Ui.Controls.SymbolRegular.Key24,          () => OpenPasswordGen_Click(this, null)),
                new(L("S.cmd.toggletheme"), Wpf.Ui.Controls.SymbolRegular.WeatherMoon24,  ToggleTheme),
                new(L("S.snip.manage"),     Wpf.Ui.Controls.SymbolRegular.Code24,         ManageSnippets),
            };

            // „Snippety…" (wysyłka) tylko wtedy, gdy jest DOKĄD wysłać — inaczej pozycja w palecie
            // obiecywałaby akcję kończącą się komunikatem „brak terminala".
            if (SnippetTarget() != null) all.Add(new(L("S.m.snippets"), Wpf.Ui.Controls.SymbolRegular.Code24, () => OpenSnippets()));

            var srv = _active?.Server;
            if (srv != null)
            {
                all.Add(new(L("S.m.edit"), Wpf.Ui.Controls.SymbolRegular.Edit24, () => EditServer(srv), srv.Name));
                all.Add(new(L("S.m.diag"), Wpf.Ui.Controls.SymbolRegular.Pulse24, () => DiagnoseServer(srv), srv.Name));
                if (!string.IsNullOrWhiteSpace(srv.MacAddress)) all.Add(new(L("S.m.wol"), Wpf.Ui.Controls.SymbolRegular.Power24, () => WakeServer(srv), srv.Name));
            }

            if (filter.Length == 0) return all;

            foreach (var set in Core.HomeModel.Sets(_vm.Servers))
                all.Add(new(string.Format(L("S.cmd.openset"), set.Name), Wpf.Ui.Controls.SymbolRegular.Flash24, () => _pages.OpenAll(set.Servers),
                    string.Format(L("S.cmd.openset.sub"), set.Servers.Count), set.Name));

            var ranked = all
                .Select(a => new { a, score = Math.Max(Core.CommandPalette.Score(a.label, filter), a.also == null ? -1 : Core.CommandPalette.Score(a.also, filter)) })
                .Where(x => x.score >= 0)
                .OrderByDescending(x => x.score)
                .Select(x => x.a).ToList();

            // Na końcu: wpisany tekst jako adres. Spacja oznacza, że to na pewno nie adres.
            string typed = QuickSwitchSearch.Text.Trim();
            if (typed.Length > 0 && !typed.Contains(' '))
                ranked.Add(new(string.Format(L("S.cmd.address"), typed), Wpf.Ui.Controls.SymbolRegular.PlugConnected24,
                    () => QuickConnectFromText(typed), L("S.cmd.address.sub")));
            return ranked;
        }

        /// <param name="also">Dodatkowy tekst, po którym można znaleźć polecenie (np. nazwa grupy).</param>
        private sealed record PaletteAction(string label, Wpf.Ui.Controls.SymbolRegular icon, Action act, string sub = null, string also = null);

        private Wpf.Ui.Controls.SymbolIcon PaletteIcon(Wpf.Ui.Controls.SymbolRegular symbol) => new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = symbol, FontSize = 20, Foreground = Res("TextSec"), VerticalAlignment = VerticalAlignment.Center
        };

        private Border PaletteRow(UIElement icon, string title, string sub, string hint, Action go)
        {
            var end = hint == null ? null : new TextBlock
            {
                Text = hint, Foreground = Res("TextSec"), FontSize = (double)FindResource("FontSmall"), VerticalAlignment = VerticalAlignment.Center
            };
            var row = new Border
            {
                MinHeight = 44, Padding = new Thickness(12, 4, 12, 4), CornerRadius = Radii.Sm, Background = Brushes.Transparent, Cursor = Cursors.Hand,
                Child = _pages.Row(icon, title, sub, end)
            };
            // Mysz przejmuje zaznaczenie, żeby na liście nigdy nie było dwóch podświetleń.
            row.MouseMove += (s, e) => SelectPalette(_paletteFlat.FindIndex(x => x.row == row));
            row.MouseLeftButtonUp += (s, e) => { e.Handled = true; go(); };
            return row;
        }

        private void AddPaletteRow(Panel group, Border row, Action go)
        {
            group.Children.Add(row);
            _paletteFlat.Add((row, go));
        }

        // Góra/Dół po płaskiej liście wierszy (sesje -> serwery -> polecenia), z zawijaniem.
        private void MovePaletteSel(int dir)
        {
            if (_paletteFlat.Count == 0) return;
            SelectPalette(_paletteSel < 0
                ? (dir > 0 ? 0 : _paletteFlat.Count - 1)
                : ((_paletteSel + dir) % _paletteFlat.Count + _paletteFlat.Count) % _paletteFlat.Count);
            _paletteFlat[_paletteSel].row.BringIntoView();
        }

        private void SelectPalette(int index)
        {
            if (index == _paletteSel) return;
            if (_paletteSel >= 0 && _paletteSel < _paletteFlat.Count) _paletteFlat[_paletteSel].row.Background = Brushes.Transparent;
            _paletteSel = index;
            if (index >= 0) _paletteFlat[index].row.Background = Res("Elevated");
        }

        // ---------- Snippety komend ----------

        // Zapisana komenda wysyłana do terminala kliknięciem albo skrótem. Treść przechodzi przez
        // podstawienie zmiennych serwera, więc jeden wpis („ssh {user}@{host}", „tail -f /var/log/…")
        // działa na wszystkich maszynach zamiast kopii per serwer.

        private readonly List<(Border row, Brush rest, Action go)> _snipFlat = new List<(Border, Brush, Action)>();
        private int _snipSel = -1;
        private Action _snipFirstAction;
        // Lista wczytana raz na otwarcie popupu. Filtrowanie przebudowuje wiersze przy KAŻDYM znaku,
        // więc czytanie pliku w BuildSnippetList byłoby odczytem z dysku na literę.
        private List<Models.CommandSnippet> _snips = new List<Models.CommandSnippet>();
        // Sesja, z której otwarto listę — wybór z popupu ma trafić tam, gdzie naciśnięto skrót, nawet
        // jeśli w międzyczasie aktywna stała się inna karta.
        private Session _snipFrom;

        // Cel wysyłki. Skrót naciśnięty W TERMINALU wskazuje swoją sesję wprost — i to ona wygrywa, bo
        // przy widoku dzielonym klawiatura może być w karcie, która nie jest aktywna. Bez wskazania
        // bierzemy aktywną kartę. Sesje w oderwanych oknach (SessionWindow) to wyłącznie RDP — nie mają
        // terminala, więc nie ma czego tam szukać.
        private Session SnippetTarget(Session from = null)
        {
            if (from != null && from.IsTerm && from.Connected) return from;
            return (_active != null && _active.IsTerm && _active.Connected) ? _active : null;
        }

        internal void OpenSnippets(Session from = null)
        {
            var target = SnippetTarget(from);
            _snipFrom = target;
            if (target == null) { SetStatus(L("S.snip.noterm"), StatusKind.Info); return; }

            _snips = SnippetStore.Load();
            SnipTarget.Text = string.Format(L("S.snip.target"), target.Server?.Name ?? "");
            SnippetSearch.Text = "";
            BuildSnippetList("");
            SnippetPopup.IsOpen = true;
            SnippetSearch.Dispatcher.BeginInvoke(new Action(() => SnippetSearch.Focus()), DispatcherPriority.Input);
        }

        private void SnippetSearch_TextChanged(object sender, TextChangedEventArgs e) => BuildSnippetList(SnippetSearch.Text);

        private void SnippetSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Down) { MoveSnipSel(1); e.Handled = true; }
            else if (e.Key == Key.Up) { MoveSnipSel(-1); e.Handled = true; }
            else if (e.Key == Key.Enter)
            {
                var go = (_snipSel >= 0 && _snipSel < _snipFlat.Count) ? _snipFlat[_snipSel].go : _snipFirstAction;
                if (go != null) { go(); e.Handled = true; }
            }
            else if (e.Key == Key.Escape) { SnippetPopup.IsOpen = false; e.Handled = true; }
        }

        private void BuildSnippetList(string filter)
        {
            SnipList.Children.Clear();
            SnipManageHost.Children.Clear();
            _snipFlat.Clear();
            _snipSel = -1;
            _snipFirstAction = null;

            var all = _snips;
            string f = (filter ?? "").Trim();

            // Ranking ten sam co w palecie poleceń: dokładne > prefiks > granica słowa > podciąg.
            // Szukamy i po nazwie, i po treści — komendę pamięta się częściej niż nadaną jej nazwę.
            var matched = all
                .Select(x => new { x, score = Math.Max(Core.CommandPalette.Score(x.Name ?? "", f),
                                                       Core.CommandPalette.Score(x.Command ?? "", f)) })
                .Where(x => x.score >= 0)
                .OrderByDescending(x => x.score)
                .ToList();

            if (all.Count == 0) SnipList.Children.Add(SnippetHint(L("S.snip.empty")));
            else if (matched.Count == 0) SnipList.Children.Add(SnippetHint(L("S.snip.nomatch")));

            foreach (var m in matched)
            {
                var snip = m.x;
                // Numer skrótu bierze się z pozycji w PEŁNEJ liście, nie w przefiltrowanej — inaczej
                // filtrowanie zmieniałoby przypisanie klawiszy w trakcie patrzenia na nie.
                int number = all.IndexOf(snip) + 1;
                var from = _snipFrom;
                Action go = () => { SnippetPopup.IsOpen = false; SendSnippet(snip, from); };
                if (_snipFirstAction == null) _snipFirstAction = go;
                var row = (Border)BuildSnippetRow(snip, number <= 9 ? number.ToString() : "", go);
                SnipList.Children.Add(row);
                _snipFlat.Add((row, row.Background, go));
            }

            SnipManageHost.Children.Add(BuildActionRow(L("S.snip.manage"),
                () => { SnippetPopup.IsOpen = false; ManageSnippets(); }));
        }

        // Wiersz „Zarządzaj…" pod listą snippetów.
        private FrameworkElement BuildActionRow(string label, Action onClick)
        {
            var row = new Border
            {
                Padding = new Thickness(7, 6, 7, 6),
                CornerRadius = Radii.Sm,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 1, 0, 1),
                Child = new TextBlock
                {
                    Text = label, Foreground = Res("TextPrim"), FontSize = (double)TryFindResource("FontSmall"),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0)
                }
            };
            row.MouseEnter += (s, e) => row.Background = Res("Elevated");
            row.MouseLeave += (s, e) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (s, e) => { e.Handled = true; onClick(); };
            return row;
        }

        private FrameworkElement SnippetHint(string text) => new TextBlock
        {
            Text = text,
            Foreground = Res("TextTer"),
            FontSize = (double)TryFindResource("FontSmall"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 6, 8, 8)
        };

        // Wiersz: numer skrótu, nazwa i podgląd komendy. Komenda monospace i w JEDNYM wierszu — to ona
        // decyduje, czy wysyłamy to, co trzeba, a nazwa bywa myląca (np. dwa warianty tego samego).
        private FrameworkElement BuildSnippetRow(Models.CommandSnippet snip, string hotkey, Action onClick)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var num = new TextBlock
            {
                Text = hotkey,
                Foreground = Res("TextTer"),
                FontFamily = TryFindResource("Mono") as System.Windows.Media.FontFamily,
                FontSize = (double)TryFindResource("FontCaption"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(num, 0);
            grid.Children.Add(num);

            var text = new StackPanel();
            text.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(snip.Name) ? SnippetStore.FirstLine(snip.Command) : snip.Name,
                Foreground = Res("TextPrim"),
                FontSize = (double)TryFindResource("FontSmall"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            text.Children.Add(new TextBlock
            {
                Text = SnippetStore.FirstLine(snip.Command),
                Foreground = Res("TextTer"),
                FontFamily = TryFindResource("Mono") as System.Windows.Media.FontFamily,
                FontSize = (double)TryFindResource("FontCaption"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var row = new Border
            {
                Padding = new Thickness(7, 6, 7, 6),
                CornerRadius = Radii.Sm,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 1, 0, 1),
                Child = grid
            };
            row.MouseEnter += (s, e) => row.Background = Res("Elevated");
            row.MouseLeave += (s, e) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (s, e) => { e.Handled = true; onClick(); };
            return row;
        }

        private void MoveSnipSel(int dir)
        {
            if (_snipFlat.Count == 0) return;
            if (_snipSel >= 0 && _snipSel < _snipFlat.Count)
                _snipFlat[_snipSel].row.Background = _snipFlat[_snipSel].rest;
            _snipSel = ((_snipSel < 0 ? (dir > 0 ? -1 : 0) : _snipSel) + dir + _snipFlat.Count) % _snipFlat.Count;
            _snipFlat[_snipSel].row.Background = Res("Elevated");
        }

        /// <summary>Ctrl+Shift+1..9 w terminalu — snippet o tym numerze (pozycja na liście).</summary>
        internal void SendSnippetByNumber(int number, Session from = null)
        {
            var all = SnippetStore.Load();
            if (number < 1 || number > all.Count) { SetStatus(string.Format(L("S.snip.nonumber"), number), StatusKind.Info); return; }
            SendSnippet(all[number - 1], from);
        }

        // Wysyłka: podstaw zmienne serwera, zamień na strumień klawiszy i wpuść do transportu tak,
        // jakby użytkownik to wpisał (serwer odbije echo, komenda wejdzie do historii powłoki).
        private void SendSnippet(Models.CommandSnippet snip, Session from = null)
        {
            var target = SnippetTarget(from);
            if (target == null) { SetStatus(L("S.snip.noterm"), StatusKind.Info); return; }

            string expanded = Core.SnippetVars.Expand(snip.Command, target.Server);
            target.Term.SendText(Core.SnippetVars.ToKeystrokes(expanded, snip.SendEnter));
            target.Term.FocusTerminal();
            SetStatus(string.Format(L("S.snip.sent"),
                string.IsNullOrWhiteSpace(snip.Name) ? SnippetStore.FirstLine(snip.Command) : snip.Name), StatusKind.Ok);
        }

        internal void ManageSnippets()
        {
            var win = new SnippetWindow { Owner = this };
            win.ShowDialog();
            _snips = SnippetStore.Load();   // popup mógł zostać otwarty ponownie z tej samej listy
        }

        // Przełącz motyw Ciemny <-> Jasny z palety (System też ląduje w Ciemny/Jasny). Bez round-tripu przez combo
        // Ustawień (jego handler czyta też język/styl listy — mogłoby je nadpisać, gdy Ustawienia nie były otwarte).
        private void ToggleTheme()
        {
            _settings.Theme = _settings.Theme == "Light" ? "Dark" : "Light";
            ThemeManager.Apply(_settings.Theme, _settings.AccentColor, _settings.ThemeVariantDark, _settings.ThemeVariantLight);
            RenderTree(SearchBox.Text);   // wiersze/karty zależą od motywu
            RebuildTabStrip();
            RefreshThemedViews();
            QueueSettingsSave();
        }

        private void BuildFlyoutLists(string filter)
        {
            filter = (filter ?? "").Trim().ToLowerInvariant();
            FlyoutSessions.Children.Clear();
            FlyoutServers.Children.Clear();

            foreach (var s in _sessions)
            {
                if (!RdpUtils.MatchesFilter(s.Server, filter)) continue;
                var dot = s.Connected ? ServerStatus.Online : ServerStatus.Offline;
                var session = s;
                // Aktywuj KONKRETNĄ sesję (przy duplikatach HandleFlyoutClick trafiałby zawsze w pierwszą).
                FlyoutSessions.Children.Add(BuildFlyoutRow(s.Server, dot, s == _active, () =>
                {
                    Activate(session);
                    FsPopup.IsOpen = false;
                    CollapseFlyout();
                }));
            }

            foreach (var server in _vm.Servers)
            {
                if (!RdpUtils.MatchesFilter(server, filter)) continue;
                var srv = server;
                FlyoutServers.Children.Add(BuildFlyoutRow(server, server.Status, false, () => HandleFlyoutClick(srv)));
            }
        }

        private FrameworkElement BuildFlyoutRow(ServerInfo server, ServerStatus dotStatus, bool isActive, Action onClick)
        {
            var row = new Border
            {
                Padding = new Thickness(7, 6, 7, 6),
                CornerRadius = Radii.Sm,
                Background = isActive ? Res("AccentSoft") : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 1, 0, 1)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new Border
            {
                Width = 18, Height = 18, CornerRadius = Radii.Xs, Background = AvatarBrush(server),
                Child = new TextBlock
                {
                    Text = ServerInitials(server), Foreground = AvatarInk(AvatarBrush(server)), FontSize = 9.5, FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(avatar, 0);
            grid.Children.Add(avatar);

            var name = new TextBlock
            {
                Text = server.Name, Foreground = Res("TextPrim"), FontSize = (double)TryFindResource("FontSmall"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);

            // Ten sam znacznik co w liście serwerów — kształt plus kolor. Zostawienie tu samej kropki
            // znosiłoby sens kształtów gdzie indziej: użytkownik uczyłby się dwóch kodów naraz.
            var dot = StatusGlyph.Host();
            var (shape, key) = StatusGlyph.For(dotStatus);
            StatusGlyph.Set(dot, shape, Res(key));
            System.Windows.Automation.AutomationProperties.SetName(dot, StatusLabel(dotStatus));
            Grid.SetColumn(dot, 2);
            grid.Children.Add(dot);

            row.Child = grid;
            row.MouseEnter += (s, e) => { if (!isActive) row.Background = Res("Elevated"); };
            row.MouseLeave += (s, e) => { if (!isActive) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += (s, e) => { e.Handled = true; onClick(); };
            return row;
        }

        private void HandleFlyoutClick(ServerInfo server)
        {
            var existing = _sessions.Find(x => x.Server == server);
            if (existing != null)
            {
                Activate(existing);            // przełącz — zostajemy w pełnym ekranie
                FsPopup.IsOpen = false;
                CollapseFlyout();
                return;
            }

            OpenServer(server);                // nowa zakładka + aktywacja (wczytuje też zapisane hasło)
            var s = _active;
            FsPopup.IsOpen = false;
            CollapseFlyout();

            // Konto Windows/zapisane hasło łączą od razu; brak poświadczeń -> formularz w karcie (działa też w pełnym ekranie).
            BeginConnect(s);
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // Sonda diagnostyczna podświetlenia ikon paska kart — PRZED F1/F11, bo te nie patrzą na
            // modyfikatory. Ctrl+Shift jest wymagane, więc zwykła praca aplikacji nie jest ruszona.
            // Szczegóły i sposób odczytu: Diagnostics/HoverProbe.cs.
            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                // Ten sam skrót co w terminalu (tam łapie go strona, bo WebView2 nie przepuszcza klawiszy
                // do WPF) — żeby lista snippetów otwierała się identycznie z karty i z samego terminala.
                if (e.Key == Key.K) { OpenSnippets(); e.Handled = true; return; }
                if (e.Key == Key.F12) { Diagnostics.HoverProbe.Toggle(this); e.Handled = true; return; }
                if (e.Key == Key.F11) { Diagnostics.HoverProbe.ToggleForcedHover(this); e.Handled = true; return; }
                if (e.Key == Key.F10)
                {
                    // Diagnostyka (nie ścieżka użytkownika) — bez klucza tłumaczeń, surowy MessageBox.
                    AppMessage.Show(this, "Zapisano próbkę:\n" + Diagnostics.HoverProbe.Dump(this),
                                    "Sonda hover", MessageBoxButton.OK, MessageBoxImage.Information);
                    e.Handled = true; return;
                }
            }

            // F1 = ściąga ze skrótami; Esc zamyka ją, zanim zajmie się nim pełny ekran.
            if (e.Key == Key.F1) { ShortcutsPopup.IsOpen = !ShortcutsPopup.IsOpen; e.Handled = true; return; }
            if (e.Key == Key.Escape && ShortcutsPopup.IsOpen) { ShortcutsPopup.IsOpen = false; e.Handled = true; return; }

            if (e.Key == Key.F11) { _fs.ToggleFullscreen(); return; }
            if (e.Key == Key.Escape && _isFullscreen) { _fs.ToggleFullscreen(); return; }

            var mods = Keyboard.Modifiers;

            // Alt+1..9 -> skok do zakładki (Alt zamienia e.Key na Key.System, cyfra jest w SystemKey).
            if ((mods & ModifierKeys.Alt) != 0)
            {
                int n = DigitIndex(e.Key == Key.System ? e.SystemKey : e.Key);
                if (n >= 0) { ActivateByIndex(n); e.Handled = true; }
                return;
            }

            if ((mods & ModifierKeys.Control) != 0)
            {
                if (e.Key == Key.Tab) { CycleSession((mods & ModifierKeys.Shift) != 0 ? -1 : 1); e.Handled = true; }
                else if (e.Key == Key.W) { if (_active != null) RequestCloseSession(_active); e.Handled = true; }
                else if (e.Key == Key.F) { FocusServerSearch(); e.Handled = true; }
                else if (e.Key == Key.K || e.Key == Key.P) { OpenCommandPalette(); e.Handled = true; }   // Ctrl+P: wcześniejszy skrót
                else if (e.Key == Key.D0 || e.Key == Key.NumPad0) { ZoomTo(1.0); e.Handled = true; }
                else if (e.Key == Key.OemPlus || e.Key == Key.Add) { ZoomTo(_settings.UiScale + 0.1); e.Handled = true; }
                else if (e.Key == Key.OemMinus || e.Key == Key.Subtract) { ZoomTo(_settings.UiScale - 0.1); e.Handled = true; }
            }
        }

        // Zwraca 0-based indeks zakładki dla klawiszy 1..9 (górny rząd i NumPad), inaczej -1.
        private static int DigitIndex(Key k)
        {
            if (k >= Key.D1 && k <= Key.D9) return k - Key.D1;
            if (k >= Key.NumPad1 && k <= Key.NumPad9) return k - Key.NumPad1;
            return -1;
        }

        private void ActivateByIndex(int i)
        {
            if (i >= 0 && i < _sessions.Count) Activate(_sessions[i]);
        }

        private void CycleSession(int dir)
        {
            if (_sessions.Count == 0) return;
            int idx = _active == null ? -1 : _sessions.IndexOf(_active);
            idx = ((idx + dir) % _sessions.Count + _sessions.Count) % _sessions.Count;
            Activate(_sessions[idx]);
        }

        // ---------- Pomocnicze ----------

        // Szybkie połączenie: łączy od razu, BEZ zapisywania serwera na liście (sesja tymczasowa).
        private void QuickConnect_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new InputDialog(L("S.quickConnect"),
                L("S.prompt.quickconnect.label"), "") { Owner = this };
            if (dlg.ShowDialog() != true) return;
            QuickConnectFromText(dlg.Value);
        }

        // Wspólna ścieżka szybkiego łączenia (dialog z paska bocznego oraz pole w pustym stanie kanwy).
        private void QuickConnectFromText(string text)
        {
            var (host, port, user, domain) = RdpUtils.ParseQuickConnect(text, _settings.DefaultPort);
            if (string.IsNullOrWhiteSpace(host)) return;

            var srv = new ServerInfo
            {
                Name = host, Host = host, Port = port, Username = user, Domain = domain,
                Group = L("S.group.quick"), Status = ServerStatus.Offline
            };
            srv.Initials = RdpUtils.MakeInitials(srv.Name);

            // Tymczasowy — nie trafia do _vm.Servers ani do JSON; otwieramy sesję i łączymy
            // (jeśli brak poświadczeń, zapyta o nie prompt).
            LaunchServer(srv, autoConnect: true, forceNew: true);
        }

        private void AddServer_Click(object sender, RoutedEventArgs e)
        {
            // Pusta grupa = domyślny „kosz" lokalizowany przy wyświetlaniu (RenderTree), nie zapisujemy tu nazwy PL.
            // Domyślne przekierowania z Ustawień → Połączenie (nowe serwery; „dyski" obejmują też drukarki).
            var server = new ServerInfo
            {
                Group = "", Status = ServerStatus.Offline, Port = _settings.DefaultPort,
                RedirectClipboard = _settings.DefaultRedirectClipboard,
                RedirectDrives = _settings.DefaultRedirectDrives,
                RedirectPrinters = _settings.DefaultRedirectDrives
            };
            AddServer(server);
        }

        /// <summary>Okno nowego serwera z podanymi danymi na start (pusty albo np. urządzenie z Tailscale).</summary>
        internal void AddServer(ServerInfo server)
        {
            var dlg = new ServerEditWindow(server, "", _credProfiles, _vm.Servers) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                _vm.Add(server);
                PersistServers();
                SaveCredential(server, dlg.EnteredPassword);
                RenderTree(SearchBox.Text);
                CheckReachabilityAsync();
                // Wpis REST nie pokazuje się na liście serwerów — przełącz na widok REST, żeby było
                // widać, gdzie trafił (inaczej „dodałem i zniknęło").
                if (server.Protocol == RemoteProtocol.Rest) ShowView("Rest");
            }
        }

        // Import: modal z kartami źródeł (Compass §4.7). Modal zwraca wybór; właściwy import (z oknem
        // wyboru pliku) uruchamiamy tutaj, żeby dialog należał do MainWindow.
        private void OpenImport_Click(object sender, RoutedEventArgs e)
        {
            var w = new ImportWindow { Owner = this };
            if (w.ShowDialog() != true) return;
            switch (w.Selected)
            {
                case "mstsc": ImportMstsc_Click(this, null); break;
                case "sshconfig": ImportSshConfig(); break;
                case "rdp": ImportRdp_Click(this, null); break;
                case "mrng": ImportMrng_Click(this, null); break;
                case "rdcman": ImportRdg_Click(this, null); break;
                case "rdm": ImportRdm_Click(this, null); break;
                case "filezilla": ImportFileZilla_Click(this, null); break;
                case "protonpass": ImportProtonPass(); break;
                case "postman": ImportPostman_Click(this, null); break;
            }
        }

        private void ImportMrng_Click(object sender, RoutedEventArgs e)
            => ImportExternal(L("S.dlg.importmrng.title"), L("S.dlg.mrng.filter"),
                text => ExternalImport.ParseMRemoteNg(text));

        private void ImportRdg_Click(object sender, RoutedEventArgs e)
            => ImportExternal(L("S.dlg.importrdg.title"), L("S.dlg.rdg.filter"),
                text => ExternalImport.ParseRdcMan(text, _settings.DefaultPort));

        private void ImportRdm_Click(object sender, RoutedEventArgs e)
            => ImportExternal(L("S.dlg.importrdm.title"), L("S.dlg.rdm.filter"),
                text => ExternalImport.ParseRdm(text));

        private void ImportFileZilla_Click(object sender, RoutedEventArgs e)
            => ImportExternal(L("S.dlg.importfz.title"), L("S.dlg.fz.filter"),
                text => ExternalImport.ParseFileZilla(text),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileZilla"));

        // Import kolekcji Postman: tworzy JEDEN wpis REST (= kolekcja) i zasila jego drzewo w rest.json.
        // Sekrety (Bearer/Basic) → Credential Manager. Inaczej niż ImportExternal (który dodaje wiele serwerów).
        // Plik ŚRODOWISKA (eksport env Postmana: ma „values", brak „item") też jest tu obsługiwany — karta
        // importu obiecuje „kolekcje i środowiska", a parser kolekcji wywalał się na env-eksporcie.
        private void ImportPostman_Click(object sender, RoutedEventArgs e)
        {
            string title = L("S.dlg.importpostman.title");
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = L("S.dlg.postman.filter") };
            if (dlg.ShowDialog(this) != true) return;

            string text;
            try { text = System.IO.File.ReadAllText(dlg.FileName); }
            catch (Exception ex)
            {
                AppMessage.Show(string.Format(L("S.msg.importrdp.fail"), System.IO.Path.GetFileName(dlg.FileName)) + "\n" + ex.Message,
                    title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (TryImportPostmanEnvironment(text)) return;

            Core.PostmanImport.Result res;
            try { res = Core.PostmanImport.Parse(text); }
            catch (Exception ex)
            {
                AppMessage.Show(string.Format(L("S.msg.importrdp.fail"), System.IO.Path.GetFileName(dlg.FileName)) + "\n" + ex.Message,
                    title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.RequestCount == 0)
            {
                AppMessage.Show(L("S.msg.postman.empty"), title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var entry = new ServerInfo
            {
                Name = res.Name,
                Protocol = RemoteProtocol.Rest,
                Host = "",
                Group = "HTTP",   // kolekcje zbierają się w grupie HTTP w drzewie serwerów
                Initials = RdpUtils.MakeInitials(res.Name)
            };
            _vm.Add(entry);

            // Środowiska z importu są teraz GLOBALNE — przenieś je do wspólnego store (ActiveEnvironmentId
            // kolekcji wskazuje ich Id, więc wybór po imporcie działa). Wyczyść z kolekcji, by nie dublować w rest.json.
            if (res.Collection.Environments.Count > 0)
            {
                var envs = EnvironmentStore.Load();
                foreach (var env in res.Collection.Environments)
                    if (!envs.Any(x => x.Id == env.Id)) envs.Add(env);
                EnvironmentStore.Save(envs);
                res.Collection.Environments.Clear();
            }

            RestStore.Put(entry.Id, res.Collection);
            int secrets = 0;
            foreach (var kv in res.Secrets)
                if (!string.IsNullOrEmpty(kv.Value)) { CredentialStore.TrySave(kv.Key, "", kv.Value); secrets++; }
            // Sekret auth CAŁEJ kolekcji — cel liczony z Id nowego wpisu (importer go nie znał).
            if (!string.IsNullOrEmpty(res.CollectionSecret)
                && CredentialStore.TrySave("RdpManager:restcoll:" + entry.Id, "", res.CollectionSecret)) secrets++;

            PersistServers();
            RenderTree(SearchBox.Text);
            SetStatus(string.Format(L("S.st.imported"), 1), StatusKind.Ok);

            AppMessage.Show(
                string.Format(L("S.msg.postman.done"), res.RequestCount, res.Collection.Folders.Count)
                + (secrets > 0 ? "\n" + string.Format(L("S.msg.import.withpass"), secrets) : ""),
                title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // Rozpoznaje eksport ŚRODOWISKA Postmana (obiekt z „values", bez „item") i importuje go do
        // globalnego EnvironmentStore. true = plik obsłużony (wołający nie próbuje parsera kolekcji).
        private bool TryImportPostmanEnvironment(string text)
        {
            if (!Core.PostmanImport.LooksLikeEnvironment(text)) return false;   // nie env → parser kolekcji

            var env = Core.PostmanImport.ParseEnvironment(text, out var blanked);
            var envs = EnvironmentStore.Load();
            // Unikalna nazwa (jak w RestEnvWindow) — import dwa razy nie tworzy dwóch „Production".
            string baseName = string.IsNullOrWhiteSpace(env.Name) ? L("S.rest.env.newenv") : env.Name.Trim();
            var names = new HashSet<string>(envs.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            env.Name = baseName;
            for (int i = 2; names.Contains(env.Name); i++) env.Name = baseName + " " + i;
            envs.Add(env);
            EnvironmentStore.Save(envs);
            // Uaktywnij zaimportowane środowisko globalnie — {{zmienne}} działają od razu, bez ręcznego wyboru.
            EnvironmentStore.SetActiveId(env.Id);
            RefreshOpenRestConsoles();
            if (_restMode) RefreshRestEnvChip();

            string msg = string.Format(L("S.rest.env.imported"), env.Name);
            if (blanked.Count > 0)
                msg += "\n\n" + string.Format(L("S.rest.env.import.secretswarn"), string.Join(", ", blanked));
            AppMessage.Show(msg, L("S.rest.env.importtitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }

        // Wspólny przebieg importu z innego menedżera: plik → parser → dedup po host:port:login → zapis.
        // Hasła nie są przenoszone (mRemoteNG/RDCMan szyfrują je własnymi kluczami).
        private void ImportExternal(string title, string filter, Func<string, ExternalImport.Result> parse, string initialDir = null)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter };
            if (!string.IsNullOrEmpty(initialDir) && System.IO.Directory.Exists(initialDir)) dlg.InitialDirectory = initialDir;
            if (dlg.ShowDialog(this) != true) return;

            ExternalImport.Result result;
            try { result = parse(System.IO.File.ReadAllText(dlg.FileName)); }
            catch (Exception ex)
            {
                AppMessage.Show(
                    string.Format(L("S.msg.importrdp.fail"), System.IO.Path.GetFileName(dlg.FileName)) + "\n" + ex.Message,
                    title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var newServers = ExternalImport.NewServers(_vm.Servers, result);
            int added = 0, skipped = result.Servers.Count - newServers.Count, withPass = 0;
            foreach (var srv in newServers)
            {
                _vm.Add(srv);
                added++;
                if (result.Passwords.TryGetValue(srv.Id, out var pw) && !string.IsNullOrEmpty(pw))
                {
                    srv.SavePassword = true;
                    SaveCredential(srv, pw);   // hasło → Credential Manager (DPAPI), nigdy do JSON
                    withPass++;
                }
            }

            if (added > 0)
            {
                PersistServers();
                RenderTree(SearchBox.Text);
                CheckReachabilityAsync();
                SetStatus(string.Format(L("S.st.imported"), added), StatusKind.Ok);
            }

            AppMessage.Show(
                string.Format(L("S.st.imported"), added)
                + (skipped > 0 ? "\n" + string.Format(L("S.msg.mstsc.skipped"), skipped) : "")
                + (result.UnsupportedProtocol > 0
                    ? "\n" + string.Format(L("S.msg.import.unsupported"), result.UnsupportedProtocol) : "")
                + "\n\n" + (withPass > 0 ? string.Format(L("S.msg.import.withpass"), withPass) : L("S.msg.import.nopass")),
                title, MessageBoxButton.OK,
                added > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        private sealed class DiskFiles : Core.SshConfig.IFiles
        {
            public string Home { get; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
            public bool Exists(string path) => System.IO.File.Exists(path);
            public string Read(string path)
            {
                try { return System.IO.File.ReadAllText(path); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
            }
            public IEnumerable<string> Glob(string pattern)
            {
                try
                {
                    string dir = System.IO.Path.GetDirectoryName(pattern);
                    return System.IO.Directory.Exists(dir) ? System.IO.Directory.GetFiles(dir, System.IO.Path.GetFileName(pattern)).OrderBy(f => f, StringComparer.Ordinal).ToList() : new List<string>();
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException) { return new List<string>(); }
            }
        }

        // Plik jest zwykle w stałym miejscu, więc pytamy o niego dopiero, gdy go tam nie ma.
        /// <summary>Hasła z pliku eksportu Proton Pass do Menedżera poświadczeń. Waypoint niczego z pliku nie zapisuje poza wybranymi hasłami.</summary>
        private void ImportProtonPass()
        {
            string title = L("S.proton.title");
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = L("S.proton.filter") };
            if (dlg.ShowDialog(this) != true) return;
            List<Core.ProtonPassExport.Login> logins;
            try { logins = Core.ProtonPassExport.Read(System.IO.File.ReadAllBytes(dlg.FileName), dlg.FileName); }
            catch (Core.ProtonPassExport.UnreadableException ex) { AppMessage.Show(L(ex.Encrypted ? "S.proton.encrypted" : "S.proton.unrecognized"), title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { AppMessage.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            var targets = Core.ProtonPassExport.Targets(_vm.Servers, _credProfiles);
            var matches = Core.ProtonPassExport.FindMatches(targets, logins);
            string Saved(string id) => CredentialStore.TryRead(CredTargetOf(id), out var p) ? p ?? "" : "";
            int same = matches.RemoveAll(m => Saved(m.Target.Id) is { Length: > 0 } p && m.Logins.Any(l => l.Password == p));
            if (matches.Count == 0)
            {
                AppMessage.Show(same > 0 ? L("S.proton.uptodate") : string.Format(L("S.proton.nomatch"), logins.Count), title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var rest = new List<string>();
            if (same > 0) rest.Add(string.Format(L("S.proton.same"), same));
            if (targets.Count - matches.Count - same is > 0 and var none) rest.Add(string.Format(L("S.proton.rest"), none));
            var w = new ProtonPassImportWindow(matches, matches.Select(m => m.Target.Id).Where(id => Saved(id).Length > 0).ToHashSet(), string.Join(" ", rest)) { Owner = this };
            if (w.ShowDialog() != true) return;

            int saved = 0;
            foreach (var (target, login) in w.Chosen)
            {
                if (_credProfiles.FirstOrDefault(p => "profile:" + p.Id == target.Id) is { } profile)
                {
                    if (CredentialStore.TrySave(profile.CredTarget, profile.Username, login.Password)) saved++;
                    continue;
                }
                var s = _vm.Servers.FirstOrDefault(x => x.Id == target.Id);
                if (s == null) continue;
                if (string.IsNullOrWhiteSpace(s.Username) && s.Protocol != RemoteProtocol.Vnc)
                {
                    int i = login.Name.LastIndexOf('\\');
                    s.Username = login.Name.Substring(i + 1);
                    if (i > 0 && s.Protocol == RemoteProtocol.Rdp && string.IsNullOrWhiteSpace(s.Domain)) s.Domain = login.Name.Substring(0, i);
                }
                if (!CredentialStore.TrySave(s.CredTarget, s.Username, login.Password)) continue;
                s.SavePassword = true;
                saved++;
            }
            PersistServers();
            RenderTree(SearchBox.Text);
            if (saved < w.Chosen.Count) WarnCredSaveFailed();
            if (AppMessage.Show(string.Format(L("S.proton.saved"), saved) + "\n\n" + L("S.proton.delete"), title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { System.IO.File.Delete(dlg.FileName); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { AppMessage.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private string CredTargetOf(string id) => _credProfiles.FirstOrDefault(p => "profile:" + p.Id == id)?.CredTarget ?? _vm.Servers.FirstOrDefault(s => s.Id == id)?.CredTarget ?? "";

        private void ImportSshConfig()
        {
            var files = new DiskFiles();
            string path = files.Home + "/.ssh/config";
            if (!files.Exists(path))
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Title = L("S.sshcfg.title") };
                if (dlg.ShowDialog(this) != true) return;
                path = dlg.FileName;
            }
            var r = Core.SshConfig.Import(files, path, _vm.Servers, defaultKeys: true);
            foreach (var s in r?.Servers ?? new List<ServerInfo>())
            {
                s.PrivateKeyPath = s.PrivateKeyPath.Replace('/', '\\');
                s.Initials = RdpUtils.MakeInitials(s.Name);
                _vm.Add(s);
            }
            bool any = r?.Servers.Count > 0;
            if (any)
            {
                PersistServers();
                RenderTree(SearchBox.Text);
                CheckReachabilityAsync();
            }
            var lines = new List<string> { any ? string.Format(L("S.st.imported"), r.Servers.Count) : L("S.sshcfg.none") };
            if (r?.AlreadyOnList > 0) lines.Add(string.Format(L("S.sshcfg.already"), r.AlreadyOnList));
            if (r?.Git > 0) lines.Add(string.Format(L("S.sshcfg.git"), r.Git));
            if (r?.ProxyCommands.Count > 0) lines.Add(string.Format(L("S.sshcfg.proxy"), string.Join(", ", r.ProxyCommands)));
            AppMessage.Show(string.Join("\n", lines), L("S.sshcfg.title"), MessageBoxButton.OK, any ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        private void ImportRdp_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = L("S.dlg.importrdp.title"),
                Filter = L("S.dlg.rdp.filterAll"),
                Multiselect = true
            };
            if (dlg.ShowDialog(this) != true) return;
            ImportRdpFiles(dlg.FileNames);
        }

        // Import plików .rdp — wspólne dla menu importu i upuszczenia na drzewo (drag&drop z Eksploratora).
        internal void ImportRdpFiles(IEnumerable<string> paths)
        {
            if (paths == null) return;
            int imported = 0;
            foreach (var path in paths)
            {
                try
                {
                    var server = RdpFile.Parse(System.IO.File.ReadAllText(path));
                    server.Group = L("S.group.imported");
                    if (string.IsNullOrWhiteSpace(server.Name))
                        server.Name = System.IO.Path.GetFileNameWithoutExtension(path);
                    server.Status = ServerStatus.Offline;
                    _vm.Add(server);
                    imported++;
                }
                catch (Exception ex)
                {
                    AppMessage.Show(string.Format(L("S.msg.importrdp.fail"), System.IO.Path.GetFileName(path)) + "\n" + ex.Message,
                        L("S.msg.importrdp.title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }

            if (imported > 0)
            {
                PersistServers();
                RenderTree(SearchBox.Text);
                CheckReachabilityAsync();
                SetStatus(string.Format(L("S.st.imported"), imported), StatusKind.Ok);
            }
        }


        // Zaciąga historię połączeń wbudowanego klienta RDP (mstsc) z rejestru: host (+ port) i ostatni login.
        // mstsc nie ma eksportu zbiorczego, więc to jest „jedno kliknięcie = wszystkie znane połączenia".
        private void ImportMstsc_Click(object sender, RoutedEventArgs e)
        {
            List<MstscEntry> entries;
            try { entries = MstscHistory.Read(); }
            catch (Exception ex)
            {
                AppMessage.Show(L("S.msg.mstsc.readfail") + "\n" + ex.Message,
                    L("S.msg.mstsc.title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (entries.Count == 0)
            {
                AppMessage.Show(L("S.msg.mstsc.none"),
                    L("S.msg.mstsc.title"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Dedup po host:port — nie duplikujemy już dodanych serwerów.
            var existing = new HashSet<string>(
                _vm.Servers.Select(s => (s.Host ?? "") + ":" + s.Port), StringComparer.OrdinalIgnoreCase);

            int added = 0, skipped = 0;
            foreach (var en in entries)
            {
                var (host, port) = RdpUtils.SplitHostPort(en.Address, _settings.DefaultPort);
                if (string.IsNullOrWhiteSpace(host)) continue;
                if (!existing.Add(host + ":" + port)) { skipped++; continue; }

                // Rozdziel ewentualne „DOMENA\user" na domenę i login (Waypoint trzyma je osobno).
                string domain = "", user = en.Username ?? "";
                int bs = user.IndexOf('\\');
                if (bs > 0) { domain = user.Substring(0, bs); user = user.Substring(bs + 1); }

                var srv = new ServerInfo
                {
                    Name = host,
                    Host = host,
                    Port = port,
                    Username = user,
                    Domain = domain,
                    Group = L("S.group.imported.mstsc"),
                    Status = ServerStatus.Offline
                };
                srv.Initials = RdpUtils.MakeInitials(srv.Name);
                _vm.Add(srv);
                added++;
            }

            if (added > 0)
            {
                PersistServers();
                RenderTree(SearchBox.Text);
                CheckReachabilityAsync();
                SetStatus(string.Format(L("S.st.importedMstsc"), added), StatusKind.Ok);
            }

            AppMessage.Show(
                string.Format(L("S.msg.mstsc.summary"), added) +
                (skipped > 0 ? "\n" + string.Format(L("S.msg.mstsc.skipped"), skipped) : "") +
                "\n\n" + L("S.msg.mstsc.nopass"),
                L("S.msg.mstsc.title"), MessageBoxButton.OK,
                added > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        internal void ExportRdp(ServerInfo server)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("S.dlg.exportrdp.title"),
                Filter = L("S.dlg.rdp.filter"),
                FileName = MakeSafeFileName(server.Name ?? server.Host ?? "serwer") + ".rdp"
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                System.IO.File.WriteAllText(dlg.FileName, RdpFile.Serialize(server));
                SetStatus(string.Format(L("S.st.exported"), System.IO.Path.GetFileName(dlg.FileName)), StatusKind.Ok);
            }
            catch (Exception ex)
            {
                AppMessage.Show(L("S.msg.exportrdp.fail") + "\n" + ex.Message,
                    L("S.msg.exportrdp.title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static string MakeSafeFileName(string name)
        {
            foreach (var c in System.IO.Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "serwer" : name;
        }

        // Duplikuje serwer: kopia wszystkich ustawień (nowy Id → osobny wpis w sejfie), nazwa z „(kopia)",
        // od razu otwiera edytor — szybkie dodanie przez skopiowanie i zmianę jednej rzeczy.
        internal void DuplicateServer(ServerInfo src)
        {
            // Kopia całego obiektu: wyliczanie pól gubiło te dodane później (profil, tagi, notatki, opcje FTP).
            var copy = src.ShallowClone();
            copy.Id = Guid.NewGuid().ToString("N");   // osobny CredTarget
            copy.Name = ((src.Name ?? "").Trim() + " " + L("S.copy.suffix")).Trim();
            copy.Tunnels = new List<string>(src.Tunnels ?? new List<string>());
            copy.Tags = new List<string>(src.Tags ?? new List<string>());
            copy.Pinned = false;
            copy.Status = ServerStatus.Offline;
            copy.LatencyMs = -1;

            string pw = "";
            if (src.SavePassword) CredentialStore.TryRead(src.CredTarget, out pw);

            var dlg = new ServerEditWindow(copy, pw, _credProfiles, _vm.Servers) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            _vm.Add(copy);
            if (copy.Protocol == RemoteProtocol.Rest) DuplicateRestData(src.Id, copy.Id);   // skopiuj też drzewo kolekcji
            PersistServers();
            SaveCredential(copy, dlg.EnteredPassword);
            RenderTree(SearchBox.Text);
            if (_restMode) BuildRestModule();   // duplikat kolekcji ma się pojawić w module
            CheckReachabilityAsync();
        }

        // Kopiuje dane kolekcji REST (rest.json) na nowy wpis: świeże Id żądań/folderów + przeniesione sekrety auth
        // (żądania, foldery — auth dziedziczone — i kolekcja jako całość, jeśli mają własne uwierzytelnianie).
        private void DuplicateRestData(string srcId, string dstId)
        {
            var copy = RestStore.DeepCopy(RestStore.For(srcId), out var reqMap, out var folderMap);
            foreach (var kv in reqMap)
                if (CredentialStore.TryRead("RdpManager:rest:" + kv.Key, out var sec) && !string.IsNullOrEmpty(sec))
                    CredentialStore.TrySave("RdpManager:rest:" + kv.Value, "", sec);
            foreach (var kv in folderMap)
                if (CredentialStore.TryRead("RdpManager:restfolder:" + kv.Key, out var sec) && !string.IsNullOrEmpty(sec))
                    CredentialStore.TrySave("RdpManager:restfolder:" + kv.Value, "", sec);
            if (CredentialStore.TryRead("RdpManager:restcoll:" + srcId, out var collSec) && !string.IsNullOrEmpty(collSec))
                CredentialStore.TrySave("RdpManager:restcoll:" + dstId, "", collSec);
            RestStore.Put(dstId, copy);
        }

        internal void EditServer(ServerInfo server)
        {
            string current = "";
            if (server.SavePassword) CredentialStore.TryRead(server.CredTarget, out current);

            var dlg = new ServerEditWindow(server, current, _credProfiles, _vm.Servers) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                PersistServers();
                SaveCredential(server, dlg.EnteredPassword);
                RenderTree(SearchBox.Text);
                if (_restMode) BuildRestModule();   // nazwa kolekcji mogła się zmienić
                CheckReachabilityAsync();

                // odśwież otwarte sesje tego serwera (etykiety zakładek + pasek aktywnej)
                RefreshTabTitles();
                _sm.ServerEdited(server);
                if (_active?.Server == server)
                {
                    UpdateToolbarMode();
                    FsName.Text = server.Name + " · " + server.Host;
                }
            }
        }

        internal void DeleteServer(ServerInfo server)
        {
            if (!AppMessage.Ask(L("S.msg.delete"), string.Format(L("S.msg.delete.title"), server.Name), L("S.m.delete"), danger: true))
                return;

            foreach (var open in _sessions.Where(x => x.Server == server).ToList())
                CloseSession(open);

            _vm.Remove(server);
            CredentialStore.Delete(server.CredTarget);
            CleanupRestData(server);   // wpis REST: kolekcja w rest.json + sekrety auth (inaczej sieroty)
            PersistServers();
            RenderTree(SearchBox.Text);
            if (_restMode) BuildRestModule();
            CheckReachabilityAsync();
        }

        // Usuwany wpis REST zostawiał sieroty: kolekcję w rest.json i sekrety auth żądań/folderów/kolekcji
        // w Credential Managerze (DeleteServer czyścił tylko CredTarget serwera). Sprzątamy komplet.
        private void CleanupRestData(ServerInfo server)
        {
            if (server.Protocol != RemoteProtocol.Rest) return;
            var coll = RestStore.For(server.Id);
            foreach (var r in coll.Requests) CredentialStore.Delete(r.AuthCredTarget);
            foreach (var f in coll.Folders) CredentialStore.Delete(f.AuthCredTarget);
            CredentialStore.Delete("RdpManager:restcoll:" + server.Id);
            RestStore.Remove(server.Id);
        }

        // Menu zbiorcze dla zaznaczonych serwerów (Ctrl/Shift+klik): przenieś N do grupy / usuń N.
        internal ContextMenu BuildBulkContextMenu(List<ServerInfo> servers)
        {
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = string.Format(L("S.m.bulk.count"), servers.Count), IsEnabled = false });
            menu.Items.Add(new Separator());

            var move = new MenuItem { Header = L("S.m.bulk.move") };
            foreach (var g in ExistingGroupNames())
            {
                string target = g;
                var mi = new MenuItem { Header = g };
                mi.Click += (s, e) => MoveServersToGroup(servers, target);
                move.Items.Add(mi);
            }
            if (move.Items.Count > 0) move.Items.Add(new Separator());
            var newGrp = new MenuItem { Header = L("S.m.bulk.move.new") };
            newGrp.Click += (s, e) =>
            {
                var dlg = new InputDialog(L("S.prompt.newgroup.title"), L("S.prompt.newgroup.label"), "") { Owner = this };
                if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value))
                    MoveServersToGroup(servers, dlg.Value.Trim());
            };
            move.Items.Add(newGrp);
            menu.Items.Add(move);

            menu.Items.Add(new Separator());
            var del = new MenuItem { Header = string.Format(L("S.m.bulk.delete"), servers.Count) };
            del.Click += (s, e) => DeleteServers(servers);
            menu.Items.Add(del);
            return menu;
        }

        // Nazwy istniejących (niepustych) grup — cel dla „przenieś do grupy". Kolejność pojawiania się.
        private List<string> ExistingGroupNames()
        {
            var names = new List<string>();
            foreach (var s in _vm.Servers)
                if (!string.IsNullOrWhiteSpace(s.Group) && !names.Contains(s.Group))
                    names.Add(s.Group);
            return names;
        }

        private void MoveServersToGroup(List<ServerInfo> servers, string group)
        {
            foreach (var s in servers) s.Group = group;
            PersistServers();
            RenderTree(SearchBox.Text);
        }

        // Usuwa wiele serwerów naraz (JEDNO potwierdzenie). Odzwierciedla czyszczenie z DeleteServer
        // (zamknięcie otwartych sesji + skasowanie poświadczeń z Credential Managera).
        private void DeleteServers(List<ServerInfo> servers)
        {
            if (servers.Count == 0) return;
            if (!AppMessage.Ask(L("S.msg.bulkdelete"), string.Format(L("S.msg.bulkdelete.title"), servers.Count), L("S.m.delete"), danger: true))
                return;

            foreach (var server in servers)
            {
                foreach (var open in _sessions.Where(x => x.Server == server).ToList())
                    CloseSession(open);
                _vm.Remove(server);
                CredentialStore.Delete(server.CredTarget);
                CleanupRestData(server);
            }
            PersistServers();
            RenderTree(SearchBox.Text);
            CheckReachabilityAsync();
        }

        internal void PersistServers()
        {
            ServerRepository.Save(_vm.Servers.ToList());
            _sync?.Request();
            if (_currentView == "Server") _pages.BuildServer();   // edycja albo usunięcie serwera pokazanego na stronie
        }

        private void PersistProfiles()
        {
            CredentialProfileRepository.Save(_credProfiles);
            _sync?.Request();
        }

        // ---------- Wspólna lista serwerów ----------

        private Services.SyncService _sync;

        /// <summary>Nanosi zmiany z innych komputerów. Istniejące obiekty zmieniamy w miejscu, bo trzymają je otwarte karty.</summary>
        internal void ApplySync(Core.SyncResult r)
        {
            // Pierwsze dołączenie: ten sam serwer ma już we wspólnej liście inne Id, więc hasło i odnośniki idą za nim.
            foreach (var (from, to) in r.ServerIds)
            {
                var server = _vm.FindById(from);
                if (server == null) continue;
                MoveCredential(server.CredTarget, "RdpManager:" + to, server.Username);
                server.Id = to;
                foreach (var ids in new[] { _settings.RecentIds, _settings.AutoConnectServerIds, _settings.LastOpenServerIds }.Concat(_tabs.GroupServerIds()))
                    for (int i = 0; i < ids.Count; i++) if (ids[i] == from) ids[i] = to;
            }
            foreach (var (from, to) in r.ProfileIds)
            {
                var profile = _credProfiles.FirstOrDefault(p => p.Id == from);
                if (profile == null) continue;
                MoveCredential(profile.CredTarget, "RdpManager:profile:" + to, profile.Username);
                profile.Id = to;
            }
            if (r.ServerIds.Count > 0) { _tabs.SaveTabGroups(); SettingsStore.Save(_settings); }

            if (r.RemovedServers.Count > 0)
            {
                try { Core.AtomicFile.WriteAllText(System.IO.Path.Combine(SettingsStore.Dir, "servers.before-sync.json"), System.Text.Json.JsonSerializer.Serialize(_vm.Servers.ToList())); }
                catch (System.IO.IOException) { /* kopia dodatkowa; zwykła .bak i tak powstaje */ }
                foreach (var id in r.RemovedServers) CredentialStore.Delete("RdpManager:" + id);
            }
            foreach (var id in r.RemovedProfiles) CredentialStore.Delete("RdpManager:profile:" + id);

            var servers = r.Servers.Select(json =>
            {
                var fresh = System.Text.Json.JsonSerializer.Deserialize<ServerInfo>(json);
                var known = _vm.FindById(fresh.Id);
                if (known == null || known.Name != fresh.Name) fresh.Initials = RdpUtils.MakeInitials(fresh.Name);
                if (known == null) return fresh;
                known.CopyFrom(fresh);
                return known;
            }).ToList();
            _credProfiles.Clear();
            _credProfiles.AddRange(r.Profiles.Select(json => System.Text.Json.JsonSerializer.Deserialize<CredentialProfile>(json)));
            _vm.LoadServers(servers);
            // Zapis wprost, bez PersistServers: to nie jest zmiana z tego komputera.
            ServerRepository.Save(servers);
            CredentialProfileRepository.Save(_credProfiles);

            RenderTree(SearchBox.Text);
            RefreshTabTitles();
            if (_currentView == "Server") _pages.BuildServer();
            else if (_currentView == "Dashboard") BuildDashboard();
            else if (_currentView == "Settings") { BuildProfilesList(); BuildAutoConnectList(); }
            CheckReachabilityAsync();
        }

        private static void MoveCredential(string from, string to, string user)
        {
            if (!CredentialStore.TryRead(from, out var password) || string.IsNullOrEmpty(password)) return;
            if (CredentialStore.TrySave(to, user, password)) CredentialStore.Delete(from);
        }

        private void ShowSyncState()
        {
            if (_sync == null) return;
            bool on = _sync.Enabled;
            SyncPath.Text = on ? _settings.SyncFolder : L("S.set.sync.sub");
            SyncStatus.Text = _sync.Status;
            SyncStatus.Visibility = on && _sync.Status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            SyncStatus.Foreground = Res(_sync.Failed ? "Danger" : "TextSec");
            SyncOn.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            SyncNow.Visibility = SyncOff.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void SyncOn_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L("S.set.sync.pick") };
            string cloud = Environment.GetEnvironmentVariable("OneDrive") ?? "";
            if (System.IO.Directory.Exists(cloud)) dlg.InitialDirectory = cloud;
            if (dlg.ShowDialog(this) != true) return;
            bool existed = System.IO.File.Exists(System.IO.Path.Combine(dlg.FolderName, Services.SyncService.FileName));
            SyncOn.IsEnabled = false;
            int? added = await _sync.EnableAsync(dlg.FolderName);
            SyncOn.IsEnabled = true;
            if (added == null) AppMessage.Show(_sync.Status, L("S.set.sync"), MessageBoxButton.OK, MessageBoxImage.Warning);
            else SetStatus(existed ? string.Format(L("S.sync.joined"), added) : L("S.sync.created"), StatusKind.Ok);
            ShowSyncState();
        }

        private async void SyncNow_Click(object sender, RoutedEventArgs e) => await _sync.RunAsync();

        private void SyncOff_Click(object sender, RoutedEventArgs e)
        {
            if (AppMessage.Ask(L("S.set.sync.off.note"), L("S.set.sync.off.title"), L("S.set.sync.off"))) _sync.Disable();
        }

        internal void SaveCredential(ServerInfo server, string password)
        {
            if (server.SavePassword && !string.IsNullOrEmpty(password))
            {
                if (!CredentialStore.TrySave(server.CredTarget, server.Username, password)) WarnCredSaveFailed();
            }
            else
                CredentialStore.Delete(server.CredTarget);   // nie zapisujemy / kasujemy stare
        }

        // Awatar serwera: własny kolor (hex) → gradient od koloru do jego ciemniejszego wariantu;
        // brak koloru → automatyczny wg grupy. Inicjały zawsze z NAZWY (nie ze starego zapisu z IP).
        internal Brush AvatarBrush(ServerInfo s)
        {
            if (s != null && !string.IsNullOrWhiteSpace(s.AvatarColor))
            {
                try
                {
                    var c = (Color)ColorConverter.ConvertFromString(s.AvatarColor);
                    var c2 = Color.FromRgb((byte)(c.R * 0.78), (byte)(c.G * 0.78), (byte)(c.B * 0.78));
                    var g = new LinearGradientBrush(c, c2, 45); g.Freeze();
                    return g;
                }
                catch { /* zły hex → fallback do grupy */ }
            }
            return AvatarBrush(s?.Group);
        }

        /// <summary>Kolor ikony serwera na liście i karcie: własny kolor serwera, a bez niego kolor protokołu.</summary>
        internal Brush ServerIconBrush(ServerInfo s) => string.IsNullOrWhiteSpace(s.AvatarColor) ? ProtocolBrush(s.Protocol) : AvatarBrush(s);

        internal static string ServerInitials(ServerInfo s) => RdpUtils.MakeInitials(s?.Name);

        // Inkaust czytelny na dowolnym kolorze awatara. Białe inicjały na WSZYSTKICH kolorach dawały
        // kontrast 2.16-4.42 — na bursztynie i zieleni tekst po prostu ginął, bo to kolory jasne.
        // Przyciemnienie palety naprawiłoby kontrast, ale bursztyn zrobiłby się brązem, a turkus
        // butelkową zielenią — kolor grupy przestałby być rozpoznawalny. Dlatego zmienną jest INKAUST,
        // nie tło: bierzemy ten z dwóch, który wypada lepiej. Najgorszy przypadek idzie z 2.16 na 4.31.
        // Konsekwencja jest widoczna i zamierzona: część awatarów ma teraz ciemne inicjały zamiast białych.
        private static readonly Brush AvatarInkLight = Brushes.White;
        private static readonly Brush AvatarInkDark = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x20));

        internal static Brush AvatarInk(Brush background)
        {
            // Punkt odniesienia = środek gradientu: tam leżą inicjały. Dla pędzla jednolitego — jego kolor.
            Color c;
            if (background is LinearGradientBrush g && g.GradientStops.Count >= 2)
            {
                Color a = g.GradientStops[0].Color, b = g.GradientStops[g.GradientStops.Count - 1].Color;
                c = Color.FromRgb((byte)((a.R + b.R) / 2), (byte)((a.G + b.G) / 2), (byte)((a.B + b.B) / 2));
            }
            else if (background is SolidColorBrush sb) c = sb.Color;
            else return AvatarInkLight;

            // Reguła („biel, chyba że ciemny jest wyraźnie lepszy") siedzi w ColorMath.PrefersDarkInk —
            // dzielimy ją z tekstem na przycisku w kolorze akcentu, bo to jedno i to samo pytanie.
            return RdpManager.Core.ColorMath.PrefersDarkInk(c) ? AvatarInkDark : AvatarInkLight;
        }

        internal void CopyToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) { SetStatus(L("S.st.copyempty"), StatusKind.Ok); return; }
            try { Clipboard.SetText(text); SetStatus(L("S.st.copied"), StatusKind.Ok); }
            catch { /* schowek chwilowo zajęty przez inny proces */ }
        }

        private static string ReadPassword(ServerInfo s)
            => CredentialStore.TryRead(s.CredTarget, out var p) ? (p ?? "") : "";

        // Jak ReadPassword, ale z EFEKTYWNEGO celu (profil poświadczeń albo własny) — do kopiowania z menu.
        internal string ReadEffPassword(ServerInfo s)
            => CredentialStore.TryRead(EffCredTarget(s), out var p) ? (p ?? "") : "";

        // ---------- Profile poświadczeń ----------
        // Serwer może wskazywać współdzielony profil (CredentialProfileId). Gdy wskazuje, login/domena/hasło
        // przy łączeniu pochodzą z PROFILU, nie z pól serwera. Poniższe „Eff*" rozwiązują to w jednym miejscu.
        private CredentialProfile ProfileFor(ServerInfo s)
            => string.IsNullOrEmpty(s?.CredentialProfileId) ? null
               : _credProfiles.FirstOrDefault(p => p.Id == s.CredentialProfileId);

        internal bool HasProfile(ServerInfo s) => ProfileFor(s) != null;
        internal string EffUser(ServerInfo s)       { var p = ProfileFor(s); return p != null ? p.Username : s.Username; }
        internal string EffDomain(ServerInfo s)     { var p = ProfileFor(s); return p != null ? p.Domain   : s.Domain; }
        internal string EffCredTarget(ServerInfo s) { var p = ProfileFor(s); return p != null ? p.CredTarget : s.CredTarget; }
        /// <summary>Wskazanie hasła w menedżerze haseł: z profilu, jeśli serwer go używa, inaczej własne.</summary>
        internal string EffPasswordRef(ServerInfo s) => Core.PasswordRef.Parse(ProfileFor(s) is { } p ? p.PasswordRef : s.PasswordRef)?.ToString() ?? "";
        internal bool   EffSavedPw(ServerInfo s)    { var p = ProfileFor(s); return p != null || s.SavePassword; }

        // Tożsamość do łączenia: kontrolka SSH czyta server.Username WEWNĘTRZNIE (auth + SFTP), więc gdy jest
        // profil, podajemy płytką kopię serwera z podmienionym loginem/domeną (transient) — bez ruszania kodu
        // uwierzytelniania w SshTerminalControl. Dla RDP ustawiamy UserName/Domain wprost (EffUser/EffDomain).
        internal ServerInfo ConnectIdentity(ServerInfo s)
        {
            var p = ProfileFor(s);
            if (p == null) return s;
            var c = s.ShallowClone();
            c.Username = p.Username;
            c.Domain = p.Domain;
            return c;
        }

        private Brush AvatarBrush(string group)
        {
            switch (group)
            {
                case "Produkcja": return Res("AvProd");
                case "Staging": return Res("AvStaging");
                case "Klienci": return Res("AvClient");
            }
            var key = group ?? "";
            if (!_avatarCache.TryGetValue(key, out var b))
            {
                int i = Math.Abs(StableHash(key)) % GroupPalette.Length;
                var c1 = (Color)ColorConverter.ConvertFromString(GroupPalette[i][0]);
                var c2 = (Color)ColorConverter.ConvertFromString(GroupPalette[i][1]);
                b = new LinearGradientBrush(c1, c2, 45);
                b.Freeze();
                _avatarCache[key] = b;
            }
            return b;
        }

        internal Brush GroupDotBrush(string group)
        {
            switch (group)
            {
                case "Produkcja": return Res("GdProd");
                case "Staging": return Res("GdStaging");
                case "Klienci": return Res("GdClient");
            }
            return AvatarBrush(group) is LinearGradientBrush g
                ? new SolidColorBrush(g.GradientStops[0].Color)
                : Res("GdClient");
        }

        private static int StableHash(string s)
        {
            int h = 17;
            foreach (char c in s) h = h * 31 + c;
            return h;
        }

        // internal: wołany też przez Services/ReachabilityService (kolor kropki statusu po sondzie).
        internal Brush StatusBrush(ServerStatus status)
        {
            switch (status)
            {
                case ServerStatus.Online: return Res("Online");
                case ServerStatus.Idle: return Res("Idle");
                default: return Res("Offline");
            }
        }

        /// <summary>Tekstowy odpowiednik stanu SESJI (czytnik ekranu — stan nie tylko kształtem).</summary>
        internal static string SessionStateLabel(SessionState state)
        {
            switch (state)
            {
                case SessionState.Connecting: return LocalizationManager.S("S.sess.connecting");
                case SessionState.Connected: return LocalizationManager.S("S.sess.connected");
                case SessionState.Disconnected: return LocalizationManager.S("S.sess.disconnected");
                default: return LocalizationManager.S("S.sess.failed");
            }
        }

        /// <summary>Tekstowy odpowiednik statusu (dla czytników ekranu — status nie tylko kolorem).</summary>
        internal static string StatusLabel(ServerStatus status)
        {
            switch (status)
            {
                case ServerStatus.Online: return LocalizationManager.S("S.status.online");
                case ServerStatus.Idle: return LocalizationManager.S("S.status.idle");
                default: return LocalizationManager.S("S.status.offline");
            }
        }

        // ---------- Osiągalność serwerów (logika w Services/ReachabilityService — PR 2 refaktoru) ----------
        // Cienkie shimy: wołane z wielu miejsc (dodanie/edycja/usunięcie serwera, WOL/diagnoza z menu),
        // więc delegują do serwisu bez zmiany tych wywołań.

        private void CheckReachabilityAsync() => _reach?.CheckNow();

        internal void WakeServer(ServerInfo server) => _reach?.WakeServer(server);

        internal void DiagnoseServer(ServerInfo server) => _reach?.DiagnoseServer(server);

        private Services.PasswordManagerService _passwords;
        internal Services.PasswordManagerService Passwords => _passwords ??= new Services.PasswordManagerService(this);

        internal Services.TailscaleService Tailscale { get; } = new Services.TailscaleService();

    }
}
