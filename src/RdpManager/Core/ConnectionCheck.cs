using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RdpManager.Models;

namespace RdpManager.Core
{
    public enum CheckStep { Name, Ping, Port, Service }
    public enum CheckState { Waiting, Running, Ok, Note, Failed, Skipped }

    public enum PortResult { Open, Refused, NoAnswer, Unreachable }

    /// <summary>Kto odpowiada na otwartym porcie.</summary>
    public enum ServiceResult
    {
        /// <summary>Przedstawiła się właściwa usługa.</summary>
        Expected,
        /// <summary>Usługa milczy z natury (Telnet bez powitania).</summary>
        Silent,
        /// <summary>Coś odpowiada, ale nie to, czego szukamy.</summary>
        Different,
        /// <summary>Połączenie przyjęte i od razu zamknięte: blokada adresu, limit połączeń.</summary>
        Closed,
        /// <summary>Port otwarty, a po drugiej stronie cisza.</summary>
        NoReply
    }

    /// <summary>Wniosek dla użytkownika; tekst i wskazówkę dobiera okno.</summary>
    public enum CheckVerdict { Works, NameUnknown, HostSilent, PortFiltered, PortClosed, Unreachable, OtherService, ServiceClosed, ServiceSilent }

    /// <summary>
    /// Sprawdzenie połączenia krok po kroku: nazwa w DNS, ping, port, odpowiedź usługi. Każdy krok zawęża przyczynę, więc wynik
    /// mówi, co zrobić, a nie tylko „nie działa". Nie loguje się i nie wysyła żadnych haseł.
    /// </summary>
    public sealed class ConnectionCheck
    {
        public string Host { get; }
        public int Port { get; }
        public RemoteProtocol Protocol { get; }
        private readonly bool _implicitTls;
        private readonly TimeSpan _timeout;

        public bool HostIsIp { get; }
        public IReadOnlyList<IPAddress> Addresses { get; private set; } = Array.Empty<IPAddress>();
        public int NameMs { get; private set; }
        /// <summary>null = brak odpowiedzi na ping (zapory często go blokują, więc sam nic nie przesądza).</summary>
        public int? PingMs { get; private set; }
        public PortResult PortState { get; private set; }
        public int PortMs { get; private set; }
        public ServiceResult Service { get; private set; }
        /// <summary>Jak przedstawiła się usługa, np. „SSH-2.0-OpenSSH_9.6". Oczyszczone ze znaków sterujących.</summary>
        public string Banner { get; private set; } = "";
        public CheckVerdict Verdict { get; private set; }

        private readonly Dictionary<CheckStep, CheckState> _states = Enum.GetValues<CheckStep>().ToDictionary(s => s, _ => CheckState.Waiting);
        public CheckState State(CheckStep step) => _states[step];

        public ConnectionCheck(string host, int port, RemoteProtocol protocol, bool implicitTls = false, TimeSpan? timeout = null)
        {
            Host = (host ?? "").Trim().Trim('[', ']');
            Port = port;
            Protocol = protocol;
            _implicitTls = implicitTls;
            _timeout = timeout ?? TimeSpan.FromSeconds(5);
            HostIsIp = IPAddress.TryParse(Host, out var ip);
            if (HostIsIp) Addresses = new[] { ip };
        }

        /// <summary>Wykonuje kroki po kolei; <paramref name="changed"/> po każdej zmianie stanu. Rzuca tylko przy anulowaniu.</summary>
        public async Task RunAsync(Action changed, CancellationToken cancel = default)
        {
            void Set(CheckStep s, CheckState state) { _states[s] = state; changed?.Invoke(); }

            Set(CheckStep.Name, CheckState.Running);
            if (!HostIsIp)
            {
                var sw = Stopwatch.StartNew();
                try { Addresses = await WithTimeout(t => Dns.GetHostAddressesAsync(Host, t), cancel); }
                catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException) { }
                NameMs = (int)sw.ElapsedMilliseconds;
                if (Addresses.Count == 0)
                {
                    Verdict = CheckVerdict.NameUnknown;
                    foreach (var s in new[] { CheckStep.Ping, CheckStep.Port, CheckStep.Service }) _states[s] = CheckState.Skipped;
                    Set(CheckStep.Name, CheckState.Failed);
                    return;
                }
            }
            Set(CheckStep.Name, CheckState.Ok);

