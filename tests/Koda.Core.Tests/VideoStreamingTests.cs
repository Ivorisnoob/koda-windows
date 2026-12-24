using System.Net;
using Koda.Core.Playback;
using Koda.Core.Storage;
using Koda.Core.Video.Streaming;

namespace Koda.Core.Tests;

/// <summary>A small WebM made here, served by ranges over a connection that misbehaves on request.</summary>
public class VideoStreamingTests : IDisposable
{
    private const int Segments = 4, FramesEach = 5, FrameBytes = 3000;
    private readonly string _dir = Path.Combine(Fixtures.Scratch, $"stream-{Guid.NewGuid():N}");
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(20));

    public void Dispose()
    {
        _limit.Dispose();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task EveryFrameArrivesInOrderThroughDropsAndAnExpiredLink()
    {
        var (file, format) = Film(247, 720, 1_000_000);
        var line = new Line(file) { DropEvery = 7000, Refuses = "https://host/old" };
        var renewed = 0;
        var fetcher = Fetcher(line, () => { renewed++; return [format with { Url = "https://host/new" }]; });
        using var store = new SegmentStore(_dir);
        var old = format with { Url = "https://host/old" };
        using var loader = await TrackLoader.OpenAsync(fetcher, store, [old], old, old, true, 0, _limit.Token);

        var times = new List<long>();
        for (var i = 0; i < Segments; i++)
        {
            var (rendition, data) = await loader.OpenAsync(i, _limit.Token);
            var reader = new SegmentReader(rendition, i, data);
            for (var n = 0; await reader.NextAsync(_limit.Token) is { } frame; n++)
            {
                Assert.Equal(n == 0, frame.IsKey);
                Assert.Equal(FrameBytes, frame.Count);
                Assert.All(frame.Bytes.AsSpan(frame.Offset, frame.Count).ToArray(), b => Assert.Equal((byte)(i * FramesEach + n + 1), b));
                times.Add(frame.Shown / TimeSpan.TicksPerMillisecond);
            }
        }

        Assert.Equal(Enumerable.Range(0, Segments * FramesEach).Select(n => n * 200L), times);
        Assert.Equal(1, renewed);
    }

    [Fact]
    public async Task ASizeChosenMidPlayTakesOverAtASegmentsStart()
    {
        var (_, big) = Film(248, 1080, 2_000_000);
        var (file, small) = Film(247, 720, 1_000_000);
        using var store = new SegmentStore(_dir);
        using var loader = await TrackLoader.OpenAsync(Fetcher(new Line(file)), store, [big, small], big, big, true, 0, _limit.Token);
        Assert.Equal(1080, (await loader.OpenAsync(0, _limit.Token)).Rendition.Format.Lines);

        loader.Use(small, pinned: true, keepNext: false);
        while (loader.Target.Format.Lines != 720) await Task.Delay(10, _limit.Token);
        Assert.Equal(720, (await loader.OpenAsync(1, _limit.Token)).Rendition.Format.Lines);
    }

    [Fact]
    public void FindsTheSegmentPlayingAtATime()
    {
        var (file, format) = Film(247, 720, 1_000_000);
        var rendition = Rendition.Parse(format, file[..(int)(format.IndexEnd + 1)]);
        Assert.Equal(Segments, rendition.Segments.Length);
        Assert.Equal(TimeSpan.FromSeconds(Segments).Ticks, rendition.Duration);
        Assert.Equal([0, 0, 1, 3, 3], new[] { -1, 0.99, 1, 3.5, 99 }.Select(s => rendition.SegmentAt(TimeSpan.FromSeconds(s).Ticks)));
        Assert.Equal(file.Length, rendition.Segments[^1].Offset + rendition.Segments[^1].Length);
    }

    [Fact]
    public async Task AFileRefusedWithFreshLinksTooIsAnError()
    {
        var (file, format) = Film(247, 720, 1_000_000);
        var tries = 0;
        var fetcher = Fetcher(new Line(file) { Refuses = "https://host/" }, () => [format with { Url = $"https://host/{++tries}" }]);
        await Assert.ThrowsAsync<MediaRefusedException>(() => fetcher.ReadAsync(format, 0, 100, _limit.Token));
        Assert.Equal(2, tries);
    }

    [Fact]
    public void AutoFollowsTheConnectionButNotEveryDip()
    {
        MediaFormat Size(int lines, int bandwidth) => new(lines, "vp9", "", lines * 16 / 9, lines, 30, bandwidth, 1, 0, 0);
        MediaFormat[] ladder = [Size(1080, 4_000_000), Size(720, 2_000_000), Size(360, 500_000)];

        Assert.Equal(720, ConnectionSpeed.Choose(ladder, ladder[1], 0, 0).Lines);           // nothing measured yet
        Assert.Equal(360, ConnectionSpeed.Choose(ladder, ladder[0], 1_000_000, 5).Lines);   // too slow
        Assert.Equal(1080, ConnectionSpeed.Choose(ladder, ladder[0], 1_000_000, 40).Lines); // plenty in hand
        Assert.Equal(720, ConnectionSpeed.Choose(ladder, ladder[1], 50_000_000, 3).Lines);  // not yet
        Assert.Equal(1080, ConnectionSpeed.Choose(ladder, ladder[1], 50_000_000, 12).Lines);
        Assert.Equal(360, ConnectionSpeed.Choose(ladder, ladder[0], 1000, 0).Lines);        // the least there is
    }

    [Fact]
    public async Task ASongCarriesOnWhenItsConnectionDrops()
    {
        var bytes = Enumerable.Range(0, 60_000).Select(i => (byte)(i % 251)).ToArray();
        var line = new Line(bytes) { DropEvery = 25_000 };
        var store = new AudioStore(_dir);
        using var loader = CachingLoader.Create(Song(bytes.Length), null, store, line)!;
        var got = new byte[bytes.Length];
        Assert.Equal(bytes.Length, await loader.ReadAsync(0, got, _limit.Token));
        Assert.Equal(bytes, got);
    }

    [Fact]
    public async Task AWarmedSongHasItsStartAndIsNotFetchedTwice()
    {
        var line = new Line(new byte[SongWarmer.Head * 2]);
        using var http = new HttpClient(line);
        var store = new AudioStore(_dir);
        var song = Song(SongWarmer.Head * 2);
        Assert.False(SongWarmer.IsWarm(store, "v"));
        await SongWarmer.WarmAsync(song, null, store, http, _limit.Token);
        await SongWarmer.WarmAsync(song, null, store, http, _limit.Token);
        Assert.True(SongWarmer.IsWarm(store, "v"));
        Assert.Equal(SongWarmer.Head, store.ContiguousLength("v", 0));
        Assert.Equal(1, line.Requests);

        store.BeginUse("w"); // playing or downloading: left alone
        await SongWarmer.WarmAsync(song with { VideoId = "w" }, null, store, http, _limit.Token);
        Assert.Equal(1, line.Requests);
    }

    private static ResolvedStream Song(long length) => new("v", new Uri("https://host/song"), "ua", 140, length, 200, null, null);

    private static MediaFetcher Fetcher(Line line, Func<IReadOnlyList<MediaFormat>>? renew = null) =>
        new(new HttpClient(line), "agent", new ConnectionSpeed(), _ => Task.FromResult(renew?.Invoke() ?? []));

    /// <summary>One-second segments of five frames, each frame filled with its own number.</summary>
    private static (byte[] File, MediaFormat Format) Film(int itag, int lines, int bandwidth)
    {
        var clusters = Enumerable.Range(0, Segments).Select(s => Element([0x1F, 0x43, 0xB6, 0x75], [
            .. Element([0xE7], Number(s * 1000)),
            .. Enumerable.Range(0, FramesEach).SelectMany(f => Element([0xA3], [
                0x81, (byte)(f * 200 >> 8), (byte)(f * 200), (byte)(f == 0 ? 0x80 : 0),
                .. Enumerable.Repeat((byte)(s * FramesEach + f + 1), FrameBytes)])),
        ])).ToArray();
        var info = Element([0x15, 0x49, 0xA9, 0x66], [
            .. Element([0x2A, 0xD7, 0xB1], Number(1_000_000)),
            .. Element([0x44, 0x89], [.. BitConverter.GetBytes(Segments * 1000d).Reverse()])]);

        byte[] Cues(int first) => Element([0x1C, 0x53, 0xBB, 0x6B], [.. Enumerable.Range(0, Segments).SelectMany(s => Element([0xBB], [
            .. Element([0xB3], Number(s * 1000)),
            .. Element([0xB7], Element([0xF1], Number(first + clusters.Take(s).Sum(c => c.Length))))]))]);
        var cues = Cues(info.Length + Cues(0).Length);

        var header = Element([0x1A, 0x45, 0xDF, 0xA3], []);
        var file = (byte[])[.. header, .. Element([0x18, 0x53, 0x80, 0x67], [.. info, .. cues, .. clusters.SelectMany(c => c)])];
        var end = file.Length - clusters.Sum(c => c.Length) - 1;
        return (file, new MediaFormat(itag, "vp9", $"https://host/{itag}", lines * 16 / 9, lines, 5, bandwidth, file.Length, end - cues.Length + 1, end));
    }

    private static byte[] Number(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Element(byte[] id, byte[] body) =>
        [.. id, 0x08, 0, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];

    private sealed class Line(byte[] file) : HttpMessageHandler
    {
        /// <summary>Each answer breaks off after this many bytes.</summary>
        public int DropEvery { get; init; } = int.MaxValue;
        /// <summary>Links starting so get a 403.</summary>
        public string? Refuses { get; init; }
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Requests);
            if (Refuses is not null && request.RequestUri!.ToString().StartsWith(Refuses, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var range = request.Headers.Range!.Ranges.Single();
            var (from, to) = ((int)range.From!.Value, (int)range.To!.Value);
            var content = new StreamContent(new Dropping(file[from..(to + 1)], DropEvery));
            content.Headers.ContentRange = new(from, to, file.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        }
    }

    private sealed class Dropping(byte[] bytes, int after) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (Position >= after) throw new IOException("the connection dropped");
            return base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, after - Position)], cancellation);
        }
    }
}
