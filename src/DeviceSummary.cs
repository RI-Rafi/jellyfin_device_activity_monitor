using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

// Keep one accumulator per device even when the dashboard covers years of activity.
internal sealed class DeviceSummary(string id, bool recent)
{
    private readonly Dictionary<string, long> _ips = new();
    private long _lastTitle;
    private long _lastSnapshot;
    private long _savedAt;
    private double? _savedRate;
    private DateTime _activity;
    private readonly TransferWindow _window = new();
    private string? _currentIp;
    private PlaybackReading? _reading;
    private long _playAt;
    private string? _item, _device;
    private bool _matches = true;
    private double? _liveBitrate;

    // Name and IP are display groups only. Raw device IDs stay intact in storage.
    public static string GroupId(string mode, string device, string name, string ip)
    {
        if (mode == "device") return device;
        var identity = string.IsNullOrWhiteSpace(name) ? "id:" + device : "name:" + name.Trim().ToUpperInvariant();
        return mode == "ip" ? ip.Length + ":" + ip + identity : identity;
    }

    public void AddSamples(Transfer[] samples) => _window.Merge(samples);

    public string Id { get; } = id;
    public string Name { get; private set; } = "";
    public bool Connected { get; private set; }
    public string Playing { get; private set; } = "";
    public string Recent { get; private set; } = "";
    public HashSet<string> Users { get; } = new();
    public HashSet<string> Clients { get; } = new();
    public IEnumerable<string> Ips => _ips.OrderByDescending(pair => pair.Value).Select(pair => pair.Key);
    public string? CurrentIp => _currentIp ?? Ips.FirstOrDefault();
    public string ConnectionType => ConnectionClassifier.Classify(CurrentIp);
    public long First { get; private set; } = long.MaxValue;
    public long Last { get; private set; }
    public long LastRequest { get; private set; }
    public long Total { get; private set; }
    public long Media { get; private set; }
    public long Other => Total - Media;
    public double? Speed => recent ? _window.MegabytesPerSecond() ?? _savedRate : _matches ? _reading?.Speed : null;
    public int SampleCount => recent ? _window.Samples.Count : _matches ? _reading?.Count ?? 0 : 0;
    public double? Bitrate => !_matches || (recent && (_window.Samples.Count == 0 || Playing.Length == 0 || _reading?.Count is null or 0)) ? null : Playing.Length > 0 ? _liveBitrate : _reading?.Bitrate;
    public bool Paused { get; private set; }
    public long? PositionTicks { get; private set; }
    public long? RuntimeTicks { get; private set; }
    public long DisconnectedAt { get; set; }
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
        if (record.Key.Kind == "play" && data.First >= _playAt)
        {
            _playAt = data.First;
            _item = record.Key.Item;
            _device = device.Id;
            _reading = data.Reading;
        }
        if (data.SavedRate != null && data.Last >= _savedAt)
        {
            _savedAt = data.Last;
            _savedRate = data.SavedRate;
        }
        if (data.Snapshot != null && data.Last > _lastSnapshot)
        {
            Snapshot = data.Snapshot;
            _lastSnapshot = data.Last;
        }
    }

    public void UpdateSession(SessionInfo session, PlaybackMonitor monitor)
    {
        var playing = session.NowPlayingItem;
        if (playing == null && !session.IsActive) return;
        if (Name.Length == 0) Name = Device.DisplayName(session.DeviceName);
        Connected = true;
        if (session.LastActivityDate >= _activity)
        {
            _activity = session.LastActivityDate;
            var ip = Device.Address(session.RemoteEndPoint);
            if (ip.Length != 0) _currentIp = ip;
        }
        if (playing == null || Playing.Length > 0) return;
        Playing = PlaybackMonitor.Title(playing);
        Paused = session.PlayState?.IsPaused == true;
        if (Paused) Playing = "Paused · " + Playing;
        PositionTicks = session.PlayState?.PositionTicks;
        RuntimeTicks = playing.RunTimeTicks ?? session.FullNowPlayingItem?.RunTimeTicks;
        var current = Plugin.Options?.ShowSpeed == true ? monitor.Current(session) : null;
        _matches = current != null || (_item == playing.Id.ToString("N") && _device == session.DeviceId);
        _reading = current ?? _reading;
        _liveBitrate = PlaybackMonitor.Bitrate(session, _reading?.Bitrate ?? session.FullNowPlayingItem?.TotalBitrate);
    }
}
