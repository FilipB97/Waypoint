using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    public class ProtonPassExportTests
    {
        private static IEnumerable<JsonObject> All() => JsonNode.Parse(File.ReadAllText(SharedFile.Path("proton-pass-cases.json"))).AsArray().Select(n => n.AsObject());
        public static IEnumerable<object[]> Cases() => All().Select(c => new object[] { (string)c["name"] });

        /// <summary>Te same przypadki sprawdza Mac (ProtonPassExportTests.swift).</summary>
        [Theory, MemberData(nameof(Cases))]
        public void WspolnePrzypadki(string name)
        {
            var c = All().First(x => (string)x["name"] == name);
            string text = (string)c["text"];
            if (c["error"] is { } error)
            {
                Assert.Equal((string)error == "encrypted", Assert.Throws<ProtonPassExport.UnreadableException>(() => ProtonPassExport.Parse(text)).Encrypted);
                return;
            }
            var logins = ProtonPassExport.Parse(text);
            Assert.Equal((int)c["logins"], logins.Count);
            var targets = c["targets"].AsArray().Select(t => new ProtonPassExport.Target((string)t["id"], (string)t["name"], (string)t["host"], (string)t["user"], (string)t["domain"]));
            string Show(string id, IEnumerable<string> list, int selected) => id + ": " + string.Join(" ; ", list) + " → " + selected;
            Assert.Equal(c["expect"].AsArray().Select(e => Show((string)e["id"], e["logins"].AsArray().Select(l => (string)l), e["selected"] == null ? -1 : (int)e["selected"])),
                ProtonPassExport.FindMatches(targets, logins).Select(m => Show(m.Target.Id, m.Logins.Select(l => l.Title + "|" + l.Name + "|" + l.Password), m.Selected)));
        }

        private static byte[] Zip(params (string Name, string Text)[] files)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, text) in files) { using var s = zip.CreateEntry(name).Open(); s.Write(Encoding.UTF8.GetBytes(text)); }
            return ms.ToArray();
        }

        [Fact]
        public void Pliki()
        {
            string json = (string)All().First()["text"];
            Assert.Equal(2, ProtonPassExport.Read(Zip(("Proton Pass/files/notatka.json", "{}"), ("Proton Pass/data.json", json)), "Proton Pass_export.zip").Count);
            Assert.Equal(2, ProtonPassExport.Read(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray(), "data.json").Count);
            bool Encrypted(byte[] file, string name) => Assert.Throws<ProtonPassExport.UnreadableException>(() => ProtonPassExport.Read(file, name)).Encrypted;
            Assert.True(Encrypted(Zip(("Proton Pass/data.pgp", "x")), "a.zip"));
            Assert.True(Encrypted(new byte[] { 0xC3, 1 }, "data.PGP"));
            Assert.False(Encrypted(Zip(("zdjecie.png", "x")), "a.zip"));
            Assert.False(Encrypted(Encoding.ASCII.GetBytes("PK uszkodzony"), "a.zip"));
        }

        [Theory]
        [InlineData("ssh://jan@Serwer.pl:22/x", "serwer.pl")]
        [InlineData("https://[fe80::1]:8443", "fe80::1")]
        [InlineData("fe80::1", "fe80::1")]
        [InlineData(" 10.0.0.1:3389 ", "10.0.0.1")]
        [InlineData("srv.firma.local.", "srv.firma.local")]
        [InlineData("", "")]
        public void SamAdres(string url, string host) => Assert.Equal(host, ProtonPassExport.HostOf(url));

        [Fact]
        public void KtoMozeDostacHaslo()
        {
            var profile = new CredentialProfile { Name = "P", Username = "jan" };
            var manager = new CredentialProfile { Name = "M", Username = "ola", PasswordRef = "bitwarden://x" };
            ServerInfo S(string name, RemoteProtocol p, Action<ServerInfo> set = null) { var s = new ServerInfo { Id = name, Name = name, Host = "h", Protocol = p }; set?.Invoke(s); return s; }
            var list = ProtonPassExport.Targets(new[]
            {
                S("rdp", RemoteProtocol.Rdp), S("windows", RemoteProtocol.Rdp, s => s.UseWindowsAccount = true), S("ssh", RemoteProtocol.Ssh), S("klucz", RemoteProtocol.Ssh, s => s.PrivateKeyPath = "k"),
                S("agent", RemoteProtocol.Sftp, s => s.SshAgent = true), S("ftp", RemoteProtocol.Ftp), S("anonim", RemoteProtocol.Ftp, s => s.FtpAnonymous = true), S("vnc", RemoteProtocol.Vnc), S("www", RemoteProtocol.Http),
                S("wpis", RemoteProtocol.Ssh, s => s.PasswordRef = "op://a/b/c"), S("z-profilem", RemoteProtocol.Ssh, s => s.CredentialProfileId = profile.Id), S("profil-zniknal", RemoteProtocol.Ssh, s => s.CredentialProfileId = "nie-ma")
            }, new[] { profile, manager });
            Assert.Equal(new[] { "rdp", "ssh", "ftp", "vnc", "profil-zniknal", "profile:" + profile.Id }, list.Select(t => t.Id));
        }
    }
}