            // Ping i port naraz: ping wyłączonego komputera czeka na limit czasu, a to nie on decyduje o wyniku.
            Set(CheckStep.Ping, CheckState.Running);
            Set(CheckStep.Port, CheckState.Running);
            var ping = PingAsync(cancel);
            Socket socket = null;
            try
            {
                var sw = Stopwatch.StartNew();
                (socket, PortState) = await ConnectAsync(cancel);
                PortMs = (int)sw.ElapsedMilliseconds;
                Set(CheckStep.Port, PortState == PortResult.Open ? CheckState.Ok : CheckState.Failed);
                PingMs = await ping;
                Set(CheckStep.Ping, PingMs != null ? CheckState.Ok : CheckState.Note);

                if (socket == null)
                {
                    Verdict = PortState switch
                    {
                        PortResult.Refused => CheckVerdict.PortClosed,
                        PortResult.Unreachable => CheckVerdict.Unreachable,
                        _ => PingMs != null ? CheckVerdict.PortFiltered : CheckVerdict.HostSilent
                    };
                    Set(CheckStep.Service, CheckState.Skipped);
                    return;
                }

                Set(CheckStep.Service, CheckState.Running);
                (Service, Banner) = await AskServiceAsync(socket, cancel);
                Verdict = Service switch
                {
                    ServiceResult.Different => CheckVerdict.OtherService,
                    ServiceResult.Closed => CheckVerdict.ServiceClosed,
                    ServiceResult.NoReply => CheckVerdict.ServiceSilent,
                    _ => CheckVerdict.Works
                };
                Set(CheckStep.Service, Service switch { ServiceResult.Expected => CheckState.Ok, ServiceResult.Silent => CheckState.Note, _ => CheckState.Failed });
            }
            finally { socket?.Dispose(); }
        }

