# Prawdziwe sesje: Waypoint łączy się z maszyną, na której działa (RDP przez 127.0.0.2 i .3, SSH, VNC), a skrypt klika
# przez UI Automation. Uruchamiane w CI (.github/workflows/sessions.yml) na jednorazowej maszynie: zakłada konta
# i włącza Pulpit zdalny, więc NIE uruchamiać na własnym komputerze.
param([Parameter(Mandatory)][string]$Exe, [string]$Shots = "shots", [Parameter(Mandatory)][ValidateSet("logowanie", "jako", "ekran", "podzial", "terminal", "posredni", "lista", "systemy", "vnc")][string]$Only)
$ErrorActionPreference = "Stop"
if (-not $env:CI) { throw "Tylko w CI: skrypt zakłada konta i włącza Pulpit zdalny." }

Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -Namespace W -Name Api -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int t, bool r);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e);
'@
New-Item -ItemType Directory -Force $Shots | Out-Null
$Shots = (Resolve-Path $Shots).Path
$dir = Join-Path $env:APPDATA "RdpManager"
$AE = [System.Windows.Automation.AutomationElement]
$script:failed = @()

# ---------- klocki ----------
function All($prop, $value) {
  $c = [System.Windows.Automation.AndCondition]::new(
    [System.Windows.Automation.PropertyCondition]::new($AE::ProcessIdProperty, $script:p.Id),
    [System.Windows.Automation.PropertyCondition]::new($prop, $value))
  try { @($AE::RootElement.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)) } catch { @() }
}
function Visible($id) { @(All $AE::AutomationIdProperty $id | Where-Object { -not $_.Current.IsOffscreen }).Count -gt 0 }
function HasText($n) { @(All $AE::NameProperty $n | Where-Object { -not $_.Current.IsOffscreen }).Count -gt 0 }
function WaitFor([scriptblock]$cond, [int]$sec, [string]$what) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($sw.Elapsed.TotalSeconds -lt $sec) {
    if ($script:p.HasExited) { throw "Waypoint się zamknął (kod $($script:p.ExitCode)), czekając na: $what" }
    if (& $cond) { return }
    Start-Sleep -Milliseconds 400
  }
  throw "Nie doczekałem się w ${sec} s: $what"
}
function Get-One($prop, $value, [scriptblock]$where = { $true }) {
  $script:hit = $null
  WaitFor { $script:hit = All $prop $value | Where-Object $where | Select-Object -First 1; $null -ne $script:hit } 15 "element $value"
  $script:hit
}
function Press($e) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function ClickId($id) { Press (Get-One $AE::AutomationIdProperty $id) }
function ClickName($n) { Press (Get-One $AE::NameProperty $n { $_.Current.ControlType -ne [System.Windows.Automation.ControlType]::Text }) }
function Type-Into($id, $text) { (Get-One $AE::AutomationIdProperty $id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text) }
function Check($id, [bool]$on) {
  $t = (Get-One $AE::AutomationIdProperty $id).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
  if (($t.Current.ToggleState -eq "On") -ne $on) { $t.Toggle() }
}
function Center($e) { $r = $e.Current.BoundingRectangle; ,@([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2)) }
function Mouse($at, $flag) { [W.Api]::SetCursorPos($at[0], $at[1]) | Out-Null; Start-Sleep -Milliseconds 150; if ($flag) { [W.Api]::mouse_event($flag, 0, 0, 0, [IntPtr]::Zero) } }
function ClickMouse($e) { $c = Center $e; Mouse $c 2; Mouse $c 4; Start-Sleep -Milliseconds 500 }
function RightClick($e) { $c = Center $e; Mouse $c 8; Mouse $c 16; Start-Sleep -Milliseconds 500 }
function TabOf($n) { Get-One $AE::NameProperty $n { $_.Current.BoundingRectangle.Y -lt 40 } }
function RowOf($n) { Get-One $AE::NameProperty $n { $_.Current.BoundingRectangle.Y -gt 40 -and $_.Current.BoundingRectangle.X -lt 200 } }
# Klucz serwera mógł zatwierdzić już poprzedni scenariusz na tej maszynie, więc pytanie o niego jest opcjonalne.
function WaitConnected($what) {
  WaitFor { (HasText "Pierwsze połączenie z tym serwerem") -or (Visible "DisconnectBtn") } 60 $what
  if (HasText "Pierwsze połączenie z tym serwerem") { ClickName "Zaufaj i połącz" }
  WaitFor { Visible "DisconnectBtn" } 60 $what
}
function Type-Terminal($text) { Mouse @(500, 400) 2; [W.Api]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 500; [System.Windows.Forms.SendKeys]::SendWait($text + "{ENTER}") }
function Shot($name) {
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $img = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($img).CopyFromScreen(0, 0, 0, 0, $img.Size)
  $script:n++; $img.Save((Join-Path $Shots ("{0:00}-{1}.png" -f $script:n, $name)))
}
function LoggedOn($user) { ((quser 2>$null) -join "`n") -match "(?m)^[ >]$user\s+rdp-tcp" }
function SessionId($user) { if (((quser 2>$null) -join "`n") -match "(?m)^[ >]$user\s+(?:\S+\s+)?(\d+)\s") { $Matches[1] } }
function Forget-Passwords { foreach ($s in $servers) { cmdkey /delete:"RdpManager:$($s.Id)" 2>$null | Out-Null } }

