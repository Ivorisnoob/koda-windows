namespace Koda.Core.Video.Streaming;

/// <summary>
/// Keeps one track (the picture or the sound) downloaded ahead of the player, one bounded request
/// at a time. The reader says which segment it is on with <see cref="Open"/>; that segment comes
/// first, then the ones after it until a minute is in hand. Each segment is given a size when its
/// download begins, so the picture can follow the connection, and a chosen quality arrives at the
/// next segment, without the player noticing either.
/// </summary>
public sealed class TrackLoader : IDisposable
{
    /// <summary>One request covers up to this much, as on Android: fewer round trips, and a seek
    /// never throws away more than what was still coming.</summary>
    private const long MostPerRequest = 10L << 20;
    private const long MostAhead = 64L << 20;
    private static readonly long TimeAhead = TimeSpan.FromSeconds(60).Ticks;

    private sealed class Run(Rendition rendition, int first, int last, SegmentData data, CancellationToken stop)
    {
        public readonly Rendition Rendition = rendition;
        public readonly int Last = last;
        public readonly CancellationTokenSource Cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        public int At = first;
        public SegmentData Data = data;
    }

    private readonly object _gate = new();
    private readonly MediaFetcher _fetcher;
    private readonly SegmentStore _store;
    private readonly List<MediaFormat> _ladder;
    private readonly Rendition?[] _assigned;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Rendition _target;
    private MediaFormat _top;
    private bool _pinned;
    private int _cursor;

    /// <summary>The segment whose frames the player has begun to take, so its size is settled.</summary>
    private int _begun = -1;

    /// <summary>Set while a segment given up waits for its new size.</summary>
    private TaskCompletionSource? _deciding;
    /// <summary>Another size was asked for since <see cref="_target"/> last followed.</summary>
    private bool _isChosenAnew;
    private Run? _run;

    /// <summary>A chosen size can't be joined mid-play (its segments fall elsewhere): the source
    /// has to be opened again on it.</summary>
    public event Action<MediaFormat>? NeedsReopening;

    private TrackLoader(MediaFetcher fetcher, SegmentStore store, IReadOnlyList<MediaFormat> ladder, Rendition first,
        MediaFormat top, bool pinned, long start)
    {
        _fetcher = fetcher;
        _store = store;
        _ladder = [.. ladder];
        _target = first;
        _top = top;
        _pinned = pinned;
        _assigned = new Rendition?[first.Segments.Length];
        _cursor = first.SegmentAt(start);
        // The first segment is on its way before the player asks.
        _ = Task.Run(PumpAsync);
    }

    /// <param name="ladder">Tallest first.</param>
    /// <param name="first">The size to begin with.</param>
    /// <param name="top">The tallest size to play.</param>
    /// <param name="pinned">Only ever <paramref name="top"/>; otherwise smaller when the connection asks for it.</param>
    /// <param name="start">Where play begins, in ticks: downloaded first.</param>
    public static async Task<TrackLoader> OpenAsync(MediaFetcher fetcher, SegmentStore store, IReadOnlyList<MediaFormat> ladder,
        MediaFormat first, MediaFormat top, bool pinned, long start, CancellationToken cancellation) =>
        new(fetcher, store, ladder, await HeadAsync(fetcher, store, first, cancellation).ConfigureAwait(false), top, pinned, start);

    /// <summary>The size new downloads are made in.</summary>
    public Rendition Target
    {
        get { lock (_gate) return _target; }
    }

    /// <summary>The reader is on this segment now: its bytes, here or coming.</summary>
    public async ValueTask<(Rendition Rendition, SegmentData Data)> OpenAsync(int index, CancellationToken cancellation)
    {
        Task? deciding;
        lock (_gate)
        {
            _cursor = index;
            _begun = -1;
            deciding = _deciding?.Task;
        }

        if (deciding is not null) await deciding.WaitAsync(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var rendition = _assigned[index] ??= _target;
            var data = _store.Get(rendition, index);
            if (_run is { } run && !StillUseful(run, rendition, index, data)) Drop(run);
            Wake();
            return (rendition, data);
        }
    }

    /// <summary>The first frame of the segment is about to be used: from here its size stays.
    /// False when it was just given up for a smaller one.</summary>
    public bool Begin(int index, SegmentData data)
    {
        lock (_gate)
        {
            if (data.HasFailed) return false;
            if (_cursor == index) _begun = index;
            return true;
        }
    }

