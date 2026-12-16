using System.Diagnostics;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

internal sealed class TrafficFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var store = app.ApplicationServices.GetRequiredService<ActivityStore>();
        var playback = app.ApplicationServices.GetRequiredService<PlaybackMonitor>();
        var identities = app.ApplicationServices.GetRequiredService<MediaIdentity>();
        var library = app.ApplicationServices.GetRequiredService<ILibraryManager>();
        var titles = app.ApplicationServices.GetRequiredService<IMemoryCache>();
        var logger = app.ApplicationServices.GetRequiredService<ILogger<TrafficFilter>>();
        app.Use(async (context, downstream) =>
        {
            var request = context.Request;
            var path = request.Path.Value ?? "";
            var options = Plugin.Options;
            if (options?.Enabled != true || HttpMethods.IsHead(request.Method)
                || request.Headers.Upgrade.ToString().Equals("websocket", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/DeviceActivityMonitor/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/web/", StringComparison.OrdinalIgnoreCase))
            {
                await downstream(context);
                return;
            }

            var response = context.Response;
            var original = response.Body;
            var generation = store.Generation;
            var startTime = DateTimeOffset.UtcNow;
            var started = startTime.ToUnixTimeMilliseconds();
            var clock = Stopwatch.GetTimestamp();
            long bytes = 0;
            long transferId = 0;
            PlaybackRate? rate = null;
            string? playId = null;
            ActivityKey? key = null;
            var title = "";
            bool identified = false;

            void Account(long count, long writtenAt)
            {
                if (count <= 0) return;
                if (generation != store.Generation || Plugin.Options?.Enabled != true)
                {
                    // Never resurrect cleared bytes. Keep counting later writes on a long-lived stream.
                    generation = store.Generation;
                    rate = null;
                    bytes = 0;
                    transferId = 0;
                    startTime = DateTimeOffset.UtcNow;
                    started = startTime.ToUnixTimeMilliseconds();
                    clock = Stopwatch.GetTimestamp();
                    return;
                }
                if (!identified)
                {
                    identified = true;
                    var ip = Device.Address(context.Connection.RemoteIpAddress?.ToString());
                    var device = Device.From(context.User, ip);
                    var success = response.StatusCode is 200 or 206;
                    var media = success && IsMedia(request);
                    var negotiation = success && path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase);
                    var item = "";
                    if (media || negotiation)
                    {
                        var values = request.RouteValues;
                        var id = (values["itemId"] ?? values["recordingId"] ?? values["streamId"])?.ToString();
                        if (Guid.TryParse(id, out var itemId)) item = itemId.ToString("N");
                    }
                    if (negotiation && device != null) identities.Remember(device, item);
                    if (device == null && media && context.User.FindFirst("Jellyfin-IsApiKey")?.Value != "True")
                        device = identities.Resolve(request, item, ip);
                    if (device == null)
                    {
                        if (media) logger.LogDebug("Skipped a media response without a unique device match");
                        return;
                    }
                    if (media)
                    {
                        if (Guid.TryParse(item, out var guid))
                        {
                            try
                            {
                                title = titles.GetOrCreate("dam.title." + item, entry =>
                                {
                                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
                                    entry.Size = 1;
                                    var entity = library.GetItemById(guid);
                                    return entity is Episode episode
                                        ? $"{episode.SeriesName} · S{episode.ParentIndexNumber:00}E{episode.IndexNumber:00} · {episode.Name}"
                                        : entity?.Name ?? item;
                                }) ?? item;
                            }
                            catch (Exception error)
                            {
                                logger.LogDebug(error, "Could not resolve a media title");
                                title = item;
                            }
                        }
                        else title = "Live stream";
                    }
                    key = new(ActivityKey.Today, device, media ? "media" : "other", media ? item : "");
                }
                if (key is null) return;
                var now = DateTimeOffset.Now;
                var day = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (key.Day != day)
                {
                    key = key with { Day = day };
                    bytes = 0;
                    transferId = 0;
                    startTime = now;
                    clock = Stopwatch.GetTimestamp();
                }
                Transfer? sample = null;
                if (key.Kind == "media" && Plugin.Options?.ShowSpeed == true)
                {
                    if (transferId == 0) transferId = Random.Shared.NextInt64(1, long.MaxValue);
                    bytes += count;
                    var elapsed = Math.Max(TimeSpan.TicksPerMillisecond, Stopwatch.GetElapsedTime(clock, writtenAt).Ticks);
                    sample = new(transferId, startTime.UtcTicks, startTime.UtcTicks + elapsed, bytes);
                }
                var timestamp = now.ToUnixTimeMilliseconds();
                store.Record(key, new Entry
                {
                    Title = title, First = Math.Max(started, new DateTimeOffset(now.Date).ToUnixTimeMilliseconds()),
                    Last = timestamp, Bytes = count, LastRequest = key.Kind == "media" ? started : 0
                }, generation, sample);
                if (sample.HasValue && !path.EndsWith("/Download", StringComparison.OrdinalIgnoreCase))
                {
                    playId ??= request.Query["PlaySessionId"].FirstOrDefault() ?? "";
                    rate = playback.Measure(key, playId, generation, sample.Value, count, rate);
                }
            }

            // Setting Body installs ASP.NET's streaming send-file fallback, including range offsets.
            var stream = new MeteredStream(original, context.RequestAborted, (count, writtenAt) =>
            {
                try { Account(count, writtenAt); }
                catch (Exception error)
                {
                    logger.LogDebug("Skipped device accounting after {ErrorType}", error.GetType().Name);
                }
            });
            response.Body = stream;
            try { await downstream(context); }
            finally
            {
                response.Body = original;
                stream.Report();
            }
        });
        next(app);
    };

    private static bool IsMedia(HttpRequest request)
    {
        var path = request.Path.Value ?? "";
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;
        // Match the media endpoint also when Jellyfin runs behind a URL prefix.
        var categoryIndex = Array.FindLastIndex(parts, p => p.Equals("videos", StringComparison.OrdinalIgnoreCase)
            || p.Equals("audio", StringComparison.OrdinalIgnoreCase) || p.Equals("items", StringComparison.OrdinalIgnoreCase)
            || p.Equals("livetv", StringComparison.OrdinalIgnoreCase));
        if (categoryIndex < 0 || categoryIndex + 2 >= parts.Length) return false;
        var category = parts[categoryIndex].ToLowerInvariant();
        var action = parts[categoryIndex + 2].Split('.')[0].ToLowerInvariant();
        return category switch
        {
            "videos" or "audio" => action is "stream" or "universal" or "hls" or "hls1",
            "items" => action is "file" or "download",
            "livetv" => parts.Length > categoryIndex + 3 && parts[categoryIndex + 3].StartsWith("stream", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

}

// Forward every write without buffering media. Publish deltas during long transfers and on exit.
internal sealed class MeteredStream(Stream destination, CancellationToken aborted, Action<long, long> publish) : Stream
{
    private long _pending;
    private long _nextReport;
    private long _writtenAt;

    private void Written(int length)
    {
        _pending += length;
        _writtenAt = Stopwatch.GetTimestamp();
        if (Environment.TickCount64 >= _nextReport)
        {
            Report();
            _nextReport = Environment.TickCount64 + 1000;
        }
    }

    public void Report()
    {
        if (_pending == 0) return;
        publish(_pending, _writtenAt);
        _pending = 0;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
    {
        aborted.ThrowIfCancellationRequested();
        await destination.WriteAsync(data, token);
        Written(data.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        aborted.ThrowIfCancellationRequested();
        destination.Write(buffer, offset, count);
        Written(count);
    }

    public override void Flush() => destination.Flush();
    public override Task FlushAsync(CancellationToken token) => destination.FlushAsync(token);
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
