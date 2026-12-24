using System.Net;
using Koda.Core.Storage;

namespace Koda.Core.Playback;

/// <summary>
/// Brings in the start of a song before it is asked for, so a skip to it sounds at once. As on
/// Android: enough to begin with, and the rest comes when it plays.
/// </summary>
public static class SongWarmer
{
    /// <summary>About half a minute of sound.</summary>
    public const int Head = 512 * 1024;

    public static bool IsWarm(AudioStore store, string videoId) =>
        store.GetEntry(videoId) is { } entry
        && (entry.IsComplete || store.ContiguousLength(videoId, 0) >= Math.Min(Head, entry.ContentLength ?? Head));

    /// <summary>Nothing here is worth a word to the listener: a song that couldn't be warmed is
    /// fetched the ordinary way when it plays.</summary>
    public static async Task WarmAsync(ResolvedStream stream, Song? song, AudioStore store, HttpClient http,
        CancellationToken cancellation)
    {
        // One that is playing or downloading is already being fetched, maybe in another format.
        if (stream.Url.IsFile || stream.ContentLength is not > 0 || store.IsInUse(stream.VideoId)) return;
        store.Prepare(stream, song);
        var from = store.ContiguousLength(stream.VideoId, 0);
        var to = Math.Min(Head, stream.ContentLength.Value);
        if (from >= to) return;

        store.BeginUse(stream.VideoId);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, stream.Url);
            request.Headers.TryAddWithoutValidation("Range", $"bytes={from}-{to - 1}");
            request.Headers.TryAddWithoutValidation("User-Agent", stream.UserAgent);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent) return;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
            if (bytes.Length <= to - from) store.Write(bytes, from, stream.VideoId);
        }
        finally
        {
            store.EndUse(stream.VideoId);
        }
    }
}
