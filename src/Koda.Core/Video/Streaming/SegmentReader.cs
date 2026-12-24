using System.Buffers.Binary;
using Koda.Core.Playback;

namespace Koda.Core.Video.Streaming;

/// <summary>One frame ready for a decoder. Times are 100 ns ticks.</summary>
public readonly record struct MediaFrame(byte[] Bytes, int Offset, int Count, long Shown, long Decoded, long Duration, bool IsKey);

/// <summary>
/// Reads one segment's frames in order while it is still arriving: each is handed over as soon as
/// its own bytes are here, so a start never waits for a whole segment (16 MB of 4K).
/// </summary>
public sealed class SegmentReader(Rendition rendition, int index, SegmentData data)
{
    private readonly bool _webm = rendition.Format.IsVp9;
    private readonly long _frameDuration = rendition.Format.Fps > 0 ? TimeSpan.TicksPerSecond / rendition.Format.Fps : 333_333;

    /// <summary>After a wait, how much more to have before going on: about 0.8 s of media, so play
    /// resumes once rather than stuttering frame by frame.</summary>
    private readonly int _cushion = (int)Math.Min(4 << 20, rendition.Format.Bandwidth / 8L * 4 / 5);

    private int _position;
    private long _clusterTime;
    private Fmp4Audio.Frame[] _frames = [];
    private int _next;
    private long _nextStart;

    public int Index { get; } = index;
    public Rendition Rendition => rendition;
    private int Length => data.Bytes.Length;

    /// <summary>The next frame; null at the segment's end.</summary>
    public ValueTask<MediaFrame?> NextAsync(CancellationToken cancellation) =>
        _webm ? NextWebMAsync(cancellation) : NextMp4Async(cancellation);

    /// <summary>Waits until there is enough to start on.</summary>
    public Task PrepareAsync(CancellationToken cancellation) => ArriveAsync(Math.Min(Length, _cushion), cancellation);

    private async ValueTask NeedAsync(long end, CancellationToken cancellation)
    {
        if (end > Length) throw new InvalidDataException("a frame past its segment");
        if (data.Filled < end) await ArriveAsync((int)Math.Min(Length, end + _cushion), cancellation).ConfigureAwait(false);
    }

    private async Task ArriveAsync(int count, CancellationToken cancellation)
    {
        var arriving = data.WaitAsync(count, cancellation);
        for (int quiet = 0, seen = data.Filled; ; )
        {
            try
            {
                await arriving.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                // The download goes on trying by itself; only a long silence is an error.
                quiet = data.Filled == seen ? quiet + 5 : 0;
                seen = data.Filled;
                if (quiet >= 45) throw new IOException("nothing arrived for 45 seconds");
            }
        }
    }

    private async ValueTask<MediaFrame?> NextWebMAsync(CancellationToken cancellation)
    {
        while (_position < Length)
        {
            await NeedAsync(Math.Min(Length, _position + Ebml.MostHeader), cancellation).ConfigureAwait(false);
            var body = _position;
            if (!Ebml.TryElement(data.Bytes.AsSpan(0, data.Filled), ref body, out var id, out var size)) return null;

            // Stepped into: their children are read in this same loop.
            if (id is Ebml.Cluster or Ebml.BlockGroup)
            {
                _position = body;
                continue;
            }

            if (size < 0) throw new InvalidDataException("an element of unknown size");
            var end = body + size;
            if (id == Ebml.Timecode)
            {
                await NeedAsync(end, cancellation).ConfigureAwait(false);
                _clusterTime = Ebml.Unsigned(data.Bytes, body, (int)size);
            }
            else if (id is Ebml.SimpleBlock or Ebml.Block)
            {
                await NeedAsync(end, cancellation).ConfigureAwait(false);
                // Track number (one byte for YouTube's single track), signed 16-bit time, flags.
                var time = _clusterTime + BinaryPrimitives.ReadInt16BigEndian(data.Bytes.AsSpan(body + 1));
                var key = id == Ebml.SimpleBlock ? (data.Bytes[body + 3] & 0x80) != 0 : _first;
                _first = false;
                _position = (int)end;
                var shown = time * rendition.TimecodeScale / 100;
                return new MediaFrame(data.Bytes, body + 4, (int)size - 4, shown, shown, _frameDuration, key);
            }

            _position = (int)Math.Min(Length, end);
        }

        return null;
    }

    private bool _first = true;

    private async ValueTask<MediaFrame?> NextMp4Async(CancellationToken cancellation)
    {
        while (_next >= _frames.Length)
        {
            if (_position + 8 > Length) return null;
            await NeedAsync(_position + 8, cancellation).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.Bytes.AsSpan(_position));
            if (size < 8) throw new InvalidDataException("a bad box size");
            if (data.Bytes.AsSpan(_position + 4, 4).SequenceEqual("moof"u8))
            {
                await NeedAsync(_position + size, cancellation).ConfigureAwait(false);
                var start = _nextStart > 0 ? _nextStart
                    : (long)((decimal)rendition.Segments[Index].Start * rendition.Timescale / TimeSpan.TicksPerSecond);
                // Offsets are kept from the segment's start, so the moof is placed at _position.
                _frames = Fmp4Audio.ParseMoof(data.Bytes.AsSpan(_position + 8, (int)size - 8), _position, _position + size,
                    start, rendition.DefaultDuration, rendition.DefaultSize);
                _next = 0;
                if (_frames.Length > 0) _nextStart = _frames[^1].StartTicks + _frames[^1].DurationTicks;
            }

            _position = (int)Math.Min(Length, (long)_position + size);
        }

        var isFirst = _first;
        _first = false;
        var frame = _frames[_next++];
        await NeedAsync(frame.Offset + frame.Size, cancellation).ConfigureAwait(false);
        var decoded = Rendition.Ticks(frame.StartTicks - rendition.EditStart, rendition.Timescale);
        var shown = Rendition.Ticks(frame.StartTicks + frame.CompositionTicks - rendition.EditStart, rendition.Timescale);
        var duration = Rendition.Ticks(frame.DurationTicks, rendition.Timescale);
        if (rendition.Audio is { } audio)
        {
            var adts = audio.Adts(data.Bytes.AsSpan((int)frame.Offset, frame.Size));
            return new MediaFrame(adts, 0, adts.Length, shown, shown, duration, true);
        }

        var picture = StartCodes((int)frame.Offset, frame.Size, isFirst);
        return new MediaFrame(picture, 0, picture.Length, shown, decoded, duration, isFirst);
    }

    /// <summary>MP4 puts a length before each piece of an H.264 frame; Media Foundation's decoder
    /// wants start codes, and the parameter sets ahead of a keyframe.</summary>
    private byte[] StartCodes(int offset, int count, bool key)
    {
        var sets = key ? rendition.ParameterSets : [];
        var prefix = rendition.NalLengthSize;
        var source = data.Bytes.AsSpan(offset, count);
        var pieces = 0;
        for (var at = 0; at + prefix <= count; pieces++) at += prefix + (int)Ebml.Unsigned(source, at, prefix);

        var frame = new byte[sets.Length + count + pieces * (4 - prefix)];
        sets.CopyTo(frame, 0);
        var to = sets.Length;
        for (var at = 0; at + prefix <= count;)
        {
            var length = (int)Ebml.Unsigned(source, at, prefix);
            at += prefix;
            if (length < 0 || at + length > count) throw new InvalidDataException("a bad H.264 frame");
            frame[to + 3] = 1;
            source.Slice(at, length).CopyTo(frame.AsSpan(to + 4));
            to += 4 + length;
            at += length;
        }

        return frame;
    }
}
