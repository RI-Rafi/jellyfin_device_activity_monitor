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
    private static readonly Lazy<byte[]> Sample = new(() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(1_000_000));

    [HttpGet("Probe.js"), AllowAnonymous]
    public IActionResult Script()
    {
        Response.Headers.CacheControl = "no-store";
        if (Plugin.Options is not { Enabled: true, ShowSpeed: true }) return NoContent();
        return File(GetType().Assembly.GetManifestResourceStream(GetType().Namespace + ".Web.probe.js")!, "text/javascript");
    }

    [HttpPost("Sample")]
    public IActionResult GetSample()
    {
        Response.Headers.CacheControl = "private, no-store, no-transform";
        if (Plugin.Options is not { Enabled: true, ShowSpeed: true }) return NotFound();
        var device = Device.From(User, null);
        if (device == null) return Forbid();
        var id = _monitor.Claim(device.Id);
        if (id == null) return NoContent();
        Response.Headers["X-Activity-Test"] = id;
        return File(Sample.Value, "application/octet-stream");
    }

    [HttpPost("Result")]
    public IActionResult Result([FromQuery] string id, [FromQuery] double milliseconds)
    {
        if (Plugin.Options is not { Enabled: true, ShowSpeed: true }) return NotFound();
        var device = Device.From(User, null);
        if (device == null) return Forbid();
        return _monitor.Finish(device.Id, id, milliseconds) ? NoContent() : BadRequest();
    }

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
    public IActionResult Report([FromQuery] string range = "1", [FromQuery] string? deviceId = null)
    {
        Response.Headers.CacheControl = "private, no-store";
        var period = Period(range);
        var rows = _store.Read(period.First, period.Last, deviceId);
        if (deviceId != null)
        {
            var history = rows
                .GroupBy(r => (r.Key.Day, r.Key.Item))
                .Select(group => new
                {
                    group.Key.Day, group.Key.Item,
                    Title = group.OrderByDescending(r => r.Key.Kind == "play").First().Data.Title,
                    At = group.Max(r => r.Data.Last),
                    Bytes = group.Sum(r => r.Data.Bytes),
                    Plays = group.Where(r => r.Key.Kind == "play").OrderByDescending(r => r.Data.First)
                        .Select(r => new { At = r.Data.First, r.Data.Speed, r.Data.Snapshot })
                }).OrderByDescending(x => x.At).ToArray();
            return Ok(history);
        }

        var summaries = new Dictionary<string, DeviceSummary>();
        foreach (var row in rows)
        {
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var id = row.Key.Device.Id;
            if (!summaries.TryGetValue(id, out var summary)) summaries[id] = summary = new DeviceSummary(id);
            summary.Add(row);
        }
        var live = sessions.Sessions.Where(s => !string.IsNullOrEmpty(s.DeviceId) && s.UserId != Guid.Empty)
            .GroupBy(s => s.DeviceId);
        foreach (var group in live)
        {
            if (summaries.TryGetValue(group.Key, out var summary))
                summary.UpdateSession(group.OrderByDescending(s => s.NowPlayingItem != null)
                    .ThenByDescending(s => s.IsActive).ThenByDescending(s => s.LastActivityDate).First());
        }
        var devices = summaries.Values.OrderByDescending(d => d.Connected).ThenByDescending(d => d.Last).ToArray();
        return Ok(new { Devices = devices, Today = period.Last, Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            HasResourceMonitor = _monitor.HasResourceMonitor, Enabled = Plugin.Options?.Enabled == true });
    }

    [Authorize(Roles = "Administrator"), HttpGet("Addresses")]
    public IActionResult Addresses([FromQuery] string deviceId)
    {
        Response.Headers.CacheControl = "private, no-store";
        return Ok(_store.Addresses(deviceId).ToArray());
    }

    [Authorize(Roles = "Administrator"), HttpPost("Clear")]
    public IActionResult Clear()
    {
        _store.Clear();
        return NoContent();
    }

    [Authorize(Roles = "Administrator"), HttpGet("Export")]
    public async Task Export([FromQuery] string range = "1")
    {
        var period = Period(range);
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentDisposition = $"attachment; filename=\"activity-{period.First}-{period.Last}.csv\"";
        await using var output = new StreamWriter(Response.Body, new UTF8Encoding(true), 16384, leaveOpen: true);
        await output.WriteLineAsync("Day,Device ID,Device name,User,Client,IP,Type,Item ID,Title,First UTC,Last UTC,Last media request UTC,Bytes,MB,Speed Mbps,Snapshot,Connection Type");
        foreach (var row in _store.Read(period.First, period.Last))
        {
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var key = row.Key;
            var device = key.Device;
            var data = row.Data;
            await output.WriteLineAsync(string.Join(",", key.Day, Cell(device.Id), Cell(device.Name), Cell(device.User),
                Cell(device.Client), Cell(device.Ip), key.Kind, key.Item, Cell(data.Title), Time(data.First), Time(data.Last),
                Time(data.LastRequest), data.Bytes, (data.Bytes / 1_000_000m).ToString(CultureInfo.InvariantCulture),
                data.Speed?.ToString("F3", CultureInfo.InvariantCulture), Cell(data.Snapshot ?? ""),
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
