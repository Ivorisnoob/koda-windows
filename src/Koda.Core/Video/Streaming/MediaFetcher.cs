using System.Net;

namespace Koda.Core.Video.Streaming;

/// <summary>googlevideo refused the file and a fresh link didn't help.</summary>
public sealed class MediaRefusedException(string message) : IOException(message);

/// <summary>
/// Reads parts of a video's files. Three rules, the first two learnt on Android:
/// <list type="bullet">
/// <item>Every request names its end. googlevideo paces an open-ended one to about the video's
/// own bitrate [measured December 2026: 6 Mbit/s against 63 on the same 7.2 Mbit/s 1080p60
/// file], which can never build a buffer.</item>
/// <item>The User-Agent is the client's the link was issued to, or the answer is 403.</item>
/// <item>Trouble is repaired here, under the player: a dropped connection carries on from the byte
/// it reached for as long as it takes, and a link that expired is swapped for a fresh one to the
/// same file. Only a file refused twice over is an error.</item>
/// </list>
/// </summary>
public sealed class MediaFetcher
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(8);
    private readonly HttpClient _http;
    private readonly string _userAgent;
    private readonly Func<CancellationToken, Task<IReadOnlyList<MediaFormat>>> _renew;
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private readonly Dictionary<int, MediaFormat> _fresh = [];

    /// <summary>One pool of connections for every video, so the next one starts on a warm one.</summary>
    public static HttpClient Shared { get; } = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public ConnectionSpeed Speed { get; }

    /// <param name="renew">Resolves the video again and answers its formats, with new links.</param>
    public MediaFetcher(HttpClient http, string userAgent, ConnectionSpeed speed,
        Func<CancellationToken, Task<IReadOnlyList<MediaFormat>>> renew)
    {
        _http = http;
        _userAgent = userAgent;
        Speed = speed;
        _renew = renew;
    }

    public async Task<byte[]> ReadAsync(MediaFormat format, long from, int count, CancellationToken cancellation)
    {
        var bytes = new byte[count];
        var got = 0;
        await ReadAsync(format, from, from + count, () => bytes.AsMemory(got), n => got += n, cancellation).ConfigureAwait(false);
        return bytes;
    }

    /// <summary>Reads [from, to) into the memory <paramref name="next"/> offers, telling
    /// <paramref name="arrived"/> as bytes land.</summary>
    public async Task ReadAsync(MediaFormat format, long from, long to, Func<Memory<byte>> next, Action<int> arrived,
        CancellationToken cancellation)
    {
        var at = from;
        var failures = 0;
        var renewals = 0;
        while (at < to)
        {
            cancellation.ThrowIfCancellationRequested();
            var url = UrlOf(format);
            var before = at;
            long first = 0;
            var clock = new System.Diagnostics.Stopwatch();
            try
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                idle.CancelAfter(Silence);
                using var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = _http.DefaultRequestVersion };
                request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                request.Headers.TryAddWithoutValidation("Range", $"bytes={at}-{to - 1}");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    if (++renewals > 2) throw new MediaRefusedException($"googlevideo refused the file ({(int)response.StatusCode})");
                    await RenewAsync(format, url, cancellation).ConfigureAwait(false);
                    continue;
                }

                // A 200 is the whole file from its start: never bytes for this place.
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != at)
                    throw new HttpRequestException($"unexpected answer {(int)response.StatusCode}");

                await using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                while (at < to)
                {
                    // Checked by hand: a read answered from the socket's buffer never looks.
                    cancellation.ThrowIfCancellationRequested();
                    var memory = next();
                    if (memory.Length > to - at) memory = memory[..(int)(to - at)];
                    var n = await body.ReadAsync(memory, idle.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    idle.CancelAfter(Silence);
                    at += n;
                    if (!clock.IsRunning)
                    {
                        // The wait for an answer is the server's, not the line's.
                        first = n;
                        clock.Start();
                    }

                    arrived(n);
                }

                if (at < to && at == before) throw new HttpRequestException("an empty answer");
                failures = 0;
            }
            catch (MediaRefusedException)
            {
                throw;
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && IsPassing(error))
            {
                failures = at > before ? 1 : failures + 1;
                // Straight back the first time, then up to a second between tries.
                await Task.Delay(failures == 1 ? 50 : Math.Min(1000, 125 << Math.Min(failures, 3)), cancellation).ConfigureAwait(false);
            }
            finally
            {
                // The sound shares the line with the picture, so its own rate says little.
                if (format.Height > 0) Speed.Add(at - before - first, clock.Elapsed);
            }
        }
    }

    private static bool IsPassing(Exception error) =>
        error is HttpRequestException or IOException or OperationCanceledException
        || error is MusicException { Kind: MusicException.Reason.Network or MusicException.Reason.BadResponse };

    private string UrlOf(MediaFormat format)
    {
        lock (_fresh) return _fresh.TryGetValue(format.Itag, out var newer) && newer.IsSameFile(format) ? newer.Url : format.Url;
    }

    /// <summary>One renewal serves the picture and the sound: whoever comes second finds the link
    /// already changed.</summary>
    private async Task RenewAsync(MediaFormat format, string refused, CancellationToken cancellation)
    {
        await _renewing.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (UrlOf(format) != refused) return;
            var formats = await _renew(cancellation).ConfigureAwait(false);
            lock (_fresh)
            {
                foreach (var fresh in formats) _fresh[fresh.Itag] = fresh;
            }

            if (UrlOf(format) == refused) throw new MediaRefusedException("the file changed on YouTube");
        }
        finally
        {
            _renewing.Release();
        }
    }
}
