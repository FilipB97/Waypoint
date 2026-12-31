using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using RdpManager.Core;

namespace RdpManager.Services
{
    /// <summary>Urządzenia z sieci Tailscale użytkownika, pytane z zainstalowanego tu programu (bez konta i klucza API).</summary>
    internal sealed class TailscaleService
    {
        private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale");
        private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(20);

        private DateTime _asked;
        private Task<TailscaleStatus> _running;

        private static string Tool => CommandLineTool.Find("tailscale.exe", Path.Combine(Folder, "tailscale.exe"));

        public bool Installed => Tool != null;

        /// <summary>Ostatni znany stan; null = nie zainstalowano albo jeszcze nie pytaliśmy.</summary>
        public TailscaleStatus Status { get; private set; }

        /// <summary>Stan inny niż poprzednio; wątek UI.</summary>
        public event Action Changed;

        /// <summary>Odświeża stan, jeśli jest starszy niż kilkanaście sekund. Równoczesne pytania dzielą jedną odpowiedź.</summary>
        public async Task<TailscaleStatus> GetAsync(bool force = false)
        {
            if (_running != null) return await _running;
            if (!force && DateTime.UtcNow - _asked < Fresh) return Status;
            _running = AskAsync();
            try
            {
                var old = Status;
                Status = await _running;
                _asked = DateTime.UtcNow;
                if (!Same(old, Status)) Changed?.Invoke();
                return Status;
            }
            finally { _running = null; }
        }

        private static async Task<TailscaleStatus> AskAsync()
        {
            string tool = await Task.Run(() => Tool);
            if (tool == null) return null;
            var r = await CommandLineTool.RunAsync(tool, new[] { "status", "--json" }, TimeSpan.FromSeconds(5));
            // Zatrzymana usługa: polecenie kończy się błędem i zwykłym tekstem zamiast JSON-a.
            return (r == null ? null : TailscaleStatus.Parse(r.Text)) ?? TailscaleStatus.Stopped;
        }

        private static bool Same(TailscaleStatus a, TailscaleStatus b)
            => ReferenceEquals(a, b) || a != null && b != null && a.Running == b.Running && a.NeedsLogin == b.NeedsLogin && System.Linq.Enumerable.SequenceEqual(a.Devices, b.Devices);

        /// <summary>Otwiera program Tailscale (ikona w zasobniku), żeby go włączyć albo się zalogować.</summary>
        public static bool OpenApp()
        {
            string app = Path.Combine(Folder, "tailscale-ipn.exe");
            if (!File.Exists(app)) return false;
            try { Process.Start(new ProcessStartInfo(app) { UseShellExecute = true })?.Dispose(); return true; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
    }
}
