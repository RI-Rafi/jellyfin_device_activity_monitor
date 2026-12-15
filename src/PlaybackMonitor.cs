using System.Text.Json;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

internal sealed class PlaybackMonitor(
    ISessionManager sessions, ActivityStore store, IServiceProvider services,
    IPluginManager plugins, ILogger<PlaybackMonitor> logger) : BackgroundService
{
    private sealed record Start(ActivityKey Key, long At, int Generation, string Session, bool Claimed = false, bool Completed = false);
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
        sessions.PlaybackStart += OnStart;
        sessions.PlaybackStopped += OnStop;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Save();
                lock (_starts)
                {
                    var stale = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
                    foreach (var key in _starts.Where(pair => pair.Value.At < stale).Select(pair => pair.Key).ToArray())
                        _starts.Remove(key);
                }
            }
        }
        finally
        {
            sessions.SessionStarted -= OnSession;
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
        var generation = store.Generation;
        var device = new Device(session.DeviceId, session.DeviceName ?? "", session.UserName ?? "",
            session.Client ?? "", session.RemoteEndPoint ?? "");
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Record(new(ActivityKey.Today, device, "other", ""), new Entry { First = at, Last = at }, generation);
    }

    private void OnStop(object? sender, PlaybackStopEventArgs args)
    {
        if (string.IsNullOrEmpty(args.DeviceId)) return;
        lock (_starts)
        {
            if (_starts.TryGetValue(args.DeviceId, out var start) && start.Session == args.PlaySessionId)
                _starts.Remove(args.DeviceId);
        }
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs args)
    {
        var settings = Plugin.Options;
        if (settings?.Enabled != true || string.IsNullOrEmpty(args.DeviceId)) return;
        var device = new Device(args.DeviceId, args.DeviceName ?? "", args.Session?.UserName ?? "",
            args.ClientName ?? "", args.Session?.RemoteEndPoint ?? "");
        var item = args.Item?.Id ?? args.MediaInfo?.Id ?? Guid.Empty;
        var key = new ActivityKey(ActivityKey.Today, device, "play", item.ToString("N"), Guid.NewGuid().ToString("N"));
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var start = new Start(key, at, store.Generation, args.PlaySessionId ?? "");
        lock (_starts)
        {
            if (_starts.TryGetValue(device.Id, out var previous) && previous.Generation == start.Generation
                && previous.Key.Item == key.Item && previous.Session.Length > 0 && previous.Session == start.Session) return;
            _starts[device.Id] = start;
        }
        var title = Title(args.MediaInfo ?? args.Session?.NowPlayingItem);
        store.Record(key, new Entry { First = at, Last = at, Title = title.Length > 0 ? title : args.Item?.Name ?? "Playback" }, start.Generation);
        if (settings.ShowSnapshot) _ = Task.Run(() => CaptureAsync(start));
    }

    public string? Claim(string device)
    {
        lock (_starts)
        {
            if (!_starts.TryGetValue(device, out var start) || start.Claimed || start.Generation != store.Generation
                || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - start.At > 15000) return null;
            _starts[device] = start with { Claimed = true };
            return start.Key.Play;
        }
    }

    public bool Finish(string device, string id, double milliseconds)
    {
        lock (_starts)
        {
            if (!_starts.TryGetValue(device, out var start) || !start.Claimed || start.Completed || start.Key.Play != id
                || start.Generation != store.Generation || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - start.At > 45000
                || !double.IsFinite(milliseconds) || milliseconds is < 0.1 or > 30000) return false;
            _starts[device] = start with { Completed = true };
            store.Record(start.Key, new Entry { First = start.At, Last = start.At, Speed = 8000d / milliseconds }, start.Generation);
            return true;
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