function Start-Waypoint($settings, $list = $servers) {
  New-Item -ItemType Directory -Force $dir | Out-Null
  ConvertTo-Json @($list) -Depth 5 | Set-Content (Join-Path $dir "servers.json") -Encoding utf8
  Remove-Item (Join-Path $dir "sync-state.json") -ErrorAction SilentlyContinue
  (@{ Theme = "Dark"; RestorePrompt = $false; CheckUpdates = $false; ConfirmCloseConnected = $false; VncWarned = $true } + $settings) |
    ConvertTo-Json -Depth 5 | Set-Content (Join-Path $dir "settings.json") -Encoding utf8
  $script:p = Start-Process $Exe -PassThru
  WaitFor { $script:p.Refresh(); $script:p.MainWindowHandle -ne 0 } 60 "okno główne"
  [W.Api]::MoveWindow($script:p.MainWindowHandle, 0, 0, 1020, 720, $true) | Out-Null
  [W.Api]::SetForegroundWindow($script:p.MainWindowHandle) | Out-Null
  Start-Sleep 3
}
function Stop-Waypoint {
  if ($script:p -and -not $script:p.HasExited) { Stop-Process -Id $script:p.Id -Force; $script:p.WaitForExit() }
  foreach ($u in $users) { $id = SessionId $u; if ($id) { logoff $id 2>$null } }
  Start-Sleep 2
}
function Scenario($scenario, $name, [scriptblock]$body) {
  if ($scenario -ne $Only) { return }
  Write-Host "=== $name"
  try {
    & $body
    if (Test-Path (Join-Path $dir "crash.log")) { throw "crash.log:`n$(Get-Content (Join-Path $dir 'crash.log') -Raw)" }
    Write-Host "OK  $name"
  } catch {
    $script:failed += "$name -> $($_.Exception.Message)"
    Write-Host "BŁĄD $name -> $($_.Exception.Message)"
    try { Shot ("BLAD-" + ($name -replace '[^\w]+', '-')) } catch { }
  } finally { Stop-Waypoint; Remove-Item (Join-Path $dir "crash.log") -ErrorAction SilentlyContinue }
}
function Submit($user, $pass, [bool]$save = $false) {
  WaitFor { Visible "LoginPass" } 20 "formularz logowania"
  if ($user) { Type-Into "LoginUser" $user }
  Type-Into "LoginPass" $pass
  Check "LoginSave" $save
  ClickId "LoginBtn"
}

# ---------- maszyna ----------
$users = "wpjeden", "wpdwa"
$pass = "Aa1!" + [guid]::NewGuid().ToString("N").Substring(0, 14)   # tylko na czas tego przebiegu
foreach ($u in $users) {
  New-LocalUser $u -Password (ConvertTo-SecureString $pass -AsPlainText -Force) -PasswordNeverExpires | Out-Null
  Add-LocalGroupMember Administrators $u
  # Pierwsze logowanie zakłada profil i trwa kilkadziesiąt sekund; niech nie zjada czasu połączenia.
  Start-Process cmd "/c exit" -Credential ([pscredential]::new($u, (ConvertTo-SecureString $pass -AsPlainText -Force))) -LoadUserProfile -WorkingDirectory C:\ -Wait
}
Set-ItemProperty "HKLM:\System\CurrentControlSet\Control\Terminal Server" fDenyTSConnections 0
Enable-NetFirewallRule -DisplayGroup "Remote Desktop" -ErrorAction SilentlyContinue
Start-Service TermService
if (Get-Service sshd -ErrorAction SilentlyContinue) { Set-Service sshd -StartupType Manual; Start-Service sshd } else { Write-Host "Brak serwera SSH" }
foreach ($port in 3389, 22) { Write-Host "Port $port otwarty: $((Test-NetConnection 127.0.0.1 -Port $port -WarningAction SilentlyContinue).TcpTestSucceeded)" }

$servers = @(
  @{ Id = "e2erdp1"; Name = "Pulpit A"; Host = "127.0.0.2"; Port = 3389; Protocol = "Rdp"; Group = "Test"; AuthenticationLevel = 0 },
  @{ Id = "e2erdp2"; Name = "Pulpit B"; Host = "127.0.0.3"; Port = 3389; Protocol = "Rdp"; Group = "Test"; AuthenticationLevel = 0 },
  @{ Id = "e2essh"; Name = "Terminal"; Host = "127.0.0.1"; Port = 22; Protocol = "Ssh"; Group = "Test" },
  @{ Id = "e2evnc"; Name = "Ekran VNC"; Host = "127.0.0.1"; Port = 5900; Protocol = "Vnc"; Group = "Test" })

