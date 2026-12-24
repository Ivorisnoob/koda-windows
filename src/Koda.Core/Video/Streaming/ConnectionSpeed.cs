namespace Koda.Core.Video.Streaming;

/// <summary>
/// How fast the connection is, from the video's own downloads: a quick average and a slow one,
/// the lower of the two believed, so a drop shows at once and one good moment doesn't.
/// </summary>
public sealed class ConnectionSpeed
{
    private readonly object _gate = new();
    private double _quick, _slow, _quickWeight, _slowWeight;

    /// <summary>Bits a second; 0 until something was measured.</summary>
    public double BitsPerSecond
    {
        get
        {
            lock (_gate)
            {
                return _quickWeight == 0 ? 0 : Math.Min(_quick / _quickWeight, _slow / _slowWeight);
            }
        }
    }

    public void Add(long bytes, TimeSpan took)
    {
        // Small quick answers measure the round trip, not the connection.
        if (took <= TimeSpan.Zero || (bytes < 64 * 1024 && took.TotalSeconds < 0.5)) return;
        var rate = bytes * 8 / took.TotalSeconds;

        // A quick download counts as much as a second-long one: weighed by time alone, a line
        // that recovered would take minutes to outweigh the slow downloads before it.
        var weight = Math.Clamp(took.TotalSeconds, 1, 5);
        lock (_gate)
        {
            var quick = Math.Pow(0.5, weight / 1.5);
            var slow = Math.Pow(0.5, weight / 3);
            _quick = _quick * quick + rate * (1 - quick);
            _quickWeight = _quickWeight * quick + (1 - quick);
            _slow = _slow * slow + rate * (1 - slow);
            _slowWeight = _slowWeight * slow + (1 - slow);
        }
    }

    /// <summary>
    /// The size Auto plays next. Steps up only with some video in hand, and rides out a dip while
    /// there is plenty; without a measurement yet it stays where it is.
    /// </summary>
    /// <param name="ladder">Tallest first.</param>
    /// <param name="ahead">Seconds of video already here.</param>
    public static MediaFormat Choose(IReadOnlyList<MediaFormat> ladder, MediaFormat current, double bitsPerSecond, double ahead)
    {
        if (bitsPerSecond <= 0) return current;
        var fits = ladder.FirstOrDefault(f => f.Needs <= bitsPerSecond * 0.75) ?? ladder[^1];
        if (fits.Bandwidth > current.Bandwidth && ahead < 8) return current;
        if (fits.Bandwidth < current.Bandwidth && ahead > 25) return current;
        return fits;
    }
}
