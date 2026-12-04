using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static class DirectTests
{
    private static void Require(bool success, string what)
    {
        if (!success) throw new Exception("Failed: " + what);
    }

    public static int Main()
    {
        var path = Path.Combine(Path.GetTempPath(), "direct-test-" + Guid.NewGuid().ToString("N") + ".sqlite3");
        try
        {
            Require(RtuReader.Crc(Encoding.ASCII.GetBytes("123456789"), 9) == 0x4b37, "reference CRC");
            var request = RtuReader.Request(1, 4, 232, 2);
            Require(request.Take(6).SequenceEqual(new byte[] { 1, 4, 0, 232, 0, 2 }), "read request");
            try { RtuReader.Request(1, 6, 232, 1); throw new Exception("Write function accepted"); }
            catch (ArgumentException) { }
            var frame = new byte[] { 1, 4, 4, 0, 0, 65, 168, 0, 0 };
            var crc = RtuReader.Crc(frame, 7);
            frame[7] = (byte)crc;
            frame[8] = (byte)(crc >> 8);
            var points = new Dictionary<string, RegisterPoint> {
                { "nmhcMeasured", new RegisterPoint { Function = 4, Address = 232, Format = "f32", Order = "CDAB" } }
            };
            var sample = RtuReader.Sample(points, (function, address, count) =>
            {
                Require(function == 4 && address == 232 && count == 2, "poll range");
                return RtuReader.Reply(frame, 1, function, count);
            });
            Require(sample["nmhcMeasured"] == 21, "poll float decode");
            var calculated = new Dictionary<string, double?> { { "nmhcStandard", 2.5 }, { "flow", 200 } };
            SerialCollector.FillEmissionRate(new DirectConfig { EmissionRateFromStandardFlow = true }, calculated);
            Require(Math.Abs(calculated["nmhcEmissionRate"].Value - 0.0005) < 1e-10, "site emission calculation");
            calculated["flow"] = null;
            SerialCollector.FillEmissionRate(new DirectConfig { EmissionRateFromStandardFlow = true }, calculated);
            Require(!calculated["nmhcEmissionRate"].HasValue, "missing flow stays unknown");
            frame[4]++;
            try { RtuReader.Reply(frame, 1, 4, 2); throw new Exception("Invalid CRC accepted"); }
            catch (IOException) { }
            var now = DurableStore.Now();
            var hour = now - now % DurableStore.Hour;
            var previousHour = hour - DurableStore.Hour;
            sample["nmhcEmissionRate"] = 0.25;
            sample["nmhcStandard"] = 23;
            using (var database = new DurableStore(path, 2, 2))
            {
                database.Store(previousHour, sample, true);
                database.Store(previousHour + 1000, sample, true);
                database.Store(previousHour + DurableStore.Minute, sample, true);
                database.Store(previousHour + DurableStore.Minute + 1000, sample, true);
                database.Store(previousHour + DurableStore.Minute + 2000,
                    new Dictionary<string, double?> { { "nmhcMeasured", 999 } }, false);
                database.Store(previousHour + 2 * DurableStore.Minute,
                    new Dictionary<string, double?> { { "nmhcMeasured", 999 } }, true);
                database.Store(previousHour + 2 * DurableStore.Minute + 100,
                    new Dictionary<string, double?> { { "nmhcMeasured", 999 } }, true);
                database.Store(hour, sample, true);
                database.Store(hour + 1000, sample, true);
                var massHour = previousHour - DurableStore.Hour;
                var recorder = new MinuteAccumulator(database, 2);
                recorder.Add(massHour, new Dictionary<string, double?> { { "nmhcStandard", 10 }, { "flow", 1800000 } });
                recorder.Add(massHour + 1000, new Dictionary<string, double?> { { "nmhcStandard", 30 }, { "flow", 600000 } });
                recorder.Add(massHour + DurableStore.Minute, new Dictionary<string, double?> { { "nmhcStandard", 60 }, { "flow", 600000 } });
                recorder.Add(massHour + DurableStore.Minute + 1000, new Dictionary<string, double?> { { "nmhcStandard", 60 }, { "flow", 600000 } });
                recorder.Add(massHour + 2 * DurableStore.Minute, new Dictionary<string, double?> { { "nmhcStandard", 999 } });
                recorder.Add(massHour + 2 * DurableStore.Minute + 1000, new Dictionary<string, double?> { { "nmhcStandard", 999 } });
                recorder.FinishBefore(previousHour);
            }
            using (var database = new DurableStore(path, 2, 2))
            {
                var live = SerialCollector.Json(database.Live());
                Require(live.Contains("\"nmhcMeasured\":21") && live.Contains("\"methaneMeasured\":null"), "persistent live data");
                var history = SerialCollector.Json(database.History(hour + 2 * DurableStore.Minute));
                Require(history.Split(new[] { "\"startAt\"" }, StringSplitOptions.None).Length == 15, "12 hours and two minutes");
                Require(history.Contains(DurableStore.Iso(previousHour) +
                    "\",\"thcMeasured\":null,\"methaneMeasured\":null,\"nmhcMeasured\":21,\"nmhcEmissionRate\":0.25"),
                    "quality, distinct seconds, hourly measurements and emissions");
                Require(history.Contains(DurableStore.Iso(hour) +
                    "\",\"thcMeasured\":null,\"methaneMeasured\":null,\"nmhcMeasured\":21"), "completed minute");
                Require(history.Split(new[] { "\"nmhcStandard\":23" }, StringSplitOptions.None).Length == 3,
                    "standard concentration is available for the legacy minute and hour");
                Require(history.Contains("\"nmhcEmissionKg\":1}"), "hourly mass sums the product of each valid minute's concentration and flow");
                Require(history.Contains("\"nmhcStandard\":23,\"nmhcEmissionKg\":null"), "legacy rate alone does not supply mass");
                CheckApi(database, live);
                CheckDashboard(database, path + ".serial.json", path + ".alarm.json", previousHour);
                var stamp = hour + 3 * DurableStore.Minute;
                var oldMethane = new Dictionary<string, double?> { { "methaneMeasured", 8 } };
                database.Store(stamp, oldMethane, true);
                database.Store(stamp + 1000, oldMethane, true);
                var recorder = new MinuteAccumulator(database, 2);
                recorder.Add(stamp, new Dictionary<string, double?> { { "nmhcMeasured", 21 }, { "nmhcStandard", 31 } });
                recorder.Add(stamp + 500, new Dictionary<string, double?> { { "nmhcMeasured", 24 }, { "nmhcStandard", 34 } });
                recorder.Add(stamp + 2000, new Dictionary<string, double?> { { "nmhcMeasured", 27 }, { "nmhcStandard", 37 } });
                var next = stamp + DurableStore.Minute;
                recorder.FinishBefore(next - 1);
                Require(!SerialCollector.Json(database.History(next)).Contains("\"nmhcMeasured\":24"), "unfinished minutes are not stored");
                recorder.FinishBefore(next);
                recorder.Add(next, new Dictionary<string, double?> { { "nmhcMeasured", 99 } });
                recorder.Add(next + 100, new Dictionary<string, double?> { { "nmhcMeasured", 99 } });
                recorder.FinishBefore(next + DurableStore.Minute);
            }
            using (var database = new DurableStore(path, 2, 2))
            {
                var stamp = hour + 3 * DurableStore.Minute;
                var history = SerialCollector.Json(database.History(stamp + 2 * DurableStore.Minute));
                Require(history.Contains(DurableStore.Iso(stamp) +
                    "\",\"thcMeasured\":null,\"methaneMeasured\":8,\"nmhcMeasured\":24,\"thcStandard\":null,\"methaneStandard\":null,\"nmhcStandard\":34"),
                    "standard minute average and existing raw history coexist");
                Require(!history.Contains("\"nmhcMeasured\":99"), "minute aggregate keeps distinct-second quality");
                var duplicate = new MinuteAccumulator(database, 2);
                duplicate.Add(stamp, new Dictionary<string, double?> { { "nmhcMeasured", 88 } });
                duplicate.Add(stamp + 1000, new Dictionary<string, double?> { { "nmhcMeasured", 88 } });
                duplicate.FinishBefore(stamp + DurableStore.Minute);
                Require(!SerialCollector.Json(database.History(stamp + DurableStore.Minute)).Contains("\"nmhcMeasured\":88"), "one durable record per minute");
            }
            CheckCustomFactor(path + ".custom.sqlite3");
            Console.WriteLine("PASS read-only RTU, legacy HTTPS API, integrated display, custom factors, single-file alarms and SQLite history");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm", path + ".serial.json", path + ".alarm.json",
                path + ".custom.sqlite3", path + ".custom.sqlite3-wal", path + ".custom.sqlite3-shm" }) File.Delete(file);
        }
    }

    private static void CheckDashboard(DurableStore database, string configPath, string settingsFile, long sampleHour)
    {
        var original = new DirectConfig { DashboardEnabled = true, SiteName = "Win7 CEMS test", AlarmSettingsFile = settingsFile };
        const string proxyOrigin = "https://monitor.example.test";
        original.DashboardAllowedOrigins = new[] { proxyOrigin + ":443/" };
        foreach (var key in DurableStore.LiveFields.Where(key => key != "oxygen"))
            original.Points.Add(key, new RegisterPoint { Function = 4, Address = 232, Format = "f32" });
        File.WriteAllText(configPath, SerialCollector.Json(original));
        File.WriteAllText(settingsFile, "{\"short\":29,\"long\":42}");
        var config = DirectConfig.Load(configPath);
        config.PersistDashboard();
        Require(config.Alarm.Short == 29 && config.Alarm.Long == 42 &&
            !CollectorConfigFile.Has(CollectorConfigFile.Parse(File.ReadAllText(configPath)), "AlarmSettingsFile"),
            "legacy thresholds are migrated to the unified config");
        var dashboard = new DashboardSite(config, database);
        var temporaryPort = new TcpListener(IPAddress.Loopback, 0);
        temporaryPort.Start();
        var address = "http://127.0.0.1:" + ((IPEndPoint)temporaryPort.LocalEndpoint).Port;
        temporaryPort.Stop();
        using (var listener = new HttpListener())
        {
            listener.Prefixes.Add(address + "/");
            listener.Start();
            var serving = new Thread(() =>
            {
                try
                {
                    while (listener.IsListening)
                        SerialCollector.Respond(listener.GetContext(), database, null, null, dashboard);
                }
                catch (HttpListenerException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };
            serving.Start();
            try
            {
                Require(DashboardRequest(address + "/", 200).Contains("排放量（kg）"), "embedded current dashboard");
                Require(DashboardRequest(address + "/styles.css", 200).Contains(".hour-emission"), "embedded styles");
                Require(DashboardRequest(address + "/dashboard.js", 200).Contains("nmhcEmissionKg"), "embedded script");
                Require(DashboardRequest(address + "/", 200).Contains("href=\"/history\"") &&
                    DashboardRequest(address + "/history", 200).Contains("href=\"/\"") &&
                    DashboardRequest(address + "/history.js", 200).Contains("/api/history/dates") &&
                    DashboardRequest(address + "/history.css", 200).Contains("grid-template-areas: \"selection\" \"plots\""),
                    "the live entry and responsive history page are embedded");
                Require(DashboardRequest(address + "/", 200).Contains("href=\"/masthead.css\"") &&
                    DashboardRequest(address + "/history", 200).Contains("href=\"/masthead.css\"") &&
                    DashboardRequest(address + "/masthead.css", 200).Contains(".masthead-title h1"), "both pages use the shared masthead");
                Require(DashboardRequest(address + "/", 200).Contains("/viewer-presence.js") &&
                    DashboardRequest(address + "/history", 200).Contains("/viewer-presence.js") &&
                    DashboardRequest(address + "/viewer-presence.js", 200).Contains("X-CEMS-Viewer"), "both pages load the viewer counter");
                var firstViewer = Guid.NewGuid().ToString("N");
                Require(DashboardRequest(address + "/api/status", 200, viewerId: "invalid").Contains("\"onlineViewers\":0") &&
                    DashboardRequest(address + "/api/live", 200, viewerId: firstViewer).Contains("\"onlineViewers\":1") &&
                    DashboardRequest(address + "/api/status", 200, viewerId: firstViewer.ToUpperInvariant()).Contains("\"onlineViewers\":1") &&
                    DashboardRequest(address + "/api/status", 200, viewerId: Guid.NewGuid().ToString("N")).Contains("\"onlineViewers\":2") &&
                    DashboardRequest(address + "/api/live", 200).Contains("\"onlineViewers\":2"),
                    "live and history share a count of unique browser IDs and ignore ordinary API traffic");
                var historyUrl = address + "/api/history";
                var standardReport = DashboardRequest(historyUrl + "?period=24", 200);
                Require(standardReport.Contains("\"validHours\":2,\"massHours\":1") && standardReport.Contains("\"total\":1") &&
                    standardReport.Contains("\"flow\":900000"), "hourly history reuses minute quality, flow and mass rules");
                Require(DashboardRequest(historyUrl + "?period=24&basis=measured", 200).Contains("\"mean\":21,\"total\":null"),
                    "measured history uses measured readings and preserves unavailable mass");
                Require(DashboardRequest(historyUrl + "?period=720", 200).Contains("\"daily\":true,\"hours\":720"), "30-day aggregation");
                var date = HistoryDate.Label(sampleHour);
                Require(DashboardRequest(historyUrl + "/dates?month=" + date.Substring(0, 7), 200).Contains("\"" + date + "\""),
                    "date availability includes legacy minute readings");
                DashboardRequest(historyUrl + "?start=" + date + "&end=" + date, 200);
                DashboardRequest(historyUrl + "?start=1971-01-01&end=1971-01-01", 400);
                DashboardRequest(historyUrl + "?start=2026-02-31&end=" + date, 400);
                DashboardRequest(historyUrl + "/dates?month=2026-13", 400);
                DashboardRequest(address + "/api/v1/live", 404);
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"status\":\"connecting\""), "initial dashboard state");
                var values = DurableStore.LiveFields.ToDictionary(field => field, field => (double?)1);
                values["nmhcMeasured"] = 40;
                values["oxygen"] = null;
                dashboard.Publish(new LiveSample(DurableStore.Now(), values));
                var reading = DashboardRequest(address + "/api/live", 200);
                var status = DashboardRequest(address + "/api/status", 200);
                Require(status.Contains("\"status\":\"live\"") && status.Contains("\"siteName\":\"Win7 CEMS test\"") &&
                    !status.Contains("\"hourly\""), "history masthead reads live state without querying history");
                Require(reading.Contains("\"status\":\"live\"") && reading.Contains("\"oxygen\":null"),
                    "a missing hidden point preserves live status");
                Require(reading.Contains("\"historyBasis\":\"standard\"") && reading.Contains("\"nmhcEmissionKg\":1") &&
                    reading.Contains("\"level\":\"none\"") && reading.Contains("\"field\":\"nmhcStandard\"") &&
                    reading.Contains("\"siteName\":\"Win7 CEMS test\""),
                    "the default dashboard uses standard concentrations and the matching alarm field");
                var savedBeforeSwitch = File.ReadAllText(configPath);
                var measuredUrl = address + "/api/live?basis=measured";
                DashboardRequest(address + "/api/display/basis", 405, address, "{\"basis\":\"measured\"}");
                var measured = DashboardRequest(measuredUrl, 200);
                Require(measured.Contains("\"concentrationBasis\":\"measured\"") && measured.Contains("\"field\":\"nmhcMeasured\"") &&
                    measured.Contains("\"MinuteTrend\":[\"thcMeasured\",\"methaneMeasured\",\"nmhcMeasured\"]") &&
                    measured.Contains("\"AverageField\":\"nmhcMeasured\"") && measured.Contains("\"HourlyField\":\"nmhcMeasured\"") &&
                    measured.Contains("\"level\":\"short\"") && measured.Contains("\"nmhcEmissionKg\":1"),
                    "the measured view uses measured trends, thresholds and alarm state");
                var standard = DashboardRequest(address + "/api/live?basis=standard", 200);
                Require(standard.Contains("\"HourlyField\":\"nmhcStandard\"") && standard.Contains("\"level\":\"none\"") &&
                    DashboardRequest(measuredUrl, 200).Contains("\"level\":\"short\"") && File.ReadAllText(configPath) == savedBeforeSwitch,
                    "two clients retain independent alarm views and do not write the configuration");
                var partialValues = new Dictionary<string, double?>(values);
                partialValues["humidity"] = null;
                dashboard.Publish(new LiveSample(DurableStore.Now(), partialValues));
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"status\":\"partial\""),
                    "a missing visible point reports partial status");
                var settings = address + "/api/alarm/settings?basis=measured";
                DashboardRequest(settings, 403, "http://outside.invalid", "{\"short\":20,\"long\":21}");
                DashboardRequest(settings, 403, "http://monitor.example.test", "{\"short\":20,\"long\":21}");
                DashboardRequest(settings, 403, proxyOrigin + ":8443", "{\"short\":20,\"long\":21}");
                DashboardRequest(settings, 403, proxyOrigin + "/test/..", "{\"short\":20,\"long\":21}");
                DashboardRequest(settings, 403, proxyOrigin, "{\"short\":20,\"long\":21}", "cross-site");
                DashboardRequest(settings, 400, address, "{\"short\":\"20\",\"long\":21}");
                DashboardRequest(settings, 413, address, new string(' ', 1025));
                Require(DashboardRequest(settings, 200, address, "{\"short\":20.5,\"long\":39}").Contains("\"level\":\"long\""),
                    "valid settings immediately reevaluate the latest reading");
                DashboardRequest(settings, 200, proxyOrigin, "{\"short\":15,\"long\":38}", "same-origin");
                dashboard.Publish(new LiveSample(DurableStore.Now() - 9000, values));
                var stale = DashboardRequest(measuredUrl, 200);
                Require(stale.Contains("\"status\":\"offline\"") && stale.Contains("\"dataAvailable\":false") &&
                    stale.Contains("\"level\":\"long\"") && DashboardRequest(address + "/api/live", 200).Contains("\"level\":\"none\""),
                    "stale data preserves the previous alarm separately for each basis");
                dashboard = new DashboardSite(DirectConfig.Load(configPath), database);
                var restarted = DashboardRequest(address + "/api/live", 200);
                Require(restarted.Contains("\"short\":15,\"long\":38") &&
                    restarted.Contains("\"concentrationBasis\":\"standard\""), "alarm thresholds survive restart and the default remains standard");
                File.WriteAllText(settingsFile, "{");
                dashboard = new DashboardSite(DirectConfig.Load(configPath), database);
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"short\":15,\"long\":38"),
                    "a legacy alarm document cannot override unified settings");
                var saved = CollectorConfigFile.Parse(File.ReadAllText(configPath));
                Require(CollectorConfigFile.Has(saved, "Alarm") && CollectorConfigFile.Has(saved, "Dashboard") &&
                    CollectorConfigFile.Has(saved, "Points"), "saving an alarm preserves display and point definitions");
            }
            finally { listener.Stop(); serving.Join(5000); }
        }
    }

    private static void CheckCustomFactor(string path)
    {
        var config = new DirectConfig
        {
            DashboardEnabled = true,
            Dashboard = new DashboardConfiguration
            {
                Pollutants = new[] { new PollutantDisplay { Name = "二氧化硫", Measured = "sulfurWet", Standard = "sulfur", Decimals = 3 } },
                Parameters = new[] { new ParameterDisplay { Name = "标况流量", Field = "flow", Unit = "Nm³/h" } },
                MinuteTrend = new[] { "sulfur" }, AverageField = "sulfur", HourlyField = "sulfur", EmissionFlow = "flow",
            },
            Alarm = new CollectorAlarm { Field = "sulfur", Short = 10, Long = 30 },
        };
        foreach (var key in new[] { "sulfur", "sulfurWet", "flow" })
            config.Points.Add(key, new RegisterPoint { Function = 4, Address = 232, Format = "f32" });
        config.Dashboard.Validate(config.Points);
        var now = DurableStore.Now();
        var hour = now - now % DurableStore.Hour;
        var values = new Dictionary<string, double?> { { "sulfur", 20 }, { "sulfurWet", 12 }, { "flow", 30000 } };
        using (var database = new DurableStore(path, 1, 1, config))
        {
            var minute = new MinuteAccumulator(database, 1);
            minute.Add(hour - DurableStore.Hour - DurableStore.Minute,
                new Dictionary<string, double?> { { "sulfur", 60 }, { "flow", 30000 } });
            minute.Add(hour - DurableStore.Minute, values);
            minute.Add(hour, values);
            minute.FinishBefore(hour + DurableStore.Minute);
        }
        using (var database = new DurableStore(path, 1, 1, config))
        {
            var history = SerialCollector.Json(database.History(hour + DurableStore.Minute));
            Require(history.Split(new[] { "\"sulfur\":20" }, StringSplitOptions.None).Length == 3 &&
                history.Split(new[] { "\"sulfurWet\":12" }, StringSplitOptions.None).Length == 3 &&
                history.Contains("\"sulfur\":20,\"sulfurWet\":12,\"nmhcEmissionKg\":0.01,\"emissionKgByBasis\":{\"measured\":0.006,\"standard\":0.01}") &&
                history.Contains("\"emissionKgByBasis\":{\"measured\":null,\"standard\":0.03}"),
                "both bases persist and hourly mass uses the selected concentration with independent quality checks");
        }
    }

    private static string DashboardRequest(string url, int status, string origin = null, string json = null, string fetchSite = null, string viewerId = null)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Timeout = 5000;
        if (viewerId != null) request.Headers["X-CEMS-Viewer"] = viewerId;
        if (json != null)
        {
            request.Method = "PUT";
            request.Headers["Origin"] = origin;
            if (fetchSite != null) request.Headers["Sec-Fetch-Site"] = fetchSite;
            request.ContentType = "application/json";
            var body = Encoding.UTF8.GetBytes(json);
            request.ContentLength = body.Length;
            using (var output = request.GetRequestStream()) output.Write(body, 0, body.Length);
        }
        HttpWebResponse response;
        try { response = (HttpWebResponse)request.GetResponse(); }
        catch (WebException error)
        {
            response = error.Response as HttpWebResponse;
            if (response == null) throw;
        }
        using (response)
        using (var reader = new StreamReader(response.GetResponseStream()))
        {
            Require((int)response.StatusCode == status, "unexpected dashboard status " + response.StatusCode + " for " + url);
            return reader.ReadToEnd();
        }
    }

    private static void CheckApi(DurableStore database, string live)
    {
        var temporaryPort = new TcpListener(IPAddress.Loopback, 0);
        temporaryPort.Start();
        var address = "http://127.0.0.1:" + ((IPEndPoint)temporaryPort.LocalEndpoint).Port + "/";
        temporaryPort.Stop();
        var token = "Bearer fixture";
        using (var listener = new HttpListener())
        {
            listener.Prefixes.Add(address);
            listener.Start();
            var serving = new Thread(() =>
            {
                SerialCollector.Respond(listener.GetContext(), database, token);
                SerialCollector.Respond(listener.GetContext(), database, token, () => new { sampledAt = "immediate", values = new { nmhcMeasured = 22 } });
                for (var i = 0; i < 3; i++) SerialCollector.Respond(listener.GetContext(), database, token);
            }) { IsBackground = true };
            serving.Start();
            Require(Fetch(address + "api/v1/live", token) == live, "live endpoint");
            Require(Fetch(address + "api/v1/live", token).Contains("\"nmhcMeasured\":22"), "live readings do not wait for minute storage");
            var first = Fetch(address + "api/v1/history", token);
            Require(first.Contains("\"hourly\"") && first.Contains("\"nmhcEmissionRate\":0.25"), "history endpoint");
            Require(Fetch(address + "api/v1/history", token) == first, "second HTTP client receives the same history");
            try { Fetch(address + "api/v1/live", "Bearer wrong"); throw new Exception("Wrong token accepted"); }
            catch (WebException error) { Require(((HttpWebResponse)error.Response).StatusCode == HttpStatusCode.Unauthorized, "token check"); }
            Require(serving.Join(5000), "HTTP listener completed");
        }
    }

    private static string Fetch(string url, string token)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Timeout = 5000;
        request.Headers["Authorization"] = token;
        using (var response = request.GetResponse())
        using (var reader = new StreamReader(response.GetResponseStream())) return reader.ReadToEnd();
    }
}
