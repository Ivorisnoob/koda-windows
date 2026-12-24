namespace Koda.Core.Video.Streaming;

/// <summary>The segment was given up for a smaller size before any of it was used: open it again.</summary>
public sealed class SegmentReplacedException() : IOException("replaced by a smaller size");

/// <summary>One segment's bytes, filled from the front as they arrive.</summary>
public sealed class SegmentData(int length)
{
    private readonly object _gate = new();
    private readonly List<(int Count, TaskCompletionSource Done)> _waiting = [];
    private Exception? _failure;
    private volatile int _filled;

    public byte[] Bytes { get; } = GC.AllocateUninitializedArray<byte>(length);
    public int Filled => _filled;
    public bool IsComplete => _filled == Bytes.Length;
    internal bool HasFailed => _failure is not null;
    internal long LastUsed { get; set; }

    internal void Advance(int count)
    {
        lock (_gate)
        {
            _filled += count;
            for (var i = _waiting.Count - 1; i >= 0; i--)
            {
                if (_waiting[i].Count > _filled) continue;
                _waiting[i].Done.TrySetResult();
                _waiting.RemoveAt(i);
            }
        }
    }

    internal void Fail(Exception error)
    {
        lock (_gate)
        {
            _failure = error;
            foreach (var (_, done) in _waiting) done.TrySetException(error);
            _waiting.Clear();
        }
    }

    public Task WaitAsync(int count, CancellationToken cancellation)
    {
        lock (_gate)
        {
            if (_filled >= count) return Task.CompletedTask;
            if (_failure is { } failure) return Task.FromException(failure);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((count, done));
            return done.Task.WaitAsync(cancellation);
        }
    }
}

/// <summary>
/// The segments of the video being watched. The recent ones stay in memory; every whole one also
/// goes to a temporary file, so a seek back anywhere already watched, or back to a quality used
/// before, needs no network. The file is one append-only log that Windows deletes when it is
/// closed, even if Koda is killed; a full or unwritable disk only costs that second copy.
/// </summary>
public sealed class SegmentStore : IDisposable
{
    private const long MostInMemory = 96L << 20;
    private const long MostOnDisk = 4L << 30;
    private readonly object _gate = new();
    private readonly Dictionary<(string File, int Index), SegmentData> _memory = [];
    private readonly Dictionary<(string File, int Index), long> _disk = [];
    private readonly Dictionary<string, Rendition> _heads = [];
    private readonly string? _directory;
    private FileStream? _file;
    private long _fileEnd;
    private long _use;
    private bool _diskFailed;
    private bool _disposed;

    /// <param name="directory">Where the temporary file goes; memory only when null.</param>
    public SegmentStore(string? directory) => _directory = directory;

    /// <summary>One encoding of the video, whichever link it is read by.</summary>
    private static string FileOf(MediaFormat format) => $"{format.Itag}/{format.Length}/{format.Modified}";

    /// <summary>The format's setup and index, if read before.</summary>
    public Rendition? HeadOf(MediaFormat format)
    {
        lock (_gate) return _heads.GetValueOrDefault(FileOf(format));
    }

    internal void Keep(Rendition rendition)
    {
        lock (_gate) _heads[FileOf(rendition.Format)] = rendition;
    }

    public bool Has(Rendition rendition, int index)
    {
        lock (_gate)
        {
            var key = (FileOf(rendition.Format), index);
            return _disk.ContainsKey(key) || (_memory.TryGetValue(key, out var data) && data.IsComplete);
        }
    }

    /// <summary>The segment, whole, partly here, or empty and waiting to be filled.</summary>
    public SegmentData Get(Rendition rendition, int index)
    {
        var key = (FileOf(rendition.Format), index);
        lock (_gate)
        {
            if (!_memory.TryGetValue(key, out var data) || data.HasFailed)
            {
                data = new SegmentData(rendition.Segments[index].Length);
                if (_disk.TryGetValue(key, out var offset) && !TryRead(offset, data)) _disk.Remove(key);
                _memory[key] = data;
            }

            data.LastUsed = ++_use;
            return data;
        }
    }

    /// <summary>A segment arrived whole: written to disk, and old ones let go from memory.</summary>
    internal void Completed(Rendition rendition, int index, SegmentData data)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var key = (FileOf(rendition.Format), index);
            if (!_diskFailed && _directory is not null && !_disk.ContainsKey(key) && _fileEnd + data.Bytes.Length <= MostOnDisk)
            {
                try
                {
                    _file ??= Open(_directory);
                    RandomAccess.Write(_file.SafeFileHandle, data.Bytes, _fileEnd);
                    _disk[key] = _fileEnd;
                    _fileEnd += data.Bytes.Length;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _diskFailed = true;
                }
            }

            Trim();
        }
    }

    /// <summary>The video was left: only its disk copy stays.</summary>
    public void LeaveMemory()
    {
        lock (_gate) _memory.Clear();
    }

    private void Trim()
    {
        var held = _memory.Values.Sum(d => (long)d.Bytes.Length);
        if (held <= MostInMemory) return;
        foreach (var (key, data) in _memory.OrderBy(p => p.Value.LastUsed).ToArray())
        {
            // Read-ahead is newer than what was played, so the oldest are behind the playhead.
            if (held <= MostInMemory || _memory.Count <= 2) return;
            _memory.Remove(key);
            held -= data.Bytes.Length;
        }
    }

    private bool TryRead(long offset, SegmentData data)
    {
        try
        {
            var read = 0;
            while (read < data.Bytes.Length)
            {
                var n = RandomAccess.Read(_file!.SafeFileHandle, data.Bytes.AsSpan(read), offset + read);
                if (n == 0) return false;
                read += n;
            }

            data.Advance(read);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static FileStream Open(string directory)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, $"{Guid.NewGuid():n}.tmp"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _memory.Clear();
            _disk.Clear();
            _file?.Dispose();
            _file = null;
        }
    }
}
