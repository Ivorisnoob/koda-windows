using System.Globalization;
using Koda.Core.InnerTube;
using Koda.Core.Video.Streaming;

namespace Koda.Core.Video;

/// <summary>One rung of a video's quality ladder.</summary>
/// <param name="Height">The picture's lines: the shorter side, so a portrait video reads as its real quality.</param>
public sealed record VideoQuality(int Height, int Fps, int Bandwidth)
{
    /// <summary>As the Quality menu shows it: 1080p60, 2160p (4K).</summary>
    public string Label
    {
        get
        {
            var text = $"{Height}p{(Fps > 30 ? Fps.ToString(CultureInfo.InvariantCulture) : "")}";
            return Height switch
            {
                >= 4320 => text + " (8K)",
                >= 2160 => text + " (4K)",
                >= 1440 => text + " (QHD)",
                >= 720 => text + " (HD)",
                _ => text,
            };
        }
    }
}

/// <summary>
/// A recorded video's files: every picture Koda can play, and its soundtrack. YouTube keeps them
/// apart, so <c>Koda.Playback.VideoSource</c> reads both and hands Windows one stream, as
/// Android's merged source does. Media Foundation is never given a link or a container: it
/// refuses YouTube's HLS master, stalls on its WebM index, and fetches a plain link too slowly.
/// </summary>
/// <param name="Pictures">VP9 and H.264, in no particular order.</param>
public sealed record VideoStream(
    string VideoId,
    IReadOnlyList<MediaFormat> Pictures,
    MediaFormat Sound,
    string UserAgent,
    DateTimeOffset? ExpiresAt)
{
    public bool IsFresh(DateTimeOffset? now = null) =>
        ExpiresAt is not { } e || (now ?? DateTimeOffset.UtcNow).AddMinutes(10) < e;

    /// <summary>
    /// The sizes to offer, tallest first, one per height and all in one codec so play can move
    /// between them. VP9 where this PC decodes it: the better picture at every height and the
    /// only one above 1080p. H.264 where it doesn't, or where a new upload has no VP9 that tall yet.
    /// </summary>
    public IReadOnlyList<MediaFormat> Ladder(bool vp9)
    {
        var better = Rungs(true);
        var plain = Rungs(false);
        if (better.Length == 0 || plain.Length == 0) return better.Length == 0 ? plain : vp9 ? better : [];
        return vp9 && better[0].Lines >= plain[0].Lines ? better : plain;

        MediaFormat[] Rungs(bool isVp9) => Pictures
            .Where(f => f.IsVp9 == isVp9)
            .GroupBy(f => f.Lines)
            .Select(g => g.OrderByDescending(f => f.Fps).ThenByDescending(f => f.Bandwidth).First())
            .OrderByDescending(f => f.Lines)
            .ToArray();
    }

    /// <summary>From a <c>/player</c> answer; null when it has no picture or no AAC sound to read.</summary>
    public static VideoStream? From(Json root, string videoId, string userAgent, DateTimeOffset? expiresAt)
    {
        var formats = root["streamingData"]["adaptiveFormats"].Array;

        // 8-bit VP9 only: the 10-bit HDR ones (vp9.2) come out washed out on an SDR screen.
        var pictures = formats.Select(MediaFormat.From).OfType<MediaFormat>()
            .Where(f => f.Lines > 0 && (f.IsVp9 || f.Codec.StartsWith("avc1", StringComparison.Ordinal)))
            .ToArray();

        // A dubbed video carries several soundtracks; the default one, at its best bitrate.
        var sounds = formats.Select(f => (Json: f, Format: MediaFormat.From(f)!))
            .Where(s => s.Format is not null && s.Format.Codec.StartsWith("mp4a", StringComparison.Ordinal)).ToArray();
        var original = sounds.Where(s => s.Json["audioTrack"]["audioIsDefault"].Bool == true).ToArray();
        var untagged = sounds.Where(s => !s.Json["audioTrack"].Exists).ToArray();
        var pool = original.Length > 0 ? original : untagged.Length > 0 ? untagged : sounds;
        return pictures.Length == 0 || pool.Length == 0
            ? null
            : new VideoStream(videoId, pictures, pool.MaxBy(s => s.Format.Bandwidth).Format, userAgent, expiresAt);
    }
}
