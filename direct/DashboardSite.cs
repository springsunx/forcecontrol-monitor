using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
#if NET
using System.Text.Json;
#else
using System.Web.Script.Serialization;
#endif

internal sealed class DashboardSite
{
    private const int LiveMaxAgeMs = 8000;
    private const int MaxAlarmBody = 1024;
    private static readonly string[] DisplayedLiveFields = DurableStore.LiveFields.Where(field => field != "oxygen").ToArray();
    private readonly DirectConfig config;
    private readonly DurableStore database;
    private readonly object liveGate = new object();
    private readonly object historyGate = new object();
    private readonly long started = DurableStore.Now();
    private readonly Dictionary<string, Asset> assets;
    private LiveSample live;
    private AlarmThresholds thresholds;
    private string alarmLevel = "none";
    private long historyLoaded;
    private DirectHistory history;

    internal DashboardSite(DirectConfig config, DurableStore database)
    {
        this.config = config;
        this.database = database;
        assets = new Dictionary<string, Asset>
        {
            { "/", LoadAsset("index.html", "text/html") },
            { "/styles.css", LoadAsset("styles.css", "text/css") },
            { "/dashboard.js", LoadAsset("dashboard.js", "text/javascript") },
        };
        thresholds = new AlarmThresholds(30, 40);
        try { thresholds = ParseThresholds(File.ReadAllText(config.AlarmSettingsFile)); }
        catch (FileNotFoundException) { }
        catch (Exception error)
        {
            if (!(error is InvalidDataException) && !(error is IOException) && !(error is UnauthorizedAccessException)) throw;
            Console.Error.WriteLine("Alarm settings: " + error.Message);
        }
    }

    internal void Publish(LiveSample sample)
    {
        lock (liveGate)
        {
            live = sample;
            EvaluateAlarm(DurableStore.Now());
        }
    }

    internal void Respond(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
        var path = request.Url.AbsolutePath;
        if (path == "/api/alarm/settings" && request.HttpMethod == "PUT")
        {
            UpdateAlarmSettings(request, response);
            return;
        }
        if (request.HttpMethod != "GET")
        {
            response.Headers["Allow"] = path == "/api/alarm/settings" ? "PUT" : "GET";
            response.StatusCode = 405;
            return;
        }
        if (path == "/api/live")
        {
            SerialCollector.WriteJson(response, 200, Snapshot());
            return;
        }
        if (path == "/healthz")
        {
            SerialCollector.WriteResponse(response, 200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("ok\n"));
            return;
        }
        Asset asset;
        if (assets.TryGetValue(path, out asset))
            SerialCollector.WriteResponse(response, 200, asset.ContentType, asset.Bytes);
        else response.StatusCode = 404;
    }

    private object Snapshot()
    {
        var now = DurableStore.Now();
        DirectHistory currentHistory;
        lock (historyGate)
        {
            if (history == null || now < historyLoaded || now - historyLoaded >= 10000)
            {
                history = database.History(now);
                historyLoaded = now;
            }
            currentHistory = history;
        }
        lock (liveGate)
        {
            var offline = now - (live == null ? started : live.Stamp) > LiveMaxAgeMs;
            var status = offline ? "offline" : live == null ? "connecting" :
                DisplayedLiveFields.Any(field => !live.Values.ContainsKey(field) || !live.Values[field].HasValue) ? "partial" : "live";
            return new
            {
                status,
                siteName = config.SiteName,
                sampledAt = live == null ? null : DurableStore.Iso(live.Stamp),
                values = live == null ? new Dictionary<string, double?>() : live.Values,
                historyBasis = config.Points.ContainsKey("nmhcStandard") ? "standard" : "measured",
                currentHistory.minuteTrend,
                currentHistory.hourly,
                alarm = AlarmSnapshot(now),
            };
        }
    }

    private double? AlarmReading(long now)
    {
        double? value;
        return live != null && now - live.Stamp <= LiveMaxAgeMs &&
            live.Values.TryGetValue("nmhcMeasured", out value) ? value : null;
    }

    private void EvaluateAlarm(long now)
    {
        var value = AlarmReading(now);
        if (value.HasValue)
            alarmLevel = value > thresholds.Long ? "long" : value > thresholds.Short ? "short" : "none";
    }

    private object AlarmSnapshot(long now)
    {
        return new { level = alarmLevel, @short = thresholds.Short, @long = thresholds.Long, dataAvailable = AlarmReading(now).HasValue };
    }

