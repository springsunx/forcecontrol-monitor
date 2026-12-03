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
                CheckDashboard(database, path + ".alarm.json");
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
            Console.WriteLine("PASS read-only RTU, legacy HTTPS API contract, integrated dashboard, alarm settings and SQLite history");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm", path + ".alarm.json", path + ".alarm.json.tmp" }) File.Delete(file);
        }
    }

    private static void CheckDashboard(DurableStore database, string settingsFile)
    {
        var config = new DirectConfig { DashboardEnabled = true, SiteName = "Win7 CEMS test", AlarmSettingsFile = settingsFile };
        config.Points.Add("nmhcStandard", new RegisterPoint());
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
                DashboardRequest(address + "/api/v1/live", 404);
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"status\":\"connecting\""), "initial dashboard state");
                var values = DurableStore.LiveFields.ToDictionary(field => field, field => (double?)1);
                values["nmhcMeasured"] = 40;
                values["oxygen"] = null;
                dashboard.Publish(new LiveSample(DurableStore.Now(), values));
                var reading = DashboardRequest(address + "/api/live", 200);
                Require(reading.Contains("\"status\":\"live\"") && reading.Contains("\"oxygen\":null"),
                    "a missing hidden point preserves live status");
                Require(reading.Contains("\"historyBasis\":\"standard\"") && reading.Contains("\"nmhcEmissionKg\":1") &&
                    reading.Contains("\"level\":\"short\"") && reading.Contains("\"siteName\":\"Win7 CEMS test\""),
                    "dashboard exposes minute and hour history and strict thresholds");
                var partialValues = new Dictionary<string, double?>(values);
                partialValues["humidity"] = null;
                dashboard.Publish(new LiveSample(DurableStore.Now(), partialValues));
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"status\":\"partial\""),
                    "a missing visible point reports partial status");
                var settings = address + "/api/alarm/settings";
                DashboardRequest(settings, 403, "http://outside.invalid", "{\"short\":20,\"long\":21}");
                DashboardRequest(settings, 400, address, "{\"short\":\"20\",\"long\":21}");
                DashboardRequest(settings, 413, address, new string(' ', 1025));
                Require(DashboardRequest(settings, 200, address, "{\"short\":20.5,\"long\":39}").Contains("\"level\":\"long\""),
                    "valid settings immediately reevaluate the latest reading");
                DashboardRequest(settings, 200, address, "{\"short\":15,\"long\":38}");
                dashboard.Publish(new LiveSample(DurableStore.Now() - 9000, values));
                var stale = DashboardRequest(address + "/api/live", 200);
                Require(stale.Contains("\"status\":\"offline\"") && stale.Contains("\"dataAvailable\":false") &&
                    stale.Contains("\"level\":\"long\""), "stale data preserves the previous alarm");
                dashboard = new DashboardSite(config, database);
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"short\":15,\"long\":38"), "alarm settings survive restart");
                File.WriteAllText(settingsFile, "{");
                dashboard = new DashboardSite(config, database);
                Require(DashboardRequest(address + "/api/live", 200).Contains("\"short\":30,\"long\":40"),
                    "invalid alarm settings do not prevent the collector and dashboard from starting");
            }
            finally { listener.Stop(); serving.Join(5000); }
        }
    }

    private static string DashboardRequest(string url, int status, string origin = null, string json = null)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Timeout = 5000;
        if (json != null)
        {
            request.Method = "PUT";
            request.Headers["Origin"] = origin;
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
