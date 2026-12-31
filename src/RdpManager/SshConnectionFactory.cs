using System;
using System.Collections.Generic;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using RdpManager.Core;
using RdpManager.Models;

namespace RdpManager
{
    /// <summary>
    /// Buduje połączenia SSH.NET (SshClient/SftpClient) na wspólnych poświadczeniach: hasło/klucz
    /// (z passphrasem) + weryfikacja klucza hosta (TOFU, współdzielony magazyn <see cref="KnownHosts"/>).
    /// Używany przez terminal SSH (powłoka) oraz przez sesje plikowe SFTP (osobny protokół) — dzięki
    /// czemu zaufanie kluczy hosta i logika uwierzytelniania są w jednym miejscu.
    /// </summary>
    public class SshConnectionFactory : IFileConnector, IDisposable
    {
        /// <summary>Serwer pośredni (jump host): połączenie idzie tunelem przez niego. null = bezpośrednio. Może mieć własny.</summary>
        public SshConnectionFactory Via { get; set; }

        /// <summary>Serwer ustawiony przez <see cref="SetIdentity"/>.</summary>
        public ServerInfo Server => _server;

        /// <summary>Źródło kluczy, gdy serwer ma włączonego agenta SSH.</summary>
        public Func<IReadOnlyList<SshAgentKey>> AgentKeys { get; set; } = SshAgent.LoadKeys;

        private readonly object _jumpLock = new object();
        private readonly Dictionary<string, ForwardedPortLocal> _jumpPorts = new Dictionary<string, ForwardedPortLocal>();
        private SshClient _jump;
        private bool _disposed;

        /// <summary>(host:port, odcisk, czyZmianaKlucza) → true = ufaj. Wołane z wątku SSH; obsługa marshaluje na UI.</summary>
        public Func<string, string, bool, bool> TrustHostKey;

        /// <summary>Klucz zaszyfrowany — poproś o passphrase (parametr: ścieżka). null = anuluj. Wątek SSH.</summary>
        public Func<string, string> RequestKeyPassphrase;

        private ServerInfo _server;          // parametry ostatniego połączenia
        private string _password;
        private string _hostKeyHost;
        private string _hostKeyEntry;        // host w magazynie kluczy; za serwerem pośrednim z jego adresem
        private int _hostKeyPort;
        private PrivateKeyFile _loadedKey;   // cache: passphrase pytamy raz, nie przy każdym łączu
        private string _loadedKeyPath;

        /// <summary>Zapamiętuje poświadczenia (login/host/klucz z serwera + hasło w pamięci) do kolejnych łączeń.</summary>
        public void SetIdentity(ServerInfo server, string password)
        {
            _server = server;
            _password = password;
        }

        // Wspólne dla terminala i SFTP (osobne łącza TCP na tych samych poświadczeniach).
        public ConnectionInfo BuildConnectionInfo()
        {
            var server = _server;
            var password = _password;
            if (server == null) throw new InvalidOperationException("Brak poświadczeń połączenia (SetIdentity nie wywołane).");

            var methods = new List<AuthenticationMethod>();
            // Jedna metoda „publickey" ze wszystkimi kluczami: najpierw wskazany plik, potem agent.
            var keys = new List<IPrivateKeySource>();
            if (!string.IsNullOrWhiteSpace(server.PrivateKeyPath)) keys.Add(LoadPrivateKey(server.PrivateKeyPath));
            if (server.SshAgent)
            {
                try { keys.AddRange(AgentKeys()); }
                catch (SshAgentException ex)
                {
                    if (keys.Count == 0 && string.IsNullOrEmpty(password))   // inaczej zostaje plik klucza albo hasło
                        throw new SshAgentException(ex.Empty, LocalizationManager.S(ex.Empty ? "S.ssh.agent.empty" : "S.ssh.agent.none"));
                }
            }
            if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(server.Username, keys.ToArray()));
            if (!string.IsNullOrEmpty(password))
            {
                methods.Add(new PasswordAuthenticationMethod(server.Username, password));
                // Wiele serwerów używa keyboard-interactive zamiast czystego "password".
                var kbi = new KeyboardInteractiveAuthenticationMethod(server.Username);
                kbi.AuthenticationPrompt += (o, e) => { foreach (var p in e.Prompts) p.Response = password; };
                methods.Add(kbi);
            }
            if (methods.Count == 0)
                methods.Add(new NoneAuthenticationMethod(server.Username));

