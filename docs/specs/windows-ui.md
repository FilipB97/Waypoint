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

Do zrobienia. Muszą dalej działać: przeciąganie kart, grupy, podział widoku i tryb skupienia.

## 3. Pulpit, strona serwera i Ctrl+K

Do zrobienia. Strona serwera otwierana z menu wiersza.
