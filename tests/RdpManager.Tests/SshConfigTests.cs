using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RdpManager.Core;
using RdpManager.Models;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Przypadki z tests/shared/ssh-config-cases.json; te same sprawdza Mac (SshConfigTests.swift).</summary>
    public class SshConfigTests
    {
        private sealed class Files : SshConfig.IFiles
        {
            private readonly Dictionary<string, string> _text;
            private readonly HashSet<string> _keys;
            public Files(JsonNode c)
            {
                _text = c["files"].AsObject().ToDictionary(x => x.Key, x => (string)x.Value);
                _keys = c["keys"].AsArray().Select(x => (string)x).ToHashSet();
            }
            public string Home => "/home/u";
            public string Read(string path) => _text.GetValueOrDefault(path);
            public bool Exists(string path) => _keys.Contains(path) || _text.ContainsKey(path);
            public IEnumerable<string> Glob(string pattern)
                => _text.Keys.Where(k => Regex.IsMatch(k, "^" + Regex.Escape(pattern).Replace("\\*", "[^/]*") + "$")).OrderBy(k => k, StringComparer.Ordinal);
        }

        private static JsonArray Cases() => (JsonArray)JsonNode.Parse(File.ReadAllText(SharedFile.Path("ssh-config-cases.json")));
        public static IEnumerable<object[]> Names() => Cases().Select(c => new object[] { (string)c["name"] });

        private static JsonObject Run(JsonNode c)
        {
            var existing = c["existing"].Deserialize<List<ServerInfo>>();
            var r = SshConfig.Import(new Files(c), "/home/u/.ssh/config", existing, defaultKeys: true);
            var names = existing.Concat(r.Servers).ToDictionary(s => s.Id, s => s.Name);
            return new JsonObject
            {
                ["servers"] = new JsonArray(r.Servers.Select(s => (JsonNode)new JsonObject
                {
                    ["name"] = s.Name, ["host"] = s.Host, ["port"] = s.Port, ["user"] = s.Username, ["key"] = s.PrivateKeyPath, ["agent"] = s.SshAgent,
                    ["via"] = s.SshServerId.Length == 0 ? "" : names[s.SshServerId], ["tunnels"] = new JsonArray(s.Tunnels.Select(t => (JsonNode)t).ToArray())
                }).ToArray()),
                ["alreadyOnList"] = r.AlreadyOnList, ["git"] = r.Git, ["proxyCommands"] = new JsonArray(r.ProxyCommands.Select(x => (JsonNode)x).ToArray())
            };
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void Import(string name)
        {
            var c = Cases().First(x => (string)x["name"] == name);
            Assert.Equal(ListSync.Canonical(c["expect"]), ListSync.Canonical(Run(c)));
        }

        /// <summary>Po zmianie zasad: WAYPOINT_CASES_UPDATE=1 dotnet test, a potem przegląd różnic w pliku.</summary>
        [Fact]
        public void OdswiezOczekiwane()
        {
            if (Environment.GetEnvironmentVariable("WAYPOINT_CASES_UPDATE") != "1") return;
            var cases = Cases();
            foreach (var c in cases) c["expect"] = Run(c);
            File.WriteAllText(SharedFile.Path("ssh-config-cases.json"), cases.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        }

        [Fact]
        public void BrakPliku()
            => Assert.Null(SshConfig.Import(new Files(JsonNode.Parse("{\"files\":{},\"keys\":[]}")), "/home/u/.ssh/config", new List<ServerInfo>(), true));
    }
}
