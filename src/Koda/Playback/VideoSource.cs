using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Koda.Core.Video;
using Koda.Core.Video.Streaming;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace Koda.Playback;

/// <summary>
/// A video's picture and sound as one Windows media source: one player, so Windows keeps the two
/// together, waits for both and seeks both. The frames come out of <see cref="TrackLoader"/>'s
/// segments one at a time; Media Foundation sees no link, no container and no change of quality,
/// only the next frame.
/// </summary>
internal sealed class VideoSource : IDisposable
{
    private readonly TrackLoader _pictures;
    private readonly TrackLoader _sounds;
    private readonly Feed _picture;
    private readonly Feed _sound;
    private readonly long _start;
    private long _soundDelay;
    private bool _started;
    private volatile bool _closed;

    public MediaStreamSource Stream { get; }

    /// <summary>What ended the source, for the message; null while it is well.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>The picture moved to another size.</summary>
    public event Action? QualityChanged;

    /// <summary>The chosen size can only play from a source opened on it.</summary>
    public event Action<MediaFormat>? NeedsReopening;

    /// <param name="ladder">One codec's sizes, tallest first.</param>
    /// <param name="first">The size to begin with.</param>
    /// <param name="top">The tallest size to play.</param>
    /// <param name="pinned">Only ever <paramref name="top"/>; otherwise smaller when the connection asks for it.</param>
    public static async Task<VideoSource> OpenAsync(MediaFetcher fetcher, SegmentStore store, IReadOnlyList<MediaFormat> ladder,
        MediaFormat first, MediaFormat top, bool pinned, MediaFormat sound, TimeSpan start, CancellationToken cancellation)
    {
        var pictures = TrackLoader.OpenAsync(fetcher, store, ladder, first, top, pinned, start.Ticks, cancellation);
        var sounds = TrackLoader.OpenAsync(fetcher, store, [sound], sound, sound, true, start.Ticks, cancellation);
        try
        {
            await Task.WhenAll(pictures, sounds).ConfigureAwait(false);
            return new VideoSource(await pictures.ConfigureAwait(false), await sounds.ConfigureAwait(false), start.Ticks);
        }
        catch (Exception)
        {
            // The half that did open would go on downloading.
            foreach (var half in new[] { pictures, sounds })
                _ = half.ContinueWith(t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
            throw;
        }
    }

    private VideoSource(TrackLoader pictures, TrackLoader sounds, long start)
    {
        _pictures = pictures;
        _sounds = sounds;
        _start = start;
        _picture = new Feed(pictures, start, wholeSegments: true);
        _sound = new Feed(sounds, start, wholeSegments: false);
        _picture.Moved += () => QualityChanged?.Invoke();
        _pictures.NeedsReopening += format => NeedsReopening?.Invoke(format);

        var format = pictures.Target.Format;
        var video = format.IsVp9 ? VideoEncodingProperties.CreateVp9() : VideoEncodingProperties.CreateH264();
        video.Width = (uint)format.Width;
        video.Height = (uint)format.Height;
        video.Bitrate = (uint)format.Bandwidth;
        if (format.Fps > 0)
        {
            video.FrameRate.Numerator = (uint)format.Fps;
            video.FrameRate.Denominator = 1;
        }

        var track = sounds.Target;
        var audio = AudioEncodingProperties.CreateAacAdts((uint)track.SampleRate, (uint)track.Channels, (uint)track.Format.Bandwidth);
        Stream = new MediaStreamSource(new VideoStreamDescriptor(video), new AudioStreamDescriptor(audio))
        {
            CanSeek = true,
            Duration = TimeSpan.FromTicks(Math.Max(pictures.Target.Duration, track.Duration)),

            // Not zero: with no buffer of its own Windows never says it ran dry, and its clock
            // runs on over a frozen picture [measured December 2026].
            BufferTime = TimeSpan.FromSeconds(0.5),
        };
        Stream.Starting += OnStarting;
        Stream.SampleRequested += OnSampleRequested;
        Stream.Closed += (_, _) => Dispose();
    }

    /// <summary>The size of the frames going to the player.</summary>
    public MediaFormat Quality => _picture.Rendition?.Format ?? _pictures.Target.Format;

    public double SecondsAhead => _pictures.SecondsAhead;

    /// <summary>Smooth motion shows each picture a frame late; the sound waits as long.</summary>
    public TimeSpan SoundDelay
    {
        set => Interlocked.Exchange(ref _soundDelay, value.Ticks);
    }

    /// <summary>Whether the player has been left waiting for a frame. Windows itself goes on
    /// saying it plays.</summary>
    public bool IsWaiting => _picture.IsWaiting || _sound.IsWaiting;

    /// <summary>Another size from the next segment on.</summary>
    public void Use(MediaFormat top, bool pinned) => _pictures.Use(top, pinned, keepNext: _picture.TimeLeftInSegment < TimeSpan.FromSeconds(1.5).Ticks);

    /// <summary>The keyframe nearest a place: a seek there shows its picture at once, where any
    /// other place has to be decoded up to.</summary>
    public double NearestKeyframe(double seconds)
    {
        var track = _pictures.Target;
        var ticks = TimeSpan.FromSeconds(seconds).Ticks;
        var segment = track.Segments[track.SegmentAt(ticks)];
        var isLast = segment.End >= track.Duration;
        var nearest = !isLast && segment.End - ticks < ticks - segment.Start ? segment.End : segment.Start;
        return TimeSpan.FromTicks(nearest).TotalSeconds;
    }

    private void OnStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
    {
        // No position: a resume, from where the feeds are. The very first start is asked for at
        // zero or nowhere, and begins where the video was left instead.
        var asked = args.Request.StartPosition?.Ticks;
        if (!_started)
        {
            _started = true;
            if (asked is null or 0)
            {
                args.Request.SetActualStartPosition(TimeSpan.FromTicks(_start));
                return; // the feeds were made there
            }
        }

        if (asked is not { } place) return;

        // Said back every time, though it is the place asked for: without it Windows' clock can
        // count up from zero, or not start again at all, after a seek [measured December 2026].
        args.Request.SetActualStartPosition(TimeSpan.FromTicks(place));
        _picture.Seek(place);
        _sound.Seek(place);
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var request = args.Request;
        var isPicture = request.StreamDescriptor is VideoStreamDescriptor;
        _ = AnswerAsync(request, request.GetDeferral(), isPicture ? _picture : _sound, isPicture);
    }

    private async Task AnswerAsync(MediaStreamSourceSampleRequest request, MediaStreamSourceSampleRequestDeferral deferral,
        Feed feed, bool isPicture)
    {
        try
        {
            if (await feed.NextAsync().ConfigureAwait(false) is { } frame)
            {
                var delay = isPicture ? 0 : Interlocked.Read(ref _soundDelay);
                var sample = MediaStreamSample.CreateFromBuffer(frame.Bytes.AsBuffer(frame.Offset, frame.Count),
                    TimeSpan.FromTicks(Math.Max(0, frame.Shown) + delay));
                sample.DecodeTimestamp = TimeSpan.FromTicks(frame.Decoded + delay);
                sample.Duration = TimeSpan.FromTicks(frame.Duration);
                sample.KeyFrame = frame.IsKey;
                request.Sample = sample;
            }

            // No sample is the end of the track.
        }
        catch (Exception error)
        {
            if (_closed) return;
            Failure ??= error;
            Stream.NotifyError(MediaStreamSourceErrorStatus.ConnectionToServerLost);
        }
        finally
        {
            deferral.Complete();
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _picture.Close();
        _sound.Close();
        _pictures.Dispose();
        _sounds.Dispose();
    }

    /// <summary>One track's frames in order, from wherever the last seek put it.</summary>
    private sealed class Feed(TrackLoader loader, long start, bool wholeSegments)
    {
        private sealed class Place(int index, long from)
        {
            public int Index = index;
            public readonly long From = from;
            public SegmentReader? Reader;
            public long Reached = from;
            public readonly CancellationTokenSource Left = new();
        }

        private readonly SemaphoreSlim _turn = new(1, 1);
        private volatile Place _place = new(loader.Target.SegmentAt(start), start);
        private long _askedAt;

        public bool IsWaiting => Interlocked.Read(ref _askedAt) is var at and > 0 && Environment.TickCount64 - at > 200;

        public Rendition? Rendition { get; private set; }

        public event Action? Moved;

        public long TimeLeftInSegment
        {
            get
            {
                var place = _place;
                return loader.Target.Segments[Math.Min(place.Index, loader.Target.Segments.Length - 1)].End - place.Reached;
            }
        }

        public void Seek(long ticks)
        {
            var was = _place;
            _place = new Place(loader.Target.SegmentAt(ticks), ticks);
            was.Left.Cancel();
        }

        public void Close() => _place.Left.Cancel();

        public async Task<MediaFrame?> NextAsync()
        {
            await _turn.WaitAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _askedAt, Environment.TickCount64);
            try
            {
                while (true)
                {
                    var place = _place;
                    MediaFrame? frame;
                    try
                    {
                        frame = await ReadAsync(place).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (place != _place)
                    {
                        continue; // a seek meanwhile: from the new place
                    }

                    if (place == _place) return frame;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _askedAt, 0);
                _turn.Release();
            }
        }

        private async Task<MediaFrame?> ReadAsync(Place place)
        {
            while (place.Index < loader.Target.Segments.Length)
            {
                if (place.Reader is null)
                {
                    var (rendition, data) = await loader.OpenAsync(place.Index, place.Left.Token).ConfigureAwait(false);
                    var reader = new SegmentReader(rendition, place.Index, data);
                    try
                    {
                        await reader.PrepareAsync(place.Left.Token).ConfigureAwait(false);
                    }
                    catch (SegmentReplacedException)
                    {
                        continue;
                    }

                    if (!loader.Begin(place.Index, data)) continue;
                    place.Reader = reader;
                    if (rendition != Rendition)
                    {
                        Rendition = rendition;
                        Moved?.Invoke();
                    }
                }

                if (await place.Reader.NextAsync(place.Left.Token).ConfigureAwait(false) is not { } frame)
                {
                    place.Reader = null;
                    place.Index++;
                    continue;
                }

                // A picture is built on the ones before it, so those go to the decoder too and
                // Windows drops them unseen; sound starts right at the place.
                if (!wholeSegments && frame.Shown + frame.Duration <= place.From) continue;
                place.Reached = frame.Shown;
                return frame;
            }

            return null;
        }
    }
}
