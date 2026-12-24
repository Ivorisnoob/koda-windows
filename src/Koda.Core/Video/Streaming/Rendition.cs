using System.Buffers.Binary;
using Koda.Core.InnerTube;
using Koda.Core.Playback;

namespace Koda.Core.Video.Streaming;

/// <summary>One picture or sound file of a video, as the <c>/player</c> answer lists it.</summary>
/// <param name="Codec">The codecs string: <c>vp9</c>, <c>avc1.640028</c>, <c>mp4a.40.2</c>.</param>
/// <param name="IndexEnd">The last byte of the index; the file's head (setup, then index) is 0 to here.</param>
public sealed record MediaFormat(int Itag, string Codec, string Url, int Width, int Height, int Fps,
    int Bandwidth, long Length, long IndexStart, long IndexEnd, string Modified = "", int Average = 0)
{
    /// <summary>What a connection has to carry, in bits a second. <see cref="Bandwidth"/> is the
    /// file's peak, often twice its average, and a minute of read-ahead evens the peaks out.</summary>
    public int Needs => Average > 0 ? (int)Math.Min(Bandwidth, Math.Max(Average * 1.25, Bandwidth * 0.6)) : Bandwidth;

    public bool IsVp9 => Codec == "vp9";

    /// <summary>The picture's lines: the shorter side, so a portrait video reads as its real quality.</summary>
    public int Lines => Math.Min(Width, Height);

    /// <summary>The same file under a newer signature: its bytes and offsets still hold.</summary>
    public bool IsSameFile(MediaFormat other) =>
        Itag == other.Itag && Length == other.Length && Modified == other.Modified;

    /// <summary>Null when the format has no plain URL, length or index to read it by.</summary>
    public static MediaFormat? From(Json format)
    {
        if (format["url"].NonEmpty is not { } url
            || !long.TryParse(format["contentLength"].String, out var length) || length <= 0
            || !long.TryParse(format["indexRange"]["start"].String, out var indexStart)
            || !long.TryParse(format["indexRange"]["end"].String, out var indexEnd)
            || indexEnd <= indexStart || indexEnd >= length)
        {
            return null;
        }

        var mime = format["mimeType"].String ?? "";
        var at = mime.IndexOf("codecs=\"", StringComparison.Ordinal);
        if (at < 0) return null;
        return new MediaFormat(format["itag"].Int ?? 0, mime[(at + 8)..].TrimEnd('"'), url,
            format["width"].Int ?? 0, format["height"].Int ?? 0, format["fps"].Int ?? 0,
            format["bitrate"].Int ?? 0, length, indexStart, indexEnd, format["lastModified"].String ?? "", format["averageBitrate"].Int ?? 0);
    }
}

/// <summary>A stretch of the file that starts on a keyframe. Times are 100 ns ticks.</summary>
public readonly record struct MediaSegment(long Offset, int Length, long Start, long Duration)
{
    public long End => Start + Duration;
}

/// <summary>
/// A <see cref="MediaFormat"/> with its head read: where every segment is and when it plays, and
/// what a decoder needs before the first frame. YouTube's VP9 is WebM (Cues), its H.264 and AAC
/// are fragmented MP4 (sidx); past this class both are a list of segments.
/// </summary>
public sealed class Rendition
{
    public required MediaFormat Format { get; init; }
    public required MediaSegment[] Segments { get; init; }

    /// <summary>WebM's unit of time, in nanoseconds.</summary>
    internal long TimecodeScale { get; init; } = 1_000_000;

    internal uint Timescale { get; init; } = 1;
    internal uint DefaultDuration { get; init; }
    internal uint DefaultSize { get; init; }

    /// <summary>Where the edit list says the picture starts, in <see cref="Timescale"/> units.</summary>
    internal long EditStart { get; init; }

    /// <summary>H.264's parameter sets with start codes, sent ahead of every keyframe.</summary>
    internal byte[] ParameterSets { get; init; } = [];
    internal int NalLengthSize { get; init; } = 4;
    internal Fmp4Audio.AudioConfig? Audio { get; init; }

    public int SampleRate => Audio?.SampleRate ?? 0;
    public int Channels => Audio?.Channels ?? 0;

    public long Duration => Segments[^1].End;

    /// <summary>The segment playing at <paramref name="ticks"/>; the first or last past either end.</summary>
    public int SegmentAt(long ticks)
    {
        int low = 0, high = Segments.Length - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Segments[middle].Start <= ticks) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    /// <summary>Whether play can cross from one to the other at any segment's start: YouTube cuts
    /// a codec's sizes at the same places.</summary>
    public bool IsAlignedWith(Rendition other)
    {
        if (Segments.Length != other.Segments.Length) return false;
        for (var i = 0; i < Segments.Length; i++)
        {
            if (Math.Abs(Segments[i].Start - other.Segments[i].Start) > 200_000) return false;
        }

        return true;
    }

