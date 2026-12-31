using System;
using System.IO;
using System.Linq;
using System.Text;
using RdpManager.Core;

namespace RdpManager
{
    /// <summary>
    /// Zapis jednej sesji terminala do pliku tekstowego. Plik powstaje z pierwszą treścią, więc nieudane połączenie nie zostawia
    /// pustego. Każdy wiersz trafia na dysk od razu: po zerwaniu sesji albo awarii widać wszystko do ostatniej linii.
    /// </summary>
    public sealed class SessionTranscript : IDisposable
    {
        public string FilePath { get; }

        /// <summary>Zapis się nie udał (brak miejsca, folder zniknął). Zgłaszane raz; dalsza treść nie jest zapisywana.</summary>
        public event Action<string> Failed;

        private readonly object _lock = new object();
        private readonly TranscriptText _text;
        private readonly string _header;
        private StreamWriter _writer;
        private bool _closed;

        /// <summary>Folder domyślny: Dokumenty\Waypoint.</summary>
        public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Waypoint");

        public SessionTranscript(string folder, string name, string address, DateTime now)
        {
            FilePath = Path.Combine(folder, FileName(name, now));
            _header = name + " (" + address + "), " + now.ToString("yyyy-MM-dd HH:mm:ss");
            _text = new TranscriptText(line => _writer.WriteLine(line), LocalizationManager.S("S.term.log.fullscreen"));
        }

        public static string FileName(string name, DateTime now)
        {
            var bad = Path.GetInvalidFileNameChars();
            string safe = new string((name ?? "").Select(c => bad.Contains(c) || c is ':' or '\\' or '/' ? '_' : c).ToArray()).Trim(' ', '.');
            if (safe.Length > 80) safe = safe.Substring(0, 80).TrimEnd();
            return now.ToString("yyyy-MM-dd HH-mm-ss") + (safe.Length > 0 ? " " + safe : "") + ".log";
        }

        public void Append(string chunk)
        {
            lock (_lock)
            {
                if (_closed) return;
                try
                {
                    if (_writer == null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                        // Czytanie w trakcie (podgląd logu) dozwolone; dopisywanie, gdyby dwie sesje zaczęły się w tej samej sekundzie.
                        _writer = new StreamWriter(new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                        _writer.WriteLine(_header);
                        _writer.WriteLine();
                    }
                    _text.Append(chunk);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    _closed = true;
                    try { _writer?.Dispose(); } catch (IOException) { /* ten sam błąd przy zamykaniu */ }
                    Failed?.Invoke(ex.Message);
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                if (_writer == null) return;
                try
                {
                    _text.Finish();
                    _writer.WriteLine();
                    _writer.WriteLine(string.Format(LocalizationManager.S("S.term.log.end"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
                    _writer.Dispose();
                }
                catch (IOException) { /* dysk pełny; treść do tego miejsca jest zapisana */ }
            }
        }
    }
}