# ---------- RDP ----------
Scenario "logowanie" "RDP: złe hasło, poprawne, zapamiętanie, rozłączenie" {
  Start-Waypoint @{ AutoConnectServerIds = @("e2erdp1") }
  WaitFor { Visible "LoginPass" } 20 "formularz logowania"
  Shot "rdp-formularz"
  Submit "wpjeden" "zle-haslo-123"
  WaitFor { (Visible "LoginNote") -and (HasText "Serwer nie przyjął loginu albo hasła. Popraw dane i spróbuj ponownie.") } 60 "powrót do formularza po złym haśle"
  Shot "rdp-zle-haslo"
  Submit "wpjeden" $pass $true
  WaitFor { LoggedOn "wpjeden" } 120 "zalogowana sesja RDP"
  WaitFor { Visible "DisconnectBtn" } 20 "przycisk rozłączania"
  Start-Sleep 12; Shot "rdp-polaczony"
  if (((cmdkey /list) -join "`n") -notmatch "RdpManager:e2erdp1") { throw "hasło nie trafiło do Menedżera poświadczeń" }

  ClickId "DisconnectBtn"
  WaitFor { (Visible "EndReconnect") -and (HasText "Rozłączono") } 30 "ekran po rozłączeniu przez użytkownika"
  if (Visible "EndReason") { throw "rozłączenie przez użytkownika pokazuje powód jak przy błędzie" }
  Shot "rdp-rozlaczony"
  ClickId "EndReconnect"
  WaitFor { Visible "DisconnectBtn" } 60 "ponowne połączenie bez pytania o hasło"
  Start-Sleep 5; Shot "rdp-ponownie"

  # „Wyloguj" z wnętrza sesji (nie z zewnątrz: to byłoby zakończenie przez administratora).
  schtasks /create /tn wyloguj /tr "shutdown /l" /sc once /st 23:59 /ru wpjeden /it /f | Out-Null
  schtasks /run /tn wyloguj | Out-Null
  WaitFor { (Visible "EndReconnect") -and (HasText "Rozłączono") } 60 "zwykły koniec po wylogowaniu"
  Shot "rdp-wylogowany"
  ClickId "EndReconnect"
  WaitFor { LoggedOn "wpjeden" } 120 "nowa sesja"
  WaitFor { Visible "DisconnectBtn" } 30 "połączona karta"
  Start-Sleep 5
  Stop-Service TermService -Force -ErrorAction SilentlyContinue
  Get-CimInstance Win32_Service -Filter "Name='TermService'" | Where-Object ProcessId -ne 0 | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  WaitFor { Visible "EndReconnect" } 90 "ekran po awarii serwera"
  Shot "rdp-awaria"
}

Scenario "jako" "RDP: Połącz jako… przy działającej sesji" {
  Start-Waypoint @{ AutoConnectServerIds = @("e2erdp1") }
  Submit "wpjeden" $pass $true
  WaitFor { Visible "DisconnectBtn" } 120 "połączona karta"
  WaitFor { LoggedOn "wpjeden" } 60 "sesja wpjeden"
  ClickName "Rozwiń panel"; Start-Sleep 2; Shot "rdp-panel-rozwiniety"
  RightClick (RowOf "Pulpit A"); ClickName "Połącz jako…"
  WaitFor { Visible "LoginCancel" } 15 "formularz z Anuluj"
  Shot "polacz-jako"
  ClickId "LoginCancel"
  WaitFor { -not (Visible "LoginPass") } 10 "powrót do sesji"
  Start-Sleep 2; Shot "polacz-jako-anulowane"
  if (-not (LoggedOn "wpjeden")) { throw "Anuluj przerwało działającą sesję" }
  RightClick (RowOf "Pulpit A"); ClickName "Połącz jako…"
  Submit "wpdwa" $pass
  WaitFor { LoggedOn "wpdwa" } 120 "sesja wpdwa"
  WaitFor { Visible "DisconnectBtn" } 30 "połączona karta"
  Start-Sleep 10; Shot "polacz-jako-drugi-uzytkownik"
  # Anulowanie zaraz po wysłaniu formularza: ani stara, ani nowa sesja nie ma prawa wrócić.
  RightClick (RowOf "Pulpit A"); ClickName "Połącz jako…"
  Submit "wpjeden" $pass
  $cancel = $null
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while (-not $cancel -and $sw.Elapsed.TotalSeconds -lt 5) { $cancel = All $AE::AutomationIdProperty "ConnectCancel" | Select-Object -First 1 }
  if ($cancel) {
    Press $cancel
    WaitFor { Visible "EndReconnect" } 30 "ekran po anulowaniu"
    Start-Sleep 8
    if (Visible "DisconnectBtn") { throw "anulowane połączenie i tak się nawiązało" }
    Shot "polacz-jako-anulowane-w-trakcie"
  } else { Write-Host "Połączenie było szybsze niż kliknięcie Anuluj; ten krok pominięty." }
}

Scenario "ekran" "RDP: pełny ekran i tryb skupienia" {
  Forget-Passwords
  Start-Waypoint @{ AutoConnectServerIds = @("e2erdp1") }
  Submit "wpjeden" $pass $true
  WaitFor { LoggedOn "wpjeden" } 120 "sesja"
  WaitFor { Visible "DisconnectBtn" } 30 "połączona karta"
  Start-Sleep 8
  ClickName "Tryb skupienia (wł/wył) — lewa krawędź wysuwa panel"; Start-Sleep 6; Shot "tryb-skupienia"
  ClickName "Tryb skupienia (wł/wył) — lewa krawędź wysuwa panel"; Start-Sleep 5; Shot "tryb-skupienia-wylaczony"
  ClickName "Pełny ekran (na tym monitorze)"; Start-Sleep 7; Shot "pelny-ekran"
  tsdiscon (SessionId "wpjeden")
  WaitFor { Visible "EndReconnect" } 60 "ekran rozłączenia w pełnym ekranie"
  Shot "pelny-ekran-rozlaczony"
  ClickId "EndReconnect"
  WaitFor { LoggedOn "wpjeden" } 60 "ponowne połączenie w pełnym ekranie"
  Start-Sleep 6; Shot "pelny-ekran-ponownie"
}

