using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    public class PasswordRefTests
    {
        [Theory]
        [InlineData("op://Praca/Serwer/password", PasswordManagerKind.OnePassword, "op://Praca/Serwer/password")]
        [InlineData(" bitwarden://Serwer web ", PasswordManagerKind.Bitwarden, "Serwer web")]
        [InlineData("keepassxc://Serwery/web 01", PasswordManagerKind.KeePassXc, "Serwery/web 01")]
        [InlineData("pass://Praca/Serwer web/password", PasswordManagerKind.ProtonPass, "pass://Praca/Serwer web/password")]
        [InlineData("pass://Praca/Serwer web/", PasswordManagerKind.ProtonPass, "pass://Praca/Serwer web/password")]   // samo „pass://sejf/wpis" oddaje cały wpis
        [InlineData("pass://Praca/Serwer/Baza.hasło", PasswordManagerKind.ProtonPass, "pass://Praca/Serwer/Baza.hasło")]
        public void Wskazanie(string text, PasswordManagerKind kind, string entry)
        {
            var r = PasswordRef.Parse(text);
            Assert.Equal((kind, entry), (r.Kind, r.Entry));
            Assert.Equal(r, PasswordRef.Parse(r.ToString()));
        }

        [Theory]
        [InlineData("")]
        [InlineData("moje hasło")]
        [InlineData("op://Praca")]
        [InlineData("pass://Praca")]
        [InlineData("bitwarden://")]
        [InlineData("bitwarden://--session=x")]   // nie może stać się opcją programu
        [InlineData("keepassxc://-a")]
        [InlineData("keepassxc://a\nb")]
        public void NiepoprawneWskazanie(string text) => Assert.Null(PasswordRef.Parse(text));

        /// <summary>Podstawiony program: odpowiada na polecenia i zapisuje, co dostał.</summary>
        private sealed class Fake
        {
            public readonly List<string> Calls = new List<string>();
            public Func<string[], string, Dictionary<string, string>, (int, string, string)> Answer;
            public string Database = "";
            public readonly Queue<string> Master = new Queue<string>();
            public readonly List<bool> Asked = new List<bool>();
            public PasswordManagers Managers => _managers ??= new PasswordManagers(k => "/" + k, (path, args, _, input, env, _) =>
            {
                Calls.Add(string.Join(" ", args));
                var (code, text, error) = Answer(args, input, env ?? new Dictionary<string, string>());
                return Task.FromResult(new CommandLineTool.Output(code, text, error));
            }, () => Database);
            private PasswordManagers _managers;
            public Task<string> Read(string reference) => Managers.ReadAsync(PasswordRef.Parse(reference), (_, wrong) => { Asked.Add(wrong); return Task.FromResult(Master.Count > 0 ? Master.Dequeue() : null); });
            public async Task<PasswordProblem> Problem(string reference) => (await Assert.ThrowsAsync<PasswordManagerException>(() => Read(reference))).Problem;
        }

        [Fact]
        public async Task OnePassword()
        {
            var f = new Fake { Answer = (a, _, _) => (0, "tajne ", "") };
            Assert.Equal("tajne ", await f.Read("op://v/i/p"));   // spacja na końcu należy do hasła
            Assert.Equal("read --no-newline op://v/i/p", f.Calls.Single());
            f.Answer = (_, _, _) => (1, "", "No accounts configured for use with 1Password CLI.\n");
            Assert.Equal(PasswordProblem.NotSignedIn, await f.Problem("op://v/i/p"));
            f.Answer = (_, _, _) => (1, "", "[ERROR] 2026/12/31 18:19:16 could not read secret 'op://v/i/p': \"i\" isn't an item\n");
            var ex = await Assert.ThrowsAsync<PasswordManagerException>(() => f.Read("op://v/i/p"));
            Assert.Equal("could not read secret 'op://v/i/p': \"i\" isn't an item", ex.Detail);
        }

        [Fact]
        public void ProtonPassBezPrzedrostka() => Assert.Equal("pass://Praca/Serwer/password", PasswordRef.Parse(new PasswordRef(PasswordManagerKind.ProtonPass, "Praca/Serwer").ToString()).ToString());

        [Theory]
        [InlineData("ERROR pass-cli/src/main.rs:378: Command is not logout there is no session\nError: This operation requires an authenticated client\n", PasswordProblem.NotSignedIn)]
        [InlineData("Session is locked. Please unlock your session and try again.\nError: Error retrieving item\n\nCaused by:\n    0: Error listing vaults\n    1: Could not perform operation. Reason: SessionLocked\n", PasswordProblem.Locked)]
        [InlineData("Error: Error retrieving item\n\nCaused by:\n    0: Error finding vault by name\n    1: Could not find vault Praca\n", PasswordProblem.NotFound)]
        [InlineData("Error: Field does not exist: password\n", PasswordProblem.NotFound)]
        public async Task ProtonPassBledy(string error, PasswordProblem problem)
            => Assert.Equal(problem, await new Fake { Answer = (_, _, _) => (1, "", error) }.Problem("pass://Praca/Serwer/password"));

        [Fact]
        public async Task ProtonPass()
        {
            var f = new Fake { Answer = (_, _, _) => (0, "tajne \n", "") };
            Assert.Equal("tajne ", await f.Read("pass://Praca/Serwer web"));
            Assert.Equal("item view --output human -- pass://Praca/Serwer web/password", f.Calls.Single());
            f.Answer = (_, _, _) => (1, "", "Error: Error retrieving item\n\nCaused by:\n    0: x\n    1: Invalid status code: 503\n");
            Assert.Equal("Invalid status code: 503", (await Assert.ThrowsAsync<PasswordManagerException>(() => f.Read("pass://a/b"))).Detail);
        }

        /// <summary>Prawdziwy pass-cli bez zalogowanego konta: WAYPOINT_PROTONPASS = ścieżka programu.</summary>
        [Fact]
        public async Task PrawdziwyProtonPassBezKonta()
        {
            string tool = Environment.GetEnvironmentVariable("WAYPOINT_PROTONPASS");
            if (tool == null) return;
            var m = new PasswordManagers(_ => tool, (path, args, t, input, env, c) => CommandLineTool.RunAsync(path, args, t, input, env, c), () => "");
            Assert.Equal(PasswordProblem.NotSignedIn, (await Assert.ThrowsAsync<PasswordManagerException>(() => m.ReadAsync(PasswordRef.Parse("pass://Praca/Serwer"), null))).Problem);
        }

        private static Fake BitwardenVault(string master = "glowne") => new Fake
        {
            Answer = (a, _, env) => a[0] switch
            {
                "status" => (0, "{\"serverUrl\":null,\"status\":\"locked\"}", ""),
                "unlock" => env["WAYPOINT_BW"] == master ? (0, "SESJA", "") : env["WAYPOINT_BW"] == "stare" ? (1, "", "Invalid master password.")
                    : (1, "", "ERROR bitwarden_crypto::keys::master_key: error=The decryption operation failed\n\nCryptography error, The decryption operation failed"),
                "get" when env.GetValueOrDefault("BW_SESSION") != "SESJA" => (1, "", "Vault is locked."),
                "get" when a[2] == "web" => (0, "tajne\n", ""),
                "get" when a[2] == "dwa" => (1, "", "More than one result was found. Try getting a specific object by `id` instead."),
                "get" => (1, "", "Not found."),
                _ => (0, "Syncing complete.", "")
            }
        };

        [Fact]
        public async Task BitwardenPytaRazOHasloGlowne()
        {
            var f = BitwardenVault();
            foreach (var m in new[] { "stare", "zle", "", "glowne" }) f.Master.Enqueue(m);
            Assert.Equal("tajne", await f.Read("bitwarden://web"));
            Assert.Equal("tajne", await f.Read("bitwarden://web"));
            Assert.Equal(new[] { false, true, true, true }, f.Asked);
            Assert.DoesNotContain(f.Calls, c => c.Contains("glowne"));   // hasło główne nie idzie argumentem
        }

        [Fact]
        public async Task BitwardenBledy()
        {
            var f = BitwardenVault();
            Assert.Equal(PasswordProblem.Cancelled, await f.Problem("bitwarden://web"));
            f.Master.Enqueue("glowne");
            Assert.Equal(PasswordProblem.Ambiguous, await f.Problem("bitwarden://dwa"));
            Assert.Equal(PasswordProblem.NotFound, await f.Problem("bitwarden://nowy"));
            Assert.Equal(1, f.Calls.Count(c => c.StartsWith("sync")));   // wpis mógł dojść przed chwilą
            f = new Fake { Answer = (_, _, _) => (0, "{\"status\":\"unauthenticated\"}", "") };
            Assert.Equal(PasswordProblem.NotSignedIn, await f.Problem("bitwarden://web"));
        }

        [Fact]
        public async Task BitwardenZablokowanyWTrakcieOdblokowujeSiePonownie()
        {
            var f = BitwardenVault();
            f.Master.Enqueue("glowne");
            await f.Read("bitwarden://web");
            var vault = f.Answer;
            bool locked = true;
            f.Answer = (a, i, e) => a[0] == "get" && locked ? (1, "", "Vault is locked.") : vault(a, i, a[0] == "unlock" && !(locked = false) ? e : e);
            f.Master.Enqueue("glowne");
            Assert.Equal("tajne", await f.Read("bitwarden://web"));
        }

        [Fact]
        public async Task KeePassXc()
        {
            string db = Path.GetTempFileName();
            try
            {
                var f = new Fake { Database = db, Answer = (a, input, _) => input != "glowne" ? (1, "", "") : a[0] == "ls" ? (0, "Serwery/", "") : a[^1] == "Serwery/web" ? (0, "tajne\n", "") : (1, "", "Nie ma") };
                f.Master.Enqueue("zle"); f.Master.Enqueue("glowne");
                Assert.Equal("tajne", await f.Read("keepassxc://Serwery/web"));
                Assert.Equal(PasswordProblem.NotFound, await f.Problem("keepassxc://nie/ma"));
                Assert.Equal(new[] { false, true }, f.Asked);
                f.Database = db + ".nie-ma";
                Assert.Equal(PasswordProblem.NoDatabase, await f.Problem("keepassxc://Serwery/web"));
            }
            finally { File.Delete(db); }
        }

        [Fact]
        public async Task BrakProgramu()
        {
            var m = new PasswordManagers(_ => null, null, () => "");
            Assert.Equal(PasswordProblem.NotInstalled, (await Assert.ThrowsAsync<PasswordManagerException>(() => m.ReadAsync(PasswordRef.Parse("op://a/b/c"), null))).Problem);
        }

        /// <summary>
        /// Prawdziwy bw z kontem na serwerze testowym: WAYPOINT_BITWARDEN = „program|hasło główne|wpis|hasło|nazwa pasująca do dwóch wpisów".
        /// Sejf na wejściu zablokowany.
        /// </summary>
        [Fact]
        public async Task PrawdziwyBitwarden()
        {
            var p = Environment.GetEnvironmentVariable("WAYPOINT_BITWARDEN")?.Split('|');
            if (p == null) return;
            var m = new PasswordManagers(_ => p[0], (path, args, t, input, env, c) => CommandLineTool.RunAsync(path, args, t, input, env, c), () => "");
            var answers = new Queue<string>(new[] { "zle", p[1] });
            Assert.Equal(p[3], await m.ReadAsync(PasswordRef.Parse("bitwarden://" + p[2]), (_, _) => Task.FromResult(answers.Dequeue())));
            Assert.Equal(PasswordProblem.Ambiguous, (await Assert.ThrowsAsync<PasswordManagerException>(() => m.ReadAsync(PasswordRef.Parse("bitwarden://" + p[4]), null))).Problem);
            Assert.Equal(PasswordProblem.NotFound, (await Assert.ThrowsAsync<PasswordManagerException>(() => m.ReadAsync(PasswordRef.Parse("bitwarden://nie-ma-takiego"), null))).Problem);
        }

        /// <summary>Prawdziwy keepassxc-cli: WAYPOINT_KEEPASSXC = „program|baza|hasło główne|wpis|hasło".</summary>
        [Fact]
        public async Task PrawdziwyKeePassXc()
        {
            var p = Environment.GetEnvironmentVariable("WAYPOINT_KEEPASSXC")?.Split('|');
            if (p == null) return;
            var m = new PasswordManagers(_ => p[0], (path, args, t, input, env, c) => CommandLineTool.RunAsync(path, args, t, input, env, c), () => p[1]);
            var answers = new Queue<string>(new[] { "zle", p[2] });
            Assert.Equal(p[4], await m.ReadAsync(PasswordRef.Parse("keepassxc://" + p[3]), (_, _) => Task.FromResult(answers.Dequeue())));
            Assert.Equal(PasswordProblem.NotFound, (await Assert.ThrowsAsync<PasswordManagerException>(() => m.ReadAsync(PasswordRef.Parse("keepassxc://nie/ma"), null))).Problem);
        }
    }
}
