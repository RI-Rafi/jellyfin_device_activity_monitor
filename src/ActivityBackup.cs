using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

// Accept only the four layouts written by this plugin. Numeric byte counts are
// authoritative across the switch from decimal to binary MB in version 1.0.0.5.
internal sealed class ActivityBackup
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    internal const int MaxRows = 50_000;
    private const string Prefix = "Day,Device ID,Device name,User,Client,IP,Type,Item ID,Title,First UTC,Last UTC,Last media request UTC,Bytes,MB,";
    private const string Legacy = Prefix + "Speed Mbps,Snapshot";
    private const string Rolling = Prefix + "Device daily rolling MB/s,Snapshot,Connection Type";
    internal const string Header = Rolling + ",Playback MB/s,Media bitrate Mbps,Playback requests";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    // Compare against the decoded name, but write the original spelling. This
    // avoids decoding escaped plus signs a second time on the next report.
    public Dictionary<ActivityKey, Record> Records { get; } = new();
    public SortedSet<string> Days { get; } = new(StringComparer.Ordinal);
    public long TotalBytes { get; private set; }
    public string Digest { get; private init; } = "";

    public static ActivityBackup Parse(ReadOnlySpan<byte> file, CancellationToken cancellation)
    {
        var backup = new ActivityBackup { Digest = Convert.ToHexString(SHA256.HashData(file)) };
        if (file.StartsWith(Encoding.UTF8.Preamble)) file = file[Encoding.UTF8.Preamble.Length..];
        var header = Line(ref file);
        int width = header switch
        {
            Legacy => 16,
            Legacy + ",Connection Type" or Rolling => 17,
            Header => 20,
            _ => throw new InvalidDataException("Choose an unmodified Device Activity Monitor CSV export.")
        };
        var seen = new HashSet<ActivityKey>();
        int number = 1;
        while (!file.IsEmpty)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++number > MaxRows + 1) throw new InvalidDataException("The CSV exceeds 50,000 records. Use a smaller date range.");
            try
            {
                var fields = Split(Line(ref file), width);
                var record = ParseRecord(fields, header == Rolling || header == Header);
                var (key, data) = record;
                // Earlier versions could export separate spellings of a device's name.
                // Retain each raw record once, then combine the aliases by device ID.
                if (!seen.Add(key)) throw new InvalidDataException("Duplicate activity record.");
                var name = Device.DisplayName(key.Device.Name);
                CheckText(name);
                key = key with { Device = key.Device with { Name = name } };
                if (data.Bytes > long.MaxValue / 4 - backup.TotalBytes) throw new InvalidDataException("Traffic total is too large.");
                backup.TotalBytes += data.Bytes;
                backup.Days.Add(key.Day);
                if (backup.Records.TryGetValue(key, out var prior)) prior.Data.Merge(data);
                else backup.Records.Add(key, record);
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"Row {number}. {error.Message}");
            }
        }
        if (backup.Records.Count == 0) throw new InvalidDataException("The export has no activity rows.");
        return backup;
    }

    private static string Line(ref ReadOnlySpan<byte> raw)
    {
        var end = raw.IndexOf((byte)'\n');
        var line = end < 0 ? raw : raw[..end];
        raw = end < 0 ? [] : raw[(end + 1)..];
        if (line.Length > 16_384) throw new InvalidDataException("Record is too long.");
        if (!line.IsEmpty && line[^1] == '\r') line = line[..^1];
        var value = Utf8.GetString(line);
        if (value.Any(char.IsControl) || value.Contains('\uFEFF'))
            throw new InvalidDataException("Binary data or control characters are not allowed.");
        return value;
    }

    // Quoted text may contain commas and doubled quotes. Reject malformed quoting,
    // additional columns and embedded line breaks instead of guessing the format.
    private static string[] Split(string line, int count)
    {
        var result = new string[count];
        int pos = 0;
        for (int col = 0; col < count; col++)
        {
            int start = pos;
            if (pos < line.Length && line[pos] == '"')
            {
                start = ++pos;
                while (true)
                {
                    pos = line.IndexOf('"', pos);
                    if (pos < 0) throw new InvalidDataException("Unclosed quoted field.");
                    if (++pos == line.Length || line[pos] != '"') break;
                    pos++;
                }
                result[col] = line[start..(pos - 1)].Replace("\"\"", "\"");
            }
            else
            {
                while (pos < line.Length && line[pos] != ',')
                    if (line[pos++] == '"') throw new InvalidDataException("Unexpected quote.");
                result[col] = line[start..pos];
            }
            if (col + 1 == count ? pos != line.Length : pos >= line.Length || line[pos++] != ',')
                throw new InvalidDataException("Unexpected column count or delimiter.");
        }
        return result;
    }

    internal static bool Formula(string value)
    {
        var trimmed = value.TrimStart();
        return trimmed.Length > 0 && "=+-@＝＋－＠".Contains(trimmed[0]);
    }

    private static void CheckText(string value)
    {
        if (Formula(value) || value.Any(char.IsControl) || value.Contains('\uFEFF') ||
            value.Contains('<') || value.Contains('>') || value.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("data:text/html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unsafe text, markup or spreadsheet formula.");
    }

    private static string Text(string value, int limit)
    {
        if (Missing(value)) return "";
        if (value.Length > limit) throw new InvalidDataException("Text field is too long.");
        CheckText(value);
        return value;
    }

    private static bool Missing(string value) => value is "" or "-";

    private static long Time(string value)
    {
        if (!DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", Culture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) || time.Year < 1970)
            throw new InvalidDataException("Invalid UTC timestamp.");
        return time.ToUnixTimeMilliseconds();
    }

    private static decimal? Number(string value)
    {
        if (Missing(value)) return null;
        if (value.Length > 32 || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, Culture, out var n))
            throw new InvalidDataException("Invalid numeric field.");
        return n;
    }

    private static string? Snapshot(string raw)
    {
        if (Missing(raw)) return null;
        if (raw.Length > 4096) throw new InvalidDataException("Snapshot is too large.");
        try
        {
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var readings = new Dictionary<string, string>();
            foreach (var field in json.RootElement.EnumerateObject())
            {
                if (field.Name is not ("cpu.system" or "cpu.temperature" or "memory.percent" or "memory.total" or
                    "memory.used" or "network.download" or "network.upload" or "disk.read" or "gpu.utilization" or
                    "gpu.integrated.utilization" or "gpu.integrated.3d" or "gpu.integrated.decoder" or "gpu.integrated.encoder")
                    || field.Value.ValueKind != JsonValueKind.String) throw new JsonException();
                var value = field.Value.GetString()!;
                if (value.Length is 0 or > 64 || !char.IsAsciiDigit(value[0]) ||
                    value.Any(c => !char.IsAsciiLetterOrDigit(c) && !" .,%°/".Contains(c)) ||
                    !readings.TryAdd(field.Name, value)) throw new JsonException();
            }
            return JsonSerializer.Serialize(readings);
        }
        catch (JsonException) { throw new InvalidDataException("Invalid resource snapshot."); }
    }

    private static Record ParseRecord(string[] f, bool rolling)
    {
        if (!DateOnly.TryParseExact(f[0], "yyyy-MM-dd", Culture, DateTimeStyles.None, out var day) ||
            day.Year < 1970 || day > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1))
            throw new InvalidDataException("Invalid server day.");
        var device = new Device(Text(f[1], 1024), Text(f[2], 512), Text(f[3], 512), Text(f[4], 512), Text(f[5], 128));
        if (string.IsNullOrWhiteSpace(device.Id)) throw new InvalidDataException("Missing device ID.");
        if (device.Ip.Length > 0 && !IPAddress.TryParse(device.Ip, out _) && !IPEndPoint.TryParse(device.Ip, out _))
            throw new InvalidDataException("Invalid device address.");
        device = device with { Ip = Device.Address(device.Ip) };
        if (f.Length > 16 && f[16] is not ("Local Network" or "Tailscale" or "Direct" or "Unknown" or "-" or ""))
            throw new InvalidDataException("Invalid connection type.");
        var kind = f[6];
        var item = Text(f[7], 128);
        if (kind is not ("media" or "play" or "other") || (kind == "other" && item.Length != 0) ||
            item.Any(c => !char.IsAsciiLetterOrDigit(c) && !"_.-".Contains(c)))
            throw new InvalidDataException("Invalid record type or item ID.");
        var data = new Entry
        {
            Title = Text(f[8], 2048), First = Time(f[9]), Last = Time(f[10]),
            LastRequest = Missing(f[11]) ? 0 : Time(f[11]), Snapshot = Snapshot(f[15])
        };
        if (data.Last < data.First || data.LastRequest > data.Last || (kind != "media" && data.LastRequest != 0))
            throw new InvalidDataException("Inconsistent request times.");
        if (!long.TryParse(f[12], NumberStyles.None, Culture, out long bytes) || (kind == "play" && bytes != 0))
            throw new InvalidDataException("Invalid byte count.");
        var mb = Number(f[13]);
        if (mb != bytes / 1_000_000m && mb != bytes / 1_048_576m)
            throw new InvalidDataException("The MB and byte values disagree.");
        data.Bytes = bytes;
        var daily = Number(f[14]);
        if (rolling && kind == "media") data.SavedRate = (double?)daily;
        if (f.Length == 20)
        {
            var speed = Number(f[17]);
            var bitrate = Number(f[18]);
            if (kind == "play" && !Missing(f[19]))
            {
                if (!int.TryParse(f[19], NumberStyles.None, Culture, out int count))
                    throw new InvalidDataException("Invalid request count.");
                data.Reading = new PlaybackReading(0, 0, count, (double?)bitrate * 1e6, (double?)speed);
            }
            else if (!Missing(f[19]) || speed != null || bitrate != null)
                throw new InvalidDataException("Unexpected playback fields.");
        }
        // Exports omit Jellyfin's play ID. Keep separate starts of the same title.
        return new(new ActivityKey(f[0], device, kind, item, kind == "play" ? PlayKey(data.First) : ""), data);
    }

    public static string PlayKey(long at) => "csv-" + at.ToString(Culture);
}