Scenario "podzial" "RDP: podział ekranu, karty" {
  Forget-Passwords
  Start-Waypoint @{ AutoConnectServerIds = @("e2erdp1", "e2erdp2"); PanelAutoCollapse = $true }
  Submit "wpdwa" $pass $true
  WaitFor { LoggedOn "wpdwa" } 120 "sesja B"
  # Nieprzesłany formularz ma przetrwać przełączenie karty.
  Mouse (Center (TabOf "Pulpit A")) 2; [W.Api]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
  WaitFor { Visible "LoginUser" } 15 "formularz karty A"
  Type-Into "LoginUser" "wpjeden"
  Mouse (Center (TabOf "Pulpit B")) 2; [W.Api]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep 2
  Mouse (Center (TabOf "Pulpit A")) 2; [W.Api]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep 2
  $kept = (Get-One $AE::AutomationIdProperty "LoginUser").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
  if ($kept -ne "wpjeden") { throw "przełączenie karty skasowało wpisany login ('$kept')" }

  # Trzy sesje naraz (konsola i dwie zdalne) to za dużo dla tego Windows, więc obie połowy logują to samo konto:
  # druga przejmuje sesję pierwszej i dokładnie jedna połowa jest rozłączona.
  Type-Into "LoginUser" "wpdwa"
  RightClick (TabOf "Pulpit A"); Shot "menu-karty"; ClickName "Podziel ekran z tą sesją"
  WaitFor { Visible "BarText" } 20 "pasek: połowa czeka na login"
  Shot "podzial-czeka-na-login"
  ClickId "BarReconnect"
  Submit "wpdwa" $pass $true
  WaitFor { Visible "DisconnectBtn" } 90 "sesja A"
  Start-Sleep 6
  RightClick (TabOf "Pulpit B"); ClickName "Podziel ekran z tą sesją"
  WaitFor { Visible "BarText" } 20 "pasek o rozłączonej połowie"
  Shot "podzial"
  Start-Sleep 5; Shot "podzial-po-chwili"
  ClickId "BarReconnect"; Start-Sleep 12
  WaitFor { Visible "BarText" } 30 "teraz rozłączona jest druga połowa"
  Shot "podzial-zamiana"

  # Przeciągnięcie karty na środek drugiej grupuje je.
  $from = Center (TabOf "Pulpit B"); $to = Center (TabOf "Pulpit A")
  Mouse $from 2
  foreach ($i in 1..12) { [W.Api]::SetCursorPos([int]($from[0] + ($to[0] - $from[0]) * $i / 12), $from[1]) | Out-Null; [W.Api]::mouse_event(1, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 60 }
  Shot "przeciaganie"
  [W.Api]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep 2; Shot "po-przeciagnieciu"
  if ((Get-Content (Join-Path $dir "settings.json") -Raw | ConvertFrom-Json).TabGroups.Count -ne 1) { throw "przeciągnięcie nie utworzyło grupy" }
}

# ---------- SSH ----------
if (Get-Service sshd -ErrorAction SilentlyContinue) {
  Scenario "terminal" "SSH: nowy klucz, złe hasło, poprawne, rozłączenie" {
    Start-Waypoint @{ AutoConnectServerIds = @("e2essh") }
    Submit "wpjeden" "zle-haslo-123"
    WaitFor { HasText "Pierwsze połączenie z tym serwerem" } 30 "pytanie o klucz serwera"
    Shot "ssh-klucz"; ClickName "Zaufaj i połącz"
    WaitFor { Visible "LoginNote" } 40 "powrót do formularza"
    Shot "ssh-zle-haslo"
    Submit "wpjeden" $pass
    WaitFor { Visible "DisconnectBtn" } 60 "połączony terminal"
    Start-Sleep 5; Shot "ssh-polaczony"
    Type-Terminal "exit"
    WaitFor { (Visible "BarText") -and (HasText "Rozłączono") } 30 "zwykły koniec po exit"
    Shot "ssh-exit"
    ClickId "BarReconnect"
    Submit $null $pass
    WaitFor { Visible "DisconnectBtn" } 60 "ponownie połączony terminal"
    Start-Sleep 3
    # „Połącz jako…" przy działającym terminalu.
    RightClick (RowOf "Terminal"); ClickName "Połącz jako…"
    Submit "wpdwa" $pass
    WaitFor { Visible "DisconnectBtn" } 60 "terminal drugiego użytkownika"
    Start-Sleep 4; Shot "ssh-polacz-jako"
    if (Visible "BarText") { throw "koniec starej sesji rozłączył nową" }
    Restart-Service sshd -Force; Get-Process sshd -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne (Get-CimInstance Win32_Service -Filter "Name='sshd'").ProcessId } | Stop-Process -Force -ErrorAction SilentlyContinue
    WaitFor { Visible "BarText" } 60 "pasek nad rozłączonym terminalem"
    Shot "ssh-przerwane"
  }
}