    /// <param name="head">The file from its first byte to <see cref="MediaFormat.IndexEnd"/>.</param>
    public static Rendition Parse(MediaFormat format, byte[] head) =>
        head.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(head) == Ebml.Header
            ? ParseWebM(format, head)
            : ParseMp4(format, head);

    private static Rendition ParseWebM(MediaFormat format, byte[] head)
    {
        var position = 0;
        if (!Ebml.TryElement(head, ref position, out _, out var size)) throw Bad("no EBML header");
        position += (int)size;
        if (!Ebml.TryElement(head, ref position, out var id, out _) || id != Ebml.Segment) throw Bad("no segment");

        // Cue positions count from here.
        long origin = position;
        long scale = 1_000_000;
        double duration = 0;
        var cues = new List<(long Time, long Position)>();
        while (position < head.Length && Ebml.TryElement(head, ref position, out id, out size))
        {
            // The Segment's own Void or Cluster may run past the head; nothing after it is wanted.
            var end = (int)Math.Min(head.Length, position + Math.Max(0, size));
            if (id == Ebml.Info)
            {
                for (var p = position; p < end && Ebml.TryElement(head, ref p, out var child, out var length); p += (int)length)
                {
                    if (child == Ebml.TimecodeScale) scale = Ebml.Unsigned(head, p, (int)length);
                    else if (child == Ebml.Duration) duration = Ebml.Float(head, p, (int)length);
                }
            }
            else if (id == Ebml.Cues)
            {
                ReadCues(head, position, end, cues);
            }

            position = end;
        }

        if (cues.Count == 0) throw Bad("no cues");
        var total = (long)(duration * scale / 100);
        var segments = new MediaSegment[cues.Count];
        for (var i = 0; i < cues.Count; i++)
        {
            var offset = origin + cues[i].Position;
            var start = cues[i].Time * scale / 100;
            var last = i + 1 == cues.Count;
            var next = last ? format.Length : origin + cues[i + 1].Position;
            var until = last ? Math.Max(total, start + 1) : cues[i + 1].Time * scale / 100;
            segments[i] = Segment(format, offset, next - offset, start, until - start);
        }

        return new Rendition { Format = format, Segments = segments, TimecodeScale = scale };
    }

    private static void ReadCues(byte[] head, int position, int end, List<(long, long)> cues)
    {
        while (position < end && Ebml.TryElement(head, ref position, out var id, out var size))
        {
            var stop = position + (int)size;
            if (id == Ebml.CuePoint)
            {
                long time = 0, at = -1;
                for (var p = position; p < stop && Ebml.TryElement(head, ref p, out var child, out var length); p += (int)length)
                {
                    if (child == Ebml.CueTime) time = Ebml.Unsigned(head, p, (int)length);
                    if (child != Ebml.CueTrackPositions) continue;
                    var inner = p + (int)length;
                    for (var q = p; q < inner && Ebml.TryElement(head, ref q, out var leaf, out var leafSize); q += (int)leafSize)
                    {
                        if (leaf == Ebml.CueClusterPosition) at = Ebml.Unsigned(head, q, (int)leafSize);
                    }
                }

                if (at >= 0 && (cues.Count == 0 || cues[^1].Item2 < at)) cues.Add((time, at));
            }

            position = stop;
        }
    }

    private static Rendition ParseMp4(MediaFormat format, byte[] head)
    {
        ReadOnlyMemory<byte> file = head;
        var moov = Fmp4Audio.Find(file, "moov") ?? throw Bad("no moov box");
        var sidx = Fmp4Audio.Find(file, "sidx") ?? throw Bad("no sidx box");
        var (timescale, _) = Fmp4Audio.MediaTime(moov);
        var (defaultDuration, defaultSize) = Fmp4Audio.TrackDefaults(moov, 0);
        var stsd = Fmp4Audio.Find(moov, "trak", "mdia", "minf", "stbl", "stsd") ?? throw Bad("no stsd");

        var fragments = Fmp4Audio.FragmentsFromSidx(sidx.Span, format.IndexEnd + 1, timescale, out var total);
        if (fragments.Count == 0) throw Bad("no fragments");
        var segments = new MediaSegment[fragments.Count];
        for (var i = 0; i < segments.Length; i++)
        {
            var last = i + 1 == segments.Length;
            var next = last ? format.Length : fragments[i + 1].Offset;
            var start = Ticks(fragments[i].StartTicks, timescale);
            var until = Ticks(last ? total : fragments[i + 1].StartTicks, timescale);
            segments[i] = Segment(format, fragments[i].Offset, next - fragments[i].Offset, start, until - start);
        }

        var isAudio = format.Codec.StartsWith("mp4a", StringComparison.Ordinal);
        var (sets, nal) = isAudio ? ([], 4) : ParameterSetsOf(stsd.Span);
        return new Rendition
        {
            Format = format,
            Segments = segments,
            Timescale = timescale,
            DefaultDuration = defaultDuration,
            DefaultSize = defaultSize,
            EditStart = isAudio ? 0 : EditStartOf(moov),
            ParameterSets = sets,
            NalLengthSize = nal,
            Audio = isAudio ? Fmp4Audio.AudioConfig.FromStsd(stsd.Span) : null,
        };
    }

