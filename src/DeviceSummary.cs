using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

// Keep one accumulator per device even when the dashboard covers years of activity.
internal sealed class DeviceSummary(string id)
{
    private readonly Dictionary<string, long> _ips = new();
    private long _lastTitle;
    private long _lastSnapshot;
    private double _speeds;
    private int _samples;

    public string Id { get; } = id;
    public string Name { get; private set; } = "";
    public bool Connected { get; private set; }
    public string Playing { get; private set; } = "";
    public string Recent { get; private set; } = "";
    public HashSet<string> Users { get; } = new();
    public HashSet<string> Clients { get; } = new();
    public IEnumerable<string> Ips => _ips.OrderByDescending(pair => pair.Value).Select(pair => pair.Key);
    public string ConnectionType => ConnectionClassifier.Classify(Ips.FirstOrDefault());
    public long First { get; private set; } = long.MaxValue;
    public long Last { get; private set; }
    public long LastRequest { get; private set; }
    public long Total { get; private set; }
    public long Media { get; private set; }
    public long Other => Total - Media;
    public double? Speed => _samples == 0 ? null : _speeds / _samples;
    public string? Snapshot { get; private set; }

    public void Add(Record record)
    {
        var device = record.Key.Device;
        var data = record.Data;
        if (data.Last >= Last && device.Name.Length > 0) Name = device.Name;
        if (device.User.Length > 0) Users.Add(device.User);
        if (device.Client.Length > 0) Clients.Add(device.Client);
        if (device.Ip.Length > 0) _ips[device.Ip] = Math.Max(data.Last, _ips.GetValueOrDefault(device.Ip));
        First = Math.Min(First, data.First);
        Last = Math.Max(Last, data.Last);
        LastRequest = Math.Max(LastRequest, data.LastRequest);
        Total += data.Bytes;
        if (record.Key.Kind == "media") Media += data.Bytes;
        if (data.Title.Length > 0 && data.Last > _lastTitle)
        {
            Recent = data.Title;
            _lastTitle = data.Last;
        }
        if (data.Speed.HasValue)
        {
            _samples++;
            _speeds += data.Speed.Value;
        }
        if (data.Snapshot != null && data.Last > _lastSnapshot)
        {
            Snapshot = data.Snapshot;
            _lastSnapshot = data.Last;
        }
    }

    public void UpdateSession(SessionInfo session)
    {
        var playing = session.NowPlayingItem;
        if (!string.IsNullOrEmpty(session.DeviceName)) Name = session.DeviceName;
        Connected = playing != null || session.IsActive;
        Playing = PlaybackMonitor.Title(playing);
        if (playing != null && session.PlayState?.IsPaused == true) Playing = "Paused · " + Playing;
    }
}