    /// <summary>Another size from the next segment on. See <see cref="OpenAsync(MediaFetcher, SegmentStore, IReadOnlyList{MediaFormat}, MediaFormat, MediaFormat, bool, long, CancellationToken)"/>.</summary>
    /// <param name="keepNext">The current segment is about to end: the next one stays as it is if
    /// it is already here, rather than leave a gap.</param>
    public void Use(MediaFormat top, bool pinned, bool keepNext)
    {
        lock (_gate)
        {
            _top = top;
            _pinned = pinned;
            _isChosenAnew = true;
            for (var i = 0; i < _assigned.Length; i++)
            {
                if (i == _cursor || _assigned[i] is not { } was) continue;
                if (keepNext && i == _cursor + 1 && _store.Has(was, i)) continue;
                if (!pinned && was.Format.Lines <= top.Lines) continue;
                _assigned[i] = null;
            }

            if (_run is { } run && run.At != _cursor) Drop(run);
            Wake();
        }
    }

    /// <summary>Seconds of the track already here past the segment being read.</summary>
    public double SecondsAhead
    {
        get
        {
            lock (_gate)
            {
                var segments = _target.Segments;
                var i = _cursor + 1;
                while (i < segments.Length && _assigned[i] is { } rendition && _store.Has(rendition, i)) i++;
                return TimeSpan.FromTicks(segments[i - 1].End - segments[_cursor].End).TotalSeconds;
            }
        }
    }

    /// <summary>Stops a download. Its continuations run elsewhere, never under the caller's lock.</summary>
    private static void Drop(Run run) => _ = run.Cancel.CancelAsync();

    private void Wake()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    /// <summary>Whether what is downloading now serves a reader at <paramref name="index"/>.</summary>
    private bool StillUseful(Run run, Rendition rendition, int index, SegmentData data)
    {
        var segments = run.Rendition.Segments;
        if (data.IsComplete) return run.At >= index && segments[run.At].Start - segments[index].Start <= TimeAhead;
        if (run.Rendition != rendition || index < run.At || index > run.Last) return false;
        if (index == run.At) return ReferenceEquals(run.Data, data);
        return segments[index].Offset - segments[run.At].Offset - run.Data.Filled < 1 << 20;
    }

