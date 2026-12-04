using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;

internal sealed class DashboardSite
{
    private const int LiveMaxAgeMs = 8000;
    private const int MaxSettingsBody = 1024;
    private const int MaxViewers = 4096;
    private static readonly long ViewerTimeout = 45L * Stopwatch.Frequency;
    private readonly string[] displayedLiveFields;
    private readonly DirectConfig config;
    private readonly DurableStore database;
    private readonly object liveGate = new object();
    private readonly object historyGate = new object();
    private readonly Dictionary<Guid, long> viewers = new Dictionary<Guid, long>();
    private readonly long started = DurableStore.Now();
    private readonly Dictionary<string, Asset> assets;
    private readonly bool basisSwitchable;
    private readonly bool historyPageEnabled;
    private readonly View standardView;
    private readonly View measuredView;
    private LiveSample live;
    private CollectorAlarm thresholds;
    private long historyLoaded;
    private DirectHistory history;

    internal DashboardSite(DirectConfig config, DurableStore database)
    {
        this.config = config;
        this.database = database;
        var historyPage = LoadAsset("history.html", "text/html");
        assets = new Dictionary<string, Asset>
        {
            { "/", LoadAsset("index.html", "text/html") },
            { "/masthead.css", LoadAsset("masthead.css", "text/css") },
            { "/viewer-presence.js", LoadAsset("viewer-presence.js", "text/javascript") },
            { "/styles.css", LoadAsset("styles.css", "text/css") },
            { "/dashboard.js", LoadAsset("dashboard.js", "text/javascript") },
            { "/history", historyPage }, { "/history/", historyPage },
            { "/history.css", LoadAsset("history.css", "text/css") },
            { "/history.js", LoadAsset("history.js", "text/javascript") },
        };
        thresholds = config.Alarm;
        basisSwitchable = config.Dashboard.HasBothBases();
        historyPageEnabled = !string.IsNullOrEmpty(config.Dashboard.HourlyField);
        standardView = CreateView("standard");
        measuredView = basisSwitchable ? CreateView("measured") : standardView;
        displayedLiveFields = config.Dashboard.DisplayedFields().ToArray();
    }

    internal void Publish(LiveSample sample)
    {
        lock (liveGate)
        {
            live = sample;
            EvaluateAlarms(DurableStore.Now());
        }
    }

    internal void Respond(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
        var path = request.Url.AbsolutePath;
        var settingsRoute = path == "/api/alarm/settings";
        var view = request.QueryString["basis"] == "measured" ? measuredView : standardView;
        if (settingsRoute && request.HttpMethod == "PUT")
        {
            var body = ReadSettingsBody(request, response);
            if (body != null) UpdateAlarmSettings(body, view, response);
            return;
        }
        if (request.HttpMethod != "GET")
        {
            response.Headers["Allow"] = settingsRoute ? "PUT" : "GET";
            response.StatusCode = 405;
            return;
        }
        if (path == "/api/live")
        {
            SerialCollector.WriteJson(response, 200, Snapshot(view, CountViewers(request)));
            return;
        }
        if (path == "/api/status")
        {
            SerialCollector.WriteJson(response, 200, StatusSnapshot(CountViewers(request)));
            return;
        }
        if (path == "/api/history" || path == "/api/history/dates")
        {
            RespondHistory(request, response, path, view);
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

    private int CountViewers(HttpListenerRequest request)
    {
        Guid viewer;
        var knownId = Guid.TryParseExact(request.Headers["X-CEMS-Viewer"], "N", out viewer);
        lock (viewers)
        {
            var now = Stopwatch.GetTimestamp();
            foreach (var entry in viewers.Where(entry => now - entry.Value >= ViewerTimeout).ToArray())
                viewers.Remove(entry.Key);
            if (knownId && (viewers.Count < MaxViewers || viewers.ContainsKey(viewer)))
                viewers[viewer] = now;
            return viewers.Count;
        }
    }

    private object Snapshot(View view, int onlineViewers)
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
            return new
            {
                status = ConnectionState(now),
                siteName = config.SiteName,
                onlineViewers,
                sampledAt = live == null ? null : DurableStore.Iso(live.Stamp),
                values = live == null ? new Dictionary<string, double?>() : live.Values,
                historyBasis = basisSwitchable ? view.Basis : config.Points.ContainsKey("nmhcStandard") ? "standard" : "measured",
                concentrationBasis = basisSwitchable ? view.Basis : null,
                historyPage = historyPageEnabled,
                display = view.Display,
                currentHistory.minuteTrend,
                currentHistory.hourly,
                alarm = AlarmSnapshot(view, now),
            };
        }
    }

