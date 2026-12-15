using System.Text;
using System.Text.Encodings.Web;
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
        var library = app.ApplicationServices.GetRequiredService<ILibraryManager>();
        var titles = app.ApplicationServices.GetRequiredService<IMemoryCache>();
        var logger = app.ApplicationServices.GetRequiredService<ILogger<TrafficFilter>>();
        app.Use(async (context, downstream) =>
        {
            var request = context.Request;
            var path = request.Path.Value ?? "";
            var options = Plugin.Options;
            if (options?.Enabled != true || HttpMethods.IsHead(request.Method)
                || request.Headers.ContainsKey("Upgrade")
                || (path.Contains("/DeviceActivityMonitor/", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith("/Sample", StringComparison.OrdinalIgnoreCase)))
            {
                await downstream(context);
                return;
            }

            var normalized = path.TrimEnd('/');
            if (options.ShowSpeed && HttpMethods.IsGet(request.Method)
                && (normalized.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
                    || normalized.EndsWith("/web", StringComparison.OrdinalIgnoreCase)))
            {
                await AddSpeedScript(context, downstream, normalized);
                return;
            }
            if (path.Contains("/web/", StringComparison.OrdinalIgnoreCase))
            {
                await downstream(context);
                return;
            }

            var response = context.Response;
            var original = response.Body;
            var generation = store.Generation;
            var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ActivityKey? key = null;
            var title = "";
            bool identified = false;

            void Account(long count)
            {
                if (count <= 0 || generation != store.Generation || Plugin.Options?.Enabled != true) return;
                if (!identified)
                {
                    identified = true;
                    // Authentication and base-path handling have run by the first body write.
                    var ip = context.Connection.RemoteIpAddress;
                    var device = Device.From(context.User, (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString());
                    if (device is null) return;
                    var media = response.StatusCode is 200 or 206 && IsMedia(request);
                    var kind = media ? "media" : "other";
                    var item = "";
                    if (media)
                    {
                        var values = request.RouteValues;
                        var id = (values["itemId"] ?? values["recordingId"] ?? values["streamId"])?.ToString();
                        if (Guid.TryParse(id, out var guid))
                        {
                            item = guid.ToString("N");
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
                    key = new(ActivityKey.Today, device, kind, item);
                }
                if (key is null) return;
                var now = DateTimeOffset.Now;
                var day = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (key.Day != day) key = key with { Day = day };
                var timestamp = now.ToUnixTimeMilliseconds();
                store.Record(key, new Entry
                {
                    Title = title, First = Math.Max(started, new DateTimeOffset(now.Date).ToUnixTimeMilliseconds()),
                    Last = timestamp, Bytes = count, LastRequest = key.Kind == "media" ? started : 0
                }, generation);
            }

            // Setting Body installs ASP.NET's streaming send-file fallback, including range offsets.
            var stream = new MeteredStream(original, context.RequestAborted, Account);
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
        var category = parts[0].ToLowerInvariant();
        var action = parts[2].Split('.')[0].ToLowerInvariant();
        return category switch
        {
            "videos" or "audio" => action is "stream" or "universal" or "hls" or "hls1",
            "items" => action is "file" or "download",
            "livetv" => parts.Length >= 4 && parts[3].StartsWith("stream", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static async Task AddSpeedScript(HttpContext context, RequestDelegate next, string path)
    {
        var response = context.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        var encoding = context.Request.Headers.AcceptEncoding;
        context.Request.Headers.Remove("Accept-Encoding");
        try { await next(context); }
        finally
        {
            response.Body = original;
            context.Request.Headers.AcceptEncoding = encoding;
        }
        if (response.StatusCode == 200 && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true
            && !response.Headers.ContainsKey("Content-Encoding") && buffer.Length < 1_500_000)
        {
            var html = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0)
            {
                var prefix = HtmlEncoder.Default.Encode(path[..path.LastIndexOf("/web", StringComparison.OrdinalIgnoreCase)]);
                var script = $"<script defer src=\"{prefix}/DeviceActivityMonitor/Probe.js\"></script>";
                response.ContentLength = null;
                response.Headers.CacheControl = "private, no-store";
                await original.WriteAsync(Encoding.UTF8.GetBytes(html.Insert(end, script)), context.RequestAborted);
                return;
            }
        }
        buffer.Position = 0;
        await buffer.CopyToAsync(original, context.RequestAborted);
    }
}

// Forward every write without buffering media. Publish deltas during long transfers and on exit.
internal sealed class MeteredStream(Stream destination, CancellationToken aborted, Action<long> publish) : Stream
{
    private long _pending;
    private long _nextReport;

    private void Written(int length)
    {
        _pending += length;
        if (Environment.TickCount64 >= _nextReport)
        {
            Report();
            _nextReport = Environment.TickCount64 + 1000;
        }
    }

    public void Report()
    {
        if (_pending == 0) return;
        publish(_pending);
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
