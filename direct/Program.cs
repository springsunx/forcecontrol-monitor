using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
#if NET
using System.Text.Json;
#else
using System.Web.Script.Serialization;
#endif

public sealed class DirectConfig
{
    public string BindAddress { get; set; }
    public int Port { get; set; }
    public bool UseHttps { get; set; }
    public bool DashboardEnabled { get; set; }
    public string SiteName { get; set; }
    public string AlarmSettingsFile { get; set; }
    public string TokenFile { get; set; }
    public string DatabaseFile { get; set; }
    public string SerialPort { get; set; }
    public int Station { get; set; }
    public int BaudRate { get; set; }
    public string Parity { get; set; }
    public int StopBits { get; set; }
    public bool RtsEnable { get; set; }
    public bool DtrEnable { get; set; }
    public int InputSettleMs { get; set; }
    public int TimeoutMs { get; set; }
    public int PollMs { get; set; }
    public int PortOpenRetryMs { get; set; }
    public int MaximumRegisterGap { get; set; }
    public int MinimumSecondsPerMinute { get; set; }
    public int MinimumMinutesPerHour { get; set; }
    public double NormalFlag { get; set; }
    public bool EmissionRateFromStandardFlow { get; set; }
    public Dictionary<string, RegisterPoint> Points { get; set; }

    public DirectConfig()
    {
        BindAddress = "127.0.0.1"; Port = 8788; UseHttps = true; TokenFile = "source-token.txt";
        DatabaseFile = "data/measurements.sqlite3"; SerialPort = "COM1"; Station = 1; BaudRate = 9600;
        Parity = "N"; StopBits = 1; TimeoutMs = 450; PollMs = 1000; PortOpenRetryMs = 1000;
        MinimumSecondsPerMinute = 45; MinimumMinutesPerHour = 45;
        SiteName = "CEMS"; AlarmSettingsFile = "alarm-settings.json";
        Points = new Dictionary<string, RegisterPoint>();
    }

    internal static DirectConfig Load(string configFile)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(configFile));
        var json = File.ReadAllText(configFile);
#if NET
        var config = JsonSerializer.Deserialize<DirectConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
#else
        var config = new JavaScriptSerializer().Deserialize<DirectConfig>(json);
#endif
        IPAddress address;
        if (config == null || !IPAddress.TryParse(config.BindAddress, out address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
            (!config.UseHttps && !config.DashboardEnabled && !IPAddress.IsLoopback(address)) ||
            config.Port < 1 || config.Port > 65535 ||
            ((!config.DashboardEnabled || config.UseHttps) && string.IsNullOrWhiteSpace(config.TokenFile)) ||
            (config.DashboardEnabled && string.IsNullOrWhiteSpace(config.AlarmSettingsFile)) ||
            string.IsNullOrWhiteSpace(config.DatabaseFile) ||
            string.IsNullOrWhiteSpace(config.SerialPort) || config.Station < 1 || config.Station > 247 ||
            config.BaudRate < 300 || config.BaudRate > 115200 || !new[] { "N", "E", "O" }.Contains(config.Parity) ||
            (config.StopBits != 1 && config.StopBits != 2) || config.InputSettleMs < 0 || config.InputSettleMs > 3000 ||
            config.TimeoutMs < 50 || config.TimeoutMs > 3000 ||
            config.PollMs < 1000 || config.PollMs > 5000 || config.PortOpenRetryMs < 25 || config.PortOpenRetryMs > 5000 ||
            config.MaximumRegisterGap < 0 || config.MaximumRegisterGap > 64 ||
            config.MinimumSecondsPerMinute < 1 ||
            config.MinimumSecondsPerMinute > 60 || config.MinimumMinutesPerHour < 1 || config.MinimumMinutesPerHour > 60 ||
            !RegisterPoint.Finite(config.NormalFlag)) throw new InvalidDataException("Invalid endpoint, serial or aggregation settings.");
        if (config.Points == null || !config.Points.Keys.Any(DurableStore.LiveFields.Contains))
            throw new InvalidDataException("Configure at least one verified Modbus measurement before starting.");
        foreach (var point in config.Points)
            if (!DurableStore.Fields.Contains(point.Key) || point.Value == null || !point.Value.IsValid())
                throw new InvalidDataException("Invalid read-only Modbus definition for " + point.Key);
        if (config.EmissionRateFromStandardFlow && (!config.Points.ContainsKey("nmhcStandard") ||
            !config.Points.ContainsKey("flow") || config.Points.ContainsKey("nmhcEmissionRate")))
            throw new InvalidDataException("Emission calculation requires the verified standard concentration and flow.");
        config.BindAddress = address.ToString();
        if (!config.DashboardEnabled || config.UseHttps)
            config.TokenFile = Path.GetFullPath(Path.Combine(root, config.TokenFile));
        if (config.DashboardEnabled)
        {
            config.AlarmSettingsFile = Path.GetFullPath(Path.Combine(root, config.AlarmSettingsFile));
            var site = (config.SiteName ?? "").Trim();
            config.SiteName = site.Length == 0 ? "CEMS" : site.Substring(0, Math.Min(120, site.Length));
        }
        config.DatabaseFile = Path.GetFullPath(Path.Combine(root, config.DatabaseFile));
        return config;
    }
}

