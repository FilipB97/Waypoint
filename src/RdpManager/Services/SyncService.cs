using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using RdpManager.Core;

namespace RdpManager.Services
{
    /// <summary>
    /// Wspólna lista serwerów w folderze użytkownika (OneDrive, iCloud Drive…): docs/specs/sync.md. Scalanie robi
    /// <see cref="ListSync"/>, tu są pliki i harmonogram: chwilę po zmianie na liście oraz gdy zmieni się wspólny plik.
    /// Folder oglądamy co kilkanaście sekund, bo powiadomienia systemu o plikach w folderach chmury bywają gubione.
    /// </summary>
    internal sealed class SyncService
    {
        public const string FileName = "waypoint-sync.json";
        private const string StateName = "sync-state.json";
        private const string LocalName = "sync-local.txt";   // odcisk listy zapisanej przez aplikację
        private const long MaxBytes = 32 * 1024 * 1024;

        private readonly MainWindow _owner;
        private readonly DispatcherTimer _poll, _soon;
        private bool _busy, _again;
        private string _seen;   // jak wyglądał folder po ostatnim scaleniu; null = scal przy najbliższej okazji

        /// <summary>Zdanie do Ustawień i czy to błąd. Puste, gdy lista nie jest wspólna.</summary>
        public string Status { get; private set; } = "";
        public bool Failed { get; private set; }
        public event Action StatusChanged;

