using System.Text.Json.Nodes;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public sealed class CloudCollectionsTests
{
    private static readonly CloudCollections.Clock First = new(1, 0, new string('1', 32));
    private static readonly CloudCollections.Clock Next = new(2, 0, new string('2', 32));
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void TombstoneSurvivesSnapshotAndLateLike()
    {
        var remote = new CloudCollections();
        Assert.True(remote.Apply("likes", Obj("""{"k":"song:abc","v":null}"""), Next));
        var restored = new CloudCollections();
        restored.ApplySnapshot("likes", remote.Snapshot("likes"));
        Assert.False(restored.Apply("likes", Obj("""{"k":"song:abc","v":{"id":"abc"}}"""), First));
        Assert.Null(restored.Snapshot("likes")["items"]![0]!["v"]);
    }

    [Fact]
    public void HistoryKeepsLongestHeardTimeAndNewestMetadataThenHidesClearedPlay()
    {
        var replica = new CloudCollections();
        Assert.True(replica.Apply("history", Obj("""{"k":"play:abc:12","v":{"song":{"id":"abc","title":"Newest"},"at":12,"heard_ms":5}}"""), Next));
        Assert.True(replica.Apply("history", Obj("""{"k":"play:abc:12","v":{"song":{"id":"abc","title":"Old"},"at":12,"heard_ms":10}}"""), First));
        var play = Assert.Single(replica.VisibleHistory());
        Assert.Equal(10, play["heard_ms"]!.GetValue<long>());
        Assert.Equal("Newest", play["song"]!["title"]!.GetValue<string>());
        Assert.False(replica.Apply("history", Obj("""{"k":"clear:0:15","v":{"from":0,"to":11}}"""), First));
        Assert.True(replica.Apply("history", Obj("""{"k":"clear:0:15:abc","v":{"from":0,"to":15,"song":"abc"}}"""), First));
        Assert.Empty(replica.VisibleHistory());
        Assert.Equal(2, replica.Snapshot("history")["items"]!.AsArray().Count);
    }
}
