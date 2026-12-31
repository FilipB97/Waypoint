# Połączenie z Makiem: własny klient VNC i karta Glass

## Problem

- Sesja VNC potrafiła zostać na starej klatce. RemoteViewing 1.1.0 po zmianie rozdzielczości tworzy pusty obraz,
  nie prosi o pełne odświeżenie, a kolejną prośbę wysyła w starym rozmiarze.
- Błąd rysowania trafiał tylko do `crash.log`, sesja wyglądała na żywą.
- Nie było kursora zdalnego komputera (biblioteka o niego nie prosi), wspólnego schowka ani ZRLE,
  a odświeżanie miało limit 15 klatek/s.
- Pomniejszony ekran Retina był nieostry.

Pakiet nie daje się w tych miejscach rozszerzyć (kodowania i pętla odbioru są prywatne), stąd własny klient.

## VNC (`Core/Rfb`)

- `RfbClient`: RFB 3.3/3.7/3.8 (macOS przedstawia się jako 3.889), logowanie bez hasła albo hasłem VNC.
- Kodowania: ZRLE, Zlib, Hextile, CopyRect, Raw. Wszystkie bezstratne.
- Po zmianie rozdzielczości prośba o cały obraz w nowym rozmiarze. Kolejna prośba idzie dopiero po rozkodowaniu klatki.
- Wysyłanie przez kolejkę w osobnym wątku, `NoDelay`; zaległe ruchy myszy są zastępowane najnowszym.
- Zatrzymany obraz: gdy użytkownik klika lub pisze, a przez 2 s nic nie przychodzi, klient prosi bezwarunkowo o mały
  fragment. Brak odpowiedzi przez 4 s = komunikat w pasku stanu i prośba o cały obraz.
- Kursor: `Cursor` i `CursorWithAlpha`, skalowany razem z obrazem, dłuższy bok 24–128 punktów. Ukryty = strzałka Windows.
- Schowek: rozszerzony (UTF-8), a bez niego zwykły. Wysyłany, gdy sesja dostaje fokus; przyjmowany tylko przez widoczną
  sesję. Do wyłączenia w edycji serwera.
- Ostrość: gdy obraz stoi, skalowanie wysokiej jakości, w ruchu szybkie. Przycisk „Ostry tekst" = piksel w piksel.

### VNC przez SSH

- `ServerInfo.SshServerId`: zapisany serwer SSH, którego loginem, hasłem albo kluczem (też z profilu) zestawiany jest tunel.
- `SshConnectionFactory.OpenForward`: losowy port na 127.0.0.1, zamykany razem z połączeniem VNC. Zerwane SSH kończy sesję VNC.
- Host VNC jest adresem widzianym z serwera SSH; ten sam adres co SSH = 127.0.0.1.
- Brak wybranego serwera SSH = odmowa, nigdy ciche połączenie bezpośrednie. Wersja na Maca też odmawia.
- Port tunelu widzą inne programy na tym komputerze; chroni go hasło VNC.

## Glass (`GlassView`)

Podgląd [Glass](https://github.com/Ntarasiuk/glass) (MIT) to strona wystawiana przez zdalny komputer, więc karta to WebView2
z tą stroną. Kodu Glass nie kopiujemy.

- Host = adres. Sekrety z linku (`t`, `l`, `p`, `e` po „#") idą do Menedżera poświadczeń, nie do `servers.json`.
- Kod jednorazowy (`l`) jest kasowany po pierwszym otwarciu; dalej Glass używa własnej przepustki w katalogu WebView2.
- Osobny katalog danych `webview2-glass`. Schowek bez pytania tylko dla strony tego komputera.
- Pełny ekran strony przełącza pełny ekran Waypointa.
- Wersja na Maca otwiera adres w przeglądarce.

## Do sprawdzenia na Macu

- Czy serwer VNC w macOS wysyła kursor standardowym kodowaniem i w jakim kodowaniu jest jego schowek.
- Zachowanie VNC przy jednoczesnym połączeniu Glass.
