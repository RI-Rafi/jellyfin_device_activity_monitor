using System.Globalization;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

internal record Device(string Id, string Name, string User, string Client, string Ip)
{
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
    public double? Speed { get; set; }
    public string? Snapshot { get; set; }

    public void Merge(Entry value)
    {
        First = Math.Min(First, value.First);
        Last = Math.Max(Last, value.Last);
        Bytes += value.Bytes;
        LastRequest = Math.Max(LastRequest, value.LastRequest);
        if (value.Title.Length > 0) Title = value.Title;
        Speed ??= value.Speed;
        Snapshot ??= value.Snapshot;
    }
}

internal sealed record Record(ActivityKey Key, Entry Data);

internal sealed class ActivityStore(IApplicationPaths paths)
{
    private readonly object _pendingLock = new();
    private readonly object _databaseLock = new();
    private Dictionary<ActivityKey, Entry> _pending = new();
    private int _generation;
    private bool _initialized;
    public int Generation => Volatile.Read(ref _generation);

    public void Record(ActivityKey key, Entry delta, int generation)
    {
        lock (_pendingLock)
        {
            if (generation != _generation || Plugin.Options?.Enabled != true) return;
            Add(key, delta);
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
                    PRAGMA user_version=1;
                    """;
                command.ExecuteNonQuery();
                _initialized = true;
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public void Flush()
    {
        lock (_databaseLock)
        {
            Dictionary<ActivityKey, Entry> batch;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;
                batch = _pending;
                _pending = new();
            }
            try
            {
                using var db = Open();
                using var transaction = db.BeginTransaction();
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO activity(day,device,name,account,client,ip,kind,item,play,title,first,last,bytes,requested,speed,snapshot)
                    VALUES ($day,$device,$name,$user,$client,$ip,$kind,$item,$play,$title,$first,$last,$bytes,$request,$speed,$snapshot)
                    ON CONFLICT DO UPDATE SET
                      title=coalesce(nullif(excluded.title,''),title),
                      first=min(first,excluded.first), last=max(last,excluded.last),
                      bytes=bytes+excluded.bytes, requested=max(requested,excluded.requested),
                      speed=coalesce(speed,excluded.speed), snapshot=coalesce(snapshot,excluded.snapshot)
                    """;
                foreach (var (key, data) in batch)
                {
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
                    Bind("speed", data.Speed);
                    Bind("snapshot", data.Snapshot);
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            catch
            {
                lock (_pendingLock)
                    foreach (var (key, data) in batch) Add(key, data);
                throw;
            }
        }
    }

    public IEnumerable<Record> Read(string from, string until, string? deviceId = null)
    {
        SqliteConnection connection;
        lock (_databaseLock)
        {
            Flush();
            connection = Open();
        }
        using var db = connection;
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT day,device,name,account,client,ip,kind,item,play,title,first,last,bytes,requested,speed,snapshot
            FROM activity WHERE day >= $from AND day <= $until
            """;
        if (deviceId is not null)
        {
            query.CommandText += " AND device = $device AND kind <> 'other'";
            query.Parameters.AddWithValue("$device", deviceId);
        }
        query.CommandText += " ORDER BY day DESC";
        query.Parameters.AddWithValue("$from", from);
        query.Parameters.AddWithValue("$until", until);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var device = new Device(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5));
            var key = new ActivityKey(reader.GetString(0), device, reader.GetString(6), reader.GetString(7), reader.GetString(8));
            yield return new(key, new Entry
            {
                Title = reader.GetString(9), First = reader.GetInt64(10), Last = reader.GetInt64(11),
                Bytes = reader.GetInt64(12), LastRequest = reader.GetInt64(13),
                Speed = reader.IsDBNull(14) ? null : reader.GetDouble(14),
                Snapshot = reader.IsDBNull(15) ? null : reader.GetString(15)
            });
        }
    }

    public IEnumerable<string> Addresses(string device)
    {
        SqliteConnection connection;
        lock (_databaseLock)
        {
            Flush();
            connection = Open();
        }
        using var db = connection;
        using var query = db.CreateCommand();
        query.CommandText = "SELECT ip FROM activity WHERE device=$device AND ip<>'' GROUP BY ip ORDER BY max(last) DESC";
        query.Parameters.AddWithValue("$device", device);
        using var reader = query.ExecuteReader();
        while (reader.Read()) yield return reader.GetString(0);
    }

    public void Clear()
    {
        lock (_databaseLock)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM activity";
            cmd.ExecuteNonQuery();
            lock (_pendingLock)
            {
                _generation++;
                _pending.Clear();
            }
        }
    }
}
