WayPoint — logo / ikona (znak „W" — trasa z punktami)
=====================================================

Znak: łamana trasy w kształcie „W" z jasnymi punktami na początku i końcu
oraz większą od linii białą kropką celu pośrodku. Punkty są pełne i leżą na
siatce pikseli rozmiaru 16 px, dlatego widać je także w najmniejszej ikonie.

Kolory marki
  Gradient znaku      #5B8CFF  ->  #7C4DFF   (niebieski -> fiolet, po przekątnej)
  Punkty początku/końca #A9C4FF              (na jasnym tle #5B8CFF)
  Punkt docelowy      #FFFFFF                (na jasnym tle #0F1117)
  Ink (tło kafla)     #0F1117
  Paper (tło jasne)   #EEF1F4

MASTER
  waypoint-logo.svg                  kafel 512x512 (r=112) — źródło prawdy dla całej reszty

ZMIANA LOGO
  1. Popraw waypoint-logo.svg.
  2. Na Macu, z katalogu repo:  swift scripts/make-logo.swift
     Skrypt buduje wszystkie pliki z tego katalogu, ikonę Windows (app.ico) i pliki ikon Maca.
  3. Przenieś ręcznie geometrię wklejoną w kod:
     src/RdpManager/Themes/Logo.xaml  (znak w oknach wersji Windows)
     site/index.html                  (favicon, nagłówek, pasek okna w hero)
  4. Obrazek do social mediów (site/og-image.png): scripts\make-og-image.ps1 na Windows.

IKONA APLIKACJI — kafel (ciemne tło + znak); tak wygląda ikona w Windows
  waypoint-icon-tile.svg             wektor
  waypoint.ico                       wielorozmiarowy .ico (16-256)
  icon/waypoint-*.png                16/32/48/64/128/256/512 px

  Kafel jest wariantem DOMYŚLNYM także na pasku zadań: niesie własne ciemne tło,
  więc czyta się tak samo na jasnym i ciemnym pasku (stąd nie ma już osobnego
  wariantu „bright", który był potrzebny przy jednolitym, ciemnym znaku kobaltowym).

ZNAK BEZ TŁA — przezroczysty, do nakładek i lockupów na ciemnym tle
  waypoint-glyph.svg                 wektor
  waypoint-glyph.ico                 wielorozmiarowy .ico (16-256)
  glyph/waypoint-glyph-*.png         16/32/48/64/128/256/512 px

ZNAK NA TŁO (do dokumentów)
  waypoint-mark-on-light.svg / -512.png / -256.png    (na jasne tło — ciemna kropka celu)
  waypoint-mark-on-dark.svg  / -512.png / -256.png    (na ciemne tło — biała kropka celu)

WINDOWS
  src\RdpManager\Assets\app.ico      (w .csproj: <ApplicationIcon>Assets\app.ico</ApplicationIcon>)
  Bez Maca można go złożyć z obrazka: scripts\waypoint-icon.png  ->  scripts\make-icon.ps1

MACOS (mac/Resources)
  AppIcon.icon                       ikona warstwowa, macOS 26+ (tło i szkło: icon.json, edycja w Icon Composer)
  AppIcon.svg, AppIcon-1024.png      zwykła ikona, macOS 14 i 15
  MenuBarIconTemplate.pdf            jednokolorowy znak na pasek menu, 18 pt
