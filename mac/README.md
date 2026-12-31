# Waypoint dla macOS

Natywna aplikacja (SwiftUI) obok wersji Windows. Ten sam format danych: lista serwerów to ten sam
JSON co `servers.json` w Windows, a profil wyeksportowany z Windows (Ustawienia → Eksportuj profil…)
importuje się na Macu bez konwersji. Pola, których Mac nie używa, są przechowywane i zapisywane
z powrotem bez zmian.

## Układ

| Katalog | Co | Gdzie się buduje |
|---|---|---|
| `WaypointCore/` | logika: model serwera, magazyn, import, SSH/askpass, SFTP, FTP (libcurl), edytor, teksty pl/en | macOS **i Linux** (`swift test`) |
| `App/` | interfejs SwiftUI, zależy od `WaypointCore` | tylko macOS |
| `scripts/bundle-app.sh` | składa `dist/Waypoint.app` (uniwersalna, podpis ad-hoc) i `Waypoint-mac.zip` | macOS |
| `Resources/` | ikona warstwowa `AppIcon.icon` (macOS 26+), `AppIcon-1024.png` (macOS 14 i 15), znak na pasek menu; warstwy i obrazy buduje `scripts/make-logo.swift` z `logo-export/waypoint-logo.svg` | macOS |

## Budowanie

```
swift test --package-path mac/WaypointCore     # testy logiki (macOS albo Linux)
mac/scripts/bundle-app.sh                      # Waypoint.app (wymaga Xcode albo Command Line Tools)
open mac/dist/Waypoint.app
```

Xcode 27 wymaga jednorazowo `xcodebuild -downloadComponent MetalToolchain` (shader w SwiftTerm).
Obecny wygląd okien (Liquid Glass) daje dopiero budowa z SDK macOS 26 lub nowszym.

CI (`.github/workflows/mac.yml`) uruchamia się przy zmianach w `mac/`: testy logiki na Linuksie
i macOS, potem budowa `.app`. Gotowa paczka jest w artefakcie **Waypoint-mac** przebiegu.

**Pierwsze uruchomienie pobranej paczki:** aplikacja nie ma jeszcze podpisu Developer ID ani
notaryzacji, więc Gatekeeper ją blokuje. Prawy klik na `Waypoint.app` → **Otwórz** → Otwórz
(albo `xattr -dr com.apple.quarantine Waypoint.app`).

**Ustawienia** (⌘,): karty Ogólne, Pulpit zdalny (rozdzielczość,
skalowanie), Start („Połącz na starcie" — serwery łączone po uruchomieniu, w kolejności; też w menu
serwera na liście), Hasła i Dane (wspólna lista serwerów, zapis sesji terminala do plików).

**Wspólna lista serwerów** (Ustawienia → Dane): te same serwery na Macu i w Windows przez folder w iCloud
Drive, OneDrive lub podobny, bez haseł. Zasady i format: [docs/specs/sync.md](../docs/specs/sync.md).

**Sprawdź połączenie…** (menu serwera): nazwa w DNS, ping, port i odpowiedź usługi, z podpowiedzią, co dalej.

