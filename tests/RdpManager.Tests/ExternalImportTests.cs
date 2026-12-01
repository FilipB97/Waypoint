using System.Collections.Generic;
using System.Linq;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    public class ExternalImportTests
    {
        private const string MrngXml = @"<?xml version='1.0' encoding='utf-8'?>
<mrng:Connections xmlns:mrng='http://mremoteng.org' Name='Connections' ConfVersion='2.6'>
  <Node Name='Prod' Type='Container' Username='' Hostname=''>
    <Node Name='web1' Type='Connection' Username='admin' Domain='CORP' Hostname='10.0.0.1' Protocol='RDP' Port='3390' />
    <Node Name='lin1' Type='Connection' Username='root' Hostname='10.0.0.2' Protocol='SSH2' Port='22' />
    <Node Name='Wewn' Type='Container'>
      <Node Name='web2' Type='Connection' Hostname='10.0.0.5' Protocol='RDP' Port='3389' />
    </Node>
  </Node>
  <Node Name='vnc1' Type='Connection' Hostname='10.0.0.3' Protocol='VNC' Port='5900' />
  <Node Name='bare' Type='Connection' Hostname='10.0.0.4' Protocol='RDP' Port='abc' />
</mrng:Connections>";

        [Fact]
        public void MRemoteNg_ParsesRdpAndSsh_SkipsOtherProtocols()
        {
            var r = ExternalImport.ParseMRemoteNg(MrngXml);

            Assert.Equal(4, r.Servers.Count);
            Assert.Equal(1, r.UnsupportedProtocol);   // VNC pominięty

            var web1 = r.Servers.Single(s => s.Name == "web1");
            Assert.Equal("10.0.0.1", web1.Host);
            Assert.Equal(3390, web1.Port);
            Assert.Equal(RemoteProtocol.Rdp, web1.Protocol);
            Assert.Equal("admin", web1.Username);
            Assert.Equal("CORP", web1.Domain);
            Assert.Equal("Prod", web1.Group);

            var lin1 = r.Servers.Single(s => s.Name == "lin1");
            Assert.Equal(RemoteProtocol.Ssh, lin1.Protocol);
            Assert.Equal(22, lin1.Port);
            Assert.Equal("root", lin1.Username);
            Assert.Equal("", lin1.Domain);            // SSH bez domeny

            var web2 = r.Servers.Single(s => s.Name == "web2");
            Assert.Equal("Prod / Wewn", web2.Group);  // zagnieżdżone kontenery → ścieżka

            var bare = r.Servers.Single(s => s.Name == "bare");
            Assert.Equal(3389, bare.Port);            // niepoprawny port → domyślny
            Assert.Equal("mRemoteNG", bare.Group);    // poza kontenerem → grupa domyślna
        }

        private const string RdgXml = @"<?xml version='1.0' encoding='utf-8'?>
<RDCMan programVersion='2.90' schemaVersion='3'>
  <file>
    <properties><expanded>True</expanded><name>Firma</name></properties>
    <logonCredentials inherit='None'><userName>fileuser</userName><domain>CORP</domain></logonCredentials>
    <server><properties><name>10.1.1.1:3390</name><displayName>DC1</displayName></properties></server>
    <group>
      <properties><expanded>False</expanded><name>Prod</name></properties>
      <logonCredentials inherit='None'><userName>produser</userName><domain>PROD</domain></logonCredentials>
      <server><properties><name>web1.corp.local</name></properties></server>
    </group>
  </file>
</RDCMan>";

        [Fact]
        public void RdcMan_ParsesServersWithInheritedCredentialsAndPorts()
        {
            var r = ExternalImport.ParseRdcMan(RdgXml, 3389);

            Assert.Equal(2, r.Servers.Count);
            Assert.Equal(0, r.UnsupportedProtocol);

            var dc1 = r.Servers.Single(s => s.Name == "DC1");
            Assert.Equal("10.1.1.1", dc1.Host);
            Assert.Equal(3390, dc1.Port);             // host:port rozbite
            Assert.Equal("fileuser", dc1.Username);   // poświadczenia z poziomu pliku
            Assert.Equal("CORP", dc1.Domain);
            Assert.Equal("RDCMan", dc1.Group);
            Assert.Equal(RemoteProtocol.Rdp, dc1.Protocol);

            var web1 = r.Servers.Single(s => s.Host == "web1.corp.local");
            Assert.Equal("web1.corp.local", web1.Name);   // brak displayName → host
            Assert.Equal(3389, web1.Port);
            Assert.Equal("produser", web1.Username);      // nadpisane na poziomie grupy
            Assert.Equal("PROD", web1.Domain);
            Assert.Equal("Prod", web1.Group);
        }

        private const string RdmXml = @"<?xml version='1.0' encoding='utf-8'?>
<Connections>
  <Connection><ConnectionType>Group</ConnectionType><Name>Klienci</Name><Group></Group></Connection>
  <Connection>
    <ConnectionType>RDPConfigured</ConnectionType><Name>DC1</Name><Group>Klienci\ACME</Group>
    <Host>10.2.2.1</Host><Port>3390</Port><Username>admin</Username><Domain>CORP</Domain>
  </Connection>
  <Connection>
    <ConnectionType>RDPConfigured</ConnectionType><Name>web2</Name><Group>Klienci\ACME\Web</Group>
    <Url>10.2.2.6:3392</Url>
  </Connection>
  <Connection>
    <ConnectionType>SSHShell</ConnectionType><Name>lin1</Name><Group>Klienci\ACME</Group>
    <Host>10.2.2.2</Host><Username>root</Username>
  </Connection>
  <Connection><ConnectionType>Telnet</ConnectionType><Name>switch1</Name><Url>10.2.2.3</Url></Connection>
  <Connection><ConnectionType>WebBrowser</ConnectionType><Name>Portal</Name><Url>https://portal.example.com</Url></Connection>
  <Connection><ConnectionType>VNC</ConnectionType><Name>kiosk</Name><Host>10.2.2.9</Host></Connection>
</Connections>";

        [Fact]
        public void Rdm_MapsProtocols_SkipsGroups_CountsUnsupported()
        {
            var r = ExternalImport.ParseRdm(RdmXml);

            Assert.Equal(5, r.Servers.Count);        // folder pominięty, VNC nie dodany
            Assert.Equal(1, r.UnsupportedProtocol);  // VNC

            var dc1 = r.Servers.Single(s => s.Name == "DC1");
            Assert.Equal(RemoteProtocol.Rdp, dc1.Protocol);
            Assert.Equal("10.2.2.1", dc1.Host);
            Assert.Equal(3390, dc1.Port);
            Assert.Equal("admin", dc1.Username);
            Assert.Equal("CORP", dc1.Domain);
            Assert.Equal("Klienci / ACME", dc1.Group);   // backslash → " / "

            var web2 = r.Servers.Single(s => s.Name == "web2");
            Assert.Equal("10.2.2.6", web2.Host);         // host z <Url>, port rozbity
            Assert.Equal(3392, web2.Port);
            Assert.Equal("Klienci / ACME / Web", web2.Group);

            var lin1 = r.Servers.Single(s => s.Name == "lin1");
            Assert.Equal(RemoteProtocol.Ssh, lin1.Protocol);
            Assert.Equal(22, lin1.Port);                 // brak <Port> → domyślny
            Assert.Equal("", lin1.Domain);

            var sw = r.Servers.Single(s => s.Name == "switch1");
            Assert.Equal(RemoteProtocol.Telnet, sw.Protocol);
            Assert.Equal("10.2.2.3", sw.Host);
            Assert.Equal(23, sw.Port);
            Assert.Equal("RDM", sw.Group);               // brak <Group> → domyślna

            var portal = r.Servers.Single(s => s.Name == "Portal");
            Assert.Equal(RemoteProtocol.Http, portal.Protocol);
            Assert.Equal("https://portal.example.com", portal.Host);   // WWW: pełny URL w Host
        }

        private const string FzXml = @"<?xml version='1.0'?>
<FileZilla3 version='3.66.1' platform='windows'>
  <Servers>
    <Server>
      <Host>ftp.example.com</Host><Port>21</Port><Protocol>0</Protocol><Type>0</Type>
      <User>alice</User><Pass encoding='base64'>c2VjcmV0</Pass><Logontype>1</Logontype><Name>Prod FTP</Name>
    </Server>
    <Server>
      <Host>sftp.example.com</Host><Port>2222</Port><Protocol>1</Protocol>
      <User>bob</User><Pass encoding='base64'>cHc=</Pass><Logontype>1</Logontype><Keyfile>C:\keys\id</Keyfile><Name>Box</Name>
    </Server>
    <Folder expanded='1'>Klienci
      <Server>
        <Host>ftps.example.com</Host><Port>990</Port><Protocol>4</Protocol><Logontype>0</Logontype><Name>Public</Name>
      </Server>
    </Folder>
    <Server>
      <Host>web.example.com</Host><Port>443</Port><Protocol>3</Protocol><Name>Site</Name>
    </Server>
  </Servers>
</FileZilla3>";

        [Fact]
        public void FileZilla_MapsProtocols_ImportsPasswords_HandlesFoldersAndAnonymous()
        {
            var r = ExternalImport.ParseFileZilla(FzXml);

            Assert.Equal(3, r.Servers.Count);        // HTTPS (protokół 3) pominięty
            Assert.Equal(1, r.UnsupportedProtocol);

            var ftp = r.Servers.Single(s => s.Name == "Prod FTP");
            Assert.Equal(RemoteProtocol.Ftp, ftp.Protocol);
            Assert.Equal("ftp.example.com", ftp.Host);
            Assert.Equal(21, ftp.Port);
            Assert.Equal("alice", ftp.Username);
            Assert.Equal(3, ftp.FtpEncryption);       // FTP(0) → Auto
            Assert.False(ftp.FtpAnonymous);
            Assert.Equal("FileZilla", ftp.Group);     // serwer w korzeniu
            Assert.Equal("secret", r.Passwords[ftp.Id]);   // base64 zdekodowane

            var sftp = r.Servers.Single(s => s.Name == "Box");
            Assert.Equal(RemoteProtocol.Sftp, sftp.Protocol);
            Assert.Equal(2222, sftp.Port);
            Assert.Equal("bob", sftp.Username);
            Assert.Equal(@"C:\keys\id", sftp.PrivateKeyPath);   // <Keyfile> → klucz SFTP
            Assert.Equal("pw", r.Passwords[sftp.Id]);

            var pub = r.Servers.Single(s => s.Name == "Public");
            Assert.Equal(RemoteProtocol.Ftp, pub.Protocol);
            Assert.Equal(1, pub.FtpEncryption);       // FTPS implicit(4)
            Assert.True(pub.FtpAnonymous);            // Logontype 0
            Assert.Equal("", pub.Username);
            Assert.Equal("Klienci", pub.Group);       // folder → grupa
            Assert.False(r.Passwords.ContainsKey(pub.Id));   // anonimowy → bez hasła
        }

        // Klucz duplikatu host:port:login (oba systemy, odpowiedniki w ExternalImportTests.swift)

        private const string FzMultiXml = @"<?xml version='1.0'?>
<FileZilla3 version='3.66.1' platform='windows'>
  <Servers>
    <Server>
      <Host>ftp.example.com</Host><Port>21</Port><Protocol>0</Protocol>
      <User>user1</User><Pass encoding='base64'>cGFzczE=</Pass><Logontype>1</Logontype><Name>Konto 1</Name>
    </Server>
    <Server>
      <Host>ftp.example.com</Host><Port>21</Port><Protocol>0</Protocol>
      <User>user2</User><Pass encoding='base64'>cGFzczI=</Pass><Logontype>1</Logontype><Name>Konto 2</Name>
    </Server>
    <Server>
      <Host>ftp.example.com</Host><Port>21</Port><Protocol>0</Protocol>
      <User>user3</User><Pass encoding='base64'>cGFzczM=</Pass><Logontype>1</Logontype><Name>Konto 3</Name>
    </Server>
  </Servers>
</FileZilla3>";

        private static ServerInfo Ftp(string host, string user, int port = 21, RemoteProtocol protocol = RemoteProtocol.Ftp) =>
            new ServerInfo { Name = user + "@" + host, Host = host, Port = port, Username = user, Protocol = protocol };

        private static ExternalImport.Result ResultOf(params ServerInfo[] servers)
        {
            var r = new ExternalImport.Result();
            r.Servers.AddRange(servers);
            return r;
        }

        [Fact]
        public void R1_SameHostPort_DifferentUsername_IsAdded()
        {
            var incoming = Ftp("ftp.example.com", "user2");
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "user1") }, ResultOf(incoming));
            Assert.Same(incoming, Assert.Single(added));
        }

        [Fact]
        public void R1_EmptyUsername_VsNamedUser_IsAdded()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "") }, ResultOf(Ftp("ftp.example.com", "user1")));
            Assert.Single(added);
        }

        [Fact]
        public void R1_DifferentPort_SameUser_IsAdded()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "user1") }, ResultOf(Ftp("ftp.example.com", "user1", 2121)));
            Assert.Single(added);
        }

        [Fact]
        public void R2_SameHostPortUsername_IsSkipped()
        {
            var r = ResultOf(Ftp("ftp.example.com", "user1"));
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "user1") }, r);
            Assert.Empty(added);
            Assert.Equal(1, r.Servers.Count - added.Count);   // pominięte liczone przez wołającego
        }

        [Fact]
        public void R3_UsernameDifferingOnlyByCase_IsSkipped()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "user1") }, ResultOf(Ftp("ftp.example.com", "USER1")));
            Assert.Empty(added);
        }

        [Fact]
        public void R3_PolishUsernameDifferingByCase_IsSkipped()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "łukasz") }, ResultOf(Ftp("ftp.example.com", "ŁUKASZ")));
            Assert.Empty(added);
        }

        [Fact]
        public void R3_HostDifferingOnlyByCase_IsSkipped()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("FTP.Example.COM", "user1") }, ResultOf(Ftp("ftp.example.com", "user1")));
            Assert.Empty(added);
        }

        [Fact]
        public void R4_FtpPrefixOnImported_IsSkipped()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "user1") }, ResultOf(Ftp("ftp://ftp.example.com", "user1")));
            Assert.Empty(added);
        }

        [Fact]
        public void R4_FtpPrefixOnExisting_IsSkipped()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp://ftp.example.com", "user1") }, ResultOf(Ftp("ftp.example.com", "user1")));
            Assert.Empty(added);
        }

        [Fact]
        public void R4_SftpPrefix_IsSkipped()
        {
            Assert.Empty(ExternalImport.NewServers(
                new[] { Ftp("sftp.example.com", "user1", 22, RemoteProtocol.Sftp) },
                ResultOf(Ftp("sftp://sftp.example.com", "user1", 22, RemoteProtocol.Sftp))));
            Assert.Empty(ExternalImport.NewServers(
                new[] { Ftp("sftp://sftp.example.com", "user1", 22, RemoteProtocol.Sftp) },
                ResultOf(Ftp("sftp.example.com", "user1", 22, RemoteProtocol.Sftp))));
        }

        [Fact]
        public void R4_FtpPrefix_DifferentUsername_IsAdded()
        {
            var added = ExternalImport.NewServers(new[] { Ftp("ftp.example.com", "user1") }, ResultOf(Ftp("ftp://ftp.example.com", "user2")));
            Assert.Single(added);
        }

        [Fact]
        public void R5_ReimportFileZilla_AddsOnlyMissingAccounts()
        {
            var first = ExternalImport.ParseFileZilla(FzMultiXml);
            Assert.Equal(3, first.Servers.Count);

            // Na liście jest już user1 (i user2 zapisany z innym rozmiarem liter).
            var list = new List<ServerInfo> { Ftp("ftp.example.com", "user1"), Ftp("ftp.example.com", "User2") };
            var added = ExternalImport.NewServers(list, first);
            Assert.Equal("user3", Assert.Single(added).Username);
            Assert.Equal(2, first.Servers.Count - added.Count);
            Assert.Equal("pass3", first.Passwords[added[0].Id]);
            list.AddRange(added);

            // Drugi pełny import tego samego pliku nic nie dodaje.
            var again = ExternalImport.ParseFileZilla(FzMultiXml);
            Assert.Empty(ExternalImport.NewServers(list, again));
        }

        [Fact]
        public void R5_ImportFileZilla_IntoEmptyList_KeepsAllAccountsOnOneHost()
        {
            var r = ExternalImport.ParseFileZilla(FzMultiXml);
            var added = ExternalImport.NewServers(new List<ServerInfo>(), r);
            Assert.Equal(new[] { "user1", "user2", "user3" }, added.Select(s => s.Username).OrderBy(u => u).ToArray());
            Assert.Empty(ExternalImport.NewServers(added, ExternalImport.ParseFileZilla(FzMultiXml)));
        }

        [Fact]
        public void Batch_DuplicatesInsideOneImport_AreSkipped()
        {
            var a = Ftp("ftp.example.com", "user1");
            var b = Ftp("ftp://FTP.example.com", "USER1");   // ten sam klucz po normalizacji
            var c = Ftp("ftp.example.com", "user2");
            var added = ExternalImport.NewServers(new List<ServerInfo>(), ResultOf(a, b, c));
            Assert.Equal(2, added.Count);
            Assert.Contains(a, added);
            Assert.DoesNotContain(b, added);
            Assert.Contains(c, added);
        }

        [Fact]
        public void Parsers_EmptyDocuments_ReturnNoServers()
        {
            Assert.Empty(ExternalImport.ParseMRemoteNg("<Connections/>").Servers);
            Assert.Empty(ExternalImport.ParseRdcMan("<RDCMan/>").Servers);
            Assert.Empty(ExternalImport.ParseRdm("<Connections/>").Servers);
            Assert.Empty(ExternalImport.ParseFileZilla("<FileZilla3/>").Servers);
        }
    }
}
