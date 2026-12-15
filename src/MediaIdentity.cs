using Jellyfin.Data.Queries;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

// Native players can fetch the video separately from their signed-in control requests.
// This code only attributes bytes already written. It never changes Jellyfin authentication.
internal sealed class MediaIdentity(IDeviceManager devices, ISessionManager sessions, ActivityStore store, PlaybackMonitor playback)
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Device, string Item, string Ip), Hint> _recent = new();
    private sealed record Hint(Device Device, long Until, int Generation);

    public void Remember(Device device, string item)
    {
        if (item.Length == 0 || device.Ip.Length == 0) return;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            foreach (var k in _recent.Where(kv => kv.Value.Until < now).Select(kv => kv.Key).ToArray())
                _recent.Remove(k);
            _recent[(device.Id, item, device.Ip)] = new(device, now + 90_000, store.Generation);
        }
    }

    public Device? Resolve(HttpRequest request, string item, string ip)
    {
        // Match only an existing Jellyfin device login. Never store a token or log a URL.
        var query = request.Query;
        var token = query["ApiKey"].FirstOrDefault() ?? query["api_key"].FirstOrDefault()
            ?? request.Headers["X-Emby-Token"].FirstOrDefault() ?? request.Headers["X-MediaBrowser-Token"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(token))
        {
            var known = devices.GetDevices(new DeviceQuery { AccessToken = token }).Items.FirstOrDefault();
            if (known == null || string.IsNullOrWhiteSpace(known.DeviceId) || known.UserId == Guid.Empty) return null;
            var session = sessions.Sessions.FirstOrDefault(s => s.DeviceId == known.DeviceId && s.UserId == known.UserId);
            return new(known.DeviceId, session?.DeviceName ?? known.DeviceName, session?.UserName ?? "", known.AppName, ip);
        }

        // Reconcile headerless players with a signed-in playback negotiation or active play.
        // A shared IP (e.g. a proxy), a name or a query device ID alone is insufficient.
        if (item.Length == 0 || ip.Length == 0) return null;
        var requested = query["DeviceId"].FirstOrDefault();
        var playId = query["PlaySessionId"].FirstOrDefault();
        if (!string.IsNullOrEmpty(playId) && playback.MatchPlay(playId, item, ip) is { } playing)
            return string.IsNullOrEmpty(requested) || requested == playing.Id ? playing : null;
        var matches = new Dictionary<string, Device>();
        lock (_gate)
        {
            foreach (var (key, hint) in _recent)
                if (key.Ip == ip && key.Item == item && hint.Generation == store.Generation &&
                    hint.Until >= Environment.TickCount64)
                    matches[key.Device] = hint.Device;
        }
        foreach (var session in sessions.Sessions)
        {
            if (session.UserId == Guid.Empty || string.IsNullOrWhiteSpace(session.DeviceId)
                || session.NowPlayingItem?.Id.ToString("N") != item || Device.Address(session.RemoteEndPoint) != ip) continue;
            matches[session.DeviceId] = new(session.DeviceId, session.DeviceName ?? "", session.UserName ?? "",
                session.Client ?? "", ip);
        }
        if (!string.IsNullOrEmpty(requested)) return matches.GetValueOrDefault(requested);
        return matches.Count == 1 ? matches.Values.First() : null;
    }
}
