using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

internal static class ForceControlAgent
{
    private const string LivePath = "/api/v1/live";
    private const string HistoryPath = "/api/v1/history";
    private static readonly string BasePath = AppDomain.CurrentDomain.BaseDirectory;
    private static readonly object SnapshotLock = new object();
    private static string live;
    private static string history;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        TextWriter probeOutput = null;
        try
        {
            var mode = args.Length == 0 ? "" : args[0];
            var probe = mode.StartsWith("--probe-", StringComparison.Ordinal);
            var worker = probe || mode.StartsWith("--collect-", StringComparison.Ordinal);
            var configIndex = worker ? 1 : 0;
            var configPath = Path.GetFullPath(args.Length > configIndex ? args[configIndex] : Path.Combine(BasePath, "agent.json"));
            if (probe && args.Length > 2)
            {
                var writer = new StreamWriter(args[2], false, new UTF8Encoding(false)) { AutoFlush = true };
                probeOutput = writer;
                Console.SetOut(writer);
                Console.SetError(writer);
            }
            var config = AgentConfig.Load(configPath);
            if (worker)
            {
                if (mode == "--collect-live" || mode == "--probe-live") return RunCollector(config, false, probe);
                if (mode == "--collect-history" || mode == "--probe-history") return RunCollector(config, true, probe);
                throw new ArgumentException("Unknown collector mode");
            }
            RunListener(config, configPath);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
        finally { if (probeOutput != null) probeOutput.Dispose(); }
    }

    private static int RunCollector(AgentConfig config, bool historical, bool once)
    {
        using (var stop = new ManualResetEvent(false))
        {
            if (!once)
            {
                var supervisor = new Thread(() => {
                    try { Console.ReadLine(); }
                    catch (IOException) { }
                    try { stop.Set(); }
                    catch (ObjectDisposedException) { }
                });
                supervisor.IsBackground = true;
                supervisor.Start();
            }
            using (var reader = new ForceControlReader())
            {
                var json = new JavaScriptSerializer();
                do
                {
                    var snapshot = historical ? reader.ReadHistory(config) : reader.ReadLive();
                    if (snapshot != null)
                    {
                        Console.WriteLine(json.Serialize(snapshot));
                        Console.Out.Flush();
                    }
                    if (once) break;
                } while (!stop.WaitOne(historical ? 1000 : 2000));
            }
            return 0;
        }
    }

