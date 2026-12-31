using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RdpManager
{
    /// <summary>Ustawienia aplikacji (JSON w %APPDATA%\RdpManager\settings.json).</summary>
    public class AppSettings
    {
        /// <summary>Wersja kształtu pól. CELOWO bez domyślnej wartości = CurrentSchemaVersion — inaczej stary
        /// plik (bez tego pola) i świeży obiekt byłyby nie do odróżnienia (System.Text.Json nie zeruje pól
        /// nieobecnych w JSON, tylko zostawia wartość z inicjalizatora). 0 = nieoznaczone/sprzed wprowadzenia
        /// znacznika. SettingsStore.Save wpisuje bieżącą wersję. Żadne pole nie zmieniło jeszcze znaczenia,
        /// więc nie ma kroku Migrate() — sam znacznik na przyszłość (B5 z przeglądu). [JsonExtensionData]
        /// poniżej i tak chroni przed utratą nieznanych pól.</summary>
        public int SchemaVersion { get; set; }

        /// <summary>Publiczne dla testów (C5) i ewentualnej przyszłej migracji.</summary>
        public const int CurrentSchemaVersion = 1;

        public int DefaultPort { get; set; } = 3389;
        public int FullscreenBarDelayMs { get; set; } = 450;

        /// <summary>Krycie (0-100%) panelu bocznego wysuwanego w trybie skupienia. Panel ma prawie przezroczyste
        /// tło (Panel ~3%), więc nad jasną sesją treść przebijała — solidne podłoże o tym kryciu poprawia
        /// czytelność. 100 = w pełni kryjące. Domyślnie mocno kryjące.</summary>
        public int FocusPeekOpacity { get; set; } = 92;

        public bool ReachabilityEnabled { get; set; } = true;
        public int ReachabilityIntervalSec { get; set; } = 30;

        /// <summary>Skala interfejsu (zoom Ctrl+kółko), 1.0 = 100%.</summary>
        public double UiScale { get; set; } = 1.0;

        /// <summary>Motyw interfejsu: „Dark" | „Light" | „System".</summary>
        public string Theme { get; set; } = "Dark";

        /// <summary>Domyślny rozmiar czcionki terminala (SSH/Telnet/Serial), 8-24. Ctrl+kółko w terminalu
        /// zmienia go tylko na czas sesji — to jest wartość startowa dla nowych połączeń.</summary>
        public int TerminalFontSize { get; set; } = 14;

        /// <summary>Kolor obwódki (krawędzi) okien: "" = brak kolorowej ramki (domyślnie), "System" = akcent
        /// Windows, "#RRGGBB" = wybrany kolor. Steruje atrybutem DWMWA_BORDER_COLOR na Windows 11.</summary>
        public string WindowBorderColor { get; set; } = "";

        /// <summary>Język interfejsu: „pl" | „en".</summary>
        public string Language { get; set; } = "pl";

        /// <summary>Domyślne ustawienia połączeń RDP.</summary>
        public bool AutoReconnect { get; set; } = true;
        public int ColorDepth { get; set; } = 32;

        /// <summary>Rozdzielczość sesji RDP: 0×0 (domyślnie) = „dopasuj do okna", czyli sesja trzyma natywne
        /// piksele panelu (obraz 1:1). Wartość stała = pulpit negocjuje ten rozmiar, a SmartSizing rozciąga go
        /// do okna. Wspólne dla wszystkich serwerów RDP. Przeliczenia: <see cref="Core.RdpDisplay"/>.</summary>
        public int RdpDesktopWidth { get; set; }
        public int RdpDesktopHeight { get; set; }

        /// <summary>Skalowanie (DPI) pulpitu zdalnego w procentach: 0 (domyślnie) = „jak ekran lokalny",
        /// inaczej 100..500. Powiększa tekst i ikony W SESJI, bez zmiany rozdzielczości i bez rozmycia —
        /// na ekranach 4K/HiDPI sesja 1:1 przy 100% daje interfejs nie do odczytania.</summary>
        public int RdpScalePercent { get; set; }
        // Domyślne przekierowania dla NOWO tworzonych serwerów RDP (istniejące zachowują swoje).
        public bool DefaultRedirectClipboard { get; set; } = true;
        public bool DefaultRedirectDrives { get; set; } = false;   // dyski + drukarki
        /// <summary>Gdzie działają skróty Windows (Win, Alt+Tab) w sesji RDP: 0 = na tym komputerze,
        /// 1 = na komputerze zdalnym. Serwer może to nadpisać (ServerInfo.KeyboardHookMode).</summary>
        public int RdpKeyboardHookMode { get; set; }
        // Ile sekund czekać na TCP zanim serwer uznamy za offline (sonda osiągalności).
        public int ProbeTimeoutSeconds { get; set; } = 2;

        /// <summary>Pytaj przed zamknięciem połączonej sesji.</summary>
        public bool ConfirmCloseConnected { get; set; } = true;

        /// <summary>Zapisuj dziennik audytu połączeń (metadane, bez haseł).</summary>
        public bool ConnectionLogEnabled { get; set; } = true;

        /// <summary>Zapisuj treść sesji SSH, Telnet i COM do plików tekstowych.</summary>
        public bool TermLogEnabled { get; set; }
        /// <summary>Folder zapisów; puste = Dokumenty\Waypoint.</summary>
        public string TermLogFolder { get; set; } = "";

        /// <summary>Pokazuj na Pulpicie komputery z sieci Tailscale (gdy jest zainstalowany).</summary>
        public bool TailscaleOnHome { get; set; } = true;

        /// <summary>Baza KeePassXC (.kdbx), z której bierzemy hasła na tym komputerze.</summary>
        public string KeePassDatabase { get; set; } = "";

        /// <summary>Folder wspólnej listy serwerów (docs/specs/sync.md); puste = lista tylko na tym komputerze.</summary>
        public string SyncFolder { get; set; } = "";

        /// <summary>Pokazano już jednorazowe ostrzeżenie o braku szyfrowania: Telnet / VNC / zwykły FTP.</summary>
        public bool TelnetWarned { get; set; }
        public bool VncWarned { get; set; }

        /// <summary>VNC piksel w piksel zamiast dopasowania do okna (przycisk przy karcie, wspólny dla sesji VNC).</summary>
        public bool VncActualSize { get; set; }
        public bool FtpWarned { get; set; }

        /// <summary>Id serwerów w kolejności ostatnich połączeń (najnowsze pierwsze).</summary>
        public List<string> RecentIds { get; set; } = new List<string>();

        /// <summary>Nazwy grup zwiniętych w drzewie (klucz „__pinned__" = sekcja Przypięte).</summary>
        public List<string> CollapsedGroups { get; set; } = new List<string>();

        /// <summary>Klik na serwer otwiera go od razu w osobnym oknie zamiast jako karta w managerze.</summary>
        public bool OpenInNewWindowByDefault { get; set; }

        /// <summary>Po zmaksymalizowaniu okna ukryj panel boczny — zostają tylko karty + sesja (tryb skupienia).</summary>
        public bool ImmersiveOnMaximize { get; set; } = true;

        /// <summary>Przy starcie sprawdź w tle, czy na GitHubie jest nowsza wersja (tylko powiadomienie).</summary>
        public bool CheckUpdates { get; set; } = true;

        /// <summary>Wersja aplikacji przy ostatnim starcie — do wykrycia „właśnie zaktualizowano" i pokazania „co nowego".</summary>
        public string LastRunVersion { get; set; } = "";

        /// <summary>Minimalizacja chowa okno do zasobnika (powrót przez ikonę).</summary>
        public bool MinimizeToTray { get; set; }

        /// <summary>Globalny skrót Ctrl+Alt+Q otwiera Szybkie połączenie (działa też z zasobnika).</summary>
        public bool QuickConnectHotkey { get; set; }

        /// <summary>Id serwerów otwartych jako karty przy ostatnim zamknięciu (do przywrócenia sesji).</summary>
        public List<string> LastOpenServerIds { get; set; } = new List<string>();

        /// <summary>Pytaj na starcie o przywrócenie ostatnio otwartych połączeń.</summary>
        public bool RestorePrompt { get; set; } = true;

        /// <summary>Serwery, z którymi łączyć się automatycznie na starcie, W KOLEJNOŚCI uruchamiania.
        /// Niepuste = ma priorytet nad popupem przywracania (łączymy z tymi i popup się nie pokazuje).</summary>
        public List<string> AutoConnectServerIds { get; set; } = new List<string>();

        /// <summary>Zapisane grupy kart (stosy jak w Vivaldi). Odtwarzane przy starcie — sesje serwerów
        /// z danej grupy trafiają do niej automatycznie.</summary>
        public List<TabGroupDef> TabGroups { get; set; } = new List<TabGroupDef>();

        /// <summary>
        /// Gęstość wiersza listy serwerów i paska kart: „Default" (awatar + etykieta protokołu) |
        /// „Minimal" (kafelek z ikoną protokołu) | „Dense" (sam pasek koloru protokołu, najwięcej
        /// pozycji na ekranie). Pasek kart ma dwa stopnie, nie trzy — „Dense" zachowuje się tam
        /// jak „Minimal", bo karta bez ikony przestałaby nieść cokolwiek poza nazwą.
        /// </summary>
        public string ListStyle { get; set; } = "Default";

        /// <summary>
        /// Jak listę serwerów dzielą grupy: „Indent" (wiersze wcięte względem nagłówka — dotychczas) |
        /// „Rail" (pionowy pas w kolorze grupy przez wszystkie jej wiersze) | „Flat" (bez wcięcia,
        /// nagłówek przyklejony do góry przy przewijaniu). Niezależne od <see cref="ListStyle"/>:
        /// tamto mówi, co jest w wierszu, to — jak wiersze dzielą się na sekcje.
        /// </summary>
        public string GroupLayout { get; set; } = "Indent";

        /// <summary>Kolejność serwerów w grupie: „Manual" (przeciąganie, dotychczas) | „Name" (alfabetycznie)
        /// | „Recent" (ostatnio używane na górze). Patrz <see cref="Core.ServerSort"/> (#286).</summary>
        public string ServerSort { get; set; } = "Manual";

        /// <summary>
        /// Kształt karty na pasku kart: „Default" (zaokrąglona z podkreśleniem) | „Block" (kanciasta,
        /// karty stykają się bokami, akcent u góry) | „Marker" (jak domyślna, akcent to pionowy pasek
        /// przy lewej krawędzi). Osobno od <see cref="ListStyle"/>, bo to dwie różne rzeczy: tamto
        /// steruje GĘSTOŚCIĄ (i listy serwerów, i kart), to — kształtem samej karty.
        /// </summary>
        public string TabStyle { get; set; } = "Default";

        /// <summary>Pokazuj opóźnienie (ms) obok kropki dostępności w liście serwerów (Compass §4.3).
        /// Domyślnie wyłączone — dane z sondowania osiągalności w tle.</summary>
        public bool ShowLatency { get; set; }

        /// <summary>Szerokość panelu bocznego (lista serwerów) w px przed zoomem UI. Zmieniana przeciąganiem
        /// prawej krawędzi panelu (issue #268); przy wczytaniu przycinana do zakresu Min–Max.</summary>
        public double SidebarWidth { get; set; } = SidebarWidthDefault;
        public const double SidebarWidthDefault = 256;
        public const double SidebarWidthOldDefault = 228;   // do 3.6
        public const double SidebarWidthMin = 180;
        public const double SidebarWidthMax = 480;

        public static double ClampSidebarWidth(double width) =>
            double.IsNaN(width) ? SidebarWidthDefault : Math.Clamp(width, SidebarWidthMin, SidebarWidthMax);

        /// <summary>Panel boczny zwinięty ręcznie do wąskiego paska.</summary>
        public bool PanelCollapsed { get; set; }

        /// <summary>Zwijaj panel, gdy na wierzchu jest pulpit zdalny (RDP, VNC, Glass).</summary>
        public bool PanelAutoCollapse { get; set; } = true;

        /// <summary>Własny kolor akcentu („#RRGGBB"); pusty = domyślny Compass (per motyw). Compass §4.7 —
        /// nadpisuje rodzinę kluczy Accent* i akcent kontrolek WPF-UI (ThemeManager).</summary>
        public string AccentColor { get; set; } = "";

        /// <summary>Nazwany preset palety (Compass §4.9), osobno dla trybu ciemnego i jasnego. „Waypoint" =
        /// domyślna baza. Id z <see cref="ThemePresets"/>. Akcent (AccentColor) nakłada się na wierzch presetu.</summary>
        public string ThemeVariantDark { get; set; } = "Waypoint";
        public string ThemeVariantLight { get; set; } = "Waypoint";

        /// <summary>Czy wygląd (motyw, preset palety, akcent, obwódka, język) jest taki sam. App nakłada go przed
        /// powstaniem okna z settings.json, a okno główne może potem przywrócić migawkę sprzed aktualizacji —
        /// bez porównania paleta zostawała domyślna, choć Ustawienia pokazywały wybraną (#285).</summary>
        public static bool SameAppearance(AppSettings a, AppSettings b)
        {
            if (a == null || b == null) return false;
            static bool Eq(string x, string y) => string.Equals(x ?? "", y ?? "", System.StringComparison.Ordinal);
            return Eq(a.Theme, b.Theme) && Eq(a.AccentColor, b.AccentColor)
                && Eq(a.ThemeVariantDark, b.ThemeVariantDark) && Eq(a.ThemeVariantLight, b.ThemeVariantLight)
                && Eq(a.WindowBorderColor, b.WindowBorderColor) && Eq(a.Language, b.Language);
        }

        /// <summary>Zachowuje pola zapisane przez NOWSZĄ wersję aplikacji, których ta (starsza) wersja
        /// jeszcze nie zna: [JsonExtensionData] wczytuje nieznane właściwości tutaj i zapisuje je z powrotem.
        /// Dzięki temu uruchomienie starszego builda nie kasuje ustawień dodanych przez nowszy
        /// (np. AutoConnectServerIds). Główny bezpiecznik przeciw utracie konfiguracji przy mieszaniu wersji.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement> Extra { get; set; }
    }

    /// <summary>Zapis grupy kart w settings.json (kolor jako #AARRGGBB).</summary>
    public class TabGroupDef
    {
        public string Name { get; set; }
        public string Color { get; set; }
        public bool Collapsed { get; set; }
        public List<string> ServerIds { get; set; } = new List<string>();
    }
}
