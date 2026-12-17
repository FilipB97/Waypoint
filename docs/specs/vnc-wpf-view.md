# Widok VNC w WPF (zamiast kontrolki WinForms z RemoteViewing)

## Problem

Połączenie VNC z Waypointa (Windows) do udostępniania ekranu macOS:

- hasło na ekranie logowania Maca jest odrzucane, choć w TightVNC Viewer to samo hasło działa,
- obraz mocno laguje, wpisywane znaki pojawiają się z dużym opóźnieniem.

Przyczyna leży w `RemoteViewing.Windows.Forms.VncControl` 1.1.0 (ostatnia wersja w NuGet):

- klawiatura: `KeyDown` → `VncKeysym.FromKeyCode(KeyCode)` wysyła keysym z kodu klawisza, nie wpisany znak.
  Wielka litera idzie jako mała litera + osobny Shift, a `!` jako `1` + Shift. TightVNC wysyła keysym wpisanego znaku.
- obraz: każda zmiana to osobny `BeginInvoke` na wątek UI, kopiowanie do GDI+ `Bitmap` pod blokadą bufora
  (wątek sieciowy czeka) i rysowanie w GDI+ z interpolacją HighQualityBicubic na procesorze.
  Przy ciągłych zmianach ekranu wątek UI nie nadąża, a klawisze i mysz czekają w kolejce.

## Rozwiązanie

Z RemoteViewing zostaje tylko rdzeń protokołu (`RemoteViewing.Vnc.VncClient`). Widok piszemy w WPF: `VncView`.

### Obraz
- `Image` z `WriteableBitmap` (`Bgr32`, format bufora RemoteViewing: 32 bpp, little-endian, R<<16 G<<8 B).
- Zmienione prostokąty z `FramebufferChanged` sumujemy w jeden obszar. Na wątek UI idzie najwyżej jedno
  zadanie naraz (priorytet `Background`, niższy niż wejście), które kopiuje obszar przez `WritePixels`.
- Zmiana rozmiaru ekranu zdalnego tworzy nową bitmapę.
- Dopasowanie do okna: `Stretch=Uniform`, obraz wyśrodkowany, skalowanie liniowe po stronie WPF (GPU).

### Mysz
- Pozycja przeliczana z obrazu na piksele ekranu zdalnego, przycinana do jego granic.
- Przyciski: lewy=1, środkowy=2, prawy=4, kółko w górę=8, w dół=16 (wciśnięcie i puszczenie na każdy ząbek).
- Kursor Windows widoczny. Kliknięcie w obraz daje fokus klawiatury.

### Klawiatura (jak TightVNC)
- Znaki z `TextInput` → keysym znaku (Latin-1 wprost, reszta `0x01000000 + kod Unicode`), wciśnięcie i puszczenie.
  Znaki sterujące (< 0x20, 0x7F) pomijane, bo przychodzą jako klawisze specjalne.
- Klawisze specjalne i modyfikatory z `PreviewKeyDown/Up` → keysym z mapy (Enter, Backspace, Tab, Esc, strzałki,
  Home/End, PgUp/PgDn, Insert/Delete, F1–F12, Shift, Ctrl, Alt, Win → Super, czyli Command na Macu).
  Caps Lock nie jest wysyłany, bo znaki z `TextInput` mają już właściwą wielkość liter.
- Skróty: gdy wciśnięty jest Ctrl, Alt albo Win (ale nie AltGr = Ctrl+Alt), litera i cyfra idą jako keysym z klawisza
  (`a`–`z`, `0`–`9`), bo `TextInput` ich nie daje.
- AltGr (polskie znaki): przed znakiem z `TextInput` wysyłane są puszczenia wciśniętych modyfikatorów innych niż Shift,
  po znaku ponowne wciśnięcia.
- Utrata fokusu: puszczenie wszystkich wciśniętych klawiszy.

## Poza zakresem
- Wydajniejsze kodowania (Tight/JPEG, ZRLE): RemoteViewing ich nie ma. Przez słabe łącze dalej wolniej niż TightVNC.
- Kursor wysyłany przez serwer (pseudo-encoding Cursor).
- Przechwytywanie klawisza Win i skrótów systemowych Windows.
- Osobne okno (tear-off) dla VNC: dziś go nie ma i zostaje bez zmian.
- Skróty Waypointa (Esc, F11, Ctrl+W, Ctrl+Tab, Alt+1..9) przy fokusie w sesji VNC idą do serwera, jak w RDP.
- Polskie litery idą jako keysymy Unicode (`0x01000105` dla „ą”), TightVNC wysyła starsze keysymy Latin-2.
  Czy macOS przyjmuje Unicode, trzeba sprawdzić na Macu.

## Po przeglądzie
- Kółko: małe kroki touchpada są sumowane, ząbek co pełne 120.
- Modyfikatory puszczane wokół znaku tylko przy AltGr (Ctrl+Spacja zostaje skrótem).
- Połówki par surogatów (emoji) pomijane.
- Przełączenie na kartę połączonej sesji VNC daje jej fokus klawiatury (jak RDP, #273).

## Kryteria akceptacji
1. Hasło z wielkimi literami, cyframi i znakami specjalnymi wpisane w Waypoincie działa na ekranie logowania macOS.
2. Wpisywane znaki pojawiają się bez wyraźnego opóźnienia, przy ciągłych zmianach ekranu okno reaguje na mysz i klawiaturę.
3. Obraz wyśrodkowany i dopasowany do okna z zachowaniem proporcji. Kliknięcie trafia w punkt pod kursorem.
4. Kółko myszy przewija, prawy przycisk otwiera menu kontekstowe.
5. Testy jednostkowe: mapa keysymów (znaki, klawisze specjalne, skróty), przeliczanie pozycji myszy, maska przycisków.