        public SyncService(MainWindow owner)
        {
            _owner = owner;
            _poll = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromSeconds(15) };
            _poll.Tick += async (_, _) => { if (await Task.Run(() => Look(Folder)) != _seen) await RunAsync(); };
            _soon = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromSeconds(1.5) };
            _soon.Tick += async (_, _) => { _soon.Stop(); await RunAsync(); };
        }

        private string Folder => _owner._settings.SyncFolder ?? "";
        public bool Enabled => Folder.Length > 0;

        public async void Start()
        {
            if (!Enabled) return;
            // Listę zmieniło coś poza Waypointem: łączymy jak przy pierwszym dołączeniu, żeby nie rozesłać usunięć.
            if (!SameAsSaved()) File.Delete(StatePath);
            _poll.Start();
            await RunAsync();
        }

        public void Stop() { _poll.Stop(); _soon.Stop(); }

        /// <summary>Lista na tym komputerze się zmieniła; kilka zmian pod rząd to jedno scalenie.</summary>
        public void Request()
        {
            if (!Enabled) return;
            RememberList();
            _soon.Stop();
            _soon.Start();
        }

        private static string LocalPath => Path.Combine(SettingsStore.Dir, LocalName);

        private string Fingerprint() => ListSync.Fingerprint(_owner._vm.Servers.Select(ToJson), _owner._credProfiles.Select(ToJson));

        /// <summary>Zapamiętuje, jak wygląda lista zapisana przez aplikację. Wołać po każdym jej zapisie.</summary>
        public void RememberList()
        {
            try { AtomicFile.WriteAllText(LocalPath, Fingerprint()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* najwyżej następny start połączy listy */ }
        }

        private bool SameAsSaved()
        {
            try { return File.Exists(LocalPath) && File.ReadAllText(LocalPath) == Fingerprint(); }
            catch (IOException) { return false; }
        }

        /// <summary>Włącza wspólną listę w folderze. Zwraca liczbę serwerów, które doszły, albo null, gdy się nie udało (powód w <see cref="Status"/>).</summary>
        public async Task<int?> EnableAsync(string folder)
        {
            Stop();
            File.Delete(StatePath);   // zawsze jak pierwsze dołączenie: listy się łączą i nic nie ginie
            _owner._settings.SyncFolder = folder;
            // Przykłady z pierwszego uruchomienia nie mają czego szukać na liście, która już istnieje.
            if (File.Exists(Path.Combine(folder, FileName)))
                foreach (var sample in _owner._vm.Servers.Where(Models.TestData.IsSample).ToList()) _owner._vm.Remove(sample);
            int? added = await RunAsync();
            if (added == null) _owner._settings.SyncFolder = "";
            else _poll.Start();
            SettingsStore.Save(_owner._settings);
            return added;
        }

        public void Disable()
        {
            Stop();
            _owner._settings.SyncFolder = "";
            SettingsStore.Save(_owner._settings);
            try { File.Delete(StatePath); } catch (IOException) { /* przy ponownym włączeniu i tak kasujemy */ }
            Report("", false);
        }

        private static string StatePath => Path.Combine(SettingsStore.Dir, StateName);

        // ---------- Scalanie ----------

        public async Task<int?> RunAsync()
        {
            if (!Enabled) return null;
            if (_busy) { _again = true; return null; }
            // Otwarte okno dialogowe może właśnie edytować serwer z listy.
            if (ComponentDispatcher.IsThreadModal) { _soon.Stop(); _soon.Start(); return null; }
            _busy = true;
            try
            {
                string folder = Folder;
                var disk = await Task.Run(() => Read(folder));
                if (folder != Folder) return null;   // w międzyczasie wyłączono albo zmieniono folder
                if (ComponentDispatcher.IsThreadModal) { _soon.Start(); return null; }
                if (disk.Error != null && disk.State == null)
                {
                    if (!disk.Retry) _seen = await Task.Run(() => Look(folder));
                    Report(disk.Error, true);
                    return null;
                }

                var r = ListSync.Merge(_owner._vm.Servers.Select(ToJson).ToList(), _owner._credProfiles.Select(ToJson).ToList(),
                    disk.State, disk.Remote, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (r.LocalChanged) _owner.ApplySync(r);
                RememberList();

                string text = r.Document.Serialize();
                string error = await Task.Run(() => Write(folder, disk, text));
                Report(error ?? string.Format(L("S.sync.ok"), DateTime.Now.ToString("t", LocalizationManager.Culture)), error != null);
                return error == null ? r.Added : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Report(string.Format(L("S.sync.err"), ex.Message), true);
                return null;
            }
            finally
            {
                _busy = false;
                if (_again) { _again = false; Request(); }
            }
        }

        private void Report(string status, bool failed)
        {
            Status = status;
            Failed = failed;
            StatusChanged?.Invoke();
        }

        private static JsonObject ToJson<T>(T item) => (JsonObject)JsonSerializer.SerializeToNode(item);
        private static string L(string key) => LocalizationManager.S(key);

        // ---------- Pliki (wątek roboczy) ----------

        private sealed class Disk
        {
            public SyncDocument State;
            public List<SyncDocument> Remote = new List<SyncDocument>();
            public string MainText;
            public List<string> Copies = new List<string>();
            /// <summary>Folderu ani pliku nie wolno teraz ruszać; zmiany zbieramy tylko w stanie lokalnym.</summary>
            public string Error;
            /// <summary>Błąd chwilowy (plik zajęty): próbujemy ponownie, nie czekając na zmianę w folderze.</summary>
            public bool Retry;
        }

        private Disk Read(string folder)
        {
            var d = new Disk();
            if (File.Exists(StatePath))
            {
                // Uszkodzony stan = jak pierwsze dołączenie: listy się połączą, najwyżej wróci coś usuniętego.
                try { d.State = SyncDocument.Parse(File.ReadAllText(StatePath)); } catch (SyncFormatException) { }
            }
            _seen = null;
            if (!Directory.Exists(folder)) { d.Error = L("S.sync.nofolder"); return d; }
            try
            {
                string main = Path.Combine(folder, FileName);
                if (File.Exists(main))
                {
                    d.MainText = ReadShared(main);
                    d.Remote.Add(SyncDocument.Parse(d.MainText));
                }
                // Kopie konfliktowe: „waypoint-sync-KOMPUTER.json", „waypoint-sync 2.json"…
                foreach (var file in Directory.EnumerateFiles(folder, "waypoint-sync*.json"))
                {
                    if (string.Equals(Path.GetFileName(file), FileName, StringComparison.OrdinalIgnoreCase)) continue;
                    try { d.Remote.Add(SyncDocument.Parse(ReadShared(file))); d.Copies.Add(file); }
                    catch (SyncFormatException) { /* nie nasz plik: zostaje w spokoju */ }
                }
            }
            catch (SyncFormatException ex) { d.Error = L(ex.Newer ? "S.sync.newer" : "S.sync.bad"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { d.Error = string.Format(L("S.sync.err"), ex.Message); d.Retry = true; }
            if (d.Error != null) d.Remote.Clear();
            return d;
        }

        private static string ReadShared(string path)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length > MaxBytes) throw new SyncFormatException(newer: false);
            using var r = new StreamReader(f);
            return r.ReadToEnd();
        }

        private string Write(string folder, Disk disk, string text)
        {
            if (disk.State?.Serialize() != text) AtomicFile.WriteAllText(StatePath, text);
            if (disk.Error != null)
            {
                if (!disk.Retry) _seen = Look(folder);
                return disk.Error;
            }
            try
            {
                if (disk.Remote.Count != 1 || disk.MainText == null || disk.Remote[0].Serialize() != text)
                    AtomicFile.WriteAllText(Path.Combine(folder, FileName), text);
                foreach (var copy in disk.Copies) File.Delete(copy);   // ich zmiany są już we wspólnym pliku
                _seen = Look(folder);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return string.Format(L("S.sync.err"), ex.Message);   // _seen zostaje null, więc spróbujemy ponownie
            }
        }

        // Odcisk folderu bez czytania plików: chmura nie musi ich wtedy pobierać.
        private static string Look(string folder)
        {
            try
            {
                if (!Directory.Exists(folder)) return "";
                return string.Join("|", new DirectoryInfo(folder).EnumerateFiles("waypoint-sync*.json")
                    .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => f.Name + ":" + f.Length + ":" + f.LastWriteTimeUtc.Ticks));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        }
    }
}
