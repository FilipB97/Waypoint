# Wspólna lista serwerów (Windows i macOS)

## Cel
Ta sama lista serwerów na każdym komputerze użytkownika. Waypoint nie ma własnego serwera: użytkownik wskazuje folder, który
i tak ma na wszystkich komputerach (OneDrive, iCloud Drive, Dropbox, dysk sieciowy).

## Co się synchronizuje
| Tak | Nie |
|---|---|
| Serwery, grupy, tagi, notatki, przypięcie, kolejność | **Hasła.** Zostają w Menedżerze poświadczeń / Pęku kluczy każdego komputera |
| Profile poświadczeń (nazwa, domena, login) | Ustawienia aplikacji, historia połączeń, zaufane klucze serwerów |
| | Kolekcje REST (mają osobne pliki) i porty COM (należą do komputera) |
| | Pola lokalne serwera: `PrivateKeyPath`, `SavePassword`, `Status`, `Initials`, `SchemaVersion` |

Folder musi należeć do użytkownika: kto może zmieniać plik, może podmienić adres serwera, a połączenie wyśle tam zapisane hasło.

## Plik `waypoint-sync.json`
```json
{
  "format": "waypoint-sync",
  "version": 1,
  "servers":  { "<Id>": { "t": 1767200000000, "data": { "Name": "…", "Host": "…" } },
                "<Id>": { "t": 1767200500000, "deleted": true } },
  "profiles": { "<Id>": { "t": 1767200000000, "data": { "Name": "…" } } },
  "order":    { "t": 1767200000000, "ids": ["<Id>", "<Id>"] }
}
```
- `t`: czas zmiany w ms (UTC).
- `data`: pola jak w `servers.json` / `credprofiles.json`, bez `Id` i pól lokalnych, bez wartości pustych (`null`, `""`, `[]`)
  i bez wartości domyślnych znanych pól. Dzięki temu Mac, który nie zapisuje pól RDP, i Windows, który zapisuje wszystkie, dają
  ten sam wpis. Nieznane pola przechodzą bez zmian.
- Obok danych aplikacji każdy komputer trzyma `sync-state.json`: ten sam format, stan po ostatnim scaleniu.

## Scalanie
1. **Oznaczenie zmian.** Lokalna lista jest porównywana ze stanem. Inny wpis dostaje `t = max(teraz, poprzednie t + 1)`, brakujący
   zostaje oznaczony `deleted`. Działa to także bez dostępu do folderu.
2. **Wybór.** Dla każdego `Id` wygrywa większe `t`. Remis: istniejący przed usuniętym, potem większy zapis kanoniczny.
3. **Kolejność** ma własne `t`, które rośnie tylko przy przestawieniu; nowe serwery trafiają na koniec. Przy remisie porównywane są
   listy uzupełnione do tych samych, istniejących serwerów.
4. **Pierwsze dołączenie** (brak `sync-state.json`): nic nie ginie, listy się łączą. Przy tym samym `Id` wygrywa wspólny plik. Ten sam
   serwer z innym `Id` (protokół, adres, port, login i nazwa) przejmuje `Id` ze wspólnego pliku razem z zapisanym hasłem.
5. Ślady po usunięciu znikają po 180 dniach.

Wynik nie zależy od kolejności scalania, więc komputery zawsze dochodzą do tej samej listy, także gdy chmura odrzuci czyjś zapis:
odrzucone zmiany są w stanie lokalnym i wracają przy następnym scaleniu. Kopie konfliktowe (`waypoint-sync*.json`) są wczytywane
i usuwane po zapisaniu wspólnego pliku.

## Zabezpieczenia
- Brak folderu, pliku nie da się odczytać, inny format albo nowsza `version`: nic nie jest zapisywane, Ustawienia pokazują powód.
- Usunięcie serwera na jednym komputerze usuwa na pozostałych także zapisane do niego hasło. Przed usunięciem lista trafia do
  `servers.before-sync.json`.
- `sync-local.txt` trzyma odcisk listy zapisanej przez aplikację. Jeśli przy starcie lista jest inna (plik uszkodzony, cofnięty przez
  antywirus, odtworzony z kopii), scalanie rusza jak pierwsze dołączenie. Bez tego brakujące serwery wyglądałyby na usunięte
  i zniknęłyby na wszystkich komputerach.
- Zmiany z zewnątrz czekają, gdy otwarte jest okno dialogowe (np. edycja serwera).

## Kod
Windows: `Core/ListSync.cs`, `Services/SyncService.cs`. Mac: `ListSync.swift`, `SyncModel.swift`. Te same przypadki testowe
w `ListSyncTests.cs` i `ListSyncTests.swift`.
