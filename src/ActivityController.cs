using System.Globalization;
using System.Text;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

[ApiController]
[Route("DeviceActivityMonitor")]
[Authorize]
public sealed class ActivityController(IServiceProvider provider, ISessionManager sessions) : ControllerBase
{
    private readonly ActivityStore _store = provider.GetRequiredService<ActivityStore>();
    private readonly PlaybackMonitor _monitor = provider.GetRequiredService<PlaybackMonitor>();

    private static (string First, string Last) Period(string range)
    {
        var today = DateTime.Today;
        var first = range switch
        {
            "3" => today.AddDays(-2),
            "7" => today.AddDays(-6),
            "1m" => today.AddMonths(-1).AddDays(1),
            "3m" => today.AddMonths(-3).AddDays(1),
            "6m" => today.AddMonths(-6).AddDays(1),
            "1y" => today.AddYears(-1).AddDays(1),
            "all" => DateTime.MinValue,
            _ => today
        };
        return (first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ActivityKey.Today);
    }

    [Authorize(Roles = "Administrator"), HttpGet("Report")]
    public IActionResult Report([FromQuery] string range = "1", [FromQuery] string? deviceId = null, [FromQuery] string groupBy = "device")
    {
        Response.Headers.CacheControl = "private, no-store";
        var period = Period(range);
        if (groupBy is not ("device" or "name" or "ip")) return BadRequest();
        var rows = _store.Read(period.First, period.Last, groupBy == "device" ? deviceId : null);
        string GroupId(Device device) => DeviceSummary.GroupId(groupBy, device.Id, device.Name, device.Ip);
        if (deviceId != null)
        {
            var history = rows.Where(r => r.Key.Kind != "other" && GroupId(r.Key.Device) == deviceId)
                .GroupBy(r => (r.Key.Day, r.Key.Item))
                .Select(group => new
                {
                    group.Key.Day, group.Key.Item,
                    Title = group.OrderByDescending(r => r.Key.Kind == "play").First().Data.Title,
                    At = group.Max(r => r.Data.Last),
                    Bytes = group.Sum(r => r.Data.Bytes),
                    Plays = group.Where(r => r.Key.Kind == "play").OrderByDescending(r => r.Data.First)
                        .Select(r => new { At = r.Data.First, r.Data.Snapshot })
                }).OrderByDescending(x => x.At).ToArray();
            return Ok(history);
        }

        var summaries = new Dictionary<string, DeviceSummary>();
        var latest = new Dictionary<string, (long At, DeviceSummary Summary)>();
        foreach (var row in rows)
        {
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var device = row.Key.Device;
            var id = GroupId(device);
            if (!summaries.TryGetValue(id, out var summary)) summaries[id] = summary = new DeviceSummary(id);
            summary.Add(row);
            if (!latest.TryGetValue(device.Id, out var current) || row.Data.Last > current.At)
                latest[device.Id] = (row.Data.Last, summary);
        }
        foreach (var session in sessions.Sessions.OrderByDescending(s => s.LastActivityDate))
        {
            if (session.UserId == Guid.Empty || string.IsNullOrEmpty(session.DeviceId)
                || !latest.TryGetValue(session.DeviceId, out var match)) continue;
            var ip = Device.Address(session.RemoteEndPoint);
            if (groupBy == "ip" && ip.Length > 0 && !match.Summary.Ips.Contains(ip)) continue;
            match.Summary.UpdateSession(session);
        }
        if (Plugin.Options?.ShowSpeed == true)
        {
            foreach (var (key, samples) in _store.ReadWindows(period.First, period.Last))
            {
                HttpContext.RequestAborted.ThrowIfCancellationRequested();
                var id = DeviceSummary.GroupId(groupBy, key.Device, key.Name, key.Ip);
                if (summaries.TryGetValue(id, out var summary)) summary.AddSamples(samples);
            }
        }
        var devices = summaries.Values.OrderBy(d => d.First).ThenBy(d => d.Name).ThenBy(d => d.Id).ToArray();
        return Ok(new { Devices = devices, Today = period.Last, Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            HasResourceMonitor = _monitor.HasResourceMonitor, Enabled = Plugin.Options?.Enabled == true });
    }

    [Authorize(Roles = "Administrator"), HttpGet("Addresses")]
    public IActionResult Addresses([FromQuery] string deviceId, [FromQuery] string groupBy = "device")
    {
        Response.Headers.CacheControl = "private, no-store";
        if (groupBy is not ("device" or "name" or "ip")) return BadRequest();
        return Ok(_store.Addresses(deviceId, groupBy).Distinct().ToArray());
    }

    [Authorize(Roles = "Administrator"), HttpPost("Clear")]
    public IActionResult Clear([FromQuery] string scope)
    {
        if (scope is not ("today" or "all")) return BadRequest();
        _store.Clear(scope == "today" ? ActivityKey.Today : null);
        return NoContent();
    }

    [Authorize(Roles = "Administrator"), HttpGet("Export")]
    public async Task Export([FromQuery] string range = "1")
    {
        var period = Period(range);
        var rates = _store.ReadWindows(period.First, period.Last).ToDictionary(r => r.Key, r =>
        {
            var window = new TransferWindow();
            window.Merge(r.Samples);
            return window.MegabytesPerSecond();
        });
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentDisposition = $"attachment; filename=\"activity-{period.First}-{period.Last}.csv\"";
        await using var output = new StreamWriter(Response.Body, new UTF8Encoding(true), 16384, leaveOpen: true);
        await output.WriteLineAsync("Day,Device ID,Device name,User,Client,IP,Type,Item ID,Title,First UTC,Last UTC,Last media request UTC,Bytes,MB,Device daily rolling MB/s,Snapshot,Connection Type");
        foreach (var row in _store.Read(period.First, period.Last))
        {
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var key = row.Key;
            var device = key.Device;
            var data = row.Data;
            var rate = key.Kind == "media" ? rates.GetValueOrDefault(new(key.Day, device.Id, device.Name, device.Ip)) : null;
            await output.WriteLineAsync(string.Join(",", key.Day, Cell(device.Id), Cell(device.Name), Cell(device.User),
                Cell(device.Client), Cell(device.Ip), key.Kind, key.Item, Cell(data.Title), Time(data.First), Time(data.Last),
                Time(data.LastRequest), data.Bytes, (data.Bytes / 1_000_000m).ToString(CultureInfo.InvariantCulture),
                rate?.ToString("F3", CultureInfo.InvariantCulture), Cell(data.Snapshot ?? ""),
                ConnectionClassifier.Classify(device.Ip)));
        }
    }

    private static string Time(long value) => value == 0 ? "" :
        DateTimeOffset.FromUnixTimeMilliseconds(value).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string Cell(string value)
    {
        var trimmed = value.TrimStart();
        if (trimmed.Length > 0 && "=+-@".Contains(trimmed[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
