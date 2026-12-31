using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace RdpManager.Core
{
    /// <summary>Kanał do programu trzymającego klucze SSH. Klucz prywatny nigdy go nie opuszcza: agent tylko podpisuje.</summary>
    public interface ISshAgentTransport
    {
        /// <summary>Wysyła jedno zapytanie (bez długości na początku) i zwraca odpowiedź. IOException = agent nie działa.</summary>
        byte[] Exchange(byte[] request);
    }

    /// <summary>Protokół agenta SSH (draft-miller-ssh-agent): lista kluczy i podpis.</summary>
    public static class SshAgentProtocol
    {
        private const byte RequestIdentities = 11, IdentitiesAnswer = 12, SignRequest = 13, SignResponse = 14;
        public const uint RsaSha512 = 4;

        /// <summary>Granica na wypadek, gdyby po drugiej stronie był program, który nie jest agentem.</summary>
        public const int MaxMessage = 256 * 1024;

        public static IReadOnlyList<(byte[] Blob, string Comment)> ListKeys(ISshAgentTransport agent)
        {
            var r = new Reader(agent.Exchange(new[] { RequestIdentities }));
            if (r.Byte() != IdentitiesAnswer) throw new IOException("Agent SSH odmówił podania listy kluczy.");
            uint count = r.UInt32();
            var keys = new List<(byte[], string)>();
            for (uint i = 0; i < count; i++)
            {
                var blob = r.Bytes();
                keys.Add((blob, Encoding.UTF8.GetString(r.Bytes())));
            }
            return keys;
        }

        /// <summary>Podpis w formacie SSH (nazwa algorytmu + dane), gotowy do wysłania serwerowi.</summary>
        public static byte[] Sign(ISshAgentTransport agent, byte[] blob, byte[] data, uint flags)
        {
            using var m = new MemoryStream();
            m.WriteByte(SignRequest);
            WriteBytes(m, blob);
            WriteBytes(m, data);
            WriteUInt32(m, flags);
            var r = new Reader(agent.Exchange(m.ToArray()));
            if (r.Byte() != SignResponse) throw new IOException("Agent SSH odmówił podpisu.");   // np. odrzucone potwierdzenie w agencie
            return r.Bytes();
        }

        /// <summary>Rodzaj klucza zapisany na początku jego części publicznej, np. „ssh-ed25519".</summary>
        public static string KeyType(byte[] blob) => Encoding.ASCII.GetString(new Reader(blob).Bytes());

        internal static void WriteUInt32(Stream s, uint v) => s.Write(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
        internal static void WriteBytes(Stream s, byte[] v) { WriteUInt32(s, (uint)v.Length); s.Write(v); }

        private sealed class Reader
        {
            private readonly byte[] _d;
            private int _i;
            public Reader(byte[] d) { _d = d ?? Array.Empty<byte>(); }
            private int Take(int n)
            {
                if (n < 0 || n > _d.Length - _i) throw new IOException("Niepełna odpowiedź agenta SSH.");
                int at = _i;
                _i += n;
                return at;
            }
            public byte Byte() => _d[Take(1)];
            public uint UInt32() { int i = Take(4); return (uint)(_d[i] << 24 | _d[i + 1] << 16 | _d[i + 2] << 8 | _d[i + 3]); }
            public byte[] Bytes() { int n = (int)Math.Min(UInt32(), int.MaxValue); int i = Take(n); return _d[i..(i + n)]; }
        }
    }

    /// <summary>Klucz z agenta jako źródło klucza dla SSH.NET.</summary>
    public sealed class SshAgentKey : IPrivateKeySource
    {
        public string Comment { get; }
        public byte[] Blob { get; }
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }

        public SshAgentKey(ISshAgentTransport agent, byte[] blob, string comment)
        {
            Blob = blob;
            Comment = comment;
            string type = SshAgentProtocol.KeyType(blob);
            // RSA: najpierw SHA-512, a „ssh-rsa" (SHA-1) dla starych urządzeń. Każda nieudana próba liczy się do limitu serwera
            // (zwykle 6), dlatego bez pośredniego SHA-256: kto zna jeden wariant SHA-2, zna oba.
            HostKeyAlgorithms = type == "ssh-rsa"
                ? new HostAlgorithm[] { new Algorithm(agent, "rsa-sha2-512", blob, SshAgentProtocol.RsaSha512), new Algorithm(agent, type, blob, 0) }
                : new HostAlgorithm[] { new Algorithm(agent, type, blob, 0) };
        }

        private sealed class Algorithm : HostAlgorithm
        {
            private readonly ISshAgentTransport _agent;
            private readonly uint _flags;
            public Algorithm(ISshAgentTransport agent, string name, byte[] blob, uint flags) : base(name) { _agent = agent; Data = blob; _flags = flags; }
            public override byte[] Data { get; }
            public override byte[] Sign(byte[] data) => SshAgentProtocol.Sign(_agent, Data, data, _flags);
            public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException();   // tylko dla kluczy hosta
        }
    }

    /// <summary>Agent nie działa albo nie ma kluczy. Osobny typ, bo to nie jest odmowa serwera.</summary>
    public sealed class SshAgentException : Exception
    {
        /// <summary>true = agent odpowiada, tylko nic w nim nie ma.</summary>
        public bool Empty { get; }
        public SshAgentException(bool empty, string message = null) : base(message ?? (empty ? "Agent SSH nie ma żadnych kluczy." : "Agent SSH nie działa.")) { Empty = empty; }
    }

    /// <summary>Agenci dostępni w Windows: usługa OpenSSH (także 1Password i KeePassXC) oraz Pageant z PuTTY.</summary>
    public static class SshAgent
    {
        /// <summary>Klucze ze wszystkich działających agentów, bez powtórzeń.</summary>
        public static IReadOnlyList<SshAgentKey> LoadKeys() => LoadKeys(new ISshAgentTransport[] { new OpenSshAgentTransport(), new PageantTransport() });

        public static IReadOnlyList<SshAgentKey> LoadKeys(IEnumerable<ISshAgentTransport> agents)
        {
            var keys = new List<SshAgentKey>();
            bool any = false;
            foreach (var agent in agents)
            {
                try
                {
                    foreach (var (blob, comment) in SshAgentProtocol.ListKeys(agent))
                        if (!keys.Any(k => k.Blob.AsSpan().SequenceEqual(blob))) keys.Add(new SshAgentKey(agent, blob, comment));
                    any = true;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { /* ten agent nie działa */ }
            }
            if (keys.Count == 0) throw new SshAgentException(empty: any);
            return keys;
        }
    }

    /// <summary>Usługa „OpenSSH Authentication Agent" przez potok nazwany.</summary>
    public sealed class OpenSshAgentTransport : ISshAgentTransport
    {
        private const string Prefix = @"\\.\pipe\";
        private readonly string _pipe;

        public OpenSshAgentTransport()
        {
            // Ta sama zmienna, której używa ssh.exe; inne wartości (np. gniazda z Git Bash) nas nie dotyczą.
            string sock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") ?? "";
            _pipe = sock.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? sock.Substring(Prefix.Length) : "openssh-ssh-agent";
        }

        public byte[] Exchange(byte[] request)
        {
            // Identification: agent sprawdza, kim jesteśmy, ale nie może działać w naszym imieniu (tak samo łączy się ssh.exe).
            using var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
            pipe.Connect(300);
            using var framed = new MemoryStream();
            SshAgentProtocol.WriteBytes(framed, request);
            pipe.Write(framed.ToArray());
            pipe.Flush();
            var head = new byte[4];
            pipe.ReadExactly(head);
            int n = head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3];
            if (n <= 0 || n > SshAgentProtocol.MaxMessage) throw new IOException("Nieprawidłowa odpowiedź agenta SSH.");
            var body = new byte[n];
            pipe.ReadExactly(body);
            return body;
        }
    }

    /// <summary>Pageant (PuTTY): pamięć współdzielona i komunikat WM_COPYDATA. Działa z każdą wersją, także starszą niż potok w 0.75.</summary>
    public sealed class PageantTransport : ISshAgentTransport
    {
        private const int MapSize = 262144;   // AGENT_MAX_MSGLEN w PuTTY
        private const int WmCopyData = 0x004A;
        private const uint CopyDataId = 0x804e50ba;   // porównywany jako liczba bez znaku na 64 bitach

        public byte[] Exchange(byte[] request)
        {
            IntPtr window = FindWindow("Pageant", "Pageant");
            if (window == IntPtr.Zero) throw new IOException("Pageant nie działa.");
            if (request.Length + 4 > MapSize) throw new IOException("Za duże zapytanie do agenta SSH.");

            string name = "WaypointPageant" + Guid.NewGuid().ToString("N");
            using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(name, MapSize);
            using var view = map.CreateViewAccessor();
            using var framed = new MemoryStream();
            SshAgentProtocol.WriteBytes(framed, request);
            view.WriteArray(0, framed.ToArray(), 0, (int)framed.Length);

            IntPtr text = Marshal.StringToHGlobalAnsi(name);
            try
            {
                var data = new CopyData { Id = (IntPtr)(long)CopyDataId, Size = name.Length + 1, Data = text };
                // Limit czasu, bo Pageant potrafi czekać na potwierdzenie użytkownika, ale zawieszony nie może zatrzymać nas na zawsze.
                if (SendMessageTimeout(window, WmCopyData, IntPtr.Zero, ref data, 0, 60000, out IntPtr ok) == IntPtr.Zero || ok == IntPtr.Zero)
                    throw new IOException("Pageant nie odpowiedział.");
            }
            finally { Marshal.FreeHGlobal(text); }

            var head = new byte[4];
            view.ReadArray(0, head, 0, 4);
            int n = head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3];
            if (n <= 0 || n > MapSize - 4) throw new IOException("Nieprawidłowa odpowiedź agenta SSH.");
            var body = new byte[n];
            view.ReadArray(4, body, 0, n);
            return body;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyData { public IntPtr Id; public int Size; public IntPtr Data; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string cls, string title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, ref CopyData lParam, uint flags, uint timeout, out IntPtr result);
    }
}
