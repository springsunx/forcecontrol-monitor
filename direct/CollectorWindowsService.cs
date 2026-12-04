#if WIN7
using System;
using System.IO;
using System.ServiceProcess;
using System.Threading;

internal sealed class CollectorWindowsService : ServiceBase
{
    private readonly Action<ManualResetEvent, Action> collector;
    private readonly string errorFile;
    private readonly ManualResetEvent stop = new ManualResetEvent(false);
    private readonly ManualResetEvent ready = new ManualResetEvent(false);
    private Thread worker;
    private Exception failure;

    private CollectorWindowsService(string name, Action<ManualResetEvent, Action> run, string configPath)
    {
        ServiceName = name;
        collector = run;
        errorFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath)), "service-error.log");
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    internal static int Host(string name, Action<ManualResetEvent, Action> run, string configPath)
    {
        using (var service = new CollectorWindowsService(name, run, configPath))
        {
            ServiceBase.Run(service);
            return service.ExitCode;
        }
    }

    protected override void OnStart(string[] args)
    {
        stop.Reset();
        ready.Reset();
        failure = null;
        worker = new Thread(() =>
        {
            var listening = false;
            try
            {
                collector(stop, () => { listening = true; ready.Set(); });
                if (!stop.WaitOne(0)) throw new IOException("The collector exited unexpectedly.");
            }
            catch (Exception error)
            {
                failure = error;
                ExitCode = 1;
                try { File.WriteAllText(errorFile, DateTime.Now.ToString("o") + " " + error + Environment.NewLine); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                ready.Set();
                if (listening && !stop.WaitOne(0)) ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { Stop(); } catch (InvalidOperationException) { }
                });
            }
        }) { IsBackground = true, Name = "CEMS collector" };
        worker.Start();
        if (!ready.WaitOne(TimeSpan.FromSeconds(15)))
        {
            stop.Set();
            throw new System.TimeoutException("The collector did not open its web listener.");
        }
        if (failure != null) throw new IOException("The collector failed to start. " + failure.GetBaseException().Message, failure);
    }

    protected override void OnStop() { WaitForCollector(); }
    protected override void OnShutdown() { WaitForCollector(); }

    private void WaitForCollector()
    {
        stop.Set();
        while (worker != null && !worker.Join(2000))
        {
            try { RequestAdditionalTime(6000); }
            catch (InvalidOperationException) { }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stop.Set();
            if (worker != null) worker.Join();
            ready.Dispose();
            stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
#endif