**Hasła i pytanie o hasło systemu:** wszystkie hasła są w jednym wpisie Pęku kluczy („Waypoint —
hasła"). Po każdej aktualizacji macOS raz pyta o hasło systemu — „Zawsze pozwalaj" wycisza je do
następnej wersji. Wydania są podpisane własnym certyfikatem (`mac/scripts/make-signing-cert.sh`,
sekrety Actions `MAC_SIGN_P12` i `MAC_SIGN_PASSWORD`, `import-signing-cert.sh`), ale to pytania nie
usuwa: aplikacji bez Team ID od Apple macOS przypina wpis do skrótu kompilacji
(`partition_id: cdhash:…`), a każdy zapis hasła przypina go od nowa. Zdjęcie tego warunku hasłem
logowania (`SecKeychainItemSetAccessWithPassword`) sprawdzone 2026-11-06 — nowa kompilacja i tak nie
czyta wpisu. Usuwa to dopiero podpis certyfikatem wydanym przez Apple, który niesie Team ID
(partycja `teamid:`). Sprawdzone 2026-11-18 z certyfikatem „Apple Development”: po „Zawsze
pozwalaj” przy pierwszym uruchomieniu kolejna kompilacja (inny CDHash) nie pyta. Taka kompilacja
lokalna: `WAYPOINT_SIGN_IDENTITY=<skrót z security find-identity -v -p codesigning>
mac/scripts/bundle-app.sh`. Wydania na GitHubie zostają na własnym certyfikacie: certyfikat
„Apple Development” służy do testów na własnych urządzeniach, a jego nazwa (imię i adres konta
Apple) jest widoczna w podpisie. Docelowo: Developer ID.

**Spotlight, Skróty, powiadomienia:** serwery są w Spotlight (wybranie wyniku = połączenie;
wyłączenie w Ustawieniach → Ogólne). Link `waypoint://connect/<nazwa serwera>` (menu serwera →
Kopiuj link do połączenia) otwiera połączenie z aplikacji Skróty („Otwórz URL" — jeden skrót może
otworzyć kilka serwerów), z Terminala (`open waypoint://connect/MSDEV-B`) albo z zakładki.
Powiadomienia systemowe: koniec długiego przesyłania plików i nieoczekiwane rozłączenie — tylko gdy
nie patrzysz na tę kartę; kliknięcie przenosi do niej.

**Aktualizacje:** Waypoint sam sprawdza nowe wydania; „Zainstaluj i uruchom ponownie" pobiera
paczkę, podmienia `Waypoint.app` w miejscu i uruchamia nową wersję — bez kwarantanny, więc bez
ponownego zatwierdzania w Ustawieniach prywatności. Warunek: aplikacja w zapisywalnym folderze
(np. Programy), nie uruchamiana prosto z Pobranych.

## Plan

| Krok | Zakres | Stan |
|---|---|---|
| 1 | Szkielet, lista serwerów (grupy, przypięte, wyszukiwanie), edytor serwera, import z Windows, CI | ✅ |
| 2 | Terminal SSH w kartach (SwiftTerm + systemowe `ssh`: agent, `~/.ssh/config`), hasła w Pęku kluczy | ✅ |
| 3 | RDP przez aplikację Microsoft **Windows App** (plik `.rdp` jak w wersji Windows) | ✅ |
| 3b | Wbudowany klient RDP (FreeRDP) w karcie: hasło z Pęku kluczy, certyfikat, rozdzielczość okna, klawiatura, mysz, schowek tekstowy | ✅ |
| 3c | RDP: pliki przez schowek (⌘C/⌘V w obie strony), przeciąganie z Findera, folder Maca jako dysk | ✅ |
| 3d | RDP: pełny ekran, dźwięk | zaplanowane: [mac-roadmap](../docs/specs/mac-roadmap.md) (U1, F1) |
| 4 | Panel plików SFTP: przeglądanie, wysyłanie/pobieranie (także folderów), zmiana nazwy, usuwanie | ✅ |
| 4b | FTP/FTPS: ten sam panel plików i edytor | ✅ |
| 5 | Edytor plików (Monaco) z bezpiecznym zapisem — jak w wersji Windows | ✅ |

## Funkcje przeniesione z wersji Windows

| Funkcja | Windows | macOS |
|---|---|---|
| Zapis przez sudo w edytorze | ✅ | ✅ |
| Snippety komend (zmienne serwera, ten sam `snippets.json`) | Ctrl+Shift+K, Ctrl+Shift+1…9 | ⇧⌘K, ⌥⌘1…9 (⇧⌘3/4/5 to zrzuty ekranu w macOS) |
| Paleta poleceń i szybkie łączenie | Ctrl+P | ⌘K (jedno pole w stylu Spotlight) |
| Szybkie połączenie (`user@host:port`, `DOMENA\user@host`) | ✅ | w palecie (⇧⌘N) |
| Szukanie w terminalu, rozmiar czcionki | ✅ | ⌘F, ⌘+ / ⌘− / ⌘0 |
| Duplikowanie i przestawianie kart | ✅ | ✅ (menu karty, przeciąganie) |
| Kropki osiągalności + opóźnienie (sonda TCP w tle) | ✅ | ✅ (Ustawienia ⌘,) |
| Zwijanie grup, zmiana nazwy grupy, przenoszenie do grupy | ✅ | ✅ (menu nagłówka i serwera) |
| Kolejność serwerów przeciąganiem | ✅ | ✅ (w obrębie sekcji) |
| Pulpit: liczniki, ostatnio używane, szybkie połączenie, aktywność | ✅ | ✅ (⇧⌘D, menu Przejdź) |
| Dziennik połączeń (`connections.log`, ten sam format) | ✅ | ✅ |
| Profile poświadczeń (ten sam `credprofiles.json`, hasło w Pęku kluczy) | ✅ | ✅ (Narzędzia → Profile poświadczeń, edytor serwera) |
| Hasło serwera w edytorze | ✅ | ✅ (Pęk kluczy) |
| Hasło z 1Password, Bitwardena, KeePassXC | ✅ | ✅ (edytor serwera, profil) |
| RDP w karcie | mstscax | FreeRDP (albo Microsoft Windows App — wybór w edycji serwera) |
| „Połącz jako…" | ✅ | ✅ |
| Generator haseł / tokenów / GUID | ✅ | ✅ (⌥⌘G) |
| Telnet, port szeregowy | ✅ | ✅ (terminal karty; `/dev/cu.*`) |
| VNC | wbudowany | Udostępnianie ekranu macOS (`vnc://`) |
| Glass | w karcie | przeglądarka |
| Strony WWW | przeglądarka | przeglądarka |
| Import: mRemoteNG, RDCMan, RDM, FileZilla | ✅ | ✅ (Plik → Importuj z innego programu) |
| Hasła z eksportu Proton Pass | ✅ | ✅ (Plik → Importuj hasła z Proton Pass) |
| Import z `~/.ssh/config` | ✅ | ✅ (Plik → Importuj z innego programu) |
| Komputery z Tailscale na Pulpicie | ✅ | ✅ |
| Eksport profilu | ✅ | ✅ (format Windows, bez haseł) |
| Dwa panele plików (lokalny + zdalny) | ✅ | ✅ |
| Wake-on-LAN | ✅ | ✅ |
| Sprawdzanie aktualizacji | ✅ | ✅ (wydania z plikiem `-mac.zip`) |
| Motywy (jasny/ciemny, presety terminala, akcent) | ✅ | ✅ |
| Karta w osobnym oknie | ✅ | ✅ |
| Klient REST (kolekcje, foldery, środowiska, Bearer/Basic z dziedziczeniem, skrypty pm.*, historia) | ✅ | ✅ (ten sam `rest.json` i `environments.json`) |
| Import kolekcji i środowisk Postmana | ✅ | ✅ (Plik → Importuj kolekcję Postman) |

## Terminal SSH

Karta uruchamia systemowe `/usr/bin/ssh` w pseudo-terminalu (SwiftTerm). Dzięki temu działa
wszystko, co działa w Terminalu: `~/.ssh/config` (aliasy, ProxyJump), agent i klucze, `known_hosts`.
Serwer pośredni można też wybrać w edycji serwera („Połącz przez"); Waypoint uruchamia wtedy `ssh` z
`ProxyCommand`, a hasło podaje tylko temu serwerowi, który o nie pyta.

Hasła: ssh pyta o nie Waypointa przez `SSH_ASKPASS` (ten sam plik wykonywalny w trybie askpass,
gniazdo Unix 0600 w prywatnym katalogu + losowy token). Pierwsza prośba o hasło dostaje hasło
z Pęku kluczy bez okna; kolejna (odrzucone hasło) albo brak zapisanego → pytanie nad kartą
z opcją „Zapisz w Pęku kluczy". Ten sam kanał obsługuje passphrase klucza, potwierdzenie
nieznanego klucza hosta i pytania 2FA. Monit wypisany przez serwer po zalogowaniu (np. `sudo`)
nigdy nie trafia do askpass, więc zapisanego hasła nie da się wyłudzić.

Zamiast hasła serwer albo profil może mieć wskazanie wpisu w menedżerze haseł (`PasswordRef`, np.
`op://Praca/Serwer/password`). Waypoint czyta je wtedy programem `op`, `bw` albo `keepassxc-cli`
(`PasswordRef.swift`). Hasło główne idzie na wejście albo do zmiennej procesu, nigdy do linii poleceń.

Skróty: Enter / dwuklik na serwerze — połącz, ⌘W — zamknij kartę, ⌘1…⌘9 — karta, ⌘⇧[ / ⌘⇧] —
poprzednia/następna.

## Lista serwerów i pulpit

Osiągalność: co `ReachabilityIntervalSec` (5–3600 s, domyślnie 30) nieblokujące TCP connect do
host:port każdego serwera (najwyżej 32 naraz, limit czasu 1–60 s) — na liście napis „offline" i, po
włączeniu, opóźnienie w ms. Serwery COM/WWW/REST są pomijane, jak w Windows. Grupy zwija się
strzałką nagłówka (stan zapamiętany), menu nagłówka zmienia nazwę grupy we wszystkich jej
serwerach, menu serwera przenosi go do innej grupy. Kolejność zmienia się przeciąganiem w obrębie
sekcji. Pulpit (bez zaznaczonego serwera, ⇧⌘D) pokazuje liczniki, ostatnio używane serwery,
pole szybkiego połączenia i aktywność z `connections.log` (ten sam format linii co w Windows,
tylko metadane — bez haseł; wyłączalny w Ustawieniach). Ustawienia zapisują się w `settings.json`
pod tymi samymi nazwami pól co w Windows.

Szczegóły zaznaczonego serwera: „Połącz", „Pliki", „Edytuj" i „Więcej" (to samo menu co na liście,
`ServerMenu`) są na pasku okna. „Ostatnie połączenia" pochodzą z `connections.log`; czas trwania jest
tylko tam, gdzie koniec da się przypisać jednoznacznie (`ConnectionLog.recent`).

**Ikona na pasku menu** (`MenuBarMenu`, wyłączana w Ustawieniach → Ogólne): połączone i przypięte serwery
(bez przypiętych — ostatnio używane), szybkie łączenie i otwarcie okna. Z ikoną zamknięcie okna nie kończy
aplikacji ani połączeń; kończy ją ⌘Q. Okno główne pokazuje zawsze `AppModel.showMainWindow` — macOS po
zakończeniu z paska „przywraca" stan bez okien, więc start sam je otwiera.

## Telnet, port szeregowy, VNC, WWW

Telnet i port szeregowy działają w tym samym terminalu co SSH: karta uruchamia plik wykonywalny
Waypointa w trybie pomocniczym (`--waypoint-helper telnet|serial …`) w pseudo-terminalu, więc
karty, szukanie, czcionka i snippety działają tak samo. Telnet negocjuje ECHO i SGA, resztę opcji
odrzuca (port maszyny stanów z Windows); port szeregowy to 8N1 bez kontroli przepływu, urządzenie
`/dev/cu.*` wybiera się w edycji serwera, prędkość jest w polu portu (jak w Windows). VNC otwiera
systemowe Udostępnianie ekranu, strony WWW — domyślną przeglądarkę (tylko http/https).

## Klient REST

Wpis z protokołem REST otwiera konsolę: drzewo żądań i folderów, metoda, adres, parametry,
nagłówki, treść (JSON/tekst/formularz), uwierzytelnianie Bearer/Basic dziedziczone po folderach
i kolekcji, skrypty pre-request i testy w API Postmana (`pm.*`, JavaScriptCore, limit 5 s),
odpowiedź (treść sformatowana, nagłówki, „Wysłane", wyniki testów) i historia. Kolekcje leżą
w `rest.json`, środowiska w `environments.json` — te same pliki co w Windows; sekrety
uwierzytelniania w Pęku kluczy.

## Pliki (SFTP)

Klient SFTP v3 jest w `WaypointCore` i rozmawia przez systemowe `ssh -s … sftp` — logowanie jest
więc identyczne jak w terminalu (config, agent, Pęk kluczy przez askpass). Pobieranie i wysyłanie
są potokowe (16 bloków po 64 KB w locie), foldery przenoszą się rekurencyjnie, nazwy z serwera są
sprawdzane (`../` z wrogiego serwera nie zapisze pliku poza wybranym katalogiem), przerwany
transfer nie zostawia połowy pliku. Karta „Pliki" otwiera się dla serwerów SFTP i — z menu
„Pliki (SFTP)" — dla serwerów SSH. Wysyłanie: przycisk albo przeciągnięcie z Findera.

Testy klienta na prawdziwym OpenSSH: `WAYPOINT_SFTP_TEST=host:port:user:klucz[:known_hosts] swift test`.

## FTP / FTPS

Klient FTP (`FtpClient`) stoi na libcurl — systemowej bibliotece macOS — bo FTPS wymaga przełączenia
gotowego połączenia na TLS (AUTH TLS) i wznowienia sesji TLS na kanale danych, czego Network.framework
nie daje. Jeden uchwyt curl na kartę (połączenie sterujące trwa między operacjami), lista z `LIST`
(format uniksowy i IIS — vsftpd nie ma `MLSD`), TLS 1.2 (serwery wymagające wznowienia sesji losowo
odrzucają transfery przy TLS 1.3). Hasło z Pęku kluczy albo pytanie w karcie; certyfikat
samopodpisany wymaga świadomej zgody, zapamiętanej dla serwera. Edycja przez FTP zapisuje w miejscu
(FTP nie ma atomowej podmiany ani odczytu uprawnień) i mówi o tym.

Testy na prawdziwym vsftpd (zwykły FTP, FTPS jawne i niejawne): `scripts/core-integration-linux.sh`
w CI albo lokalnie `WAYPOINT_FTP_TEST=host:user:hasło:portFTP:portFTPS:portFTPSniejawny swift test`.

## Edytor plików

Pliki → menu „Edytuj w Waypoint" (⌘E). Pliki roota (i inne bez prawa zapisu) można zapisać przez
**sudo** (`SudoWrite`): treść idzie przez SFTP do pliku 0600 w /tmp, a jedno polecenie `sudo -S sh -c`
na serwerze kopiuje właściciela i uprawnienia (`--reference`, GNU) i podmienia plik atomowo; bez GNU
coreutils — zapis w miejscu z zachowaniem właściciela. Hasło sudo idzie na stdin (nigdy w linii
poleceń): zapisane dla sudo, potem hasło logowania, a gdy sudo je odrzuci — pytanie z zapisem. Ta sama strona edytora i ta sama przycięta paczka Monaco co
w wersji Windows (`src/RdpManager/Assets/`), rozpakowane do zasobów `.app` i serwowane przez
WKURLSchemeHandler (`wpeditor://app`), z nakładką emulującą `window.chrome.webview`. Zapis jak
w Windows: format pliku zachowany, wykrywanie zmian na serwerze, plik tymczasowy + atomowa
podmiana z zachowaniem uprawnień, właściciela, grupy i dowiązań (`SafeWrite` — macierz przypadków
sprawdzona na OpenSSH), pliki roota tylko do odczytu. Edytor ma własne połączenie.

## RDP

Domyślnie pulpit otwiera się **w karcie Waypointa** — wbudowany klient na FreeRDP 3
(`WaypointCore/Sources/RdpShim` + `WaypointRDP`), statycznie wlinkowany (FreeRDP + OpenSSL budowane
przez `scripts/build-freerdp.sh`, w CI z pamięci podręcznej). Hasło bierze z Pęku kluczy (serwera
albo profilu poświadczeń) — pytanie nad kartą pojawia się tylko, gdy go brak albo serwer je odrzuci
(z opcją zapisu). Certyfikat serwera: przy pierwszym połączeniu karta z odciskiem
(„Zaufaj zawsze / Tylko teraz / Nie łącz"), zmiana certyfikatu to wyraźne ostrzeżenie; poziom
„nie sprawdzaj" z edycji serwera pomija pytanie. Rozdzielczość sesji = rozmiar karty (Retina 200%),
zmiana rozmiaru okna zmienia ją w locie (Display Control). Klawiatura: ⌘ działa jak Ctrl (⌘C/⌘V
w sesji), Option jak na PC: lewy = Alt (Alt+C, Alt+Tab w sesji…), prawy = AltGr — polskie znaki
w układzie polskim programisty (układ sesji idzie za układem Maca); w Ustawieniach → Pulpit zdalny
można wrócić do znaków z macOS (Option+litera jako Unicode); ⌘W, ⌘Q,
⌘1–9 zostają przy Waypoincie. Kursor pochodzi z sesji (zajęty, ładowanie, tekstowy, zmiana
rozmiaru). Wrażenia jak mstsc w sieci LAN: kompozycja pulpitu, animacje, wygładzanie czcionek,
motywy i tapeta — bez nich Windows rysuje uproszczony interfejs (bez podświetleń i animacji). Rozdzielczość (dopasowanie do okna albo stała), skalowanie
i pełna rozdzielczość Retina — w Ustawieniach (⌘,) → Pulpit zdalny, z nadpisaniem w edycji serwera;
zmiana działa od razu w otwartych kartach. Brama RD (te same dane logowania), sesja administracyjna, schowek tekstowy w obie strony.

Pliki: skopiowane w Finderze (⌘C) wkleja się w sesji (⌘V/Ctrl+V, także całe foldery); skopiowane
w Eksploratorze Waypoint od razu pobiera (postęp nad pulpitem, z przerwaniem) i kładzie do schowka
Maca — wklejenie w Finderze ⌘V. Pliki przeciągnięte z Findera na pulpit trafiają do schowka sesji
i są wklejane w miejscu upuszczenia (klik + Ctrl+V). Przeciąganie z sesji na Maca protokół RDP nie
obsługuje (Windows App też nie) — kopiuj i wklejaj. „Udostępniaj dyski" pokazuje w sesji katalog
domowy Maca jako dysk „Mac" (Ten komputer) — wygodne przy dużych plikach.

W edycji serwera można zamiast tego wybrać Microsoft **Windows App**: „Połącz" zapisuje wtedy plik
`.rdp` (te same pola co w wersji Windows) do `~/Library/Caches/Waypoint/rdp/` i otwiera go tam.
RemoteApp zawsze idzie tą drogą. Plik `.rdp` z portalu firmy da się zaimportować
(Plik → Importuj plik .rdp…), a serwer RDP wyeksportować do pliku.

Testy: na Linuksie w CI prawdziwy serwer xrdp — połączenie, TLS, kolory pikseli, zmiana
rozdzielczości, wejście, schowek w obie strony (tekst i pliki), udostępniony dysk, odrzucony certyfikat, zamknięty port. Budowa lokalna z klientem:
`mac/scripts/build-freerdp.sh ~/freerdp && WAYPOINT_FREERDP=~/freerdp mac/scripts/bundle-app.sh`
(bez `WAYPOINT_FREERDP` RDP otwiera Windows App).

## Test end-to-end w CI

`scripts/smoke-test.sh` (tylko runner CI — tworzy konto): konto testowe, własny `sshd` na
127.0.0.1:2222, hasło w Pęku kluczy; aplikacja w trybie testu (`WAYPOINT_SMOKE_DIR`, `Smoke.swift`)
loguje się raz z Pęku kluczy, raz przez pytanie w karcie, raz hasłem z KeePassXC, wykonuje komendy i zapisuje zrzuty okna.
Zrzuty i logi są w artefakcie **Waypoint-mac-smoke**.