# ---------- Serwer pośredni, agent SSH, zapis sesji, sprawdzanie połączenia ----------
if ($Only -eq "posredni") {
  $work = Join-Path $env:TEMP "wp-e2e"; New-Item -ItemType Directory -Force $work | Out-Null
  $sshKey = Join-Path $work "klucz"
  cmd /c "ssh-keygen -q -t rsa -b 3072 -N """" -f ""$sshKey"""
  # Konta są administratorami, więc Windows czyta klucze ze wspólnego pliku o ścisłych uprawnieniach.
  $auth = "C:\ProgramData\ssh\administrators_authorized_keys"
  Copy-Item "$sshKey.pub" $auth -Force
  icacls $auth /inheritance:r /grant "*S-1-5-32-544:F" /grant "SYSTEM:F" | Out-Null
  Restart-Service sshd -Force
  $jumpList = @(
    @{ Id = "e2ejump"; Name = "Bramka"; Host = "127.0.0.1"; Port = 22; Protocol = "Ssh"; Group = "Test"; Username = "wpjeden"; SshAgent = $true },
    @{ Id = "e2ecel"; Name = "Za bramka"; Host = "127.0.0.1"; Port = 22; Protocol = "Ssh"; Group = "Test"; Username = "wpdwa"; SshAgent = $true; SshServerId = "e2ejump" })
  $logs = Join-Path $work "zapisy"
  $cfg = @{ AutoConnectServerIds = @("e2ecel"); TermLogEnabled = $true; TermLogFolder = $logs }

  Scenario "posredni" "Bez agenta: czytelny błąd" {
    Stop-Service ssh-agent -Force -ErrorAction SilentlyContinue
    Start-Waypoint $cfg $jumpList
    WaitFor { Visible "EndReason" } 30 "powód, że agent nie działa"
    Shot "agent-nie-dziala"
    if (-not (@(All $AE::AutomationIdProperty "EndReason")[0].Current.Name -match "Agent SSH nie działa")) { throw "inny powód niż brak agenta" }
  }

  Scenario "posredni" "Agent OpenSSH, serwer pośredni, zapis sesji" {
    Set-Service ssh-agent -StartupType Manual; Start-Service ssh-agent
    cmd /c "ssh-add ""$sshKey"" 2>&1" | Write-Host
    Start-Waypoint $cfg $jumpList
    foreach ($i in 1, 2) {   # klucz serwera pośredniego i osobno celu za nim
      WaitFor { HasText "Pierwsze połączenie z tym serwerem" } 30 "pytanie o klucz $i"
      Shot "posredni-klucz-$i"; ClickName "Zaufaj i połącz"; Start-Sleep 2
    }
    WaitFor { Visible "DisconnectBtn" } 60 "terminal za serwerem pośrednim"
    Start-Sleep 3
    Type-Terminal "whoami"
    Start-Sleep 2; Shot "posredni-polaczony"
    Type-Terminal "exit"
    WaitFor { Visible "BarText" } 30 "koniec po exit"
    $file = Get-ChildItem $logs -Filter "*Za bramka.log" | Select-Object -First 1
    if (-not $file) { throw "nie powstał plik z zapisem sesji" }
    $text = Get-Content $file.FullName -Raw
    Write-Host "--- $($file.Name)`n$text`n---"
    if ($text -notmatch "(?m)^\S+\\wpdwa\s*$") { throw "w zapisie nie ma wyniku polecenia" }
    if ($text -match "\x1b") { throw "w zapisie zostały kody sterujące" }
    if ($text -notmatch "Koniec sesji") { throw "zapis nie jest domknięty" }

    RightClick (RowOf "Za bramka"); ClickName "Sprawdź połączenie…"
    WaitFor { HasText "Serwer działa i odpowiada." } 30 "wynik sprawdzania"
    Shot "sprawdzanie-polaczenia"
    ClickName "Zamknij"
  }

  Scenario "posredni" "Pageant" {
    Stop-Service ssh-agent -Force
    choco install putty.portable winscp.portable -y --no-progress | Select-Object -Last 2
    $winscp = Get-ChildItem "$env:ChocolateyInstall\lib\winscp.portable" -Recurse -Filter WinSCP.com | Select-Object -First 1
    $pageant = Get-ChildItem "$env:ChocolateyInstall\lib\putty.portable" -Recurse -Filter pageant.exe | Where-Object FullName -NotMatch "arm|32" | Select-Object -First 1
    Write-Host "Pageant: $($pageant.FullName)"
    & $winscp.FullName /keygen $sshKey /output="$sshKey.ppk" | Write-Host
    $pg = Start-Process $pageant.FullName "`"$sshKey.ppk`"" -PassThru; Start-Sleep 3
    Shot "pageant-uruchomiony"
    try {
      Start-Waypoint $cfg $jumpList
      WaitFor { Visible "DisconnectBtn" } 60 "terminal z kluczem z Pageanta"
      Start-Sleep 3; Shot "pageant-polaczony"
    } finally { Stop-Process -Id $pg.Id -Force -ErrorAction SilentlyContinue }
  }
}

# ---------- Wspólna lista serwerów ----------
if ($Only -eq "lista") {
  $cloud = Join-Path $env:TEMP "wp-chmura"; New-Item -ItemType Directory -Force $cloud | Out-Null
  $shared = Join-Path $cloud "waypoint-sync.json"
  function Read-Json($path) { Get-Content $path -Raw | ConvertFrom-Json }
  function Live($doc) { @($doc.servers.PSObject.Properties | Where-Object { -not $_.Value.deleted } | ForEach-Object Name | Sort-Object) -join "," }

  Scenario "lista" "Wspólna lista: zapis, zmiany z drugiego komputera, usunięcie" {
    cmdkey /generic:"RdpManager:e2erdp2" /user:x /pass:tajne | Out-Null
    Start-Waypoint @{ SyncFolder = $cloud }
    WaitFor { Test-Path $shared } 20 "utworzenie wspólnego pliku"
    Start-Sleep 1
    $doc = Read-Json $shared
    if ((Live $doc) -ne "e2erdp1,e2erdp2,e2essh,e2evnc") { throw "we wspólnym pliku są: $(Live $doc)" }
    if ((Get-Content $shared -Raw) -match "tajne|SavePassword") { throw "do wspólnego pliku trafiły dane lokalne" }

    # „Drugi komputer": dodaje serwer, zmienia nazwę i usuwa inny.
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $doc.servers | Add-Member "zmaca" ([pscustomobject]@{ t = $now; data = [pscustomobject]@{ Name = "Dodany na Macu"; Host = "10.0.0.9"; Port = 22; Protocol = "Ssh"; Group = "Test"; MacPole = "x" } })
    $doc.servers.e2erdp1.t = $now; $doc.servers.e2erdp1.data.Name = "Nazwa z Maca"
    $doc.servers.e2erdp2 = [pscustomobject]@{ t = $now; deleted = $true }
    $doc | ConvertTo-Json -Depth 10 | Set-Content $shared -Encoding utf8
    WaitFor { (HasText "Dodany na Macu") -and (HasText "Nazwa z Maca") -and -not (HasText "Pulpit B") } 40 "zmiany z drugiego komputera na liście"
    Shot "lista-zmiany-z-drugiego"
    if (((cmdkey /list) -join "`n") -match "RdpManager:e2erdp2") { throw "hasło usuniętego serwera zostało" }
    if (-not (Test-Path (Join-Path $dir "servers.before-sync.json"))) { throw "nie powstała kopia sprzed usunięcia" }
    $local = Read-Json (Join-Path $dir "servers.json")
    if (@($local | Where-Object { $_.Id -eq "zmaca" -and $_.MacPole -eq "x" }).Count -ne 1) { throw "zginęło pole nieznane tej wersji" }

    # Zmiana tutaj idzie do pliku, a kopia konfliktowa z chmury zostaje wczytana i posprzątana.
    $copy = Read-Json $shared
    $copy.servers | Add-Member "zkopii" ([pscustomobject]@{ t = $now; data = [pscustomobject]@{ Name = "Z kopii konfliktowej"; Host = "10.0.0.10"; Port = 22; Protocol = "Ssh"; Group = "Test" } })
    $copy | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $cloud "waypoint-sync-LAPTOP.json") -Encoding utf8
    WaitFor { HasText "Z kopii konfliktowej" } 40 "serwer z kopii konfliktowej"
    WaitFor { -not (Test-Path (Join-Path $cloud "waypoint-sync-LAPTOP.json")) } 10 "sprzątnięcie kopii"
    RightClick (RowOf "Terminal"); ClickName "Przypnij"
    WaitFor { (Read-Json $shared).servers.e2essh.data.Pinned -eq $true } 20 "przypięcie we wspólnym pliku"

    # Uszkodzony plik: nic nie ginie i nic nie jest nadpisywane.
    Set-Content $shared "{ uciety" -Encoding utf8
    ClickId "PanelSettings"; Start-Sleep 1; ClickMouse (Get-One $AE::NameProperty "Dane aplikacji"); Start-Sleep 18
    WaitFor { HasText "Plik wspólnej listy jest uszkodzony albo pochodzi z innego programu. Nic w nim nie zmieniam." } 20 "komunikat o uszkodzonym pliku"
    Shot "lista-uszkodzony-plik"
    if ((Get-Content $shared -Raw).Trim() -ne "{ uciety") { throw "uszkodzony plik został nadpisany" }
  }

  Scenario "lista" "Wspólna lista: uszkodzona lista na tym komputerze nie kasuje serwerów u innych" {
    Remove-Item (Join-Path $cloud "*") -Force
    Start-Waypoint @{ SyncFolder = $cloud }
    WaitFor { Test-Path $shared } 20 "utworzenie wspólnego pliku"; Start-Sleep 2
    Stop-Process -Id $script:p.Id -Force; $script:p.WaitForExit()
    Set-Content (Join-Path $dir "servers.json") "[]" -Encoding utf8
    $script:p = Start-Process $Exe -PassThru
    WaitFor { HasText "Pulpit A" } 60 "serwery wracają ze wspólnej listy"
    Start-Sleep 3
    if ((Live (Read-Json $shared)) -ne "e2erdp1,e2erdp2,e2essh,e2evnc") { throw "ze wspólnego pliku zniknęły serwery: $(Live (Read-Json $shared))" }
  }
}