    private void UpdateAlarmSettings(HttpListenerRequest request, HttpListenerResponse response)
    {
        Uri origin;
        var fetchSite = request.Headers["Sec-Fetch-Site"];
        if (!Uri.TryCreate(request.Headers["Origin"], UriKind.Absolute, out origin) ||
            origin.GetLeftPart(UriPartial.Authority) != request.Url.GetLeftPart(UriPartial.Authority) ||
            origin.PathAndQuery != "/" || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0 ||
            (!string.IsNullOrEmpty(fetchSite) && fetchSite != "same-origin"))
        {
            SerialCollector.WriteJson(response, 403, new { error = "请求来源无效" });
            return;
        }
        if (!string.Equals((request.ContentType ?? "").Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
        {
            SerialCollector.WriteJson(response, 415, new { error = "阈值设置需要 JSON" });
            return;
        }
        var bytes = new byte[MaxAlarmBody + 1];
        var count = 0;
        while (request.ContentLength64 <= MaxAlarmBody && count < bytes.Length)
        {
            var read = request.InputStream.Read(bytes, count, bytes.Length - count);
            if (read == 0) break;
            count += read;
        }
        if (request.ContentLength64 > MaxAlarmBody || count > MaxAlarmBody)
        {
            SerialCollector.WriteJson(response, 413, new { error = "阈值设置请求过大" });
            return;
        }
        AlarmThresholds next;
        try { next = ParseThresholds(Encoding.UTF8.GetString(bytes, 0, count)); }
        catch (InvalidDataException)
        {
            SerialCollector.WriteJson(response, 400, new { error = "请输入两个数值，且第二档必须大于第一档" });
            return;
        }
        object updated;
        lock (liveGate)
        {
            try { SaveThresholds(next); }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                Console.Error.WriteLine("Alarm settings: " + error.Message);
                SerialCollector.WriteJson(response, 500, new { error = "阈值保存失败，请检查看板的存储目录" });
                return;
            }
            thresholds = next;
            var now = DurableStore.Now();
            EvaluateAlarm(now);
            updated = AlarmSnapshot(now);
        }
        SerialCollector.WriteJson(response, 200, updated);
    }

    private void SaveThresholds(AlarmThresholds value)
    {
        var path = config.AlarmSettingsFile;
        var temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, SerialCollector.Json(new { @short = value.Short, @long = value.Long }) + "\n");
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    private static AlarmThresholds ParseThresholds(string text)
    {
        double lower, upper;
#if NET
        try
        {
            using (var document = JsonDocument.Parse(text))
            {
                var value = document.RootElement;
                JsonElement first, second;
                if (value.ValueKind != JsonValueKind.Object ||
                    !value.TryGetProperty("short", out first) || first.ValueKind != JsonValueKind.Number || !first.TryGetDouble(out lower) ||
                    !value.TryGetProperty("long", out second) || second.ValueKind != JsonValueKind.Number || !second.TryGetDouble(out upper))
                    throw new InvalidDataException("Alarm thresholds must be numbers.");
            }
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid alarm settings JSON.", error); }
#else
        Dictionary<string, object> value;
        try { value = new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>; }
        catch (ArgumentException error) { throw new InvalidDataException("Invalid alarm settings JSON.", error); }
        catch (InvalidOperationException error) { throw new InvalidDataException("Invalid alarm settings JSON.", error); }
        object first, second;
        if (value == null || !value.TryGetValue("short", out first) || !value.TryGetValue("long", out second) ||
            !IsJsonNumber(first) || !IsJsonNumber(second)) throw new InvalidDataException("Alarm thresholds must be numbers.");
        lower = Convert.ToDouble(first, CultureInfo.InvariantCulture);
        upper = Convert.ToDouble(second, CultureInfo.InvariantCulture);
#endif
        if (!RegisterPoint.Finite(lower) || !RegisterPoint.Finite(upper) || lower < 0 || upper <= lower)
            throw new InvalidDataException("Alarm thresholds require 0 <= short < long.");
        return new AlarmThresholds(lower, upper);
    }

#if !NET
    private static bool IsJsonNumber(object value)
    {
        return value is int || value is long || value is decimal || value is double;
    }
#endif

    private static Asset LoadAsset(string name, string mediaType)
    {
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("CemsDashboard." + name))
        using (var buffer = new MemoryStream())
        {
            if (source == null) throw new InvalidOperationException("Missing dashboard asset " + name);
            source.CopyTo(buffer);
            return new Asset(mediaType + "; charset=utf-8", buffer.ToArray());
        }
    }

    private sealed class AlarmThresholds
    {
        internal readonly double Short, Long;
        internal AlarmThresholds(double lower, double upper) { Short = lower; Long = upper; }
    }

    private sealed class Asset
    {
        internal readonly string ContentType;
        internal readonly byte[] Bytes;
        internal Asset(string contentType, byte[] bytes) { ContentType = contentType; Bytes = bytes; }
    }
}
