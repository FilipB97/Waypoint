using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RdpManager.Core
{
    /// <summary>
    /// Uruchamianie programów zewnętrznych (Tailscale, menedżery haseł) bez okna i bez powłoki: argumenty idą osobno, więc nic z
    /// listy serwerów nie może stać się poleceniem.
    /// </summary>
    public static class CommandLineTool
    {
        public sealed record Output(int ExitCode, string Text, string Error);

        /// <summary>Pełna ścieżka programu: najpierw znane miejsca instalacji, potem PATH. null = nie ma go. Folder bieżący celowo pomijamy.</summary>
        public static string Find(string exe, params string[] knownPaths)
        {
            foreach (var p in knownPaths) if (Path.IsPathFullyQualified(p) && File.Exists(p)) return p;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                string d = dir.Trim().Trim('"');
                try
                {
                    if (d.Length > 0 && Path.IsPathFullyQualified(d) && File.Exists(Path.Combine(d, exe))) return Path.Combine(d, exe);
                }
                catch (ArgumentException) { /* śmieć w PATH */ }
            }
            return null;
        }

        /// <summary>null = program nie wystartował albo przekroczył czas (wtedy jest zamykany).</summary>
        /// <param name="input">Tekst na wejście programu (np. hasło bazy): argumenty widać w menedżerze zadań, wejścia nie.</param>
        public static async Task<Output> RunAsync(string path, IEnumerable<string> args, TimeSpan timeout, string input = null, IDictionary<string, string> env = null, CancellationToken cancel = default)
        {
            var info = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(path) ?? ""
            };
            foreach (var a in args) info.ArgumentList.Add(a);
            foreach (var (k, v) in env ?? new Dictionary<string, string>()) info.Environment[k] = v;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout);
            Process p;
            try { p = Process.Start(info); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { return null; }
            using (p)
            {
                try
                {
                    var text = p.StandardOutput.ReadToEndAsync(cts.Token);
                    var error = p.StandardError.ReadToEndAsync(cts.Token);
                    try
                    {
                        if (input != null) await p.StandardInput.WriteLineAsync(input.AsMemory(), cts.Token);
                        p.StandardInput.Close();
                    }
                    catch (IOException) { /* program skończył, nie czytając wejścia */ }
                    await p.WaitForExitAsync(cts.Token);
                    return new Output(p.ExitCode, await text, await error);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* już skończył */ }
                    cancel.ThrowIfCancellationRequested();
                    return null;
                }
            }
        }
    }
}