# ---------- Tailscale, ~/.ssh/config, menedżer haseł ----------
if ($Only -eq "systemy") {
  $work = Join-Path $env:TEMP "wp-systemy"; New-Item -ItemType Directory -Force $work | Out-Null

  # Podstawiony program tailscale.exe: oddaje tę samą odpowiedź, którą sprawdzają testy jednostkowe.
  $sample = (Resolve-Path (Join-Path $PSScriptRoot "../shared/tailscale-status.json")).Path
  $code = 'using System; class P { static int Main(string[] a) { if (string.Join(" ", a) != "status --json") return 2; Console.OutputEncoding = new System.Text.UTF8Encoding(false); Console.Write(System.IO.File.ReadAllText(@"' + $sample + '")); return 0; } }'
  $code | Set-Content (Join-Path $work "ts.cs") -Encoding utf8
  powershell.exe -NoProfile -Command "Add-Type -TypeDefinition (Get-Content '$work\ts.cs' -Raw) -OutputType ConsoleApplication -OutputAssembly '$work\tailscale.exe'"
  if (-not (Test-Path "$work\tailscale.exe")) { throw "nie zbudował się podstawiony tailscale.exe" }
  $env:PATH = "$work;$env:PATH"

  Scenario "systemy" "Tailscale: komputery na Pulpicie i podpowiedź" {
    Start-Waypoint @{} @(@{ Id = "ts1"; Name = "Serwer w domu"; Host = "serwer.tail1234.ts.net"; Port = 22; Protocol = "Ssh"; Group = "Test"; Username = "x" })
    WaitFor { (HasText "Mac Studio") -and (HasText "BIURO-PC") } 30 "komputery z Tailscale"
    if (HasText "iPhone") { throw "telefon na liście komputerów" }
    Start-Sleep 1; Shot "tailscale-pulpit"
    Press (All $AE::NameProperty "Dodaj" | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button } | Select-Object -First 1)
    WaitFor { Visible "HostBox" } 15 "okno nowego serwera"
    $added = (Get-One $AE::AutomationIdProperty "HostBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($added -ne "biuro-pc.tail1234.ts.net") { throw "w oknie jest adres $added" }
    Shot "tailscale-dodaj"
    ClickName "Anuluj"; Start-Sleep 1
    RightClick (RowOf "Serwer w domu"); ClickName "Sprawdź połączenie…"
    WaitFor { @(All $AE::AutomationIdProperty "CheckHint" | Where-Object { $_.Current.Name -like "Tailscale zgłasza, że ten komputer jest wyłączony*" }).Count -gt 0 } 40 "podpowiedź z Tailscale"
    Shot "tailscale-podpowiedz"
  }

  Scenario "systemy" "Import z ~/.ssh/config" {
    $cfgDir = Join-Path $env:USERPROFILE ".ssh"; New-Item -ItemType Directory -Force $cfgDir | Out-Null
    "Host brama`n  HostName 10.9.9.1`n  User ops`nHost baza`n  HostName 10.9.9.2`n  ProxyJump brama`nHost github.com`n  User git`n" | Set-Content (Join-Path $cfgDir "config") -Encoding utf8NoBOM
    Start-Waypoint @{}
    ClickName "Więcej"; Start-Sleep 1; ClickName "Importuj…"
    Start-Sleep 1; Shot "import-okno"
    ClickMouse (Get-One $AE::NameProperty "Konfiguracja SSH")
    WaitFor { HasText "Import z konfiguracji SSH" } 15 "wynik importu"
    Shot "import-wynik"; ClickName "OK"; Start-Sleep 1
    $list = Get-Content (Join-Path $dir "servers.json") -Raw | ConvertFrom-Json
    $jump = $list | Where-Object Name -eq "brama"; $db = $list | Where-Object Name -eq "baza"
    if (-not $jump -or $db.SshServerId -ne $jump.Id -or $db.Host -ne "10.9.9.2") { throw "import nie połączył serwera z bramą" }
    if ($list | Where-Object Name -eq "github.com") { throw "wpis Gita trafił na listę" }
  }

  Scenario "systemy" "Hasła z eksportu Proton Pass" {
    # Prawdziwy układ eksportu: ZIP z „Proton Pass/data.json". Hasło terminala działa, więc import kończy się zalogowaniem.
    $exp = Join-Path $work "eksport"; New-Item -ItemType Directory -Force "$exp\Proton Pass" | Out-Null
    $login = { param($name, $user, $pw, $urls) @{ state = 1; data = @{ type = "login"; metadata = @{ name = $name; note = "" }; content = @{ itemUsername = $user; itemEmail = ""; password = $pw; urls = @($urls); totpUri = "" } } } }
    @{ version = "1.31.0"; userId = "x"; vaults = @{ v1 = @{ name = "Praca"; items = @((& $login "Serwer testowy" "wpjeden" $pass "ssh://127.0.0.1:22"), (& $login "Baza stara" "" "a" @()), (& $login "Baza nowa" "" "b" @())) } } } |
      ConvertTo-Json -Depth 12 | Set-Content "$exp\Proton Pass\data.json" -Encoding utf8NoBOM
    $zip = Join-Path $work "Proton Pass_export.zip"; Compress-Archive "$exp\Proton Pass" $zip -Force
    Start-Waypoint @{} @(
      @{ Id = "e2eproton"; Name = "Z Protona"; Host = "127.0.0.1"; Port = 22; Protocol = "Ssh"; Group = "Test" },
      @{ Id = "e2ebaza"; Name = "Baza"; Host = "10.9.9.9"; Port = 22; Protocol = "Ssh"; Group = "Test"; Username = "x" })
    ClickName "Więcej"; Start-Sleep 1; ClickName "Importuj…"; Start-Sleep 1
    ClickMouse (Get-One $AE::NameProperty "Proton Pass")
    Start-Sleep 3; [System.Windows.Forms.SendKeys]::SendWait(($zip -replace '([~+^%(){}\[\]])', '{$1}'));   # „~” z RUNNER~1 to dla SendKeys Enter
    Start-Sleep 1; [System.Windows.Forms.SendKeys]::SendWait("{ENTER}")
    WaitFor { HasText "Zapisz hasła: 1" } 20 "podgląd dopasowań"
    Shot "proton-podglad"
    ClickId "ProtonSave"
    WaitFor { @(All $AE::NameProperty "Tak").Count -gt 0 } 15 "pytanie o usunięcie pliku"
    Shot "proton-usunac"; ClickName "Tak"; Start-Sleep 1
    if (Test-Path $zip) { throw "plik eksportu nie został usunięty" }
    $s = Get-Content (Join-Path $dir "servers.json") -Raw | ConvertFrom-Json | Where-Object Id -eq "e2eproton"
    if ($s.Username -ne "wpjeden" -or -not $s.SavePassword) { throw "serwer nie dostał loginu i zapisanego hasła" }
    if ((Get-Content (Join-Path $dir "servers.json") -Raw) -match [regex]::Escape($pass)) { throw "hasło trafiło do servers.json" }
    ClickMouse (RowOf "Z Protona")
    WaitConnected "terminal z hasłem z Protona"
    Start-Sleep 2; Shot "proton-polaczony"
  }

  Scenario "systemy" "Hasło z KeePassXC" {
    choco install keepassxc -y --no-progress | Select-Object -Last 2
    $cli = Join-Path $env:ProgramFiles "KeePassXC\keepassxc-cli.exe"
    if (-not (Test-Path $cli)) { throw "brak keepassxc-cli.exe" }
    $db = Join-Path $work "hasła testowe.kdbx"
    $master = "Główne-" + [guid]::NewGuid().ToString("N").Substring(0, 12)
    $env:ENCODING_OVERRIDE = "UTF-8"; $OutputEncoding = [Text.UTF8Encoding]::new($false)
    "$master`n$master" | & $cli db-create -q -p $db
    $master | & $cli mkdir -q $db "Serwery"
    "$master`n$pass" | & $cli add -q -p -u wpjeden $db "Serwery/terminal żółty"
    Remove-Item Env:ENCODING_OVERRIDE
    Start-Waypoint @{ AutoConnectServerIds = @("e2ekp"); KeePassDatabase = $db } @(
      @{ Id = "e2ekp"; Name = "Z KeePassXC"; Host = "127.0.0.1"; Port = 22; Protocol = "Ssh"; Group = "Test"; Username = "wpjeden"; PasswordRef = "keepassxc://Serwery/terminal żółty" })
    WaitFor { Visible "MaskedBox" } 30 "pytanie o hasło główne"
    if (-not (HasText "Czekam na hasło z KeePassXC…")) { throw "karta nie mówi, na co czeka" }
    Shot "keepassxc-pytanie"
    Type-Into "MaskedBox" "zle"; ClickName "OK"
    WaitFor { @(All $AE::NameProperty "To hasło nie pasuje. Hasło główne do KeePassXC:").Count -gt 0 } 30 "ponowne pytanie"
    Type-Into "MaskedBox" $master; ClickName "OK"
    WaitConnected "terminal z hasłem z KeePassXC"
    Start-Sleep 3; Shot "keepassxc-polaczony"
    if ((Get-Content (Join-Path $dir "servers.json") -Raw) -match [regex]::Escape($pass)) { throw "hasło trafiło do servers.json" }
    RightClick (RowOf "Z KeePassXC"); ClickName "Edytuj…"
    WaitFor { Visible "HostBox" } 15 "okno edycji"
    ClickMouse (Get-One $AE::NameProperty "Logowanie"); Start-Sleep 1
    ClickName "Sprawdź"
    WaitFor { HasText "Działa: hasło zostało odczytane." } 30 "sprawdzenie wpisu"
    Shot "keepassxc-edycja"
  }
}

