using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Core.Video;
using Koda.Core.Video.Streaming;
using Koda.Helpers;
using Koda.Interop;
using Koda.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Networking.Connectivity;
using MediaPlayerElement = Koda.Controls.VideoSurface;

namespace Koda.Playback;

/// <summary>
/// The one video player: what's on, its stream on Windows' MediaPlayer, the state its
/// controls draw (time, playing, buffering), its settings (quality, speed, captions), full
/// screen and theater, and keeping it out of the music's way: starting a video pauses the
/// songs, and a song starting pauses the video. It outlives the watch page: leaving the page
/// keeps the video going in the bar, remembers where each video got to, and at the end moves
/// on to Up Next.
///
/// The bytes are Koda's own business (<see cref="VideoSource"/>, over Koda.Core's
/// Video\Streaming): one player takes picture and sound together, a change of quality happens
/// inside the playing source, and expired links and dropped connections are mended under it.
/// What reaches this class is only what can't be mended there.
/// </summary>
public sealed partial class VideoPlaybackService
{
    public static VideoPlaybackService Instance { get; } = new();

    private readonly MediaPlayer _player = new() { AutoPlay = false };
    private readonly SmoothMotionPlayback _smooth;
    private double _smoothAudioDelay;
    private readonly ConnectionSpeed _speed = new();
    private DispatcherQueueTimer? _tick;
    private DispatcherQueueTimer? _sync;
    private DispatcherQueueTimer? _forget;
    private VideoSource? _source;
    private CancellationTokenSource _opening = new();

    /// <summary>What was downloaded of the last few videos, newest first, so going back to one
    /// starts at once. Let go five minutes after the last video closes.</summary>
    private readonly List<(string Id, SegmentStore Store)> _stores = [];

    /// <summary>The place a start or seek is going to, until the picture is there.</summary>
    private double? _waitingFor;
    private DateTimeOffset _waitingSince;
    private int _nudges;

    /// <summary>Since when the player has been waiting with nothing left to download: a slow line
    /// is waited out, a stuck player isn't.</summary>
    private DateTimeOffset _idleSince;
    private bool _wasBuffering;

    /// <summary>
    /// The place a seek went to while paused: Windows shows the keyframe before it and says that
    /// is where it is, so the scrubber goes by this until the video plays.
    /// </summary>
    private double? _soughtPaused;

    /// <summary>VP9 wouldn't decode on this video: it plays in H.264 from then on.</summary>
    private bool _vp9Failed;

    /// <summary>The size was picked for this video in its menu, so it stays whatever the
    /// connection does. The size from Settings is where a video starts, and gives way to a
    /// smaller one rather than stop.</summary>
    private bool _pinned;

    /// <summary>The connection was lost for good: the video goes on by itself when it is back.</summary>
    private bool _lostConnection;
    private DateTimeOffset _lastTrouble = DateTimeOffset.MinValue;
    private string? _preparedNext;