    internal static long Ticks(long units, uint timescale) => (long)((decimal)units * TimeSpan.TicksPerSecond / timescale);

    private static MediaSegment Segment(MediaFormat format, long offset, long length, long start, long duration)
    {
        if (length <= 0 || length > int.MaxValue / 2 || offset < 0 || offset + length > format.Length)
            throw Bad($"a segment outside the file at {offset}");
        return new MediaSegment(offset, (int)length, start, Math.Max(1, duration));
    }

    /// <summary>With B-frames the first picture is shown after the first is decoded, and the edit
    /// list takes that delay back out; without it the picture trails the sound.</summary>
    private static long EditStartOf(ReadOnlyMemory<byte> moov)
    {
        if (Fmp4Audio.Find(moov, "trak", "edts", "elst") is not { } elst || elst.Length < 20) return 0;
        var span = elst.Span;
        if (BinaryPrimitives.ReadUInt32BigEndian(span[4..]) != 1) return 0;
        var start = span[0] == 1
            ? elst.Length >= 24 ? BinaryPrimitives.ReadInt64BigEndian(span[16..]) : 0
            : BinaryPrimitives.ReadInt32BigEndian(span[12..]);
        return Math.Max(0, start);
    }

    private static (byte[] Sets, int NalLength) ParameterSetsOf(ReadOnlySpan<byte> stsd)
    {
        var at = stsd.IndexOf("avcC"u8);
        if (at < 0) throw Bad("not an H.264 track");
        var config = stsd[(at + 4)..];
        var sets = new List<byte>();
        var position = 5;
        foreach (var mask in new[] { 0x1F, 0xFF })
        {
            for (var count = config[position++] & mask; count > 0; count--)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(config[position..]);
                sets.AddRange([0, 0, 0, 1]);
                sets.AddRange(config.Slice(position + 2, length));
                position += 2 + length;
            }
        }

        return ([.. sets], (config[4] & 3) + 1);
    }

    private static InvalidDataException Bad(string what) => new(what);
}

/// <summary>The few EBML pieces YouTube's WebM uses.</summary>
internal static class Ebml
{
    public const uint Header = 0x1A45DFA3, Segment = 0x18538067, Info = 0x1549A966, Cues = 0x1C53BB6B,
        Cluster = 0x1F43B675, TimecodeScale = 0x2AD7B1, Duration = 0x4489, CuePoint = 0xBB, CueTime = 0xB3,
        CueTrackPositions = 0xB7, CueClusterPosition = 0xF1, Timecode = 0xE7, SimpleBlock = 0xA3,
        BlockGroup = 0xA0, Block = 0xA1, ReferenceBlock = 0xFB;

    /// <summary>The longest an element's id and size can be.</summary>
    public const int MostHeader = 12;

    /// <summary>Reads an id and size, leaving <paramref name="position"/> at the element's body.
    /// The size is -1 for one written as unknown.</summary>
    public static bool TryElement(ReadOnlySpan<byte> bytes, ref int position, out uint id, out long size)
    {
        id = 0;
        size = 0;
        if (position >= bytes.Length) return false;
        var idLength = System.Numerics.BitOperations.LeadingZeroCount((uint)bytes[position]) - 24 + 1;
        if (idLength > 4 || position + idLength >= bytes.Length) return false;
        for (var i = 0; i < idLength; i++) id = (id << 8) | bytes[position + i];

        var at = position + idLength;
        var sizeLength = System.Numerics.BitOperations.LeadingZeroCount((uint)bytes[at]) - 24 + 1;
        if (sizeLength > 8 || at + sizeLength > bytes.Length) return false;
        size = bytes[at] & (0xFF >> sizeLength);
        for (var i = 1; i < sizeLength; i++) size = (size << 8) | bytes[at + i];
        if (size == (1L << (7 * sizeLength)) - 1) size = -1;
        position = at + sizeLength;
        return true;
    }

    public static long Unsigned(ReadOnlySpan<byte> bytes, int at, int length)
    {
        long value = 0;
        foreach (var b in bytes.Slice(at, length)) value = (value << 8) | b;
        return value;
    }

    public static double Float(ReadOnlySpan<byte> bytes, int at, int length) => length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(bytes[at..]),
        8 => BinaryPrimitives.ReadDoubleBigEndian(bytes[at..]),
        _ => 0,
    };
}
