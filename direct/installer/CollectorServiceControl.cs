#if WIN7
using System;
using System.IO;
using System.Net;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading;
using System.Diagnostics;
using Microsoft.Win32;

internal static class CollectorServiceControl
{
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(30);

    internal static bool ValidName(string name)
    {
        return name != null && Regex.IsMatch(name, "^[A-Za-z0-9_-]{1,64}$");
    }

    internal static ServiceControllerStatus Status(TrayOptions options)
    {
        using (var service = new ServiceController(options.ServiceName)) return service.Status;
    }

    internal static void Manage(TrayOptions options, string operation)
    {
        using (var service = OpenOwned(options))
        {
            if (operation == "stop" || operation == "restart") Stop(service);
            if (operation == "start" || operation == "restart") Start(service);
        }
    }

    internal static bool Apply(TrayOptions options, string staged, string backup)
    {
        using (var service = OpenOwned(options))
        {
            if (service.Status == ServiceControllerStatus.Stopped)
            {
                File.Replace(staged, options.ConfigPath, backup);
                return false;
            }
            Stop(service);
            var swapped = false;
            try
            {
                File.Replace(staged, options.ConfigPath, backup);
                swapped = true;
                StartAndVerify(service, options);
                return true;
            }
            catch (Exception error)
            {
                try
                {
                    if (swapped)
                    {
                        Stop(service);
                        DirectConfig.Load(backup).PersistDashboard();
                        File.Replace(backup, options.ConfigPath, null);
                    }
                    StartAndVerify(service, options);
                }
                catch (Exception recovery)
                {
                    throw new InvalidOperationException("自动恢复未通过。请检查 Windows 服务和采集配置。\n" +
                        error.GetBaseException().Message + "\n" + recovery.GetBaseException().Message);
                }
                throw new InvalidOperationException("新配置应用失败，采集已恢复原配置。\n" + error.GetBaseException().Message);
            }
        }
    }

    private static ServiceController OpenOwned(TrayOptions options)
    {
        if (!ValidName(options.ServiceName)) throw new ArgumentException("无效的 Windows 服务名。");
        var collector = Path.Combine(Path.GetDirectoryName(options.ConfigPath), "SerialCollector.exe");
        var expected = "\"" + collector + "\" --service \"" + options.ConfigPath + "\" " + options.ServiceName;
        var keyPath = @"SYSTEM\CurrentControlSet\Services\" + options.ServiceName;
        using (var key = Registry.LocalMachine.OpenSubKey(keyPath))
        {
            if (key == null || !string.Equals(key.GetValue("ImagePath") as string, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("服务路径与安装记录不符。");
        }
        return new ServiceController(options.ServiceName);
    }

    private static void Stop(ServiceController service)
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.StartPending)
        {
            service.WaitForStatus(ServiceControllerStatus.Running, ChangeTimeout);
            service.Refresh();
        }
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, ChangeTimeout);
    }

    private static void Start(ServiceController service)
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.StopPending)
        {
            service.WaitForStatus(ServiceControllerStatus.Stopped, ChangeTimeout);
            service.Refresh();
        }
        if (service.Status == ServiceControllerStatus.Running) return;
        if (service.Status != ServiceControllerStatus.StartPending) service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, ChangeTimeout);
    }

    private static void StartAndVerify(ServiceController service, TrayOptions options)
    {
        var started = DateTimeOffset.UtcNow;
        Start(service);
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 14000)
        {
            try
            {
                var sample = options.ReadStatus();
                if (sample != null && sample.Fresh && sample.Stamp >= started.AddSeconds(-1)) return;
            }
            catch (WebException) { }
            Thread.Sleep(500);
        }
        throw new IOException("未收到新的仪表读数。");
    }
}
#endif