internal sealed class LiveSample
{
    internal readonly long Stamp;
    internal readonly Dictionary<string, double?> Values;

    internal LiveSample(long stamp, Dictionary<string, double?> values)
    {
        Stamp = stamp;
        Values = values;
    }

    internal object SourceRecord()
    {
        return new { sampledAt = DurableStore.Iso(Stamp), values = Values };
    }
}

internal static class SerialCollector
{
    public static int Main(string[] args)
    {
        try
        {
            var mode = args.Length == 2 ? args[0] : "";
            if (args.Length > 2 || (args.Length == 2 && mode != "--check" && mode != "--probe"))
                throw new ArgumentException("Usage: SerialCollector [--check|--probe] config.json");
            var config = DirectConfig.Load(args.Length == 0 ? "serial.json" : args[args.Length - 1]);
            if (mode == "--check") { Console.WriteLine("Read-only register map validated."); return 0; }
            if (mode == "--probe")
            {
                using (var reader = new RtuReader(config))
                {
                    var values = reader.Sample();
                    FillEmissionRate(config, values);
                    Console.WriteLine(Json(new { sampledAt = DurableStore.Iso(DurableStore.Now()), values }));
                }
                return 0;
            }
            string token = null;
            if (!config.DashboardEnabled || config.UseHttps)
            {
                token = File.ReadAllText(config.TokenFile).Trim();
                if (!Regex.IsMatch(token, "^[a-fA-F0-9]{64}$"))
                    throw new InvalidDataException("The source token must contain 64 hexadecimal characters.");
            }
            Run(config, token);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); return 1; }
    }

    internal static string Json(object data)
    {
#if NET
        return JsonSerializer.Serialize(data);
#else
        return new JavaScriptSerializer().Serialize(data);
#endif
    }

    private static void Run(DirectConfig config, string token)
    {
        using (var database = new DurableStore(config.DatabaseFile, config.MinimumSecondsPerMinute, config.MinimumMinutesPerHour))
        using (var listener = new HttpListener())
        using (var stop = new ManualResetEvent(false))
        {
            var url = (config.UseHttps ? "https" : "http") + "://" + config.BindAddress + ":" + config.Port + "/";
            var dashboard = config.DashboardEnabled ? new DashboardSite(config, database) : null;
            var auth = token == null ? null : "Bearer " + token;
            listener.Prefixes.Add(url);
            listener.Start();
            LiveSample live = null;
            Exception workerFailure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    Poll(config, database, stop, snapshot =>
                    {
                        Volatile.Write(ref live, snapshot);
                        if (dashboard != null) dashboard.Publish(snapshot);
                    });
                }
                catch (Exception error)
                {
                    workerFailure = error;
                    listener.Stop();
                }
            }) { IsBackground = true };
            ConsoleCancelEventHandler cancel = (sender, args) => { args.Cancel = true; listener.Stop(); };
            Console.CancelKeyPress += cancel;
            worker.Start();
            Console.WriteLine("Serial collector listening on " + url);
            try
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = listener.GetContext(); }
                    catch (HttpListenerException) { if (!listener.IsListening) break; throw; }
                    ThreadPool.QueueUserWorkItem(_ => Respond(context, database, auth, () =>
                    {
                        var latest = Volatile.Read(ref live);
                        return latest == null ? null : latest.SourceRecord();
                    }, dashboard));
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
                stop.Set();
                worker.Join(Math.Max(8000, config.TimeoutMs * (config.Points.Count + 1)));
            }
            if (workerFailure != null) throw new IOException("The sampling worker stopped.", workerFailure);
        }
    }

    private static void Poll(DirectConfig config, DurableStore database, ManualResetEvent stop, Action<LiveSample> publish)
    {
        var history = new MinuteAccumulator(database, config.MinimumSecondsPerMinute);
        string lastError = null;
        while (!stop.WaitOne(0))
        {
            history.FinishBefore(DurableStore.Now());
            try
            {
                using (var reader = new RtuReader(config))
                {
                    while (!stop.WaitOne(0))
                    {
                        var elapsed = Stopwatch.StartNew();
                        var values = reader.Sample();
                        var stamp = DurableStore.Now();
                        FillEmissionRate(config, values);
                        var liveValues = DurableStore.LiveFields.ToDictionary(name => name, name => values.ContainsKey(name) ? values[name] : null);
                        if (liveValues.Values.Any(value => value.HasValue))
                        {
                            publish(new LiveSample(stamp, liveValues));
                            double? flag;
                            var valid = !config.Points.ContainsKey("dataFlag") ||
                                (values.TryGetValue("dataFlag", out flag) && flag == config.NormalFlag);
                            if (valid) history.Add(stamp, values);
                        }
                        history.FinishBefore(stamp);
                        lastError = null;
                        stop.WaitOne(Math.Max(0, config.PollMs - (int)elapsed.ElapsedMilliseconds));
                    }
                }
            }
            catch (Exception error)
            {
                var cause = error.GetBaseException();
                if (!(cause is IOException) && !(cause is UnauthorizedAccessException) &&
                    !(cause is TimeoutException) && !(cause is InvalidOperationException)) throw;
                if (cause.Message != lastError) Console.Error.WriteLine("Sampling paused: " + cause.Message);
                lastError = cause.Message;
                stop.WaitOne(cause is UnauthorizedAccessException ? config.PortOpenRetryMs : config.PollMs);
            }
        }
        history.FinishBefore(DurableStore.Now());
    }


    internal static void FillEmissionRate(DirectConfig config, IDictionary<string, double?> values)
    {
        if (!config.EmissionRateFromStandardFlow) return;
        var rate = values["nmhcStandard"] * values["flow"] / 1000000.0;
        values["nmhcEmissionRate"] = rate.HasValue && RegisterPoint.Finite(rate.Value) ? rate : null;
    }

    internal static void Respond(HttpListenerContext context, DurableStore database, string auth,
        Func<object> latest = null, DashboardSite dashboard = null)
    {
        try
        {
            var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            if (dashboard != null && !context.Request.Url.AbsolutePath.StartsWith("/api/v1/", StringComparison.Ordinal))
            {
                dashboard.Respond(context);
                return;
            }
            if (auth == null) { response.StatusCode = 404; return; }
            if (context.Request.HttpMethod != "GET") { response.StatusCode = 405; return; }
            if (!SameToken(context.Request.Headers["Authorization"], auth)) { response.StatusCode = 401; return; }
            object payload;
            switch (context.Request.Url.AbsolutePath)
            {
                case "/api/v1/live": payload = latest == null ? database.Live() : latest(); break;
                case "/api/v1/history": payload = database.History(DurableStore.Now()); break;
                default: response.StatusCode = 404; return;
            }
            if (payload == null) { response.StatusCode = 503; return; }
            WriteJson(response, 200, payload);
        }
        catch (HttpListenerException) { }
        catch (IOException error)
        {
            Console.Error.WriteLine(error.Message);
            try { context.Response.StatusCode = 503; } catch (InvalidOperationException) { }
        }
        catch (ObjectDisposedException) { }
        finally
        {
            try { context.Response.Close(); }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }
    }

    internal static void WriteJson(HttpListenerResponse response, int status, object payload)
    {
        WriteResponse(response, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Json(payload)));
    }

    internal static void WriteResponse(HttpListenerResponse response, int status, string contentType, byte[] bytes)
    {
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static bool SameToken(string provided, string expected)
    {
        if (provided == null || provided.Length != expected.Length) return false;
        var mismatch = 0;
        for (var i = 0; i < provided.Length; i++) mismatch |= provided[i] ^ expected[i];
        return mismatch == 0;
    }
}