# ---------- VNC ----------
if ($Only -eq "vnc") { try {
  choco install tightvnc -y --no-progress --installarguments '"SET_USEVNCAUTHENTICATION=1 VALUE_OF_USEVNCAUTHENTICATION=1 SET_PASSWORD=1 VALUE_OF_PASSWORD=Vnc12345 SET_ALLOWLOOPBACK=1 VALUE_OF_ALLOWLOOPBACK=1"' | Select-Object -Last 3
  Set-ItemProperty "HKLM:\SOFTWARE\TightVNC\Server" AllowLoopback 1 -ErrorAction SilentlyContinue
  Restart-Service tvnserver -ErrorAction Stop; Start-Sleep 3
  $vnc = (Test-NetConnection 127.0.0.1 -Port 5900 -WarningAction SilentlyContinue).TcpTestSucceeded
} catch { throw "Serwer VNC nie wystartował: $($_.Exception.Message)" } }
if ($vnc) {
  Scenario "vnc" "VNC: złe hasło, poprawne" {
    Start-Waypoint @{ AutoConnectServerIds = @("e2evnc") }
    Submit $null "zle"
    WaitFor { Visible "LoginNote" } 40 "powrót do formularza"
    Shot "vnc-zle-haslo"
    Submit $null "Vnc12345" $true
    WaitFor { Visible "DisconnectBtn" } 60 "połączony VNC"
    Start-Sleep 5; Shot "vnc-polaczony"
  }
}

if ($script:failed.Count) { Write-Host "`nNIEUDANE:"; $script:failed | ForEach-Object { Write-Host " - $_" }; exit 1 }
Write-Host "`nWszystkie scenariusze przeszły."