    private object StatusSnapshot(int onlineViewers)
    {
        lock (liveGate)
            return new { status = ConnectionState(DurableStore.Now()), siteName = config.SiteName, onlineViewers,
                sampledAt = live == null ? null : DurableStore.Iso(live.Stamp) };
    }

    private string ConnectionState(long now)
    {
        if (now - (live == null ? started : live.Stamp) > LiveMaxAgeMs) return "offline";
        if (live == null) return "connecting";
        return displayedLiveFields.Any(field => !live.Values.ContainsKey(field) || !live.Values[field].HasValue) ? "partial" : "live";
    }

    private void RespondHistory(HttpListenerRequest request, HttpListenerResponse response, string path, View view)
    {
        if (!historyPageEnabled)
        {
            SerialCollector.WriteJson(response, 404, new { error = "本站未配置历史浓度点位" });
            return;
        }
        var query = request.QueryString;
        var now = DurableStore.Now();
        var lastHour = now - now % DurableStore.Hour;
        var field = view.Display.HourlyField;
        if (path == "/api/history/dates")
        {
            long month;
            if (!HistoryDate.TryStart(query["month"], "yyyy-MM", out month))
                SerialCollector.WriteJson(response, 400, new { error = "月份格式无效" });
            else SerialCollector.WriteJson(response, 200, new
            {
                dates = database.AvailableHistoryDates(month, Math.Min(lastHour, HistoryDate.NextMonth(month)), field),
            });
            return;
        }
        long start;
        long end;
        var daily = false;
        if (query["start"] != null || query["end"] != null)
        {
            long last;
            if (!HistoryDate.TryStart(query["start"], "yyyy-MM-dd", out start) ||
                !HistoryDate.TryStart(query["end"], "yyyy-MM-dd", out last) || start > last || last >= lastHour ||
                database.AvailableHistoryDates(start, Math.Min(start + HistoryDate.Day, lastHour), field).Length == 0 ||
                (last != start && database.AvailableHistoryDates(last, Math.Min(last + HistoryDate.Day, lastHour), field).Length == 0))
            {
                SerialCollector.WriteJson(response, 400, new { error = "请选择有有效记录的起止日期，且开始日期不得晚于结束日期" });
                return;
            }
            end = Math.Min(last + HistoryDate.Day, lastHour);
            daily = end - start > 8 * HistoryDate.Day;
        }
        else
        {
            var period = query["period"] ?? "168";
            if (period != "24" && period != "168" && period != "720")
            {
                SerialCollector.WriteJson(response, 400, new { error = "时间范围无效" });
                return;
            }
            daily = period == "720";
            end = daily ? HistoryDate.Midnight(now) : lastHour;
            start = end - int.Parse(period) * DurableStore.Hour;
        }
        SerialCollector.WriteJson(response, 200, new
        {
            siteName = config.SiteName, basis = basisSwitchable ? view.Basis : null,
            concentration = new { name = view.Display.NameOf(field), unit = view.Display.UnitOf(field) },
            parameters = view.Display.Parameters, emission = !string.IsNullOrEmpty(view.Display.EmissionFlow),
            calendar = database.HistoricalDateBounds(lastHour), report = database.HistoricalRange(start, end, daily, view.Display),
        });
    }

    private double? AlarmReading(View view, long now)
    {
        double? value;
        return thresholds.Enabled && live != null && now - live.Stamp <= LiveMaxAgeMs &&
            live.Values.TryGetValue(view.AlarmField, out value) ? value : null;
    }

    private void EvaluateAlarms(long now)
    {
        EvaluateAlarm(standardView, now);
        if (basisSwitchable) EvaluateAlarm(measuredView, now);
    }