    private async Task PumpAsync()
    {
        var stop = _stop.Token;
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                await FollowQualityAsync(stop).ConfigureAwait(false);
                Run? run;
                lock (_gate)
                {
                    // Chosen just now: planning first would fetch what comes next in the old size.
                    if (_isChosenAnew) continue;
                    _run = run = Plan(stop);
                }

                if (run is null)
                {
                    await _signal.WaitAsync(stop).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await DownloadAsync(run).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    // The reader went elsewhere: plan again from there. What arrived is kept.
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // Told to the reader if it is waiting; ahead of it, tried again when reached.
                    run.Data.Fail(error);
                    bool waitedOn;
                    lock (_gate) waitedOn = _cursor > run.At;
                    if (!waitedOn) await _signal.WaitAsync(stop).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate) _run = null;
                    run.Cancel.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closed.
        }
    }

    /// <summary>The first segment missing from the reader on, and how far one request goes.</summary>
    private Run? Plan(CancellationToken stop)
    {
        var from = _target.Segments[_cursor].Start;
        long held = 0;
        for (var i = _cursor; i < _assigned.Length; i++)
        {
            var rendition = _assigned[i] ?? _target;
            var segment = rendition.Segments[i];
            if (i > _cursor && (segment.Start - from > TimeAhead || held > MostAhead)) return null;
            if (_store.Has(rendition, i))
            {
                _assigned[i] = rendition;
                held += segment.Length;
                continue;
            }

            _assigned[i] = rendition;
            var last = i;
            // Following the connection means deciding afresh every couple of segments.
            var most = _pinned || _ladder.Count == 1 ? _assigned.Length - 1 : i + 1;
            for (long size = segment.Length; last < most && size < MostPerRequest; size += rendition.Segments[last].Length)
            {
                var next = last + 1;
                // Not on into the next in this one's size when another was chosen meanwhile.
                if (rendition.Segments[next].Offset != rendition.Segments[last].Offset + rendition.Segments[last].Length
                    || (_assigned[next] ?? _target) != rendition || _store.Has(rendition, next)
                    || rendition.Segments[next].Start - from > TimeAhead || held + size > MostAhead)
                {
                    break;
                }

                last = next;
                _assigned[last] = rendition;
            }

            return new Run(rendition, i, last, _store.Get(rendition, i), stop);
        }

        return null;
    }

    private async Task DownloadAsync(Run run)
    {
        var segments = run.Rendition.Segments;
        var from = segments[run.At].Offset + run.Data.Filled;
        var to = Math.Min(from + MostPerRequest, segments[run.Last].Offset + segments[run.Last].Length);

        // From the first bytes on: a server slow to answer says nothing about the line.
        System.Diagnostics.Stopwatch? clock = null;
        long got = 0;

        await _fetcher.ReadAsync(run.Rendition.Format, from, to,
            () => run.Data.Bytes.AsMemory(run.Data.Filled),
            n =>
            {
                if (clock is null) clock = System.Diagnostics.Stopwatch.StartNew();
                else got += n;
                run.Data.Advance(n);
                if (run.Data.IsComplete)
                {
                    _store.Completed(run.Rendition, run.At, run.Data);
                    lock (_gate)
                    {
                        if (run.At < run.Last)
                        {
                            run.At++;
                            run.Data = _store.Get(run.Rendition, run.At);
                            // Part of it was here from before: the next request starts past that.
                            if (run.Data.Filled > 0) Drop(run);
                        }
                    }
                }
                else if (clock.Elapsed.TotalSeconds > 0.7)
                {
                    GiveUpIfTooSlow(run, got * 8 / clock.Elapsed.TotalSeconds);
                }
            }, run.Cancel.Token).ConfigureAwait(false);
    }

    /// <summary>The connection can't carry this size: a segment nobody has started watching that
    /// won't make it in time is dropped for a smaller one. At a video's start or after a seek that
    /// is the segment being waited for, so a slow line costs a softer picture, not a long wait.</summary>
    private void GiveUpIfTooSlow(Run run, double bitsPerSecond)
    {
        lock (_gate)
        {
            if (_pinned || run.At < _cursor || run.At == _begun || run.Rendition.Format == _ladder[^1]) return;
            if (run.At == _cursor)
            {
                if (_deciding is not null || bitsPerSecond > run.Rendition.Format.Needs * 1.1) return;
                _deciding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run.Data.Fail(new SegmentReplacedException());
            }
            else
            {
                var needs = (run.Data.Bytes.Length - run.Data.Filled) * 8 / Math.Max(1, bitsPerSecond);
                if (needs < 4 || needs < SecondsAhead) return;
            }

            for (var i = run.At; i <= run.Last; i++) _assigned[i] = null;
            Drop(run);
        }
    }

    /// <summary>Moves <see cref="_target"/> to the size chosen, or to what the connection carries.</summary>
    private async Task FollowQualityAsync(CancellationToken stop)
    {
        try
        {
            MediaFormat format, top;
            Rendition target;
            bool pinned;
            lock (_gate)
            {
                _isChosenAnew = false;
                (target, top, pinned) = (_target, _top, _pinned);
                var sizes = _ladder.Where(f => f.Lines <= top.Lines).ToArray();
                if (sizes.Length == 0) return;
                format = pinned ? top
                    : target.Format.Lines > top.Lines ? sizes[0]
                    : ConnectionSpeed.Choose(sizes, target.Format, _fetcher.Speed.BitsPerSecond, SecondsAhead);
            }

            if (format == target.Format) return;
            Rendition? rendition = null;
            try
            {
                rendition = await HeadAsync(_fetcher, _store, format, stop).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Unreadable: play goes on without that size.
            }

            var joins = rendition is not null && rendition.IsAlignedWith(target);
            lock (_gate)
            {
                if (!joins)
                {
                    _ladder.Remove(format);
                    if (_top == format) (_top, _pinned) = (target.Format, false);
                }
                else if (_pinned == pinned && _top == top)
                {
                    _target = rendition!;
                    // The line got better: what waits further ahead in a smaller size is fetched
                    // again, or a minute of it would still have to play first.
                    for (var i = _cursor + 2; i < _assigned.Length; i++)
                    {
                        if (_assigned[i]?.Format.Bandwidth < format.Bandwidth) _assigned[i] = null;
                    }
                }
            }

            if (!joins && pinned && rendition is not null) NeedsReopening?.Invoke(format);
        }
        finally
        {
            lock (_gate)
            {
                _deciding?.TrySetResult();
                _deciding = null;
            }
        }
    }
    private static async Task<Rendition> HeadAsync(MediaFetcher fetcher, SegmentStore store, MediaFormat format, CancellationToken cancellation)
    {
        if (store.HeadOf(format) is { } known) return known;
        var head = await fetcher.ReadAsync(format, 0, (int)(format.IndexEnd + 1), cancellation).ConfigureAwait(false);
        var rendition = Rendition.Parse(format, head);
        store.Keep(rendition);
        return rendition;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
        }
    }
}