    private static void RunListener(AgentConfig config, string configPath)
    {
        var scheme = config.UseHttps ? "https" : "http";
        var tokenPath = Path.Combine(Path.GetDirectoryName(configPath), config.TokenFile);
        var token = File.ReadAllText(tokenPath).Trim();
        if (!Regex.IsMatch(token, "^[a-fA-F0-9]{64}$")) throw new InvalidOperationException("The source token must contain 64 hexadecimal characters");
        using (var listener = new HttpListener())
        using (var stop = new ManualResetEvent(false))
        {
            listener.Prefixes.Add(scheme + "://" + config.BindAddress + ":" + config.Port + "/");
            listener.Start();
            ConsoleCancelEventHandler cancel = (sender, args) => { args.Cancel = true; listener.Stop(); };
            Console.CancelKeyPress += cancel;
            var liveWorker = new Thread(() => Supervise("--collect-live", configPath, stop, false));
            var historyWorker = new Thread(() => Supervise("--collect-history", configPath, stop, true));
            liveWorker.IsBackground = historyWorker.IsBackground = true;
            liveWorker.Start();
            historyWorker.Start();
            Console.WriteLine("Win7 agent listening on " + scheme + " port " + config.Port);
            try
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = listener.GetContext(); }
                    catch (HttpListenerException) { if (!listener.IsListening) break; throw; }
                    ThreadPool.QueueUserWorkItem(_ => Respond(context, "Bearer " + token));
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
                stop.Set();
                liveWorker.Join(8000);
                historyWorker.Join(8000);
            }
        }
    }

    private static void Supervise(string mode, string configPath, ManualResetEvent stop, bool historical)
    {
        while (!stop.WaitOne(0))
        {
            var start = new ProcessStartInfo(typeof(ForceControlAgent).Assembly.Location, mode + " \"" + configPath + "\"") {
                WorkingDirectory = BasePath, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using (var child = new Process { StartInfo = start })
            {
                var started = false;
                try
                {
                    started = child.Start();
                    while (!stop.WaitOne(0))
                    {
                        var line = child.StandardOutput.ReadLineAsync();
                        var timeout = Stopwatch.StartNew();
                        while (!line.IsCompleted && timeout.ElapsedMilliseconds < (historical ? 180000 : 18000))
                            if (stop.WaitOne(200)) break;
                        if (stop.WaitOne(0)) break;
                        if (!line.IsCompleted) throw new TimeoutException(mode + " collector did not return in time");
                        var payload = line.Result;
                        if (payload == null) break;
                        if (!payload.StartsWith("{", StringComparison.Ordinal) || payload.Length > 65536) continue;
                        lock (SnapshotLock)
                        {
                            if (historical) history = payload;
                            else live = payload;
                        }
                    }
                }
                catch (Exception error) { Console.Error.WriteLine(mode + ": " + error.GetBaseException().Message); }
                finally
                {
                    if (started && !child.HasExited)
                    {
                        try { child.StandardInput.Close(); }
                        catch (IOException) { }
                        if (!child.WaitForExit(5000))
                        {
                            try { child.Kill(); }
                            catch (InvalidOperationException) { }
                        }
                    }
                }
            }
            stop.WaitOne(3000);
        }
    }

    private static void Respond(HttpListenerContext context, string expected)
    {
        try
        {
            var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            if (context.Request.HttpMethod != "GET")
            {
                response.Headers["Allow"] = "GET";
                response.StatusCode = 405;
                return;
            }
            var route = context.Request.Url.AbsolutePath;
            if (route != LivePath && route != HistoryPath) { response.StatusCode = 404; return; }
            if (!SameToken(context.Request.Headers["Authorization"], expected)) { response.StatusCode = 401; return; }
            string payload;
            lock (SnapshotLock) payload = route == LivePath ? live : history;
            if (payload == null) { response.StatusCode = 503; return; }
            response.ContentType = "application/json; charset=utf-8";
            var bytes = Encoding.UTF8.GetBytes(payload);
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
        }
        catch (HttpListenerException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try { context.Response.Close(); }
            catch (ObjectDisposedException) { }
            catch (HttpListenerException) { }
            catch (IOException) { }
        }
    }

    private static bool SameToken(string token, string expected)
    {
        if (token == null || token.Length != expected.Length) return false;
        var different = 0;
        for (var i = 0; i < expected.Length; i++) different |= token[i] ^ expected[i];
        return different == 0;
    }
}

internal sealed class AgentConfig
{
    public string BindAddress { get; set; }
    public int Port { get; set; }
    public bool UseHttps { get; set; }
    public string TokenFile { get; set; }
    public int NormalDataFlag { get; set; }
    public int MinimumSecondsPerMinute { get; set; }

    public AgentConfig()
    {
        BindAddress = "127.0.0.1";
        Port = 8787;
        UseHttps = true;
        TokenFile = "source-token.txt";
        MinimumSecondsPerMinute = 45;
    }

    public static AgentConfig Load(string path)
    {
        var config = new JavaScriptSerializer().Deserialize<AgentConfig>(File.ReadAllText(path));
        IPAddress address;
        if (config == null || !IPAddress.TryParse(config.BindAddress, out address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.Equals(IPAddress.Any) || config.Port < 1 || config.Port > 65535 || String.IsNullOrWhiteSpace(config.TokenFile) ||
            config.MinimumSecondsPerMinute < 1 || config.MinimumSecondsPerMinute > 60)
            throw new InvalidOperationException("Invalid agent.json settings");
        config.BindAddress = address.ToString();
        return config;
    }
}
