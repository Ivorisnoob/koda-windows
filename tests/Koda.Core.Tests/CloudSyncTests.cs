using System.Text;
using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public sealed class CloudSyncTests
{
    [Fact]
    public async Task PersistsCursorAndProjectedTombstoneBeforeAcknowledging()
    {
        var folder = Directory.CreateTempSubdirectory("koda-sync-test").FullName;
        try
        {
            var transport = new Transport(folder);
            await using var account = new CloudAccount(folder, new Secrets(), new Native(), transport);
            await account.CreateAsync("https://cloud.example", "PC");
            await account.SynchronizeReplicaAsync();
            Assert.True(transport.CheckedAck);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class Secrets : ISecretStore
    {
        private string? _value;
        public string? Read() => _value;
        public void Write(string? v) => _value = v;
    }

    private sealed class Native : ICloudNative
    {
        private bool _pulled;
        public JsonObject Call(string method, JsonObject? args = null) => method switch
        {
            "origin" => new() { ["origin"] = args!["url"]!.DeepClone() },
            "account.create" => new() { ["account"] = 1UL, ["body"] = "", ["words"] = "placeholder" },
            "account.challenge" or "account.session" or "account.ack" => new() { ["body"] = "" },
            "session.read" => new() { ["token"] = "fixture", ["expires_ms"] = long.MaxValue },
            "account.chain_after" or "account.chain_page" or "account.snapshot_pick" or "account.push"
                or "account.acked" or "account.snapshot_due" or "account.close" => new(),
            "account.info" => new() { ["keys"] = "current" },
            "account.files" => new() { ["keys"] = "fixture", ["state"] = _pulled ? "after-page" : "before-page" },
            "account.cursor" => new() { ["cursor"] = "" },
            "account.pull" => Pull(),
            _ => throw new InvalidOperationException(method),
        };

        private JsonObject Pull()
        {
            _pulled = true;
            return new()
            {
                ["changes"] = new JsonArray(new JsonObject
                {
                    ["collection"] = "likes", ["device_id"] = new string('1', 32), ["hlc_ms"] = 1L, ["hlc_count"] = 0U,
                    ["change"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"k":"song:abc","v":null}""")),
                }),
            };
        }
    }

    private sealed class Transport(string folder) : ICloudTransport
    {
        public bool CheckedAck { get; private set; }

        public Task<byte[]> SendAsync(Uri origin, HttpMethod method, string path, byte[]? body, string? token, CancellationToken ct)
        {
            if (path == "/v1/sync/ack")
            {
                var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "cloud-state")))!;
                Assert.Equal("after-page", saved["client_state"]!.GetValue<string>());
                var item = saved["collections"]!["likes"]!["items"]![0]!.AsObject();
                Assert.Equal("song:abc", item["k"]!.GetValue<string>());
                Assert.True(item.ContainsKey("v"));
                Assert.Null(item["v"]);
                CheckedAck = true;
            }
            return Task.FromResult(path == "/v1/status"
                ? Encoding.UTF8.GetBytes("""{"collections":["likes"]}""") : Array.Empty<byte>());
        }
    }
}
