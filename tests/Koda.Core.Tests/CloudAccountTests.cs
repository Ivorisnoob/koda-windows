using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public sealed class CloudAccountTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("koda-cloud-test").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task CreatesAndReopensOneProfilesAccountWithoutWritingSecretsToLibraryFolder()
    {
        var native = new FakeNative();
        var http = new FakeTransport();
        var secrets = new MemorySecret();
        await using (var account = new CloudAccount(_folder, secrets, native, http))
        {
            Assert.Null(await account.OpenAsync());
            Assert.Equal("recovery phrase", await account.CreateAsync("cloud.example", "Windows Test"));
            Assert.Equal("key material", secrets.Read());
            var saved = File.ReadAllText(Path.Combine(_folder, "cloud-state"));
            Assert.Contains("public device state", saved);
            Assert.DoesNotContain("key material", saved);
            Assert.Equal("https://cloud.example", http.Calls.Single().origin.GetLeftPart(UriPartial.Authority));
            Assert.Equal("/v1/accounts", http.Calls.Single().path);
        }

        await using (var anotherProfile = new CloudAccount(_folder, new MemorySecret(), native, http))
            Assert.Null(await anotherProfile.OpenAsync());

        await using var reopened = new CloudAccount(_folder, secrets, native, http);
        Assert.Equal("device", (await reopened.OpenAsync())!["device_id"]!.GetValue<string>());
        await reopened.DisconnectAsync();
        Assert.Null(secrets.Read());
        Assert.False(File.Exists(Path.Combine(_folder, "cloud-state")));
        Assert.Single(http.Calls); // Disconnect is local only.
    }

    [Fact]
    public async Task RefusesRemotePlainHttpBeforeTransmittingAnyAccountData()
    {
        var http = new FakeTransport();
        await using var account = new CloudAccount(_folder, new MemorySecret(), new FakeNative(), http);
        var error = await Assert.ThrowsAsync<CloudException>(() => account.CreateAsync("http://cloud.example", "PC"));
        Assert.Equal("origin", error.Code);
        Assert.Empty(http.Calls);
    }

    [Fact]
    public async Task ServerRejectionDoesNotPersistAnAccount()
    {
        var http = new FakeTransport { Refuse = true };
        var secrets = new MemorySecret();
        var native = new FakeNative();
        await using var account = new CloudAccount(_folder, secrets, native, http);
        await Assert.ThrowsAsync<CloudException>(() => account.CreateAsync("cloud.example", "PC"));
        Assert.Null(secrets.Read());
        Assert.Empty(Directory.EnumerateFiles(_folder));
        Assert.Contains("account.close", native.Methods);
    }

    [Fact]
    public async Task Live_steps_go_on_while_an_operation_waits_on_the_network()
    {
        var http = new FakeTransport();
        await using var account = new CloudAccount(_folder, new MemorySecret(), new FakeNative(), http);
        await account.CreateAsync("cloud.example", "PC");

        var network = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        http.Hold = network.Task;
        var usage = account.ReadUsageAsync();
        Task<JsonObject> second;
        try
        {
            Assert.False(usage.IsCompleted);
            // A remote command sealed now must not queue behind the operation's request.
            Assert.Equal(42, await account.LiveServerTimeAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
            // Another operation still waits its turn.
            second = account.ReadUsageAsync();
            await Task.Delay(50);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            // Let the request go however the test went, or closing the account would wait for it.
            http.Hold = null;
            network.SetException(new CloudException("offline", "Couldn't reach the server."));
        }
        await Assert.ThrowsAsync<CloudException>(() => usage);
        await Assert.ThrowsAnyAsync<Exception>(() => second);
        Assert.Equal(42, await account.LiveServerTimeAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class MemorySecret : ISecretStore
    {
        private string? _value;
        public string? Read() => _value;
        public void Write(string? value) => _value = value;
    }

    private sealed class FakeNative : ICloudNative
    {
        public List<string> Methods { get; } = new();
        public JsonObject Call(string method, JsonObject? args = null)
        {
            Methods.Add(method);
            return method switch
            {
                "origin" => new() { ["origin"] = args!["url"]!.DeepClone() },
                "account.create" => new() { ["account"] = 1UL, ["body"] = "AA==", ["words"] = "recovery phrase" },
                "account.open" => new() { ["account"] = 2UL },
                "account.info" => new() { ["origin"] = "https://cloud.example", ["device_id"] = "device" },
                "account.files" => new() { ["keys"] = "key material", ["state"] = "public device state" },
                "account.close" => new(),
                "account.challenge" => new() { ["body"] = "AA==" },
                "live.server_now" => new() { ["server_ms"] = 42L },
                _ => throw new InvalidOperationException(method),
            };
        }
    }

    private sealed class FakeTransport : ICloudTransport
    {
        public bool Refuse { get; init; }
        public Task<byte[]>? Hold { get; set; }
        public List<(Uri origin, string path)> Calls { get; } = new();
        public Task<byte[]> SendAsync(Uri origin, HttpMethod method, string path, byte[]? body, string? token, CancellationToken ct)
        {
            Calls.Add((origin, path));
            if (Refuse) throw new CloudException("registration_closed", "Registration is closed.");
            return Hold ?? Task.FromResult(Array.Empty<byte>());
        }
    }
}
