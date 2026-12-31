using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RdpManager.Core;
using Xunit;

namespace RdpManager.Tests
{
    /// <summary>Przypadki z tests/shared/sync-cases.json; te same sprawdza Mac (ListSyncTests.swift).</summary>
    public class ListSyncTests
    {
        private static string CasesPath()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string p = Path.Combine(dir.FullName, "tests", "shared", "sync-cases.json");
                if (File.Exists(p)) return p;
            }
            return Path.Combine(Environment.GetEnvironmentVariable("WAYPOINT_REPO") ?? "", "tests", "shared", "sync-cases.json");
        }

        private static JsonArray Cases() => (JsonArray)JsonNode.Parse(File.ReadAllText(CasesPath()));
        public static IEnumerable<object[]> Names() => Cases().Select(c => new object[] { (string)c["name"] });

        private static List<JsonObject> Objects(JsonNode a) => a.AsArray().Select(x => (JsonObject)x.DeepClone()).ToList();
        private static SyncDocument Doc(JsonNode n) => n == null ? null : SyncDocument.Parse(n.ToJsonString());

        private static SyncResult Run(JsonNode c) => ListSync.Merge(Objects(c["servers"]), Objects(c["profiles"]), Doc(c["state"]), c["remote"].AsArray().Select(Doc).ToList(), (long)c["now"]);

        private static JsonObject Describe(SyncResult r) => new JsonObject
        {
            ["document"] = JsonNode.Parse(r.Document.Serialize()),
            ["servers"] = new JsonArray(r.Servers.ToArray()),
            ["profiles"] = new JsonArray(r.Profiles.ToArray()),
            ["removedServers"] = new JsonArray(r.RemovedServers.Select(x => (JsonNode)x).ToArray()),
            ["removedProfiles"] = new JsonArray(r.RemovedProfiles.Select(x => (JsonNode)x).ToArray()),
            ["serverIds"] = new JsonObject(r.ServerIds.Select(x => KeyValuePair.Create(x.Key, (JsonNode)x.Value))),
            ["profileIds"] = new JsonObject(r.ProfileIds.Select(x => KeyValuePair.Create(x.Key, (JsonNode)x.Value))),
            ["localChanged"] = r.LocalChanged,
            ["added"] = r.Added
        };

        [Theory]
        [MemberData(nameof(Names))]
        public void Scalanie(string name)
        {
            var c = Cases().First(x => (string)x["name"] == name);
            Assert.Equal(ListSync.Canonical(c["expect"]), ListSync.Canonical(Describe(Run(c))));
        }

        /// <summary>Po zmianie zasad: WAYPOINT_SYNC_UPDATE=1 dotnet test, a potem przegląd różnic w pliku.</summary>
        [Fact]
        public void OdswiezOczekiwane()
        {
            if (Environment.GetEnvironmentVariable("WAYPOINT_SYNC_UPDATE") != "1") return;
            var cases = Cases();
            foreach (var c in cases) c["expect"] = Describe(Run(c));
            File.WriteAllText(CasesPath(), cases.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void DrugieScalenieNicNieZmienia(string name)
        {
            var c = Cases().First(x => (string)x["name"] == name);
            var r = Run(c);
            var again = ListSync.Merge(r.Servers, r.Profiles, r.Document, new[] { r.Document }, (long)c["now"] + 5000);
            Assert.False(again.LocalChanged);
            Assert.Equal(r.Document.Serialize(), again.Document.Serialize());
        }

        // Kilka komputerów zmienia listę na ślepo, chmura gubi czasem czyjś zapis; na końcu wszyscy mają mieć to samo.
        [Fact]
        public void KomputeryZawszeDochodzaDoTejSamejListy()
        {
            for (int seed = 0; seed < 500; seed++)
            {
                var rnd = new Random(seed);
                var pcs = Enumerable.Range(0, 3).Select(_ => (Servers: new List<JsonObject>(), State: (SyncDocument)null)).ToArray();
                SyncDocument file = null;
                long now = 1000;
                int next = 0;
                var edits = new Dictionary<string, int>();

                void Sync(int i, bool lost)
                {
                    var r = ListSync.Merge(pcs[i].Servers, new List<JsonObject>(), pcs[i].State, file == null ? Array.Empty<SyncDocument>() : new[] { file }, now += 10);
                    pcs[i] = (r.Servers, r.Document);
                    if (!lost) file = SyncDocument.Parse(r.Document.Serialize());
                }

                for (int step = 0; step < 40; step++)
                {
                    int i = rnd.Next(3);
                    var list = pcs[i].Servers;
                    switch (rnd.Next(5))
                    {
                        case 0: list.Add(new JsonObject { ["Id"] = "s" + next, ["Name"] = "S" + next++, ["Protocol"] = "Ssh", ["Port"] = 22 }); break;
                        case 1 when list.Count > 0: list[rnd.Next(list.Count)]["Port"] = rnd.Next(1, 60000); break;
                        case 2 when list.Count > 0: list.RemoveAt(rnd.Next(list.Count)); break;
                        case 3 when list.Count > 1: var x = list[0]; list.RemoveAt(0); list.Add(x); break;
                        default: Sync(i, rnd.Next(4) == 0); break;
                    }
                }
                for (int round = 0; round < 3; round++) for (int i = 0; i < 3; i++) Sync(i, false);
                string Show(int i) => string.Join("\n", pcs[i].Servers.Select(s => ListSync.Canonical(s)));
                Assert.Equal(Show(0), Show(1));
                Assert.Equal(Show(1), Show(2));
            }
        }

        [Theory]
        [InlineData("", false)]
        [InlineData("[]", false)]
        [InlineData("{\"format\":\"inny\",\"version\":1}", false)]
        [InlineData("{\"format\":\"waypoint-sync\",\"version\":1,\"servers\":{\"a\":{\"t\":1}}}", false)]
        [InlineData("{\"format\":\"waypoint-sync\",\"version\":1,\"servers\":{\"a\":{\"da", false)]   // chmura zapisała tylko część
        [InlineData("{\"format\":\"waypoint-sync\",\"version\":2}", true)]
        public void ObcyAlboUszkodzonyPlikToOdmowa(string json, bool newer)
            => Assert.Equal(newer, Assert.Throws<SyncFormatException>(() => SyncDocument.Parse(json)).Newer);

        [Fact]
        public void OdciskListyPomijaStanAWidziBrakiIZmiany()
        {
            static JsonObject S(string id, string name, int status = 0) => new JsonObject { ["Id"] = id, ["Name"] = name, ["Status"] = status, ["Pinned"] = false };
            var none = Array.Empty<JsonObject>();
            string all = ListSync.Fingerprint(new[] { S("a", "A"), S("b", "B") }, none);
            Assert.Equal(all, ListSync.Fingerprint(new[] { S("a", "A", 2), S("b", "B") }, none));
            Assert.NotEqual(all, ListSync.Fingerprint(new[] { S("a", "A") }, none));
            Assert.NotEqual(all, ListSync.Fingerprint(new[] { S("a", "A"), S("b", "B2") }, none));
            Assert.NotEqual(all, ListSync.Fingerprint(new[] { S("a", "A"), S("b", "B") }, new[] { S("p", "P") }));
        }

        [Fact]
        public void HaslaIPolaLokalneNieTrafiajaDoPliku()
        {
            var server = (JsonObject)JsonSerializer.SerializeToNode(new Models.ServerInfo { Name = "n", Host = "h", PrivateKeyPath = "C:\\klucz", SavePassword = true });
            var text = ListSync.Merge(new[] { server }, new List<JsonObject>(), null, Array.Empty<SyncDocument>(), 1).Document.Serialize();
            foreach (var secret in new[] { "klucz", "PrivateKeyPath", "SavePassword", "Password", "Status" }) Assert.DoesNotContain(secret, text);
        }
    }
}
