using System.Text.Json;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

internal sealed class PlaybackMonitor(
    ISessionManager sessions, ActivityStore store, IServiceProvider services,
    IPluginManager plugins, ILogger<PlaybackMonitor> logger) : BackgroundService
{
    private sealed record Start(ActivityKey Key, long At, int Generation, string Session,
        PlaybackRate Rate, double? SourceBitrate, SessionInfo? Info);
    private sealed record Early(PlaybackRate Rate, long Last, int Generation);
    private readonly Dictionary<(string Device, string Item, string Session), Early> _early = new();
    private readonly Dictionary<string, long> _ended = new();
    private HashSet<string> _connected = new();
    private readonly Dictionary<string, Start> _starts = new();
    private static readonly Guid ResourceId = new("af7866df-a71e-4a60-a094-3d2f3035543b");
    private IPlugin? Resource => plugins.GetPlugin(ResourceId)?.Instance;
    public bool HasResourceMonitor => Resource != null;

    public static string Title(BaseItemDto? item) => string.IsNullOrWhiteSpace(item?.SeriesName)
        ? item?.Name ?? ""
        : $"{item.SeriesName} · S{item.ParentIndexNumber:00}E{item.IndexNumber:00} · {item.Name}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        sessions.SessionStarted += OnSession;
        sessions.SessionEnded += OnEnd;
        sessions.PlaybackStart += OnStart;
        sessions.PlaybackStopped += OnStop;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Save();
                if (Plugin.Options?.Enabled != true)
                {
                    lock (_starts)
                    {
                        _connected.Clear();
                        _ended.Clear();
                        _starts.Clear();
                        _early.Clear();
                    }
                    continue;
                }
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var live = sessions.Sessions.Where(s => s.UserId != Guid.Empty && (s.IsActive || s.NowPlayingItem != null))
                    .Select(s => s.DeviceId).ToHashSet();
                lock (_starts)
                {
                    foreach (var id in _connected)
                        if (!live.Contains(id)) _ended.TryAdd(id, now);
                    foreach (var id in _ended.Where(p => p.Value <= now - 60_000 || live.Contains(p.Key)).Select(p => p.Key).ToArray())
                        _ended.Remove(id);
                    _connected = live;
                    foreach (var key in _early.Where(p => p.Value.Last < now - 90_000).Select(p => p.Key).ToArray())
                        _early.Remove(key);
                    var stale = now - 86_400_000;
                    foreach (var key in _starts.Where(pair => pair.Value.At < stale).Select(pair => pair.Key).ToArray())
                        _starts.Remove(key);
                }
            }
        }
        finally
        {
            sessions.SessionStarted -= OnSession;
            sessions.SessionEnded -= OnEnd;
            sessions.PlaybackStart -= OnStart;
            sessions.PlaybackStopped -= OnStop;
            Save();
        }
    }

    private void Save()
    {
        try { store.Flush(); }
        catch (Exception error) { logger.LogError(error, "Could not save device activity. Will retry pending counts."); }
    }

    private void OnSession(object? sender, SessionEventArgs args)
    {
        var session = args.SessionInfo;
        if (Plugin.Options?.Enabled != true || string.IsNullOrEmpty(session.DeviceId) || session.UserId == Guid.Empty) return;
        lock (_starts)
        {
            _connected.Add(session.DeviceId);
            _ended.Remove(session.DeviceId);
        }
        var generation = store.Generation;
        var device = new Device(session.DeviceId, session.DeviceName ?? "", session.UserName ?? "",
            session.Client ?? "", Device.Address(session.RemoteEndPoint));
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Record(new(ActivityKey.Today, device, "other", ""), new Entry { First = at, Last = at }, generation);
    }

    private void OnEnd(object? sender, SessionEventArgs args)
    {
        var id = args.SessionInfo.DeviceId;
        if (Plugin.Options?.Enabled != true || string.IsNullOrEmpty(id)) return;
        lock (_starts)
        {
            _connected.Remove(id);
            _ended[id] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_starts.TryGetValue(id, out var start) && start.Info?.Id == args.SessionInfo.Id)
                _starts.Remove(id);
        }
    }

    public long DisconnectedAt(string device)
    {
        lock (_starts) return _ended.GetValueOrDefault(device);
    }

    private void OnStop(object? sender, PlaybackStopEventArgs args)
    {
        if (string.IsNullOrEmpty(args.DeviceId)) return;
        lock (_starts)
        {
            if (_starts.TryGetValue(args.DeviceId, out var start) && start.Session == (args.PlaySessionId ?? ""))
                _starts.Remove(args.DeviceId);
        }
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs args)
    {
        var settings = Plugin.Options;
        if (settings?.Enabled != true || string.IsNullOrEmpty(args.DeviceId)) return;
        var device = new Device(args.DeviceId, args.DeviceName ?? "", args.Session?.UserName ?? "",
            args.ClientName ?? "", Device.Address(args.Session?.RemoteEndPoint));
        var item = args.Item?.Id ?? args.MediaInfo?.Id ?? Guid.Empty;
        var key = new ActivityKey(ActivityKey.Today, device, "play", item.ToString("N"), Guid.NewGuid().ToString("N"));
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var generation = store.Generation;
        var session = args.PlaySessionId ?? "";
        var title = Title(args.MediaInfo ?? args.Session?.NowPlayingItem);
        var source = settings.ShowSpeed ? SourceBitrate(args) : null;
        Start start;
        lock (_starts)
        {
            if (_starts.TryGetValue(device.Id, out var previous) && previous.Generation == generation
                && previous.Key.Item == key.Item && previous.Session.Length > 0 && previous.Session == session) return;
            // Native clients can request data before sending the playback notification.
            if (!_early.Remove((device.Id, key.Item, session), out var early))
                _early.Remove((device.Id, key.Item, ""), out early);
            var rate = settings.ShowSpeed && early?.Generation == generation && early.Last >= at - 90_000
                ? early.Rate : new PlaybackRate();
            start = new Start(key, at, generation, session, rate, source, args.Session);
            _starts[device.Id] = start;
            store.Record(key, new Entry
            {
                First = at, Last = at, Title = title.Length > 0 ? title : args.Item?.Name ?? "Playback",
                Reading = settings.ShowSpeed ? rate.Read(Bitrate(args.Session, source)) : null
            }, generation);
        }
        if (settings.ShowSnapshot) _ = Task.Run(() => CaptureAsync(start));
    }

    private static double? SourceBitrate(PlaybackProgressEventArgs args)
    {
        var media = args.MediaInfo ?? args.Session?.NowPlayingItem;
        var source = media?.MediaSources?.FirstOrDefault(s => s.Id == args.MediaSourceId)
            ?? media?.MediaSources?.FirstOrDefault();
        if (source?.Bitrate is > 0) return source.Bitrate;
        if (args.Item?.TotalBitrate is > 0) return args.Item.TotalBitrate;
        var ticks = source?.RunTimeTicks ?? media?.RunTimeTicks ?? args.Item?.RunTimeTicks;
        var size = source?.Size ?? args.Item?.Size;
        return ticks > 0 && size > 0 ? size * 8d * TimeSpan.TicksPerSecond / ticks : null;
    }

    public static double? Bitrate(SessionInfo? session, double? source)
    {
        if (session?.PlayState?.PlayMethod != PlayMethod.Transcode) return source;
        var output = session.TranscodingInfo?.Bitrate;
        return output > 0 ? output : null;
    }

    // A request keeps its original accumulator even when another episode starts.
    public PlaybackRate Measure(ActivityKey key, string playId, int generation, Transfer transfer,
        long delta, PlaybackRate? existing)
    {
        lock (_starts)
        {
            var id = key.Device.Id;
            _starts.TryGetValue(id, out var start);
            var matches = start != null && start.Generation == generation && start.Key.Item == key.Item &&
                (playId.Length == 0 || start.Session.Length == 0 || start.Session == playId);
            var rate = existing;
            if (matches) rate ??= start!.Rate;
            else
            {
                var hint = (id, key.Item, playId);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (_early.TryGetValue(hint, out var early) && early.Generation == generation && early.Last >= now - 90_000)
                    rate ??= early.Rate;
                rate ??= new PlaybackRate();
                if (existing == null || early?.Rate == existing) _early[hint] = new(rate, now, generation);
            }
            rate!.Add(transfer.Start, transfer.End, delta, existing == null);
            if (matches && start!.Rate == rate)
                store.Record(start.Key, new Entry { First = start.At, Last = start.At,
                    Reading = rate.Read(Bitrate(start.Info, start.SourceBitrate)) }, generation);
            return rate;
        }
    }

    // A session can cross midnight or share a display name with a different device.
    // Prefer its own rate to a historical reading from another play in the group.
    public PlaybackReading? Current(SessionInfo session)
    {
        lock (_starts)
        {
            if (!_starts.TryGetValue(session.DeviceId, out var start) || start.Generation != store.Generation ||
                start.Key.Item != session.NowPlayingItem?.Id.ToString("N")) return null;
            return start.Rate.Read(Bitrate(session, start.SourceBitrate ?? session.FullNowPlayingItem?.TotalBitrate));
        }
    }

    public Device? MatchPlay(string playId, string item, string ip)
    {
        lock (_starts)
        {
            Device? found = null;
            foreach (var start in _starts.Values)
            {
                if (start.Generation != store.Generation || start.Session != playId ||
                    start.Key.Item != item || start.Key.Device.Ip != ip) continue;
                if (found != null) return null;
                found = start.Key.Device;
            }
            return found;
        }
    }

    // Use the optional plugin's existing sampler and enabled metric flags. No loopback
    // requests, user credentials, duplicate hardware collectors or hard assembly reference.
    private async Task CaptureAsync(Start start)
    {
        try
        {
            if (Resource is not IHasPluginConfiguration monitor) return;
            var config = monitor.Configuration;
            bool Enabled(string name) => config.GetType().GetProperty(name)?.GetValue(config) is true;
            if (!Enabled("Enabled")) return;
            var type = monitor.GetType().Assembly.GetType("Jellyfin.Plugin.ResourceMonitor.Services.HardwareMonitorService");
            if (type == null || services.GetService(type) is not { } service) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var call = type.GetMethod("GetSnapshotAsync")!.Invoke(service,
                [TimeSpan.FromSeconds(1), Enabled("DiskReadEnabled"), Enabled("CpuTemperatureEnabled"), timeout.Token])!;
            var task = (Task)call.GetType().GetMethod("AsTask")!.Invoke(call, null)!;
            await task.WaitAsync(timeout.Token);
            var result = task.GetType().GetProperty("Result")!.GetValue(task);
            var metrics = JsonSerializer.SerializeToElement(result).GetProperty("Metrics");
            var readings = new Dictionary<string, string>();
            foreach (var entry in metrics.EnumerateObject())
            {
                var selected = entry.Name switch
                {
                    "cpu.system" => Enabled("CpuEnabled"),
                    "cpu.temperature" => Enabled("CpuTemperatureEnabled"),
                    "memory.percent" or "memory.total" or "memory.used" => Enabled("MemoryEnabled"),
                    "network.download" => Enabled("DownloadEnabled"),
                    "network.upload" => Enabled("UploadEnabled"),
                    "disk.read" => Enabled("DiskReadEnabled"),
                    "gpu.utilization" => Enabled("GpuEnabled"),
                    "gpu.integrated.utilization" => Enabled("IntegratedGpuEnabled"),
                    "gpu.integrated.3d" => Enabled("IntegratedGpuEnabled") && Enabled("IntegratedGpu3dEnabled"),
                    "gpu.integrated.decoder" => Enabled("IntegratedGpuEnabled") && Enabled("IntegratedGpuDecoderEnabled"),
                    "gpu.integrated.encoder" => Enabled("IntegratedGpuEnabled") && Enabled("IntegratedGpuEncoderEnabled"),
                    _ => false
                };
                if (!selected || entry.Value.GetProperty("Value").ValueKind != JsonValueKind.Number) continue;
                var number = entry.Value.GetProperty("Value").GetDouble();
                var unit = entry.Value.GetProperty("Unit").GetString();
                readings[entry.Name] = unit switch
                {
                    "bytes" => $"{number / 1e9:0.##} GB",
                    "bytes/s" => $"{number / 1e6:0.##} MB/s",
                    _ => $"{number:0.##} {unit}"
                };
            }
            if (Plugin.Options?.ShowSnapshot == true && readings.Count > 0)
                store.Record(start.Key, new Entry { First = start.At, Last = start.At, Snapshot = JsonSerializer.Serialize(readings) }, start.Generation);
        }
        catch (Exception error) { logger.LogDebug(error, "Optional Resource Monitor snapshot unavailable"); }
    }
}
