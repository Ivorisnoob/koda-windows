using Koda.Core;
using Koda.Core.Cloud;
using Windows.Media.Playback;

namespace Koda.Playback;

public sealed partial class PlaybackService
{
    internal sealed record CarriedPlay(DateTimeOffset StartedAt, long HeardMs, bool Scrobbled);
    private CarriedPlay? _cloudInherited;
    private DateTimeOffset _cloudStartedAt;
    private long _cloudHeard;
    private Guid? _cloudPausedCounting;
    private Guid? _cloudPausedCarry;
    private DateTimeOffset _cloudCountingResumes;

    internal int CloudPlaybackGeneration => _generation;

    internal CarriedPlay? CurrentCloudPlay => Queue.Current is { } item && _cloudStartedAt != default
        ? new(_cloudStartedAt, _cloudHeard, App.LastFm.WasScrobbled(item.Id) || _cloudInherited?.Scrobbled == true) : null;

    private void StartCloudHistory(Song song)
    {
        _cloudInherited = null;
        _cloudPausedCarry = null;
        _cloudStartedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _cloudHeard = 0;
        _cloudPausedCounting = null;
        App.Library.RecordPlay(song, _cloudStartedAt);
    }

    private bool CanCountCloudPlay(Guid occurrence)
        => occurrence != _cloudPausedCounting || DateTimeOffset.UtcNow >= _cloudCountingResumes;

    private void CountCloudHeard(QueueItem item)
    {
        if (_cloudStartedAt == default) return;
        _cloudHeard += 500;
        if (_cloudInherited is not null)
            App.Library.ContinueCloudPlay(item.Song, _cloudStartedAt, _cloudHeard);
        else App.Library.AddCloudHeard(item.Song, _cloudStartedAt, _cloudHeard);
    }

    internal void SuspendCloudCounting(Guid occurrence, DateTimeOffset until)
    {
        _cloudPausedCounting = occurrence;
        _cloudCountingResumes = until;
    }

    internal void ResumeCloudCounting(Guid occurrence)
    {
        if (_cloudPausedCounting == occurrence) _cloudPausedCounting = null;
    }

    internal async Task<bool> AcceptCloudHandoffAsync(PlayQueue queue, double position, bool playing, CarriedPlay? carry,
        CancellationToken ct)
    {
        if (queue.Current is not { } current || playing && !EnsureOutput()) return false;
        // Another device's queue comes here: this one goes its own way.
        Asks(new RoomAsk.Replace());

        // The music on this PC continues until the remote stream is resolved.
        var priorGeneration = _generation;
        ResolvedStream? stream = null;
        if (playing)
        {
            stream = App.AudioStore.CompleteStream(current.Song.Id)
                ?? await Services.EngineHost.Music.StreamAsync(current.Song.Id, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (_generation != priorGeneration) return false;

        var generation = ++_generation;
        _player.Leave(0);
        _queue = queue;
        _resumeAt = Math.Max(0, position);
        _currentStream = null;
        _loaded = false;
        _resolving = false;
        _wantsToPlay = playing;
        _failedOnce = false;
        _stalledSince = null;
        _cloudInherited = carry;
        _cloudPausedCarry = playing ? null : current.Id;
        _cloudStartedAt = carry?.StartedAt ?? default;
        _cloudHeard = carry?.HeardMs ?? 0;
        _cloudPausedCounting = null;
        UpdateSmtcTrack(current.Song);

        if (stream is not null)
        {
            _currentStream = stream;
            var duration = stream.Duration ?? current.Song.Duration;
            if (duration > 0) _resumeAt = Math.Min(_resumeAt, Math.Max(0, duration.Value - .25));
            _player.Load(stream, current.Song, current.Id, _resumeAt, 0);
            _loaded = true;
            if (carry is null) StartCloudHistory(current.Song);
            else App.Library.ContinueCloudPlay(current.Song, carry.StartedAt, carry.HeardMs);
            _player.Play();
            _ = PrepareNextAsync();
        }

        TrackChanged?.Invoke();
        QueueChanged?.Invoke();
        PlayStateChanged?.Invoke();
        SaveQueue();
        if (!playing) return true;
        // Only acknowledge when audio actually began. If the load fails, the source keeps playing.
        for (var index = 0; index < 125 && _generation == generation; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (_player.State == MediaPlayerState.Playing) return true;
            await Task.Delay(40, ct);
        }
        if (_generation == generation) Pause();
        return false;
    }
}
