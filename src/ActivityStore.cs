using System.Globalization;
using System.Text.Json;
using System.Net;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

internal record Device(string Id, string Name, string User, string Client, string Ip)
{
    // Decode only for reports. Keep the original identifier and stored name intact.
    // A literal suffix (e.g. "Phone+") or a repeated plus is part of the model name.
    public static string DisplayName(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Contains("%25", StringComparison.Ordinal)) value = Uri.UnescapeDataString(value);
        if (value.Contains('+'))
        {
            var chars = value.ToCharArray();
            for (int i = 1; i + 1 < value.Length; i++)
            {
                if (value[i] == '+' && value[i - 1] != '+' && value[i + 1] != '+' &&
                    !char.IsWhiteSpace(value[i - 1]) && !char.IsWhiteSpace(value[i + 1]))
                    chars[i] = ' ';
            }
            value = new string(chars);
        }
        return value.Contains('%') ? Uri.UnescapeDataString(value).Trim() : value;
    }

    public static string Address(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (!IPAddress.TryParse(value, out var ip))
        {
            if (!IPEndPoint.TryParse(value, out var endpoint)) return value;
            ip = endpoint.Address;
        }
        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    public static Device? From(System.Security.Claims.ClaimsPrincipal user, string? ip)
    {
        var id = user.FindFirst("Jellyfin-DeviceId")?.Value;
        if (user.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(id)
            || user.FindFirst("Jellyfin-IsApiKey")?.Value == "True") return null;
        return new(id, user.FindFirst("Jellyfin-Device")?.Value ?? "", user.Identity.Name ?? "",
            user.FindFirst("Jellyfin-Client")?.Value ?? "", ip ?? "");
    }
}

internal record ActivityKey(string Day, Device Device, string Kind, string Item, string Play = "")
{
    public static string Today => DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

internal sealed class Entry
{
    public long First { get; set; } = long.MaxValue;
    public long Last { get; set; }
    public long Bytes { get; set; }
    public long LastRequest { get; set; }
    public string Title { get; set; } = "";
    public string? Snapshot { get; set; }

    public PlaybackReading? Reading { get; set; }
    public double? SavedRate { get; set; }

    public Entry Copy() => (Entry)MemberwiseClone();

    public void Merge(Entry value)
    {
        First = Math.Min(First, value.First);
        Last = Math.Max(Last, value.Last);
        Bytes += value.Bytes;
        LastRequest = Math.Max(LastRequest, value.LastRequest);
        if (value.Title.Length > 0) Title = value.Title;
        Snapshot ??= value.Snapshot;
        SavedRate ??= value.SavedRate;
        if (value.Reading != null && (Reading == null || value.Reading.Bytes > Reading.Bytes))
            Reading = value.Reading;
    }
}

internal sealed record Record(ActivityKey Key, Entry Data);

internal readonly record struct DaySpan(string From, string To)
{
    public bool Contains(string day) => string.CompareOrdinal(day, From) >= 0 && string.CompareOrdinal(day, To) <= 0;
}

internal sealed class ActivityStore(IApplicationPaths paths)
{
    private readonly object _pendingLock = new();
    private readonly object _databaseLock = new();
    private Dictionary<ActivityKey, Entry> _pending = new();
    private Dictionary<WindowKey, TransferWindow> _windows = new();
    private int _generation;
    private bool _initialized;
    public int Generation => Volatile.Read(ref _generation);

    public void Record(ActivityKey key, Entry delta, int generation, Transfer? transfer = null)
    {
        lock (_pendingLock)
        {
            if (generation != _generation || Plugin.Options?.Enabled != true) return;
            Add(key, delta);
            if (transfer.HasValue)
            {
                var window = new WindowKey(key.Day, key.Device.Id, key.Device.Name, key.Device.Ip);
                if (!_windows.TryGetValue(window, out var samples)) _windows[window] = samples = new();
                samples.Add(transfer.Value);
            }
        }
    }

