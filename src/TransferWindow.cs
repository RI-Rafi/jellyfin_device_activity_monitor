namespace Jellyfin.Plugin.DeviceActivityMonitor;

internal sealed record WindowKey(string Day, string Device, string Name, string Ip);
internal readonly record struct Transfer(long Id, long Start, long End, long Bytes);

// Each live request periodically replaces its own cumulative reading. This keeps a
// long direct play visible without treating each chunk as another HTTP request.
internal sealed class TransferWindow
{
    private const int Limit = 10;
    private readonly List<Transfer> _samples = new(Limit);
    public IReadOnlyList<Transfer> Samples => _samples;

    public void Add(Transfer transfer)
    {
        var index = _samples.FindIndex(t => t.Id == transfer.Id);
        if (index >= 0)
        {
            if (_samples[index].Bytes < transfer.Bytes) _samples[index] = transfer;
            return;
        }
        index = _samples.FindIndex(t => t.Start > transfer.Start ||
            (t.Start == transfer.Start && t.Id > transfer.Id));
        if (index < 0) index = _samples.Count;
        if (_samples.Count == Limit)
        {
            if (index == 0) return;
            _samples.RemoveAt(0);
            index--;
        }
        _samples.Insert(index, transfer);
    }

    public void Merge(IEnumerable<Transfer> samples)
    {
        foreach (var sample in samples) Add(sample);
    }

    // Decimal MB/s. Count overlapping HLS requests' elapsed time only once.
    public double? MegabytesPerSecond()
    {
        long end = 0, ticks = 0, bytes = 0;
        foreach (var sample in _samples)
        {
            bytes += sample.Bytes;
            ticks += Math.Max(0, sample.End - Math.Max(end, sample.Start));
            end = Math.Max(end, sample.End);
        }
        return ticks == 0 ? null : bytes * (TimeSpan.TicksPerSecond / 1_000_000d) / ticks;
    }
}