            _hostKeyHost = server.Host;
            _hostKeyPort = server.Port > 0 ? server.Port : 22;
            // Ten sam adres prywatny (10.0.0.5) bywa innym komputerem za innym serwerem pośrednim, więc klucz pamiętamy osobno.
            _hostKeyEntry = Via == null ? server.Host : server.Host + "@" + Via.Server.Host;
            string host = server.Host;
            int port = _hostKeyPort;
            if (Via != null)
            {
                port = Via.OpenForward(host, port);
                host = "127.0.0.1";
            }
            return new ConnectionInfo(host, port, server.Username, methods.ToArray())
            {
                Timeout = TimeSpan.FromSeconds(15),
                Encoding = Encoding.UTF8
            };
        }

        /// <summary>Podpina weryfikację klucza hosta do klienta (SshClient lub SftpClient).</summary>
        public void Attach(BaseClient client) => client.HostKeyReceived += OnHostKey;

        /// <summary>Nowy, ROZŁĄCZONY klient SFTP na bieżących poświadczeniach (wołający łączy).</summary>
        public SftpClient NewSftpClient()
        {
            var c = new SftpClient(BuildConnectionInfo());
            Attach(c);
            return c;
        }

        /// <summary>Nowy, ROZŁĄCZONY klient SSH do poleceń (zapis przez sudo) — te same poświadczenia.</summary>
        public SshClient NewSshClient()
        {
            var c = new SshClient(BuildConnectionInfo());
            Attach(c);
            return c;
        }

        /// <summary>Zdalny system plików SFTP (dla panelu plików) — rozłączony; Connect łączy.</summary>
        public IRemoteFs NewFs() => new SftpFs(NewSftpClient, NewSshClient, () => _password);

        // ---------- Serwer pośredni ----------

