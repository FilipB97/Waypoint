using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using RdpManager.Core;

namespace RdpManager.Services
{
    /// <summary>Hasła z 1Password, Bitwardena, KeePassXC i Proton Pass: gdzie są programy, pytanie o hasło główne i opisy błędów.</summary>
    internal sealed class PasswordManagerService
    {
        private readonly MainWindow _owner;
        private readonly PasswordManagers _managers;

        public PasswordManagerService(MainWindow owner)
        {
            _owner = owner;
            _managers = new PasswordManagers(FindTool, (path, args, timeout, input, env, cancel) => CommandLineTool.RunAsync(path, args, timeout, input, env, cancel), () => Database);
        }

        /// <summary>Baza KeePassXC na tym komputerze (we wspólnej liście jest tylko nazwa wpisu).</summary>
        public string Database
        {
            get => _owner._settings.KeePassDatabase ?? "";
            set { _owner._settings.KeePassDatabase = value; SettingsStore.Save(_owner._settings); }
        }

        private static string FindTool(PasswordManagerKind kind)
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return kind switch
            {
                PasswordManagerKind.OnePassword => CommandLineTool.Find("op.exe", Path.Combine(programs, "1Password CLI", "op.exe"), Path.Combine(local, @"Microsoft\WinGet\Links\op.exe")),
                // Tylko bw.exe: wersja z npm to skrypt bw.cmd, a argumentów skryptu nie da się bezpiecznie przekazać.
                PasswordManagerKind.Bitwarden => CommandLineTool.Find("bw.exe", Path.Combine(local, @"Microsoft\WinGet\Links\bw.exe")),
                // Domyślny folder oficjalnego install.ps1.
                PasswordManagerKind.ProtonPass => CommandLineTool.Find("pass-cli.exe", Path.Combine(local, @"Programs\ProtonPass\pass-cli.exe")),
                _ => CommandLineTool.Find("keepassxc-cli.exe", Path.Combine(programs, "KeePassXC", "keepassxc-cli.exe"))
            };
        }

        /// <summary>Hasło dla wskazania zapisanego przy serwerze. Rzuca <see cref="PasswordManagerException"/> albo OperationCanceledException.</summary>
        public Task<string> ReadAsync(string reference, Window dialogOwner = null, CancellationToken cancel = default)
        {
            var r = PasswordRef.Parse(reference) ?? throw new PasswordManagerException(PasswordProblem.NotFound, PasswordManagerKind.OnePassword);
            return _managers.ReadAsync(r, async (kind, wrong) => await _owner.Dispatcher.InvokeAsync(() =>
            {
                var dlg = new InputDialog(PasswordRef.DisplayName(kind), string.Format(L(wrong ? "S.pm.master.wrong" : "S.pm.master"), PasswordRef.DisplayName(kind)), "", masked: true) { Owner = dialogOwner ?? _owner };
                return dlg.ShowDialog() == true ? dlg.Value : null;
            }), cancel);
        }

        public static string Describe(PasswordManagerException ex)
            => string.Format(L("S.pm.err." + ex.Problem), PasswordRef.DisplayName(ex.Kind), ex.Detail, ex.Kind switch { PasswordManagerKind.OnePassword => "op", PasswordManagerKind.Bitwarden => "bw", PasswordManagerKind.ProtonPass => "pass-cli", _ => "keepassxc-cli" });

        private static string L(string key) => LocalizationManager.S(key);
    }
}
