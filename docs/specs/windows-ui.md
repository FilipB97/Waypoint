# Odświeżony wygląd na Windows

Makieta: https://claude.ai/artifact/QoNVo1mNYQdPve6YUmTJkZ. Wdrożenie w trzech częściach.

## 1. Panel boczny

- Jeden panel zamiast dwóch kolumn: widoki aplikacji u góry, pod nimi wyszukiwarka i lista serwerów, w stopce dodawanie
  serwera, szybkie połączenie, ustawienia i „Więcej" (import, generator haseł).
- Zwinięty panel to wąski pasek: widoki oraz przypięte i otwarte serwery. Serwery jako kafelki z inicjałami, bo przy kilku
  pulpitach zdalnych same ikony protokołu byłyby nie do odróżnienia.
- Przy RDP, VNC i Glass panel zwija się sam (`PanelAutoCollapse`). Ręczna zmiana wygrywa: przy pulpicie zdalnym do
  zamknięcia aplikacji, poza nim na stałe (`PanelCollapsed`). Logika: `Core/PanelState`.
- Wiersz w stylu domyślnym: ikona protokołu w jego kolorze (albo w kolorze ustawionym dla serwera), nazwa i krótki stan:
  „offline" albo opóźnienie. „offline" dopiero po pierwszym sprawdzeniu i tylko tam, gdzie sprawdzanie ma sens.
- Styl minimalistyczny i gęsty oraz układy grup zostają bez zmian. Klik w serwer dalej od razu łączy.

## 2. Karty i akcje sesji w pasku tytułu

- Pasek tytułu niesie karty (`CenterContent`) i akcje aktywnej sesji (`TrailingContent`). WPF-UI oddaje im kliknięcia,
  a pusta reszta paska dalej przesuwa okno; 48 px zostaje wolne także przy pełnym pasku.
- Karty zaczynają się za panelem bocznym, równo z treścią. Widać je w każdym widoku; klik wraca do sesji.
- Tryb skupienia chowa tylko panel boczny. Pasek tytułu zostaje, więc nie ma już drugiego zestawu przycisków okna.
- Styl domyślny: karta zrośnięta z treścią, z ikoną protokołu. Blokowy i znacznik zostają. Wysokość paska nie zależy od
  stylu (40 px, w zwartych układach 32 px), więc zmiana stylu nie zmienia rozdzielczości pulpitu zdalnego.
- „+" obok kart otwiera paletę poleceń.

## 3. Pulpit, strona serwera i Ctrl+K

- Pulpit ma dwie zakładki: Przegląd (szybkie połączenie, ostatnio używane, do sprawdzenia, zestawy) i dotychczasowe Statystyki.
- „Do sprawdzenia" pokazuje nową wersję oraz serwery, które nie odpowiadają, ale tylko przypięte i niedawno używane.
- Zestaw to grupa od 2 do 10 serwerów; otwiera się jednym kliknięciem.
- Strona serwera: menu wiersza, „Szczegóły". Historia pochodzi z `connections.log`; czas trwania jest tylko tam, gdzie
  dziennik ma wpis o rozłączeniu (dziś RDP).
- Ctrl+K (i Ctrl+P) szuka w kartach, serwerach i poleceniach, otwiera całą grupę i łączy z wpisanym adresem. Ctrl+F
  przenosi do listy serwerów.
- Kod: `Controllers/PagesController`, `Core/ConnectionHistory`.

## 4. Dopracowanie

Makieta: strona „Dopracowanie" w tym samym pliku.

- Panel ma dwa widoki: Pulpit i Kolekcje REST. Aplikacja startuje na Pulpicie, a zamknięcie ostatniej karty do niego wraca.
  „Ostatnie" to „Pokaż wszystkie" na Pulpicie.
- Filtr typów połączeń jest pod przyciskiem obok wyszukiwarki i przyjmuje kilka typów naraz.
- W miejscu sesji: logowanie, łączenie, powód rozłączenia. Regułę ma `Core/SessionPane`, treść `SessionManager.ShowPane`.
  Rozłączony terminal i pliki zostają na ekranie, a powód jest w pasku nad nimi. Odrzucone hasło wraca do formularza.
  Nieprzesłany formularz przetrwa przełączenie karty.
- Komunikaty: `AppMessage` zamiast MessageBox. Pytania o rzeczy nieodwracalne mają domyślnie „Anuluj".
  Krótkie potwierdzenia pokazuje `MainWindow.SetStatus` na dole okna.
- Ustawienia: kategorie w panelu, każde ustawienie to karta, zapis od razu.
- Obszar treści ma zaokrąglony róg przy panelu. Pulpit zdalny dostaje pełny prostokąt, bo jego okna nie da się przyciąć.
- Przyciski główne: akcent przyciemniony tak, żeby biały napis miał kontrast 4,5 (`ColorMath.ButtonFill`).