        /// <summary>
        /// Otwiera przez ten serwer tunel do host:port i zwraca lokalny port (127.0.0.1). Łączy się przy pierwszym użyciu
        /// i trzyma jedno połączenie dla powłoki, plików i poleceń. Blokuje, więc tylko w tle. Własny błąd zgłasza jako
        /// <see cref="SshJumpException"/>, żeby nie wyglądał na odmowę serwera docelowego.
        /// </summary>
        public int OpenForward(string host, int port)
        {
            lock (_jumpLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(SshConnectionFactory));
                try
                {
                    if (_jump == null || !_jump.IsConnected)
                    {
                        CloseJump();
                        _jump = NewSshClient();
                        _jump.KeepAliveInterval = TimeSpan.FromSeconds(30);   // NAT/zapory ubijają bezczynne połączenia
                        _jump.Connect();
                    }
                    string key = host + ":" + port;
                    if (!_jumpPorts.TryGetValue(key, out var forward) || !forward.IsStarted)
                    {
                        forward = new ForwardedPortLocal("127.0.0.1", 0, host, (uint)port);
                        _jump.AddForwardedPort(forward);
                        forward.Start();
                        _jumpPorts[key] = forward;
                    }
                    return (int)forward.BoundPort;
                }
                catch (Exception ex) when (ex is not SshJumpException)
                {
                    CloseJump();
                    throw new SshJumpException(_server, ex);
                }
            }
        }

        private void CloseJump()
        {
            foreach (var f in _jumpPorts.Values) { try { f.Dispose(); } catch { /* połączenie już padło */ } }
            _jumpPorts.Clear();
            try { _jump?.Dispose(); } catch { /* jw. */ }
            _jump = null;
        }

        /// <summary>Zamyka połączenie z serwerem pośrednim (całym łańcuchem). W tle, bo rozłączanie potrafi chwilę czekać.</summary>
        public void Dispose() => System.Threading.Tasks.Task.Run(() =>
        {
            lock (_jumpLock) { _disposed = true; CloseJump(); }
            Via?.Dispose();
        });

        // TOFU: znany klucz → OK; nowy → pytanie (domyślnie ufaj); ZMIENIONY → pytanie z ostrzeżeniem (domyślnie odrzuć).
        private void OnHostKey(object sender, HostKeyEventArgs e)
        {
            try
            {
                string fp = KnownHosts.Fingerprint(e.HostKey);

                // Odczyt→sprawdzenie pod lockiem, ale lock ZWALNIAMY przed pytaniem o zaufanie: ask(...)
                // marshaluje na wątek UI (Dispatcher.Invoke, blokująco), a trzymanie KnownHosts.Sync przez
                // ten czas potrafiło zakleszczyć równoległe sesje/SFTP dobijające się o ten sam lock.
                bool changed;
                lock (KnownHosts.Sync)
                {
                    var store = KnownHosts.Load(SettingsStore.Dir, out bool unreadable);
                    var status = KnownHosts.Check(store, _hostKeyEntry, _hostKeyPort, fp);
                    if (status == KnownHosts.Status.Match) { e.CanTrust = true; return; }
                    // Uszkodzony magazyn → fail-closed: traktuj jak ZMIANĘ klucza (ostrzeżenie, domyślnie
                    // odrzuć), zamiast cichego „nowy host?" — po uszkodzeniu każdy host wygląda jak nieznany.
                    changed = status == KnownHosts.Status.Mismatch || unreadable;
                }

                var ask = TrustHostKey;
                string shown = _hostKeyHost + ":" + _hostKeyPort + (Via == null ? "" : " " + string.Format(LocalizationManager.S("S.jump.via"), Via.Server.Name));
                bool trust = ask != null ? ask(shown, fp, changed) : !changed;
                if (trust)
                {
                    // Ponowny odczyt świeżego stanu i zapis pod lockiem. TOCTOU nieszkodliwe: inna sesja mogła
                    // w międzyczasie dopisać ten sam host — zapiszemy ten sam odcisk (idempotentnie).
                    lock (KnownHosts.Sync)
                    {
                        var store = KnownHosts.Load(SettingsStore.Dir);
                        store[KnownHosts.EntryKey(_hostKeyEntry, _hostKeyPort)] = fp;
                        KnownHosts.Save(SettingsStore.Dir, store);
                    }
                }
                e.CanTrust = trust;
            }
            catch { e.CanTrust = false; }   // wątpliwość = odmowa (bezpieczny domyślny)
        }

        // Klucz zaszyfrowany passphrasem → dopytaj przez RequestKeyPassphrase (do 3 prób).
        private PrivateKeyFile LoadPrivateKey(string path)
        {
            if (_loadedKey != null && _loadedKeyPath == path) return _loadedKey;   // passphrase pytamy raz

            try { return Cache(new PrivateKeyFile(path), path); }
            catch (SshPassPhraseNullOrEmptyException)
            {
                var ask = RequestKeyPassphrase;
                if (ask == null) throw;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    string phrase = ask(path);
                    if (phrase == null) throw new SshAuthenticationException("Anulowano podawanie passphrase klucza.");
                    try { return Cache(new PrivateKeyFile(path, phrase), path); }
                    catch (SshException) { /* złe hasło klucza — spróbuj ponownie */ }
                    catch (InvalidOperationException) { /* jw. — starsze wersje rzucają inaczej */ }
                }
                throw new SshAuthenticationException("Niepoprawna passphrase klucza (3 próby).");
            }
        }

        private PrivateKeyFile Cache(PrivateKeyFile key, string path)
        {
            _loadedKey = key;
            _loadedKeyPath = path;
            return key;
        }
    }

    /// <summary>Nie udało się połączyć z serwerem pośrednim. <see cref="Server"/> mówi którym.</summary>
    public sealed class SshJumpException : Exception
    {
        public ServerInfo Server { get; }

        /// <summary>Serwer pośredni odrzucił logowanie (a nie: nie odpowiada).</summary>
        public bool Rejected => InnerException is SshAuthenticationException;

        public SshJumpException(ServerInfo server, Exception inner)
            : base(string.Format(LocalizationManager.S(inner is SshAuthenticationException ? "S.jump.err.auth" : "S.jump.err"), server.Name, inner.Message), inner)
        { Server = server; }
    }
}