        private async Task<T> WithTimeout<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancel)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(_timeout);
            try { return await work(cts.Token); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(); }
        }

        private async Task<int?> PingAsync(CancellationToken cancel)
        {
            for (int attempt = 0; attempt < 2; attempt++)   // pierwszy pakiet ginie czasem na ustalaniu adresu MAC
            {
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(Addresses[0], TimeSpan.FromSeconds(1), cancellationToken: cancel);
                    if (reply.Status == IPStatus.Success) return (int)reply.RoundtripTime;
                }
                catch (Exception ex) when (ex is PingException or SocketException or PlatformNotSupportedException or InvalidOperationException) { return null; }
            }
            return null;
        }

        private async Task<(Socket, PortResult)> ConnectAsync(CancellationToken cancel)
        {
            var result = PortResult.NoAnswer;
            foreach (var address in Addresses.Take(4))   // nazwa miewa kilka adresów (IPv6 i IPv4); wystarczy, że działa jeden
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await WithTimeout(async t => { await socket.ConnectAsync(address, Port, t); return true; }, cancel);
                    return (socket, PortResult.Open);
                }
                catch (TimeoutException) { socket.Dispose(); }
                catch (SocketException ex)
                {
                    socket.Dispose();
                    if (ex.SocketErrorCode == SocketError.ConnectionRefused) result = PortResult.Refused;
                    else if (result != PortResult.Refused && ex.SocketErrorCode is SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown)
                        result = PortResult.Unreachable;
                }
                catch { socket.Dispose(); throw; }
            }
            return (null, result);
        }

        // ---------- Odpowiedź usługi ----------

        // Prośba o połączenie RDP z listą zabezpieczeń, które znamy (TLS, NLA). Serwer odpowiada, którego chce; nic więcej nie wysyłamy.
        private static readonly byte[] RdpHello = { 3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 0x0B, 0, 0, 0 };

        private async Task<(ServiceResult, string)> AskServiceAsync(Socket socket, CancellationToken cancel)
        {
            Stream stream = new NetworkStream(socket);
            try
            {
                if (Protocol == RemoteProtocol.Ftp && _implicitTls)
                {
                    // Tu sprawdzamy tylko, czy serwer rozmawia. Certyfikat ocenia właściwe połączenie.
                    var tls = new SslStream(stream, false, (_, _, _, _) => true);
                    await WithTimeout(async t => { await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host }, t); return true; }, cancel);
                    stream = tls;
                }
                if (Protocol == RemoteProtocol.Rdp) await stream.WriteAsync(RdpHello, cancel);
                var data = await WithTimeout(t => ReadReplyAsync(stream, t), cancel);
                return data.Length == 0 ? (ServiceResult.Closed, "") : Recognize(Protocol, data);
            }
            catch (TimeoutException) { return (Protocol == RemoteProtocol.Telnet ? ServiceResult.Silent : ServiceResult.NoReply, ""); }
            catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException) { return (ServiceResult.Closed, ""); }
        }

        private async Task<byte[]> ReadReplyAsync(Stream stream, CancellationToken cancel)
        {
            var buffer = new byte[1024];
            int n = 0;
            while (n < buffer.Length)
            {
                int got = await stream.ReadAsync(buffer.AsMemory(n), cancel);
                if (got == 0) break;
                n += got;
                if (IsComplete(Protocol, buffer.AsSpan(0, n))) break;
            }
            return buffer[..n];
        }

        // SSH może przed swoim „SSH-2.0-…" wysłać dowolne linie; reszta przedstawia się od razu.
        private static bool IsComplete(RemoteProtocol protocol, ReadOnlySpan<byte> data)
        {
            if (protocol is not (RemoteProtocol.Ssh or RemoteProtocol.Sftp)) return true;
            string text = Encoding.ASCII.GetString(data);
            int at = text.StartsWith("SSH-", StringComparison.Ordinal) ? 0 : text.IndexOf("\nSSH-", StringComparison.Ordinal);
            return at >= 0 && text.IndexOf('\n', at + 1) > 0 || LooksForeign(text);
        }

        private static bool LooksForeign(string text) => text.StartsWith("HTTP/", StringComparison.Ordinal) || text.StartsWith("220", StringComparison.Ordinal) || text.StartsWith("RFB ", StringComparison.Ordinal);

        /// <summary>Rozpoznaje usługę po pierwszych bajtach. Publiczne dla testów.</summary>
        public static (ServiceResult, string) Recognize(RemoteProtocol protocol, byte[] data)
        {
            string text = Encoding.UTF8.GetString(data);
            string first = Clean(text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "");
            switch (protocol)
            {
                case RemoteProtocol.Ssh:
                case RemoteProtocol.Sftp:
                    var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("SSH-", StringComparison.Ordinal));
                    return line != null ? (ServiceResult.Expected, Clean(line)) : (ServiceResult.Different, first);
                case RemoteProtocol.Vnc:
                    return (text.StartsWith("RFB ", StringComparison.Ordinal) ? ServiceResult.Expected : ServiceResult.Different, first);
                case RemoteProtocol.Ftp:
                    return (text.StartsWith("220", StringComparison.Ordinal) ? ServiceResult.Expected : ServiceResult.Different, first);
                case RemoteProtocol.Rdp:
                    // TPKT (3, 0, długość) i potwierdzenie połączenia X.224 (0xD0); dalej wybrane zabezpieczenie.
                    if (data.Length < 7 || data[0] != 3 || (data[5] & 0xF0) != 0xD0) return (ServiceResult.Different, first);
                    if (data.Length < 19 || data[11] != 2) return (ServiceResult.Expected, "RDP");
                    return (ServiceResult.Expected, (data[15] & 0x0A) != 0 ? "RDP, NLA" : (data[15] & 1) != 0 ? "RDP, TLS" : "RDP");
                default:
                    return (ServiceResult.Expected, first);
            }
        }

        private static string Clean(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.Trim())
            {
                if (sb.Length == 100) { sb.Append('…'); break; }
                if (!char.IsControl(c) && c != '\uFFFD' && !char.IsSurrogate(c)) sb.Append(c);
            }
            return sb.ToString().Trim();
        }
    }
}