    private void Add(ActivityKey key, Entry delta)
    {
        if (_pending.TryGetValue(key, out var existing)) existing.Merge(delta);
        else _pending.Add(key, delta);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(paths.DataPath, "device-activity-monitor.db"),
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            if (!_initialized)
            {
                using var command = connection.CreateCommand();
                command.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS activity(
                      day TEXT NOT NULL, device TEXT NOT NULL, name TEXT NOT NULL,
                      account TEXT NOT NULL, client TEXT NOT NULL, ip TEXT NOT NULL,
                      kind TEXT NOT NULL, item TEXT NOT NULL, play TEXT NOT NULL,
                      title TEXT NOT NULL, first INTEGER NOT NULL, last INTEGER NOT NULL,
                      bytes INTEGER NOT NULL, requested INTEGER NOT NULL, speed REAL, snapshot TEXT,
                      PRIMARY KEY(day,device,name,account,client,ip,kind,item,play)
                    ) WITHOUT ROWID;
                    CREATE INDEX IF NOT EXISTS by_device ON activity(device,day);
                    CREATE TABLE IF NOT EXISTS transfer_windows(
                      day TEXT NOT NULL, device TEXT NOT NULL, name TEXT NOT NULL, ip TEXT NOT NULL,
                      samples TEXT NOT NULL, PRIMARY KEY(day,device,name,ip)
                    ) WITHOUT ROWID;
                    """;
                command.ExecuteNonQuery();
                command.CommandText = "SELECT count(*) FROM pragma_table_info('activity') WHERE name='reading'";
                if ((long)command.ExecuteScalar()! == 0)
                {
                    command.CommandText = "ALTER TABLE activity ADD COLUMN reading TEXT";
                    command.ExecuteNonQuery();
                }
                command.CommandText = "PRAGMA user_version=3";
                command.ExecuteNonQuery();
                _initialized = true;
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void WriteActivity(SqliteCommand command, Dictionary<ActivityKey, Entry> batch,
        CancellationToken cancellation = default)
    {
        command.CommandText = """
            INSERT INTO activity(day,device,name,account,client,ip,kind,item,play,title,first,last,bytes,requested,snapshot,reading,speed)
            VALUES ($day,$device,$name,$user,$client,$ip,$kind,$item,$play,$title,$first,$last,$bytes,$request,$snapshot,$reading,$speed)
            ON CONFLICT DO UPDATE SET
              title=coalesce(nullif(excluded.title,''),title),
              first=min(first,excluded.first), last=max(last,excluded.last),
              bytes=bytes+excluded.bytes, requested=max(requested,excluded.requested),
              snapshot=coalesce(snapshot,excluded.snapshot),
              reading=coalesce(excluded.reading,reading), speed=coalesce(excluded.speed,speed)
            """;
        foreach (var (key, data) in batch)
        {
            cancellation.ThrowIfCancellationRequested();
            var device = key.Device;
            command.Parameters.Clear();
            void Bind(string name, object? value) => command.Parameters.AddWithValue("$" + name, value ?? DBNull.Value);
            Bind("day", key.Day);
            Bind("device", device.Id);
            Bind("name", device.Name);
            Bind("user", device.User);
            Bind("client", device.Client);
            Bind("ip", device.Ip);
            Bind("kind", key.Kind);
            Bind("item", key.Item);
            Bind("play", key.Play);
            Bind("title", data.Title);
            Bind("first", data.First);
            Bind("last", data.Last);
            Bind("bytes", data.Bytes);
            Bind("request", data.LastRequest);
            Bind("snapshot", data.Snapshot);
            Bind("speed", data.SavedRate);
            Bind("reading", data.Reading == null ? null : JsonSerializer.Serialize(data.Reading));
            command.ExecuteNonQuery();
        }
    }

    public void Flush()
    {
        lock (_databaseLock)
        {
            Dictionary<ActivityKey, Entry> batch;
            Dictionary<WindowKey, TransferWindow> windows;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;
                batch = _pending;
                _pending = new();
                windows = _windows;
                _windows = new();
            }
            try
            {
                using var db = Open();
                using var transaction = db.BeginTransaction();
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                WriteActivity(command, batch);
                foreach (var (key, window) in windows)
                {
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$day", key.Day);
                    command.Parameters.AddWithValue("$device", key.Device);
                    command.Parameters.AddWithValue("$name", key.Name);
                    command.Parameters.AddWithValue("$ip", key.Ip);
                    command.CommandText = """
                        SELECT samples FROM transfer_windows
                        WHERE day=$day AND device=$device AND name=$name AND ip=$ip
                        """;
                    if (command.ExecuteScalar() is string json)
                        window.Merge(JsonSerializer.Deserialize<Transfer[]>(json) ?? []);
                    command.CommandText = """
                        INSERT OR REPLACE INTO transfer_windows(day,device,name,ip,samples)
                        VALUES($day,$device,$name,$ip,$samples)
                        """;
                    command.Parameters.AddWithValue("$samples", JsonSerializer.Serialize(window.Samples));
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            catch
            {
                lock (_pendingLock)
                {
                    foreach (var (key, data) in batch) Add(key, data);
                    foreach (var (key, window) in windows)
                    {
                        if (_windows.TryGetValue(key, out var newer)) newer.Merge(window.Samples);
                        else _windows[key] = window;
                    }
                }
                throw;
            }
        }
    }

    // Reuse the day index and the same connection for disjoint calendar selections.
    // Each reader remains positioned on its current row until the caller consumes it.
    private static IEnumerable<SqliteDataReader> ReadDays(SqliteCommand query, IReadOnlyList<DaySpan> spans)
    {
        var from = query.Parameters.Add("$from", SqliteType.Text);
        var until = query.Parameters.Add("$until", SqliteType.Text);
        for (var i = spans.Count - 1; i >= 0; i--)
        {
            from.Value = spans[i].From;
            until.Value = spans[i].To;
            using var reader = query.ExecuteReader();
            while (reader.Read()) yield return reader;
        }
    }

    // Pin a SQLite read snapshot before copying unflushed counters. A background
    // flush cannot move bytes between the two sources in the middle of this step.
    // Release both locks before scanning history. No writes on dashboard polls.
    private SqliteTransaction BeginLiveRead(SqliteCommand query, Action copyPending)
    {
        lock (_databaseLock)
        {
            var transaction = query.Connection!.BeginTransaction(deferred: true);
            query.Transaction = transaction;
            query.CommandText = "SELECT 1 FROM activity LIMIT 1";
            query.ExecuteScalar();
            lock (_pendingLock) copyPending();
            return transaction;
        }
    }

    public IEnumerable<Record> Read(IReadOnlyList<DaySpan> spans, string? deviceId = null,
        bool includeRates = true, bool live = false)
    {
        using var db = OpenForReport(live);
        using var query = db.CreateCommand();
        Record[] pending = [];
        using var transaction = live ? BeginLiveRead(query, () =>
            pending = _pending.Select(p => new Record(p.Key, p.Value.Copy())).ToArray()) : null;
        query.CommandText = """
            SELECT day,device,name,account,client,ip,kind,item,play,title,first,last,bytes,requested,snapshot,reading,speed
            FROM activity WHERE day >= $from AND day <= $until
            """;
        if (deviceId is not null)
        {
            query.CommandText += " AND device = $device AND kind <> 'other'";
            query.Parameters.AddWithValue("$device", deviceId);
        }
        query.CommandText += " ORDER BY day DESC, device DESC";
        foreach (var reader in ReadDays(query, spans))
        {
            var device = new Device(reader.GetString(1), Device.DisplayName(reader.GetString(2)), reader.GetString(3), reader.GetString(4), Device.Address(reader.GetString(5)));
            var key = new ActivityKey(reader.GetString(0), device, reader.GetString(6), reader.GetString(7), reader.GetString(8));
            yield return new(key, new Entry
            {
                Title = reader.GetString(9), First = reader.GetInt64(10), Last = reader.GetInt64(11),
                Bytes = reader.GetInt64(12), LastRequest = reader.GetInt64(13),
                Snapshot = reader.IsDBNull(14) ? null : reader.GetString(14),
                // Old play rows used speed for an active download test. Only
                // imported media rows use that column for a saved daily average.
                SavedRate = !includeRates || key.Kind != "media" || reader.IsDBNull(16) ? null : reader.GetDouble(16),
                Reading = !includeRates || reader.IsDBNull(15) ? null : JsonSerializer.Deserialize<PlaybackReading>(reader.GetString(15))
            });
        }
        foreach (var (key, data) in pending)
        {
            if (!spans.Any(span => span.Contains(key.Day))) continue;
            if (deviceId != null && (key.Device.Id != deviceId || key.Kind == "other")) continue;
            var device = key.Device with { Name = Device.DisplayName(key.Device.Name) };
            yield return new(key with { Device = device }, data);
        }
    }

    public IEnumerable<(WindowKey Key, Transfer[] Samples)> ReadWindows(IReadOnlyList<DaySpan> spans, bool live = false)
    {
        using var db = OpenForReport(live);
        using var query = db.CreateCommand();
        (WindowKey Key, Transfer[] Samples)[] pending = [];
        using var transaction = live ? BeginLiveRead(query, () =>
            pending = _windows.Select(p => (p.Key, p.Value.Samples.ToArray())).ToArray()) : null;
        query.CommandText = """
            SELECT day,device,name,ip,samples FROM transfer_windows
            WHERE day >= $from AND day <= $until ORDER BY day DESC
            """;
        foreach (var reader in ReadDays(query, spans))
        {
            var key = new WindowKey(reader.GetString(0), reader.GetString(1), Device.DisplayName(reader.GetString(2)), reader.GetString(3));
            yield return (key, JsonSerializer.Deserialize<Transfer[]>(reader.GetString(4)) ?? []);
        }
        foreach (var (key, samples) in pending)
            if (spans.Any(span => span.Contains(key.Day)))
                yield return (key with { Name = Device.DisplayName(key.Name) }, samples);
    }

    private SqliteConnection OpenForReport(bool live = false)
    {
        lock (_databaseLock)
        {
            if (!live) Flush();
            return Open();
        }
    }

    public IEnumerable<string> Dates()
    {
        using var db = OpenForReport();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT DISTINCT day FROM activity ORDER BY day";
        using var reader = query.ExecuteReader();
        while (reader.Read()) yield return reader.GetString(0);
    }

    public IEnumerable<string> Addresses(string id, string groupBy)
    {
        using var db = OpenForReport();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT device,name,ip FROM activity WHERE ip<>''
            GROUP BY device,name,ip ORDER BY max(last) DESC
            """;
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var ip = Device.Address(reader.GetString(2));
            if (DeviceSummary.GroupId(groupBy, reader.GetString(0), Device.DisplayName(reader.GetString(1)), ip) == id)
                yield return ip;
        }
    }

