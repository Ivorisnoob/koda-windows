using Koda.Core.InnerTube;
using Koda.Core.Video;
using Koda.Core.Video.Streaming;

namespace Koda.Core.Tests;

public class VideoStreamTests
{
    private const string Tail = "\"contentLength\": \"900000\", \"indexRange\": {\"start\": \"220\", \"end\": \"874\"}";

    private static string Picture(int itag, string codec, int width, int height, int fps, int bitrate) =>
        $"{{\"itag\": {itag}, \"mimeType\": \"video/x; codecs=\\\"{codec}\\\"\", \"width\": {width}, \"height\": {height}, \"fps\": {fps}, \"bitrate\": {bitrate}, \"url\": \"https://host/{itag}\", {Tail}}}";

    private static string Sound(int itag, int bitrate, string more = "") =>
        $"{{\"itag\": {itag}, \"mimeType\": \"audio/mp4; codecs=\\\"mp4a.40.2\\\"\", \"bitrate\": {bitrate}, \"url\": \"https://host/{itag}\", {more}{Tail}}}";

    private static VideoStream? Read(params string[] formats) => VideoStream.From(
        Json.Parse($"{{\"streamingData\": {{\"adaptiveFormats\": [{string.Join(',', formats)}]}}}}"), "v", "agent", null);

    [Fact]
    public void OffersOneSizePerHeightInOneCodec()
    {
        var stream = Read(
            Picture(136, "avc1.4D401F", 1280, 720, 30, 1_000_000), Picture(137, "avc1.640028", 1920, 1080, 30, 4_300_000),
            Picture(247, "vp9", 1280, 720, 30, 900_000), Picture(248, "vp9", 1920, 1080, 30, 1_500_000),
            Picture(303, "vp9", 1920, 1080, 60, 3_000_000), Picture(315, "vp9", 3840, 2160, 60, 26_000_000),
            Picture(335, "vp9.2", 1920, 1080, 60, 9_000_000), Sound(140, 130_000))!;

        Assert.Equal([315, 303, 247], stream.Ladder(vp9: true).Select(f => f.Itag));
        Assert.Equal([137, 136], stream.Ladder(vp9: false).Select(f => f.Itag));
        Assert.Equal(140, stream.Sound.Itag);
    }

    [Fact]
    public void PlaysH264WhileANewUploadHasNoTallerVp9()
    {
        var stream = Read(Picture(137, "avc1.640028", 1920, 1080, 30, 4_300_000), Picture(244, "vp9", 854, 480, 30, 500_000), Sound(140, 130_000))!;
        Assert.Equal([137], stream.Ladder(vp9: true).Select(f => f.Itag));
    }

    [Fact]
    public void KeepsTheDefaultSoundtrackOfADubbedVideo()
    {
        var stream = Read(Picture(136, "avc1.4D401F", 1280, 720, 30, 1_000_000),
            Sound(140, 140_000, "\"audioTrack\": {\"audioIsDefault\": false}, "), Sound(139, 130_000, "\"audioTrack\": {\"audioIsDefault\": true}, "))!;
        Assert.Equal(139, stream.Sound.Itag);
    }

    [Fact]
    public void RefusesAnAnswerWithoutPictureOrSound()
    {
        Assert.Null(Read(Picture(136, "avc1.4D401F", 1280, 720, 30, 1_000_000)));
        Assert.Null(Read(Sound(140, 130_000)));
        Assert.Null(Read());
    }

    [Fact]
    public void ReadsAPortraitVideosShortSideAsItsQuality() =>
        Assert.Equal(1080, Read(Picture(137, "avc1.640028", 1080, 1920, 30, 4_300_000), Sound(140, 130_000))!.Ladder(false)[0].Lines);

    [Fact]
    public void LabelsShowFrameRateAndSize()
    {
        Assert.Equal("2160p60 (4K)", new VideoQuality(2160, 60, 1).Label);
        Assert.Equal("1080p (HD)", new VideoQuality(1080, 30, 1).Label);
        Assert.Equal("480p", new VideoQuality(480, 30, 1).Label);
    }

    [Fact]
    public void AnExpiringStreamIsNotFresh()
    {
        var now = DateTimeOffset.UtcNow;
        var stream = Read(Picture(137, "avc1.640028", 1920, 1080, 30, 1), Sound(140, 1))! with { ExpiresAt = now.AddMinutes(5) };
        Assert.False(stream.IsFresh(now));
        Assert.True((stream with { ExpiresAt = now.AddHours(1) }).IsFresh(now));
    }
}
