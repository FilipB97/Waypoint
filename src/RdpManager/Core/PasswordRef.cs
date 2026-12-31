using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RdpManager.Core
{
    public enum PasswordManagerKind { OnePassword, Bitwarden, KeePassXc, ProtonPass }

    /// <summary>
    /// Wskazanie hasła w menedżerze haseł, zapisywane przy serwerze zamiast hasła: „op://Praca/Serwer/password", „bitwarden://nazwa",
    /// „keepassxc://Grupa/Wpis", „pass://Sejf/Wpis/password" (Proton Pass). Samo nie jest sekretem, więc może iść do wspólnej listy.
    /// </summary>
    public sealed record PasswordRef(PasswordManagerKind Kind, string Entry)
    {
        private const string Bitwarden = "bitwarden://", KeePassXc = "keepassxc://", ProtonPass = "pass://";

        /// <summary>Entry dla 1Password i Proton Pass to całe „op://…" i „pass://…", bo to ich własny zapis.</summary>
        public static PasswordRef Parse(string text)
        {
            string t = (text ?? "").Trim();
            var r = t.StartsWith("op://", StringComparison.OrdinalIgnoreCase) ? new PasswordRef(PasswordManagerKind.OnePassword, t)
                : t.StartsWith(Bitwarden, StringComparison.OrdinalIgnoreCase) ? new PasswordRef(PasswordManagerKind.Bitwarden, t.Substring(Bitwarden.Length).Trim())
                : t.StartsWith(KeePassXc, StringComparison.OrdinalIgnoreCase) ? new PasswordRef(PasswordManagerKind.KeePassXc, t.Substring(KeePassXc.Length).Trim())
                : t.StartsWith(ProtonPass, StringComparison.OrdinalIgnoreCase) ? new PasswordRef(PasswordManagerKind.ProtonPass, WithField(t.TrimEnd('/'))) : null;
            return r != null && r.IsValid ? r : null;
        }

        // „pass://Sejf/Wpis" bez pola oddałoby cały wpis, a nam chodzi o hasło.
        private static string WithField(string t) => Regex.IsMatch(t, "^pass://[^/]+/[^/]+$", RegexOptions.IgnoreCase) ? t + "/password" : t;

        /// <summary>Wpis trafia do argumentów programu, więc nie może wyglądać jak jego opcja.</summary>
        public bool IsValid => Entry.Length > 0 && !Entry.Any(char.IsControl)
            && (Kind is PasswordManagerKind.OnePassword or PasswordManagerKind.ProtonPass ? Regex.IsMatch(Entry, "^(op|pass)://[^/]+/[^/]+/.+$", RegexOptions.IgnoreCase) : Entry[0] != '-');

        public override string ToString() => Kind switch { PasswordManagerKind.Bitwarden => Bitwarden + Entry, PasswordManagerKind.KeePassXc => KeePassXc + Entry,
            PasswordManagerKind.ProtonPass when !Entry.StartsWith(ProtonPass, StringComparison.OrdinalIgnoreCase) => ProtonPass + Entry, _ => Entry };

        public static string DisplayName(PasswordManagerKind kind) => kind switch { PasswordManagerKind.Bitwarden => "Bitwarden", PasswordManagerKind.KeePassXc => "KeePassXC", PasswordManagerKind.ProtonPass => "Proton Pass", _ => "1Password" };
    }

    public enum PasswordProblem { NotInstalled, NotSignedIn, Cancelled, NotFound, Ambiguous, NoDatabase, Locked, Failed }

    public sealed class PasswordManagerException : Exception
    {
        public PasswordProblem Problem { get; }
        public PasswordManagerKind Kind { get; }
        /// <summary>Słowa samego programu (przy <see cref="PasswordProblem.Failed"/>).</summary>
        public string Detail { get; }
        public PasswordManagerException(PasswordProblem problem, PasswordManagerKind kind, string detail = "") : base(kind + ": " + problem + " " + detail) { Problem = problem; Kind = kind; Detail = detail; }
    }

    /// <summary>
    /// Czyta jedno hasło programem menedżera haseł (op, bw, keepassxc-cli, pass-cli). Hasło główne idzie wejściem albo zmienną procesu, nigdy
    /// argumentem (te widać w menedżerze zadań), i zostaje w pamięci do zamknięcia aplikacji. Odpowiednik na Macu: PasswordRef.swift.
    /// </summary>
    public sealed class PasswordManagers
    {
        public delegate Task<CommandLineTool.Output> Runner(string path, string[] args, TimeSpan timeout, string input, Dictionary<string, string> env, CancellationToken cancel);

        private static readonly TimeSpan Quick = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan WithUser = TimeSpan.FromMinutes(2);   // 1Password czeka na Windows Hello

        private readonly Func<PasswordManagerKind, string> _find;
        private readonly Runner _run;
        private readonly Func<string> _database;
        private readonly SemaphoreSlim _one = new SemaphoreSlim(1);   // kilka kart naraz to nadal jedno pytanie o odblokowanie
        private string _bitwardenSession, _keePassPassword, _keePassDatabase;

        /// <param name="find">Ścieżka programu albo null, gdy go nie ma.</param>
        /// <param name="database">Baza KeePassXC wybrana na tym komputerze.</param>
        public PasswordManagers(Func<PasswordManagerKind, string> find, Runner run, Func<string> database) { _find = find; _run = run; _database = database; }

        /// <param name="ask">Pytanie o hasło główne; drugi argument = poprzednie było złe. null = użytkownik zrezygnował.</param>
        public async Task<string> ReadAsync(PasswordRef r, Func<PasswordManagerKind, bool, Task<string>> ask, CancellationToken cancel = default)
        {
            await _one.WaitAsync(cancel);
            try
            {
                string tool = _find(r.Kind) ?? throw new PasswordManagerException(PasswordProblem.NotInstalled, r.Kind);
                string password = r.Kind switch
                {
                    PasswordManagerKind.OnePassword => await OnePasswordAsync(tool, r, cancel),
                    PasswordManagerKind.ProtonPass => await ProtonPassAsync(tool, r, cancel),
                    PasswordManagerKind.Bitwarden => await BitwardenAsync(tool, r, ask, cancel),
                    _ => await KeePassAsync(tool, r, ask, cancel)
                };
                return password.Length > 0 ? password : throw new PasswordManagerException(PasswordProblem.NotFound, r.Kind);
            }
            finally { _one.Release(); }
        }

        // ---------- 1Password ----------

        private async Task<string> OnePasswordAsync(string tool, PasswordRef r, CancellationToken cancel)
        {
            var o = await Run(r.Kind, tool, new[] { "read", "--no-newline", r.Entry }, WithUser, cancel);
            if (o.ExitCode == 0) return o.Text;
            if (o.Error.Contains("No accounts configured", StringComparison.OrdinalIgnoreCase) || o.Error.Contains("not currently signed in", StringComparison.OrdinalIgnoreCase))
                throw new PasswordManagerException(PasswordProblem.NotSignedIn, r.Kind);
            // „[ERROR] 2026/12/31 18:19:16 could not read secret…"
            throw new PasswordManagerException(PasswordProblem.Failed, r.Kind, Regex.Replace(LastLine(o.Error), @"^\[ERROR\]\s+\S+\s+\S+\s+", ""));
        }

        // ---------- Proton Pass ----------

        // Komunikaty według kodu programu (protonpass/pass-cli 2.8). Sesję trzyma sam program, po jednorazowym „pass-cli login".
        private async Task<string> ProtonPassAsync(string tool, PasswordRef r, CancellationToken cancel)
        {
            var o = await Run(r.Kind, tool, new[] { "item", "view", "--output", "human", "--", r.Entry }, Quick, cancel);
            if (o.ExitCode == 0) return TrimEnd(o.Text);
            bool Says(params string[] texts) => texts.Any(t => o.Error.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (Says("requires an authenticated client")) throw new PasswordManagerException(PasswordProblem.NotSignedIn, r.Kind);
            // Kod blokady program czyta tylko z terminala, więc nie da się go podać stąd.
            if (Says("Session is locked", "SessionLocked")) throw new PasswordManagerException(PasswordProblem.Locked, r.Kind);
            if (Says("Could not find vault", "Could not find item", "Item not found", "Field does not exist")) throw new PasswordManagerException(PasswordProblem.NotFound, r.Kind);
            // Ostatni wiersz to najgłębsza przyczyna: „    1: Could not perform operation…"
            throw new PasswordManagerException(PasswordProblem.Failed, r.Kind, Regex.Replace(LastLine(o.Error), @"^(\d+:|Error:)\s*", ""));
        }

        // ---------- Bitwarden ----------

        private async Task<string> BitwardenAsync(string tool, PasswordRef r, Func<PasswordManagerKind, bool, Task<string>> ask, CancellationToken cancel)
        {
            bool synced = false;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (_bitwardenSession == null) await UnlockBitwardenAsync(tool, ask, cancel);
                var o = await Run(r.Kind, tool, new[] { "get", "password", r.Entry, "--nointeraction" }, Quick, cancel, env: Session());
                if (o.ExitCode == 0) return TrimEnd(o.Text);
                string error = o.Error + o.Text;
                if (error.Contains("Vault is locked", StringComparison.OrdinalIgnoreCase)) { _bitwardenSession = null; continue; }
                if (error.Contains("not logged in", StringComparison.OrdinalIgnoreCase)) { _bitwardenSession = null; throw new PasswordManagerException(PasswordProblem.NotSignedIn, r.Kind); }
                if (error.Contains("More than one result", StringComparison.OrdinalIgnoreCase)) throw new PasswordManagerException(PasswordProblem.Ambiguous, r.Kind);
                if (!error.Contains("Not found", StringComparison.OrdinalIgnoreCase)) throw new PasswordManagerException(PasswordProblem.Failed, r.Kind, LastLine(error));
                if (synced) break;
                // Program trzyma własną kopię sejfu; wpis dodany przed chwilą w przeglądarce będzie w niej dopiero po synchronizacji.
                await Run(r.Kind, tool, new[] { "sync", "--nointeraction" }, Quick, cancel, env: Session());
                synced = true;
            }
            throw new PasswordManagerException(PasswordProblem.NotFound, r.Kind);
        }

        // Pusty tekst = sejf odblokowany zmienną BW_SESSION użytkownika; wtedy niczego nie podstawiamy.
        private Dictionary<string, string> Session() => string.IsNullOrEmpty(_bitwardenSession) ? null : new Dictionary<string, string> { ["BW_SESSION"] = _bitwardenSession };

        private async Task UnlockBitwardenAsync(string tool, Func<PasswordManagerKind, bool, Task<string>> ask, CancellationToken cancel)
        {
            const PasswordManagerKind kind = PasswordManagerKind.Bitwarden;
            var status = await Run(kind, tool, new[] { "status" }, Quick, cancel);
            string state = "";
            try { state = (string)(JsonNode.Parse(LastLine(status.Text)) as JsonObject)?["status"] ?? ""; }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
            if (state == "unauthenticated") throw new PasswordManagerException(PasswordProblem.NotSignedIn, kind);
            if (state == "unlocked") { _bitwardenSession = ""; return; }
            for (bool wrong = false; ; wrong = true)
            {
                string master = await ask(kind, wrong) ?? throw new PasswordManagerException(PasswordProblem.Cancelled, kind);
                if (master.Length == 0) continue;
                var o = await Run(kind, tool, new[] { "unlock", "--raw", "--nointeraction", "--passwordenv", "WAYPOINT_BW" }, Quick, cancel, env: new Dictionary<string, string> { ["WAYPOINT_BW"] = master });
                if (o.ExitCode == 0 && o.Text.Trim().Length > 0) { _bitwardenSession = o.Text.Trim(); return; }
                string error = o.Error + o.Text;
                // Zależnie od wersji i konta złe hasło to „Invalid master password." albo „Cryptography error, The decryption operation failed".
                if (!error.Contains("Invalid master password", StringComparison.OrdinalIgnoreCase) && !error.Contains("decryption operation failed", StringComparison.OrdinalIgnoreCase)) throw new PasswordManagerException(PasswordProblem.Failed, kind, LastLine(error));
            }
        }

        // ---------- KeePassXC ----------

        // W Windows program domyślnie czyta i pisze w stronie kodowej konsoli, a to psuje polskie znaki w hasłach.
        private static readonly Dictionary<string, string> Utf8 = new Dictionary<string, string> { ["ENCODING_OVERRIDE"] = "UTF-8" };

        private async Task<string> KeePassAsync(string tool, PasswordRef r, Func<PasswordManagerKind, bool, Task<string>> ask, CancellationToken cancel)
        {
            string db = _database() ?? "";
            if (db.Length == 0 || !File.Exists(db)) throw new PasswordManagerException(PasswordProblem.NoDatabase, r.Kind, db);
            if (_keePassDatabase != db) _keePassPassword = null;
            for (bool wrong = false; ; wrong = true)
            {
                string master = _keePassPassword ?? await ask(r.Kind, wrong) ?? throw new PasswordManagerException(PasswordProblem.Cancelled, r.Kind);
                var o = await Run(r.Kind, tool, new[] { "show", "-q", "-s", "-a", "Password", "--", db, r.Entry }, Quick, cancel, master, Utf8);
                // Komunikaty programu są w języku systemu, więc złe hasło odróżniamy od brakującego wpisu drugim pytaniem.
                bool opened = o.ExitCode == 0 || (await Run(r.Kind, tool, new[] { "ls", "-q", "--", db }, Quick, cancel, master, Utf8)).ExitCode == 0;
                if (opened) { _keePassPassword = master; _keePassDatabase = db; }
                if (o.ExitCode == 0) return TrimEnd(o.Text);
                if (opened) throw new PasswordManagerException(PasswordProblem.NotFound, r.Kind);
                _keePassPassword = null;
            }
        }

        // ---------- Wspólne ----------

        private async Task<CommandLineTool.Output> Run(PasswordManagerKind kind, string tool, string[] args, TimeSpan timeout, CancellationToken cancel, string input = null, Dictionary<string, string> env = null)
            => await _run(tool, args, timeout, input, env, cancel) ?? throw new PasswordManagerException(PasswordProblem.Failed, kind, "timeout");

        // Tylko znak końca wiersza dopisany przez program: hasło może kończyć się spacją.
        private static string TrimEnd(string s) => s.EndsWith("\r\n", StringComparison.Ordinal) ? s[..^2] : s.EndsWith('\n') ? s[..^1] : s;
        private static string LastLine(string s) => s.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
    }
}