    public (int Added, int Updated, long Bytes) Restore(ActivityBackup backup, CancellationToken cancellation)
    {
        // Treat backup totals as cumulative counters. Compare by normalized device
        // identity, including account and IP, and by timestamp for individual plays.
        var spans = backup.Days.Select(day => new DaySpan(day, day)).ToArray();
        lock (_databaseLock)
        {
            var existing = new Dictionary<ActivityKey, Entry>();
            foreach (var (key, data) in Read(spans))
            {
                cancellation.ThrowIfCancellationRequested();
                var match = key.Kind == "play" ? key with { Play = ActivityBackup.PlayKey(data.First) } : key;
                if (!backup.Records.ContainsKey(match)) continue;
                if (existing.TryGetValue(match, out var prior)) prior.Merge(data);
                else existing.Add(match, data);
            }

            var batch = new Dictionary<ActivityKey, Entry>();
            int added = 0, updated = 0;
            long bytes = 0;
            foreach (var (key, record) in backup.Records)
            {
                cancellation.ThrowIfCancellationRequested();
                var data = record.Data;
                if (existing.TryGetValue(key, out var prior))
                {
                    if (key.Kind == "play") continue;
                    // Completely separate intervals can be added. For overlaps
                    // only fill the difference, never replay the whole counter.
                    if (data.First <= prior.Last && prior.First <= data.Last)
                        data.Bytes = Math.Max(0, data.Bytes - prior.Bytes);
                    if (data.Bytes == 0 && data.First >= prior.First && data.Last <= prior.Last &&
                        data.LastRequest <= prior.LastRequest) continue;
                    if (prior.Last >= data.Last)
                    {
                        data.Title = prior.Title;
                        data.SavedRate = prior.SavedRate;
                    }
                    updated++;
                }
                else added++;
                bytes += data.Bytes;
                batch.Add(record.Key, data);
            }
            if (batch.Count != 0)
            {
                using var db = Open();
                using var transaction = db.BeginTransaction();
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                WriteActivity(command, batch, cancellation);
                cancellation.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            return (added, updated, bytes);
        }
    }

    public void Clear(string? day)
    {
        lock (_databaseLock)
        {
            if (day != null) Flush();
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                DELETE FROM activity WHERE $day IS NULL OR day=$day;
                DELETE FROM transfer_windows WHERE $day IS NULL OR day=$day;
                """;
            cmd.Parameters.AddWithValue("$day", (object?)day ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            transaction.Commit();
            lock (_pendingLock)
            {
                _generation++;
                if (day == null)
                {
                    _pending.Clear();
                    _windows.Clear();
                }
                else
                {
                    foreach (var k in _pending.Keys.Where(k => k.Day == day).ToArray()) _pending.Remove(k);
                    foreach (var k in _windows.Keys.Where(k => k.Day == day).ToArray()) _windows.Remove(k);
                }
            }
        }
    }
}