    private void EvaluateAlarm(View view, long now)
    {
        var value = AlarmReading(view, now);
        if (value.HasValue)
            view.AlarmLevel = value > thresholds.Long ? "long" : value > thresholds.Short ? "short" : "none";
    }

    private object AlarmSnapshot(View view, long now)
    {
        return new
        {
            level = view.AlarmLevel, @short = thresholds.Short, @long = thresholds.Long, dataAvailable = AlarmReading(view, now).HasValue,
            enabled = thresholds.Enabled, field = view.AlarmField, name = config.Dashboard.NameOf(view.AlarmField), unit = config.Dashboard.UnitOf(view.AlarmField),
            basis = standardView.AlarmField != measuredView.AlarmField ? view.Basis : null,
        };
    }

    private string ReadSettingsBody(HttpListenerRequest request, HttpListenerResponse response)
    {
        var origin = DashboardConfiguration.NormalizeOrigin(request.Headers["Origin"]);
        var fetchSite = request.Headers["Sec-Fetch-Site"];
        if (origin == null ||
            (!origin.Equals(request.Url.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) &&
             !config.DashboardAllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(fetchSite) && fetchSite != "same-origin"))
        {
            SerialCollector.WriteJson(response, 403, new { error = "请求来源无效" });
            return null;
        }
        if (!string.Equals((request.ContentType ?? "").Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
        {
            SerialCollector.WriteJson(response, 415, new { error = "设置需要 JSON" });
            return null;
        }
        var bytes = new byte[MaxSettingsBody + 1];
        var count = 0;
        while (request.ContentLength64 <= MaxSettingsBody && count < bytes.Length)
        {
            var read = request.InputStream.Read(bytes, count, bytes.Length - count);
            if (read == 0) break;
            count += read;
        }
        if (request.ContentLength64 > MaxSettingsBody || count > MaxSettingsBody)
        {
            SerialCollector.WriteJson(response, 413, new { error = "设置请求过大" });
            return null;
        }
        return Encoding.UTF8.GetString(bytes, 0, count);
    }

    private View CreateView(string basis)
    {
        return new View(basis, basisSwitchable ? config.Dashboard.WithBasis(basis) : config.Dashboard,
            basisSwitchable ? config.Dashboard.FieldForBasis(thresholds.Field, basis) : thresholds.Field);
    }

    private void UpdateAlarmSettings(string body, View view, HttpListenerResponse response)
    {
        double lower, upper;
        if (!CollectorConfigFile.ReadThresholds(body, out lower, out upper))
        {
            SerialCollector.WriteJson(response, 400, new { error = "请输入两个数值，且第二档必须大于第一档" });
            return;
        }
        object updated;
        lock (liveGate)
        {
            if (!thresholds.Enabled)
            {
                SerialCollector.WriteJson(response, 409, new { error = "本站未启用超限报警" });
                return;
            }
            var next = new CollectorAlarm { Enabled = thresholds.Enabled, Field = thresholds.Field, Short = lower, Long = upper };
            try { CollectorConfigFile.Update(config.ConfigPath, document => CollectorConfigFile.Put(document, "Alarm", next)); }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                Console.Error.WriteLine("Alarm settings: " + error.Message);
                SerialCollector.WriteJson(response, 500, new { error = "阈值保存失败，请检查看板的存储目录" });
                return;
            }
            thresholds = next;
            var now = DurableStore.Now();
            EvaluateAlarms(now);
            updated = AlarmSnapshot(view, now);
        }
        SerialCollector.WriteJson(response, 200, updated);
    }

    private sealed class View
    {
        internal readonly string Basis;
        internal readonly DashboardConfiguration Display;
        internal readonly string AlarmField;
        internal string AlarmLevel = "none";

        internal View(string basis, DashboardConfiguration display, string alarmField)
        {
            Basis = basis; Display = display; AlarmField = alarmField;
        }
    }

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

    private sealed class Asset
    {
        internal readonly string ContentType;
        internal readonly byte[] Bytes;
        internal Asset(string contentType, byte[] bytes) { ContentType = contentType; Bytes = bytes; }
    }
}