    private static readonly Lazy<Task<bool>> Vp9Decodes = new(async () =>
    {
        try
        {
            var decoders = await new CodecQuery().FindAllAsync(CodecKind.Video, CodecCategory.Decoder, CodecSubtypes.VideoFormatVP90);
            return decoders.Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    });

    /// <summary>Known once the codec query answers; false until then, so the menu never offers
    /// what can't play.</summary>
    private bool _vp9;
    private DispatcherQueueTimer? _autoplayTimer;
    private DispatcherQueue? _dispatch;
    private MediaPlayerElement? _element;
    private VideoStream? _stream;
    private int _generation;
    private double _pendingPosition;
    private double _openedAt;
    private double _duration;
    private double _lastSavedPosition = -1;
    private bool _shouldPlay;
    private bool _recovering;
    private int _recoverAttempts;
    private DateTimeOffset _bufferingSince = DateTimeOffset.MaxValue;
    private bool _musicPausedForVideo;
    private CaptionCue[] _cues = [];
    private VideoCaptionTrack[] _captionTracks = [];
    private VideoCaptionTrack? _captionTrack;
    private string _caption = "";
    private bool _loadingCaptions;
    private int _autoplaySeconds;
    private static readonly SponsorBlock Sponsors = new();
    private SkipSegment[] _segments = [];
    private double _lastTickPosition;

    private VideoPlaybackService()
    {
        _smooth = new SmoothMotionPlayback(_player, SetSmoothAudioDelay);
        _smooth.Changed += () => Changed?.Invoke();
        _player.CommandManager.IsEnabled = false;
        _player.AudioCategory = MediaPlayerAudioCategory.Movie;
        _player.Volume = Math.Clamp(App.Volume / 100, 0, 1);
        _player.MediaOpened += (_, _) => OnDispatch(OnOpened);
        _player.MediaEnded += (_, _) => OnDispatch(OnEnded);
        _player.MediaFailed += (_, args) => OnDispatch(() => OnFailed(args));
        _player.PlaybackSession.PlaybackStateChanged += (_, _) => OnDispatch(OnStateChanged);
        NetworkInformation.NetworkStatusChanged += _ => OnDispatch(OnNetworkChanged);
    }

    // MARK: State

    /// <summary>The video loaded, whether or not it is playing.</summary>
    public Video? Current { get; private set; }

    /// <summary>Everything under the player: details, channel, Up Next. Fetched with the video.</summary>
    public WatchPage? Watch { get; private set; }

    public bool HasVideo => Current is not null;

    public bool IsLoading { get; private set; }

    /// <summary>Playing, or meant to be and waiting for the picture: the button shows Pause.</summary>
    public bool IsPlaying => _shouldPlay && Error is null;

    /// <summary>Waiting for the picture long enough to say so; a quick seek never shows it.</summary>
    public bool IsBuffering => _wasBuffering && _shouldPlay && Error is null;

    /// <summary>A start or seek not there yet, or a player out of data while it should be playing.</summary>
    private bool IsWaiting => _shouldPlay && Error is null && HasVideo && !IsLoading
        && (_waitingFor is not null
            || _player.PlaybackSession.PlaybackState is MediaPlaybackState.Buffering or MediaPlaybackState.Opening);

    public string? Error { get; private set; }

    /// <summary>Where the picture is, or is going: while a start or seek loads, the place asked
    /// for, so the scrubber holds still and a second skip adds to the first.</summary>
    public double Position => _waitingFor ?? _soughtPaused ?? _player.PlaybackSession.Position.TotalSeconds;

    public double Duration => _duration > 0 ? _duration : _player.PlaybackSession.NaturalDuration.TotalSeconds;

    private IReadOnlyList<MediaFormat> Ladder => _stream?.Ladder(_vp9 && !_vp9Failed) ?? [];

    /// <summary>The Quality menu: VP9 where this PC decodes it, H.264 where it doesn't.</summary>
    public IReadOnlyList<VideoQuality> Qualities => [.. Ladder.Select(f => new VideoQuality(f.Lines, f.Fps, f.Bandwidth))];

    /// <summary>0 is Auto; otherwise the height chosen.</summary>
    public int Quality { get; private set; }

    public double Speed { get; private set; } = 1;

    public VideoCaptionTrack[] CaptionTracks => _captionTracks;

    public VideoCaptionTrack? CaptionTrack => _captionTrack;

    public bool CaptionsOn { get; private set; }

    public string CurrentCaption => CaptionsOn ? _caption : "";

    /// <summary>The seconds left before Up Next starts by itself; 0 when no countdown is running.</summary>
    public int AutoplaySeconds => _autoplaySeconds;

    /// <summary>What plays after this one: the listener's queue, else YouTube's pick.</summary>
    public Video? Next => _videoQueue.Count > 0 ? _videoQueue[0].Video : IsFollowing ? null : Watch?.Next;

    /// <summary>SponsorBlock's marks for this video, for the scrubber; empty when off or none.</summary>
    public IReadOnlyList<SkipSegment> SkipSegments => App.Settings.SkipsSponsors ? _segments : [];

    /// <summary>The chapter playing now; null for a video without chapters.</summary>
    public VideoChapter? Chapter => Watch?.ChapterAt(Position);

    /// <summary>The player itself, for a page's MediaPlayerElement and the mini window.</summary>
    public MediaPlayer Player => _player;

    public string SmoothMotionStatus => _smooth.Status;

    public void SetVideoStats(bool enabled)
    {
        App.Settings.Update(s => s.ShowsVideoStats = enabled);
        Changed?.Invoke();
    }

    public void SetSmoothMotionMaxFps(int fps)
    {
        App.Settings.Update(s => s.SmoothMotionMaxFps = fps);
        UpdateSmoothMotion();
        Changed?.Invoke();
    }

    internal VideoDiagnostics Diagnostics()
    {
        var session = _player.PlaybackSession;
        var format = _source?.Quality;
        return new(Current?.Id ?? "", session.NaturalVideoWidth, session.NaturalVideoHeight,
            format is null ? "" : format.IsVp9 ? "VP9 · SDR" : "H.264 · SDR",
            format?.Fps ?? 0, IsLoading ? "Opening" : IsBuffering ? "Buffering" : IsPlaying ? "Playing" : "Paused",
            Position, Duration, Speed, _source?.SecondsAhead ?? 0, _speed.BitsPerSecond, format?.Bandwidth ?? 0, _smooth.Diagnostics);
    }

    public void SetSmoothMotion(bool enabled)
    {
        App.Settings.Update(s => s.SmoothMotion = enabled);
        UpdateSmoothMotion();
        Changed?.Invoke();
    }

    private void UpdateSmoothMotion()
    {
        if (!HasVideo) { _smooth.Idle(App.Settings.SmoothMotion); return; }
        _smooth.Update(App.Settings.SmoothMotion,
            Current?.IsLive == true, IsPlaying, IsLoading || IsWaiting, Speed, _source?.Quality.Fps ?? 0, App.Settings.SmoothMotionMaxFps);
    }

    private void SetSmoothAudioDelay(double seconds)
    {
        _smoothAudioDelay = seconds;
        if (_source is { } source) source.SoundDelay = TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Raised for anything the controls draw: the video, loading, playing, quality,
    /// speed, captions, Up Next and the autoplay countdown.</summary>
    public event Action? Changed;

    /// <summary>Raised about twice a second while a video is loaded, for the scrubber.</summary>
    public event Action? Tick;

    /// <summary>The video went to another place.</summary>
    internal event Action? Sought;

    /// <summary>A video finished; the watch page shows its end screen.</summary>
    public event Action? Ended;

    public void Connect(DispatcherQueue dispatch)
    {
        _dispatch = dispatch;
        PlaybackService.Instance.PlayStateChanged += () =>
        {
            // A song starting takes the sound back; the video waits where it is.
            if (PlaybackService.Instance.IsPlaying && IsPlaying)
            {
                PauseCore();
                _shouldPlay = false;
                Changed?.Invoke();
            }
        };
        _ = KnowVp9Async();
    }

    private async Task KnowVp9Async()
    {
        _vp9 = await Vp9Decodes.Value;
        OnDispatch(() => Changed?.Invoke());
    }

    // MARK: Opening

    public async Task PlayAsync(Video video, double? startAt = null)
    {
        // The page of the video a room watches asks for nothing new.
        if (IsFollowing && Current?.Id == video.Id && !_byRoom)
        {
            if (startAt is { } place) Seek(place);
            return;
        }

        if (AsksToStart(video, startAt)) return;
        if (Current?.Id == video.Id && _player.Source is not null && Error is null)
        {
            if (startAt is { } position) Seek(position);
            _shouldPlay = true;
            PlayCore();
            Changed?.Invoke();
            return;
        }

        _endedInRoom = false;
        Current = video;
        if (_occurrence.Video != video.Id) _occurrence = (Guid.NewGuid(), video.Id);
        _videoQueue.RemoveAll(item => item.Video.Id == video.Id);
        _vp9Failed = false;
        _pinned = false;
        _lostConnection = false;
        _segments = [];
        _lastTickPosition = 0;
        _duration = 0;
        _preparedNext = null;
        _ = LoadSegmentsAsync(video);
        Watch = null;
        Error = null;
        _caption = "";
        _captionTrack = null;
        _captionTracks = [];
        _cues = [];
        StopTranslating();
        Translation = null;
        CaptionsOn = false;
        _recoverAttempts = 0;
        _lastSavedPosition = -1;
        Quality = App.Settings.VideoQuality;
        CancelAutoplay();
        _musicPausedForVideo |= PlaybackService.Instance.IsPlaying;
        PlaybackService.Instance.PauseForVideo();
        Changed?.Invoke();
        await OpenAsync(video, startAt ?? App.Library.ProgressOf(video.Id)?.ResumeAt ?? 0, Quality, record: true);
    }

    private async Task OpenAsync(Video video, double startAt, int quality, bool record, bool play = true)
    {
        var generation = ++_generation;
        _opening.Cancel();
        _opening = new CancellationTokenSource();
        var cancellation = _opening.Token;
        CloseSource();
        _forget?.Stop();
        VideoTrace.Write($"---- open {video.Id} start at {startAt:0.00} quality={quality} {Snapshot()}");
        IsLoading = true;
        Error = null;
        _pendingPosition = startAt;
        _waitingFor = startAt;
        _shouldPlay = play;
        Changed?.Invoke();
        try
        {
            _vp9 = await Vp9Decodes.Value;
            var stream = await EngineHost.Music.VideoStreamAsync(video.Id);
            if (generation != _generation) return;
            _stream = stream;
            var source = await CreateSourceAsync(stream, quality, startAt, cancellation);
            if (generation != _generation)
            {
                source.Dispose();
                return;
            }

            SetSource(source, startAt);
            if (record) App.Library.RecordWatch(video);

            // Up Next, details and comments: the watch page's own answer, fetched once here so
            // the page, the bar and autoplay all share it.
            _ = LoadWatchAsync(video, generation);
        }
        catch (Exception error)
        {
            if (generation != _generation) return;
            VideoTrace.Write($"open failed: {error.Message}");
            IsLoading = false;
            Fail(error);
        }
    }

    private async Task LoadSegmentsAsync(Video video)
    {
        if (!App.Settings.SkipsSponsors) return;
        var segments = await Sponsors.SegmentsAsync(video.Id);
        OnDispatch(() =>
        {
            if (Current?.Id != video.Id) return;
            _segments = segments;
            Changed?.Invoke();
        });
    }

    /// <summary>
    /// Playing into a marked segment skips to its end, with a note saying what was skipped. Only
    /// when play crosses its start: a listener who seeks into one, or back to it, means to watch.
    /// </summary>
    private void SkipSponsor(double position)
    {
        var last = _lastTickPosition;
        _lastTickPosition = position;
        // Everyone in a room sees the same: only its host's player skips.
        if (!App.Settings.SkipsSponsors || _segments.Length == 0 || !IsPlaying || IsFollowing) return;
        if (position < last || position - last > 2) return;
        var segment = _segments.FirstOrDefault(s => last <= s.Start + 0.05 && position >= s.Start && position < s.End - 0.5);
        if (segment is null) return;
        Seek(segment.End, precise: true);
        _lastTickPosition = segment.End;
        App.Shell?.Note($"Skipped {segment.Label}");
    }

    // MARK: Rating and subscribing

    /// <summary>Like, dislike or clear, on the account. Drawn at once; put back if YouTube says no.</summary>
    public async Task RateAsync(LikeStatus status)
    {
        if (Watch is not { } watch || Current is not { } video) return;
        if (!EngineHost.Account.IsSignedIn)
        {
            App.Shell?.Note("Sign in to YouTube in Settings to rate videos");
            return;
        }

        var before = watch.LikeStatus;
        Watch = watch with { LikeStatus = status };
        Changed?.Invoke();
        try
        {
            await EngineHost.Music.RateVideoAsync(video.Id, status);
        }
        catch (Exception)
        {
            if (Watch is { } now && Current?.Id == video.Id) Watch = now with { LikeStatus = before };
            Changed?.Invoke();
            App.Shell?.Note("YouTube didn't take that rating. Try again.");
        }
    }

    public async Task SetSubscribedAsync(bool subscribed)
    {
        if (Watch is not { } watch || Current is not { } video) return;
        var channel = watch.Video.Channel ?? video.Channel;
        if (channel?.Id is not { } channelId) return;

        // Signed out, the channel is followed on this PC: its uploads make the Subscriptions feed.
        if (!EngineHost.Account.IsSignedIn)
        {
            App.Library.SetSubscribed(channel.Avatar is null && video.Channel?.Avatar is { } avatar ? channel with { Avatar = avatar } : channel, subscribed);
            Watch = watch with { IsSubscribed = subscribed };
            Changed?.Invoke();
            return;
        }

        var before = watch.IsSubscribed;
        Watch = watch with { IsSubscribed = subscribed };
        Changed?.Invoke();
        try
        {
            await EngineHost.Music.SetSubscribedOnYouTubeAsync(channelId, subscribed);
        }
        catch (Exception)
        {
            if (Watch is { } now && Current?.Id == video.Id) Watch = now with { IsSubscribed = before };
            Changed?.Invoke();
            App.Shell?.Note(subscribed ? "Couldn't subscribe. Try again." : "Couldn't unsubscribe. Try again.");
        }
    }

    private async Task LoadWatchAsync(Video video, int generation)
    {
        try
        {
            var watch = await EngineHost.Music.WatchPageAsync(video.Id);
            if (generation != _generation || Current?.Id != video.Id) return;
            Watch = watch;
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // The video still plays; the page shows what it knows.
        }
    }

    /// <summary>The size to play for a chosen height: a video offering less plays its best below
    /// it. Auto goes as tall as the screen shows.</summary>
    private MediaFormat Top(IReadOnlyList<MediaFormat> ladder, int quality)
    {
        var lines = quality > 0 ? quality : Math.Max(1080, DisplayRefresh.LinesFor(_element));
        return ladder.FirstOrDefault(f => f.Lines <= lines) ?? ladder[^1];
    }

    private async Task<VideoSource> CreateSourceAsync(VideoStream stream, int quality, double startAt, CancellationToken cancellation)
    {
        var ladder = Ladder;
        if (ladder.Count == 0) throw MusicException.Unplayable("This PC can't decode this video.");
        var top = Top(ladder, quality);

        // Auto begins at a good picture rather than the best one, and either begins lower on a
        // line already known to be slow.
        var first = top;
        if (!_pinned)
        {
            if (quality == 0) first = Top(ladder, Math.Min(top.Lines, 1080));
            first = ConnectionSpeed.Choose([.. ladder.Where(f => f.Lines <= top.Lines)], first, _speed.BitsPerSecond, ahead: 0);
        }

        var fetcher = new MediaFetcher(MediaFetcher.Shared, stream.UserAgent, _speed, async renewing =>
        {
            await EngineHost.Music.VideoStreamFailedAsync(stream.VideoId, renewing);
            var fresh = await EngineHost.Music.VideoStreamAsync(stream.VideoId, renewing);
            return [.. fresh.Pictures, fresh.Sound];
        });
        var store = StoreFor(stream.VideoId);
        var length = store.HeadOf(top)?.Duration is { } ticks ? TimeSpan.FromTicks(ticks).TotalSeconds : 0;
        if (length > 0 && startAt > length - 1) startAt = 0;
        return await Task.Run(() => VideoSource.OpenAsync(fetcher, store, ladder, first, top, _pinned, stream.Sound,
            TimeSpan.FromSeconds(Math.Max(0, startAt)), cancellation), cancellation);
    }

    private void SetSource(VideoSource source, double startAt)
    {
        _smooth.NewSource();
        _source = source;
        source.SoundDelay = TimeSpan.FromSeconds(_smoothAudioDelay);
        source.QualityChanged += () => OnDispatch(() =>
        {
            if (_source != source) return;
            VideoTrace.Write($"quality {source.Quality.Lines}p{source.Quality.Fps}, {source.SecondsAhead:0} s ahead, {_speed.BitsPerSecond / 1e6:0.0} Mbps");
            Changed?.Invoke();
        });
        source.NeedsReopening += format => OnDispatch(() =>
        {
            if (_source == source && Current is { } video) _ = OpenAsync(video, Position, Quality, record: false);
        });
        _player.Source = MediaSource.CreateFromMediaStreamSource(source.Stream);
        WaitForPicture(_pendingPosition);
        _openedAt = startAt;
        if (_shouldPlay) _player.Play();
    }

    private void CloseSource()
    {
        _soughtPaused = null;
        _waitingFor = null;
        if (_source is not { } source) return;
        _source = null;
        _player.Pause();
        _player.Source = null;
        source.Dispose();
    }

    private SegmentStore StoreFor(string id)
    {
        var at = _stores.FindIndex(s => s.Id == id);
        var entry = at >= 0 ? _stores[at] : (id, new SegmentStore(System.IO.Path.Combine(App.DataDirectory, "video-cache")));
        if (at >= 0) _stores.RemoveAt(at);
        foreach (var (_, store) in _stores) store.LeaveMemory();
        _stores.Insert(0, entry);
        while (_stores.Count > 3)
        {
            _stores[^1].Store.Dispose();
            _stores.RemoveAt(_stores.Count - 1);
        }

        return entry.Item2;
    }

    // MARK: Player events

    private void OnOpened()
    {
        VideoTrace.Write($"opened pending={_pendingPosition:0.00} {Snapshot()}");
        if (_source is null) return;
        _duration = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        IsLoading = false;
        try
        {
            _player.PlaybackSession.PlaybackRate = Speed;
        }
        catch (Exception)
        {
            // A source that refuses a rate still plays at 1x.
        }

        KeepUp();

        // Opened paused, the player still reads zero: put it where the video is.
        // The same goes for a seek made while it was opening.
        if (!_shouldPlay || Math.Abs(_pendingPosition - _openedAt) > 0.5) Seek(_pendingPosition, precise: true);
        Changed?.Invoke();
    }

    private void PlayCore()
    {
        VideoTrace.Write($"play {Snapshot()}");
        if (_duration > 0 && Position >= _duration - 0.3) Seek(0);
        else
        {
            if (_soughtPaused is { } place)
            {
                _soughtPaused = null;
                WaitForPicture(place);
            }

            _player.Play();
        }
    }

    private void PauseCore()
    {
        VideoTrace.Write($"pause {Snapshot()}");
        if (!IsLoading) _soughtPaused = _waitingFor; // paused before a seek was there
        _player.Pause();
    }

    // MARK: Loading state

    /// <summary>One line of state for the trace.</summary>
    private string Snapshot() =>
        $"should={_shouldPlay} wait={_waitingFor?.ToString("0.00") ?? "-"} paused at={_soughtPaused?.ToString("0.00") ?? "-"} "
        + $"video={_player.PlaybackSession.PlaybackState}@{_player.PlaybackSession.Position.TotalSeconds:0.00} "
        + $"music={PlaybackService.Instance.IsPlaying}";

    /// <summary>A start or seek counts as waiting from the moment it is asked for until the
    /// picture is moving from that place, whatever the player reports meanwhile.</summary>
    private void WaitForPicture(double at)
    {
        VideoTrace.Write($"wait for picture at {at:0.00} {Snapshot()}");
        _waitingFor = at;
        _nudges = 0;
        _waitingSince = _idleSince = DateTimeOffset.UtcNow;
        Changed?.Invoke();
    }

    /// <summary>Four times a second: whether the picture has started moving, and whether the
    /// loading state changed, so the spinner comes and goes on time.</summary>
    private void CheckPicture()
    {
        if (!HasVideo) return;
        if (!IsWaiting || _source is not { IsWaiting: false }) _idleSince = DateTimeOffset.UtcNow;

        if (_waitingFor is { } at)
        {
            var session = _player.PlaybackSession;
            var position = session.Position.TotalSeconds;
            var moving = session.PlaybackState == MediaPlaybackState.Playing && position >= at + 0.05 && position < at + 30;
            if (moving || (!_shouldPlay && !IsLoading) || Error is not null)
            {
                VideoTrace.Write($"wait over: moving={moving} should={_shouldPlay} error={Error is not null} "
                    + $"after {(DateTimeOffset.UtcNow - _waitingSince).TotalSeconds:0.00}s");
                _waitingFor = null;
            }
            else if (_nudges < 3 && !IsLoading && DateTimeOffset.UtcNow - _idleSince > TimeSpan.FromSeconds(
                    (session.PlaybackState == MediaPlaybackState.Paused ? 0.6 : 2.5) * (_nudges + 1)))
            {
                // Now and then Windows drops a play or a place given just after a paused seek.
                _nudges++;
                VideoTrace.Write($"nudge {_nudges} {Snapshot()}");
                _player.Play();
                session.Position = TimeSpan.FromSeconds(at);
            }
        }

        var waiting = IsWaiting;
        if (waiting && _bufferingSince == DateTimeOffset.MaxValue) _bufferingSince = DateTimeOffset.UtcNow;
        if (!waiting) _bufferingSince = DateTimeOffset.MaxValue;
        var buffering = waiting && DateTimeOffset.UtcNow - _bufferingSince > TimeSpan.FromMilliseconds(400);
        if (buffering != _wasBuffering)
        {
            _wasBuffering = buffering;
            Changed?.Invoke();
        }
    }

    private void OnStateChanged()
    {
        UpdateSmoothMotion();
        CheckPicture();
        Changed?.Invoke();
    }

    private void OnEnded()
    {
        if (_source is null || (_waitingFor is { } at && at < _duration - 1)) return; // a seek away from the end got in first
        // The room moves on by itself: stopped here, it would only be told to play from the top.
        _endedInRoom = IsFollowing;
        _shouldPlay = _endedInRoom;
        UpdateSmoothMotion();
        SaveProgress(force: true);
        Ended?.Invoke();
        Changed?.Invoke();
        // A queue plays on even with Autoplay off: it is what the listener lined up.
        if (!IsFollowing && Next is not null && (App.Settings.AutoplaysVideos || _videoQueue.Count > 0)) BeginAutoplay();
    }

    private void OnFailed(MediaPlayerFailedEventArgs args)
    {
        if (_source is null) return;
        _ = RecoverAsync(_source.Failure, stalled: false, $"{args.Error} 0x{args.ExtendedErrorCode?.HResult ?? 0:X8} {args.ErrorMessage}");
    }

    /// <summary>Opens the video again where it was. <paramref name="cause"/> is what the download
    /// met; null means the bytes were fine and the picture wasn't.</summary>
    private async Task RecoverAsync(Exception? cause, bool stalled, string detail)
    {
        if (_recovering || Current is not { } video) return;
        VideoTrace.Write($"recover {_recoverAttempts}: {cause?.Message ?? "decoder"} {detail} {Snapshot()}");
        var position = Position;
        var play = _shouldPlay;
        _lastTrouble = DateTimeOffset.UtcNow;
        if (++_recoverAttempts > 2)
        {
            CloseSource();
            _pendingPosition = position;
            Fail(cause ?? new InvalidOperationException("This video stopped playing. Try again."));
            return;
        }

        _recovering = true;
        try
        {
            // H.264 often stops at 1080p, so one stall alone doesn't cost the video its VP9.
            if (cause is null && _source?.Quality.IsVp9 == true && (!stalled || _recoverAttempts > 1)) _vp9Failed = true;
            else if (cause is MediaRefusedException) await EngineHost.Music.VideoStreamFailedAsync(video.Id);
            if (Current?.Id != video.Id) return;
            await OpenAsync(video, position, Quality, record: false, play);
        }
        catch (Exception error)
        {
            if (Current?.Id == video.Id) Fail(error);
        }
        finally
        {
            _recovering = false;
        }
    }

    /// <summary>The video stops with its message, and keeps its place for Try again.</summary>
    private void Fail(Exception error)
    {
        _lostConnection = error is System.IO.IOException and not MediaRefusedException or HttpRequestException
            or MusicException { Kind: MusicException.Reason.Network };
        if (_lostConnection) error = MusicException.Network();
        IsLoading = false;
        _shouldPlay = false;
        Error = $"{Errors.Title(error)}. {Errors.Describe(error)}";
        Changed?.Invoke();
    }

    private void OnNetworkChanged()
    {
        if (!_lostConnection || !HasVideo || Error is null) return;
        if (!Network.IsOnline) return;
        VideoTrace.Write("connection back");
        _ = RetryAsync();
    }

    // MARK: Transport

    public void TogglePlay()
    {
        if (Asks(IsPlaying ? new RoomAsk.Pause() : new RoomAsk.Play())) return;
        VideoTrace.Write($"toggle loading={IsLoading} source={_player.Source is not null} {Snapshot()}");
        if (!HasVideo || _player.Source is null) return;
        if (IsPlaying)
        {
            PauseCore();
            _shouldPlay = false;
            SaveProgress(force: true);
        }
        else
        {
            _musicPausedForVideo |= PlaybackService.Instance.IsPlaying;
            PlaybackService.Instance.PauseForVideo();
            CancelAutoplay();
            _shouldPlay = true;
            PlayCore();
        }

        UpdateSmoothMotion();
        Changed?.Invoke();
    }

    /// <summary>
    /// Goes to a place. A long jump lands on the keyframe nearest it, whose picture is there at
    /// once; a short one, or a <paramref name="precise"/> one (a chapter, the end of a skipped
    /// part), lands exactly.
    /// </summary>
    public void Seek(double seconds, bool precise = false)
    {
        if (!HasVideo || Asks(new RoomAsk.Seek(seconds))) return;
        _smooth.Reset();
        var duration = Duration;
        var position = Math.Max(0, duration > 0 ? Math.Min(seconds, duration) : seconds);
        VideoTrace.Write($"seek to {position:0.00} loading={IsLoading} {Snapshot()}");
        if (IsLoading)
        {
            // Not open yet: the place is taken when it is.
            _keepUpSince = null;
            _pendingPosition = position;
            _waitingFor = position;
            return;
        }

        if (_source is not { } source) return;
        if (!precise && Math.Abs(position - Position) > 15) position = source.NearestKeyframe(position);
        _endedInRoom = false;
        WaitForPicture(position);
        _soughtPaused = _shouldPlay ? null : position;
        if (_shouldPlay) _player.Play();
        _player.PlaybackSession.Position = TimeSpan.FromSeconds(position);
        _lastSavedPosition = -1;
        Tick?.Invoke();
        Sought?.Invoke();
    }

    public void Skip(double seconds) => Seek(Position + seconds, precise: true);

    public async Task NextAsync()
    {
        if (Asks(new RoomAsk.Next())) return;
        if (Next is not { } next) return;
        CancelAutoplay();
        if (_videoQueue.Count > 0) await PlayFromQueueAsync(_videoQueue[0].Id);
        else await PlayAsync(next);
    }

    public void SetSpeed(double speed)
    {
        if (IsInRoom && speed != 1)
        {
            App.Shell?.Note("Videos play at normal speed while you watch together");
            return;
        }

        Speed = speed is 0.5 or 0.75 or 1 or 1.25 or 1.5 or 1.75 or 2 ? speed : 1;
        UpdateSmoothMotion();
        try
        {
            _player.PlaybackSession.PlaybackRate = Speed;
        }
        catch (Exception)
        {
            // Ignored: the next source picks the rate up.
        }

        Changed?.Invoke();
    }

    public void SetVolume(double percent) => _player.Volume = Math.Clamp(percent / 100, 0, 1);

    public bool IsMuted
    {
        get => _player.IsMuted;
        set
        {
            _player.IsMuted = value;
            Changed?.Invoke();
        }
    }

    /// <summary>Tries the video that failed again, from where it stopped.</summary>
    public async Task RetryAsync()
    {
        if (Current is not { } video) return;

        // A lost connection says nothing against the links or the session.
        if (!_lostConnection) await EngineHost.Music.VideoStreamFailedAsync(video.Id);
        if (Current?.Id != video.Id) return;
        // The room says where it is by now, and it is opened there.
        if (Asks(new RoomAsk.Play())) return;
        _lostConnection = false;
        _recoverAttempts = 0;
        await OpenAsync(video, _source is null ? _pendingPosition : Position, Quality, record: false);
    }

    /// <summary>The menu's choice. It takes over inside the playing video, a few seconds on.</summary>
    public void SetQuality(int height)
    {
        var ladder = Ladder;
        if (Current is null || ladder.Count == 0 || (height != 0 && !ladder.Any(f => f.Lines == height))) return;
        Quality = height;
        _pinned = height != 0;
        _source?.Use(Top(ladder, height), _pinned);
        Changed?.Invoke();
    }

    // MARK: Captions

    public async Task ToggleCaptionsAsync()
    {
        if (CaptionsOn)
        {
            CaptionsOn = false;
            _caption = "";
            // Out of sight, it isn't worth a request a minute; turned on again it goes on.
            StopTranslating();
            Changed?.Invoke();
            return;
        }

        if (Translation is { } language) { await TranslateCaptionsAsync(language); return; }
        if (_captionTracks.Length == 0) await LoadCaptionTracksAsync();
        if (_captionTracks.Length == 0) return;
        await SelectCaptionAsync(_captionTrack ?? _captionTracks[0]);
    }

    public async Task LoadCaptionTracksAsync()
    {
        if (Current is not { } video || _loadingCaptions) return;
        _loadingCaptions = true;
        try
        {
            _captionTracks = await EngineHost.Music.VideoCaptionsAsync(video.Id);
            _captionTrack ??= _captionTracks.FirstOrDefault(t => !t.IsAutomatic) ?? _captionTracks.FirstOrDefault();
        }
        catch (MusicException)
        {
            _captionTracks = [];
        }
        finally
        {
            _loadingCaptions = false;
        }

        Changed?.Invoke();
    }

    public async Task SelectCaptionAsync(VideoCaptionTrack track)
    {
        StopTranslating();
        Translation = null;
        _captionTrack = track;
        var video = Current?.Id;
        CaptionCue[] cues;
        try { cues = await EngineHost.Music.VideoCaptionCuesAsync(track); }
        catch (MusicException) { cues = []; }
        // Another video, or another choice, came meanwhile.
        if (video != Current?.Id || _captionTrack != track || Translation is not null) return;
        _cues = cues;
        CaptionsOn = _cues.Length > 0;
        _caption = "";
        Changed?.Invoke();
    }

    /// <summary>What the captions are being translated into; null while they are in their own words.</summary>
    public CaptionLanguage? Translation { get; private set; }

    /// <summary>Asked for, and the first of it hasn't come yet.</summary>
    public bool IsTranslating { get; private set; }

    private CancellationTokenSource? _translating;

    private void StopTranslating()
    {
        _translating?.Cancel();
        _translating = null;
        IsTranslating = false;
    }

    /// <summary>The captions in another language, translated by YouTube a stretch ahead of playback.</summary>
    public async Task TranslateCaptionsAsync(CaptionLanguage language)
    {
        if (_captionTracks.Length == 0) await LoadCaptionTracksAsync();
        if (Current is null || CaptionTracks.Length == 0 || Core.Video.CaptionTracks.TranslationSource(_captionTracks, CaptionsOn ? _captionTrack : null) is not { } source)
        {
            App.Shell?.Note("This video has no captions that can be translated.");
            return;
        }

        StopTranslating();
        var token = (_translating = new()).Token;
        (Translation, _captionTrack, IsTranslating, CaptionsOn) = (language, source, true, true);
        (_cues, _caption) = ([], "");
        App.Settings.Update(settings => settings.CaptionTranslation = language.Id);
        Changed?.Invoke();
        try
        {
            await EngineHost.Music.TranslateCaptionsAsync(source, language.Id, () => Position, cues =>
            {
                if (token.IsCancellationRequested) return;
                _cues = cues;
                if (!IsTranslating) return;
                IsTranslating = false;
                Changed?.Invoke();
            }, token);
        }
        catch (OperationCanceledException) { }
        catch (MusicException error) when (!token.IsCancellationRequested)
        {
            App.Shell?.Note(error.Kind == MusicException.Reason.Network
                ? "The captions couldn't be translated. Check your connection."
                : $"YouTube won't translate these captions into {language.Name} right now.");
            // Their own words are better than none.
            await SelectCaptionAsync(source);
        }
    }

    // MARK: Autoplay

    private void BeginAutoplay()
    {
        _autoplaySeconds = 5;
        Changed?.Invoke();
        _autoplayTimer?.Start();
    }

    public void CancelAutoplay()
    {
        _autoplayTimer?.Stop();
        if (_autoplaySeconds == 0) return;
        _autoplaySeconds = 0;
        Changed?.Invoke();
    }

    public async Task PlayNextNowAsync()
    {
        CancelAutoplay();
        await NextAsync();
    }

    // MARK: Attach

    /// <summary>The picture-in-picture window's element while it is open: it keeps the picture,
    /// and whatever asks for it meanwhile is parked until the window closes.</summary>
    private MediaPlayerElement? _pip;
    private MediaPlayerElement? _parked;

    public bool InPictureInPicture => _pip is not null;

    public void BeginPictureInPicture(MediaPlayerElement element)
    {
        _smooth.Attach(null);
        _parked = _element;
        _element?.SetMediaPlayer(null);
        _element = null;
        _pip = element;
        Attach(element);
        Changed?.Invoke();
    }

    /// <summary>The window closed: the picture goes back to where it was asked for last.</summary>
    public void EndPictureInPicture()
    {
        if (_pip is not { } pip) return;
        _pip = null;
        Detach(pip);
        if (_parked is { } parked)
        {
            _parked = null;
            Attach(parked);
        }

        Changed?.Invoke();
    }

    /// <summary>Puts the player's picture in a page's element, taking it from wherever it was.</summary>
    public void Attach(MediaPlayerElement element)
    {
        if (_pip is not null && element != _pip)
        {
            _parked = element;
            return;
        }

        if (_element == element)
        {
            element.SetMediaPlayer(_player);
            _smooth.Attach(element);
            UpdateSmoothMotion();
            return;
        }

        _smooth.Attach(null);
        _element?.SetMediaPlayer(null);
        _element = element;
        element.SetMediaPlayer(_player);
        _smooth.Attach(element);
        UpdateSmoothMotion();
    }

    public void Detach(MediaPlayerElement element)
    {
        if (_parked == element) _parked = null;
        if (_element == element)
        {
            _smooth.Attach(null);
            element.SetMediaPlayer(null);
            _element = null;
        }
    }

    /// <summary>Whether this element is the one drawing the picture.</summary>
    public bool IsAttached(MediaPlayerElement element) => _element == element;

    // MARK: Ticks and history

    private void OnDispatch(Action action)
    {
        if (_dispatch is null) action();
        else _dispatch.TryEnqueue(() => action());
    }

    /// <summary>Called by the shell once the dispatcher is known; starts the clock and countdown.</summary>
    public void StartTimers()
    {
        if (_dispatch is null || _tick is not null) return;
        var tick = _dispatch.CreateTimer();
        tick.Interval = TimeSpan.FromMilliseconds(500);
        tick.IsRepeating = true;
        tick.Tick += (_, _) => OnTick();
        tick.Start();
        _tick = tick;

        // The loading state is checked four times a second; idle without a video.
        var sync = _dispatch.CreateTimer();
        sync.Interval = TimeSpan.FromMilliseconds(250);
        sync.IsRepeating = true;
        sync.Tick += (_, _) => CheckPicture();
        _sync = sync;
        sync.Start();

        var forget = _dispatch.CreateTimer();
        forget.Interval = TimeSpan.FromMinutes(5);
        forget.IsRepeating = false;
        forget.Tick += (_, _) =>
        {
            if (HasVideo) return;
            foreach (var (_, store) in _stores) store.Dispose();
            _stores.Clear();
        };
        _forget = forget;

        var autoplay = _dispatch.CreateTimer();
        autoplay.Interval = TimeSpan.FromSeconds(1);
        autoplay.IsRepeating = true;
        autoplay.Tick += (_, _) =>
        {
            if (_autoplaySeconds <= 0)
            {
                autoplay.Stop();
                return;
            }

            _autoplaySeconds--;
            if (_autoplaySeconds == 0)
            {
                autoplay.Stop();
                _ = PlayNextNowAsync();
            }
            else
            {
                Changed?.Invoke();
            }
        };
        _autoplayTimer = autoplay;
    }

    private void OnTick()
    {
        UpdateSmoothMotion();
        if (!HasVideo) return;
        SkipSponsor(Position);
        Tick?.Invoke();

        if (CaptionsOn && _cues.Length > 0)
        {
            var position = Position;
            var cue = _cues.LastOrDefault(c => c.Start <= position);
            var text = cue is not null && position <= cue.End ? cue.Text : "";
            if (text != _caption)
            {
                _caption = text;
                Changed?.Invoke();
            }
        }

        SaveProgress();
        PrepareNext();

        // The bytes are there and the picture still isn't: the decoder is stuck. (A slow or lost
        // connection is VideoSource's to wait out.)
        if (IsWaiting && _source is not null && DateTimeOffset.UtcNow - _idleSince > TimeSpan.FromSeconds(12))
        {
            _idleSince = DateTimeOffset.UtcNow;
            _ = RecoverAsync(null, stalled: true, "stalled");
        }

        // Playing well again: trouble later on starts its tries afresh.
        if (_recoverAttempts > 0 && !IsWaiting && IsPlaying && DateTimeOffset.UtcNow - _lastTrouble > TimeSpan.FromSeconds(30))
            _recoverAttempts = 0;
    }

    /// <summary>Near the end, Up Next's links are fetched, so it starts without the wait.</summary>
    private void PrepareNext()
    {
        if ((!App.Settings.AutoplaysVideos && _videoQueue.Count == 0) || Next is not { } next || _preparedNext == next.Id
            || _duration <= 0 || _duration - Position > 30)
        {
            return;
        }

        _preparedNext = next.Id;
        _ = PrepareAsync(next.Id);

        static async Task PrepareAsync(string id)
        {
            try
            {
                await EngineHost.Music.VideoStreamAsync(id);
            }
            catch (Exception)
            {
                // It is asked for again, and answered for, when it plays.
            }
        }
    }

    private void SaveProgress(bool force = false)
    {
        if (Current is not { } video) return;
        var position = Position;
        var duration = Duration;
        if (duration <= 0 || position <= 0) return;
        if (!force && Math.Abs(position - _lastSavedPosition) < 5) return;
        _lastSavedPosition = position;
        App.Library.SetVideoProgress(position, duration, video.Id);
    }

    /// <summary>Leaving the app: the place is kept now, not on the next tick.</summary>
    public void Flush() => SaveProgress(force: true);

    /// <summary>Releases the GPU presenter before the shell's XAML tree is destroyed.</summary>
    public void Shutdown()
    {
        Flush();
        _smooth.Attach(null);
        CloseSource();
        foreach (var (_, store) in _stores) store.Dispose();
        _stores.Clear();
    }

    /// <summary>Stops and clears the video, for closing it from the bar.</summary>
    public void Stop()
    {
        Asks(new RoomAsk.Close());
        _keepUpSince = null;
        _videoQueue.Clear();
        _smooth.NewSource();
        _generation++;
        SaveProgress(force: true);
        _opening.Cancel();
        CloseSource();
        foreach (var (_, store) in _stores) store.LeaveMemory();
        _forget?.Start();
        _lostConnection = false;
        Current = null;
        Watch = null;
        Error = null;
        IsLoading = false;
        _duration = 0;
        _stream = null;
        _cues = [];
        _captionTracks = [];
        StopTranslating();
        Translation = null;
        CaptionsOn = false;
        CancelAutoplay();
        if (_musicPausedForVideo)
        {
            _musicPausedForVideo = false;
            // Out of a room's video the songs wait: the room may go back to them itself.
            if (!IsFollowing) PlaybackService.Instance.Play();
        }

        Changed?.Invoke();
    }
}
