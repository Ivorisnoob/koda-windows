using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public sealed class CloudLibraryAdapterTests
{
    [Fact]
    public void LateCloudChangeCannotUndoAnEditOrCrossASwitchedProfile()
    {
        var first = Directory.CreateTempSubdirectory("koda-cloud-library-a");
        var second = Directory.CreateTempSubdirectory("koda-cloud-library-b");
        try
        {
            var library = new Library(first.FullName);
            var song = new Song("demo", "Title", "Artist", [], null, null, null, false, null);
            var before = library.CaptureCloudView(first.FullName)!;
            library.ToggleLike(song);
            var tombstone = new Library.CloudLikeChange("song:demo", null);
            Assert.Empty(library.ApplyCloudLikes(first.FullName, before, [tombstone]));
            Assert.True(library.IsLiked(song));

            var last = library.CaptureCloudView(first.FullName)!;
            library.Open(second.FullName);
            Assert.Empty(library.ApplyCloudLikes(first.FullName, last,
                [new("song:demo", CloudLibraryCodec.WriteSong(song))]));
            Assert.Empty(library.Liked);
        }
        finally { first.Delete(true); second.Delete(true); }
    }

    [Fact]
    public void UsesTheSiblingsPlaylistIdAndRejectsMismatchedCloudKeys()
    {
        var folder = Directory.CreateTempSubdirectory("koda-cloud-library");
        try
        {
            var library = new Library(folder.FullName);
            var captured = library.CaptureCloudView(folder.FullName)!;
            var json = CloudLibraryCodec.WritePlaylist(new("VLPL123", "My list", null, null));
            Assert.Equal("PL123", json["id"]!.GetValue<string>());
            Assert.Empty(library.ApplyCloudLikes(folder.FullName, captured, [new("playlist:other", json)]));
            Assert.Single(library.ApplyCloudLikes(folder.FullName, captured, [new("playlist:PL123", json)]));
            Assert.Equal("PL123", Assert.Single(library.Playlists).Id);
        }
        finally { folder.Delete(true); }
    }
}
