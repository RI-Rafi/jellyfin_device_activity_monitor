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

    private static List<DaySpan>? Period(string range)
    {
        if (range.StartsWith("dates:", StringComparison.Ordinal))
        {
            // Inclusive, ordered spans keep even a multi-year Shift selection short.
            var spans = new List<DaySpan>();
            foreach (var text in range[6..].Split(','))
            {
                var pair = text.Split('~');
                if (pair.Length > 2 || pair.Any(s => !DateOnly.TryParseExact(s, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) ||
                    string.CompareOrdinal(pair[0], pair[^1]) > 0 ||
                    (spans.Count > 0 && string.CompareOrdinal(spans[^1].To, pair[0]) >= 0)) return null;
                spans.Add(new(pair[0], pair[^1]));
            }
            return spans;
        }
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
        return [new(first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ActivityKey.Today)];
    }

    [Authorize(Roles = "Administrator"), HttpGet("Dates")]
    public IActionResult Dates()
    {
        Response.Headers.CacheControl = "private, no-store";
        return Ok(_store.Dates().ToArray());
    }

    [Authorize(Roles = "Administrator"), HttpGet("Report")]
    public IActionResult Report([FromQuery] string range = "1", [FromQuery] string? deviceId = null, [FromQuery] string groupBy = "device")
    {
        Response.Headers.CacheControl = "private, no-store";
        var period = Period(range);
        if (period == null) return BadRequest();
        if (groupBy is not ("device" or "name" or "ip")) return BadRequest();
        var rows = _store.Read(period, groupBy == "device" ? deviceId : null,
            includeRates: deviceId == null && Plugin.Options?.ShowSpeed == true, live: deviceId == null);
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

        var recent = Plugin.Options?.SpeedBehavior == "Recent";
        var summaries = new Dictionary<string, DeviceSummary>();
        var latest = new Dictionary<string, (long At, DeviceSummary Summary)>();
        foreach (var row in rows)
        {
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var device = row.Key.Device;
            var id = GroupId(device);
            if (!summaries.TryGetValue(id, out var summary)) summaries[id] = summary = new DeviceSummary(id, recent);
            summary.Add(row);
            if (!latest.TryGetValue(device.Id, out var current) || row.Data.Last > current.At)
                latest[device.Id] = (row.Data.Last, summary);
        }
        var today = ActivityKey.Today;
        if (period.Any(span => span.Contains(today)))
        {
            foreach (var (device, current) in latest)
                current.Summary.DisconnectedAt = Math.Max(current.Summary.DisconnectedAt, _monitor.DisconnectedAt(device));
            foreach (var session in sessions.Sessions.OrderByDescending(s => s.LastActivityDate))
            {
                if (session.UserId == Guid.Empty || string.IsNullOrEmpty(session.DeviceId)
                    || !latest.TryGetValue(session.DeviceId, out var match)) continue;
                var ip = Device.Address(session.RemoteEndPoint);
                if (groupBy == "ip" && ip.Length > 0 && !match.Summary.Ips.Contains(ip)) continue;
                match.Summary.UpdateSession(session, _monitor);
            }
        }
        if (recent && Plugin.Options?.ShowSpeed == true)
        {
            foreach (var (key, samples) in _store.ReadWindows(period, live: true))
            {
                HttpContext.RequestAborted.ThrowIfCancellationRequested();
                var id = DeviceSummary.GroupId(groupBy, key.Device, key.Name, key.Ip);
                if (summaries.TryGetValue(id, out var summary)) summary.AddSamples(samples);
            }
        }
        var devices = summaries.Values.OrderBy(d => d.First).ThenBy(d => d.Name).ThenBy(d => d.Id).ToArray();
        return Ok(new { Devices = devices, Today = today, Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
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

    private static readonly SemaphoreSlim ImportGate = new(1, 1);

    [Authorize(Roles = "Administrator"), HttpPost("Import")]
    [RequestSizeLimit(ActivityBackup.MaxBytes)]
    public async Task<IActionResult> Import(CancellationToken cancellation)
    {
        Response.Headers.CacheControl = "no-store";
        var filename = Request.Headers["X-Activity-File"].ToString();
        if (filename.Length is < 5 or > 1024 || !filename.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Request.ContentType?.Split(';')[0].Trim(), "text/csv", StringComparison.OrdinalIgnoreCase) ||
            Request.Headers.ContainsKey("Content-Encoding"))
            return BadRequest(new { Message = "Select a CSV file exported by Device Activity Monitor." });
        if (Request.ContentLength > ActivityBackup.MaxBytes) return StatusCode(413);
        if (!ImportGate.Wait(0)) return StatusCode(429, new { Message = "Another import is running. Try again shortly." });
        try
        {
            // Read only a bounded raw CSV body. No multipart files, paths,
            // temporary uploads or cached copies of a previous preview.
            var buffer = new byte[(int)(Request.ContentLength ?? ActivityBackup.MaxBytes) + 1];
            int length = 0;
            while (length < buffer.Length)
            {
                int count = await Request.Body.ReadAsync(buffer.AsMemory(length), cancellation);
                if (count == 0) break;
                length += count;
            }
            if (length > ActivityBackup.MaxBytes) return StatusCode(413);
            var backup = ActivityBackup.Parse(buffer.AsSpan(0, length), cancellation);
            if (!Request.Headers.TryGetValue("X-Activity-Confirm", out var confirm))
                return Ok(new
                {
                    backup.Digest, Rows = backup.Records.Count, backup.TotalBytes,
                    Days = backup.Days.Count, First = backup.Days.Min, Last = backup.Days.Max
                });
            if (!string.Equals(confirm.ToString(), backup.Digest, StringComparison.Ordinal))
                return Conflict(new { Message = "The file changed. Preview the CSV again." });

            var (added, updated, bytes) = _store.Restore(backup, cancellation);
            return Ok(new { Added = added, Updated = updated, Skipped = backup.Records.Count - added - updated, Bytes = bytes });
        }
        catch (DecoderFallbackException)
        {
            return BadRequest(new { Message = "The file must be a UTF-8 CSV export." });
        }
        catch (InvalidDataException error)
        {
            return BadRequest(new { Message = error.Message });
        }
        finally { ImportGate.Release(); }
    }

    [Authorize(Roles = "Administrator"), HttpGet("Export")]
    public async Task Export([FromQuery] string range = "1")
    {
        var period = Period(range);
        if (period == null) { Response.StatusCode = 400; return; }
        var rates = new Dictionary<WindowKey, TransferWindow>();
        foreach (var (key, samples) in _store.ReadWindows(period))
        {
            if (!rates.TryGetValue(key, out var window)) rates[key] = window = new();
            window.Merge(samples);
        }
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentDisposition = $"attachment; filename=\"activity-{period[0].From}-{period[^1].To}.csv\"";
        await using var output = new StreamWriter(Response.Body, new UTF8Encoding(true), 16384, leaveOpen: true);
        await output.WriteLineAsync(ActivityBackup.Header);
        foreach (var row in ExportRows(_store.Read(period)))
        {
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var key = row.Key;
            var device = key.Device;
            var data = row.Data;
            var rate = key.Kind == "media" ? rates.GetValueOrDefault(new(key.Day, device.Id, device.Name, device.Ip))?.MegabytesPerSecond() ?? data.SavedRate : null;
            await output.WriteLineAsync(string.Join(",", key.Day, Cell(device.Id), Cell(device.Name), Cell(device.User),
                Cell(device.Client), Cell(device.Ip), key.Kind, Cell(key.Item), Cell(data.Title), Time(data.First), Time(data.Last),
                Time(data.LastRequest), data.Bytes, (data.Bytes / 1_048_576m).ToString(CultureInfo.InvariantCulture),
                Number(rate), data.Snapshot == null ? "-" : Cell(data.Snapshot),
                ConnectionClassifier.Classify(device.Ip), Number(data.Reading?.Speed),
                Number(data.Reading?.Bitrate / 1_000_000), data.Reading?.Count.ToString(CultureInfo.InvariantCulture) ?? "-"));
        }
    }

    // The store orders rows by day and device ID. Coalesce only encoding
    // variants of the same record, without combining users, IPs, plays or IDs.
    private static IEnumerable<Record> ExportRows(IEnumerable<Record> rows)
    {
        var group = new Dictionary<ActivityKey, Entry>();
        (string Day, string Device)? current = null;
        foreach (var (key, data) in rows)
        {
            var next = (key.Day, key.Device.Id);
            if (current != next)
            {
                foreach (var pair in group) yield return new(pair.Key, pair.Value);
                group.Clear();
                current = next;
            }
            if (group.TryGetValue(key, out var prior)) prior.Merge(data);
            else group.Add(key, data);
        }
        foreach (var pair in group) yield return new(pair.Key, pair.Value);
    }

    private static string Number(double? value) => value?.ToString("F3", CultureInfo.InvariantCulture) ?? "-";

    private static string Time(long value) => value == 0 ? "-" :
        DateTimeOffset.FromUnixTimeMilliseconds(value).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string Cell(string value)
    {
        if (string.IsNullOrEmpty(value)) return "-";
        if (ActivityBackup.Formula(value)) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
