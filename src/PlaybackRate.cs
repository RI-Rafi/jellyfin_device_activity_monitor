using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

// Only this compact total is persisted, once per play. Traffic bytes remain on media rows.
internal sealed record PlaybackReading(long Bytes, long Ticks, int Count, double? Bitrate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SavedSpeed = null)
{
    [JsonIgnore]
    public double? Speed => SavedSpeed ?? (Ticks > 0 ? Bytes * (TimeSpan.TicksPerSecond / 1_000_000d) / Ticks : null);
}

internal sealed class PlaybackRate
{
    private long _bytes, _ticks;
    private int _requests;
    // Disjoint intervals for the current play only. Most writes extend the last interval.
    // A delayed first write can bridge older segments, so merge backwards from the end.
    private readonly List<(long Start, long End)> _intervals = new();

    public void Add(long start, long end, long delta, bool first)
    {
        if (first) _requests++;
        _bytes += delta;
        var i = _intervals.Count;
        while (i > 0 && _intervals[i - 1].Start > end) i--;
        var right = i;
        while (i > 0 && _intervals[i - 1].End >= start)
        {
            var previous = _intervals[--i];
            _ticks -= previous.End - previous.Start;
            start = Math.Min(start, previous.Start);
            end = Math.Max(end, previous.End);
        }
        _intervals.RemoveRange(i, right - i);
        _intervals.Insert(i, (start, end));
        _ticks += end - start;
    }

    public PlaybackReading Read(double? bitrate) => new(_bytes, _ticks, _requests, bitrate);
}
