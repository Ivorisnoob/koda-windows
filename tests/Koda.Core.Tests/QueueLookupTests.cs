using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Parsing;

namespace Koda.Core.Tests;

/// <summary><c>music/get_queue</c> answers with the radio's own panel rows, one per id asked for
/// (as Koda for Android reads it). The answer here is put together from the recorded radio's rows,
/// since this machine can't reach YouTube; a song row and its video version share a wrapper.</summary>
public class QueueLookupTests
{
    private static JsonArray PanelRows()
    {
        var root = JsonNode.Parse(Fixtures.Text("next-song.json"))!;
        var rows = new JsonArray();
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (key, value) in o)
                    {
                        if (key == "playlistPanelVideoRenderer") rows.Add(value!.DeepClone());
                        else Walk(value);
                    }
                    break;
                case JsonArray a:
                    foreach (var item in a) Walk(item);
                    break;
            }
        }
        Walk(root);
        return rows;
    }

    [Fact]
    public void Songs_come_back_in_the_order_asked_for()
    {
        var rows = PanelRows();
        var first = rows[0]!["videoId"]!.GetValue<string>();
        var second = rows[1]!["videoId"]!.GetValue<string>();
        var answer = new JsonObject
        {
            ["queueDatas"] = new JsonArray(
                new JsonObject { ["content"] = new JsonObject { ["playlistPanelVideoRenderer"] = rows[0]!.DeepClone() } },
                new JsonObject { ["content"] = new JsonObject { ["playlistPanelVideoRenderer"] = rows[1]!.DeepClone() } }),
        };
        var songs = Pages.QueueSongs(Json.Parse(answer.ToJsonString()), [second, "missing", first]);
        Assert.Equal([second, first], songs.Select(s => s.Id));
        Assert.All(songs, s => Assert.NotEqual(s.Id, s.Title));
        Assert.All(songs, s => Assert.NotEmpty(s.ArtistLine));
    }

    [Fact]
    public void A_wrapper_gives_the_song_rather_than_its_video()
    {
        var rows = PanelRows();
        var song = rows[0]!.DeepClone().AsObject();
        var video = rows[0]!.DeepClone().AsObject();
        video["title"] = new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = "Official Video" }) };
        video["navigationEndpoint"]!["watchEndpoint"]!["watchEndpointMusicSupportedConfigs"]!["watchEndpointMusicConfig"]!
            ["musicVideoType"] = "MUSIC_VIDEO_TYPE_OMV";
        var answer = new JsonObject
        {
            ["queueDatas"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonObject
                {
                    ["playlistPanelVideoWrapperRenderer"] = new JsonObject
                    {
                        ["primaryRenderer"] = new JsonObject { ["playlistPanelVideoRenderer"] = video },
                        ["counterpart"] = new JsonArray(new JsonObject
                        {
                            ["counterpartRenderer"] = new JsonObject { ["playlistPanelVideoRenderer"] = song },
                        }),
                    },
                },
            }),
        };
        var id = song["videoId"]!.GetValue<string>();
        var songs = Pages.QueueSongs(Json.Parse(answer.ToJsonString()), [id]);
        var only = Assert.Single(songs);
        Assert.False(only.IsVideo);
        Assert.NotEqual("Official Video", only.Title);
    }
}
