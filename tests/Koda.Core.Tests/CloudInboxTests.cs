using System.Text.Json.Nodes;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public sealed class CloudInboxTests
{
    [Fact]
    public void TakesOurMessagesOnlyAndDoesNotPlayOldSends()
    {
        var ourDevice = new string('a', 32);
        var otherDevice = new string('b', 32);
        var song = new CloudItem("song", "abc123", "Title", "Artist", null, 123_000);
        const long now = 2_700_000_000;
        var old = CloudInbox.Make(ourDevice, "play_item", song, now - 700_000);
        var young = CloudInbox.Make(ourDevice, "play_item", song, now - 60_000);
        var expired = CloudInbox.Make(ourDevice, "play_item", song, 100);
        var others = CloudInbox.Make(otherDevice, "open_item", song, now);

        var body = new JsonObject { ["items"] = new JsonArray(new[] { old, others, young, expired }
            .Select(m => (JsonNode?)new JsonObject { ["k"] = m.key, ["v"] = m.value }).ToArray()) };
        var (consumed, deliveries) = CloudInbox.Ready(body, ourDevice, now);
        Assert.Equal(3, consumed.Count);
        Assert.Contains(expired.key, consumed);
        Assert.DoesNotContain(others.key, consumed);
        Assert.Equal(new[] { "open_item", "play_item" }, deliveries.Select(x => x.Action));
    }
}
