#if WIN7
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class TrayOptions
{
    public string BoardUrl { get; set; }
    public string ConfigPath { get; set; }
    public string ServiceName { get; set; }

    internal static TrayOptions Read(string path)
    {
        var result = new JavaScriptSerializer().Deserialize<TrayOptions>(File.ReadAllText(path));
        Uri uri;
        if (result == null || !Uri.TryCreate(result.BoardUrl, UriKind.Absolute, out uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || !Path.IsPathRooted(result.ConfigPath))
            throw new InvalidDataException("托盘配置缺少有效的看板地址或采集配置路径。");
        if (!CollectorServiceControl.ValidName(result.ServiceName))
            throw new InvalidDataException("托盘配置缺少有效的 Windows 服务名。");
        return result;
    }

    internal SampleStatus ReadStatus()
    {
        var request = (HttpWebRequest)WebRequest.Create(new Uri(new Uri(BoardUrl), "/api/live"));
        request.Proxy = null;
        request.Timeout = 1600;
        request.ReadWriteTimeout = 1600;
        using (var response = request.GetResponse())
        using (var reader = new StreamReader(response.GetResponseStream()))
        {
            var value = new JavaScriptSerializer().DeserializeObject(reader.ReadToEnd()) as Dictionary<string, object>;
            return SampleStatus.Create(value["sampledAt"] as string, (string)value["status"] == "partial");
        }
    }
}

internal sealed class SampleStatus
{
    internal DateTimeOffset Stamp;
    internal bool Partial;
    internal bool Fresh { get { return Math.Abs((DateTimeOffset.UtcNow - Stamp).TotalSeconds) <= 8; } }

    internal static SampleStatus Create(string stamp, bool partial)
    {
        DateTimeOffset time;
        return DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time)
            ? new SampleStatus { Stamp = time, Partial = partial } : null;
    }
}

internal sealed class CemsTray : ApplicationContext
{
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();

    private readonly TrayOptions options;
    private readonly string optionsPath;
    private readonly NotifyIcon tray;
    private readonly System.Windows.Forms.Timer timer;
    private readonly Control ui;
    private readonly ToolStripMenuItem statusItem;
    private readonly Icon green = Indicator(Color.ForestGreen);
    private readonly Icon amber = Indicator(Color.DarkOrange);
    private readonly Icon red = Indicator(Color.Firebrick);
    private SampleStatus lastSample;
    private bool checking;
    private string state = "正在连接";

    private CemsTray(TrayOptions options, string optionsPath)
    {
        this.options = options;
        this.optionsPath = optionsPath;
        ui = new Control();
        ui.CreateControl();
        statusItem = new ToolStripMenuItem(state) { Enabled = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(statusItem);
        menu.Items.Add("打开看板", null, (_, __) => Open(options.BoardUrl));
        menu.Items.Add("采集配置", null, (_, __) => OpenSettings());
        var services = new ToolStripMenuItem("服务管理");
        services.DropDownItems.Add("启动服务", null, (_, __) => Manage("start"));
        services.DropDownItems.Add("停止服务", null, (_, __) => Manage("stop"));
        services.DropDownItems.Add("重启服务", null, (_, __) => Manage("restart"));
        menu.Items.Add(services);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出托盘", null, (_, __) => ExitThread());
        tray = new NotifyIcon { Visible = true, Icon = amber, Text = "CEMS 采集 · 正在连接", ContextMenuStrip = menu };
        tray.DoubleClick += (_, __) => Open(options.BoardUrl);
        timer = new System.Windows.Forms.Timer { Interval = 2000 };
        timer.Tick += (_, __) => Refresh();
        timer.Start();
        Refresh();
    }

    internal static int Run(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (args.Length < 2) throw new ArgumentException("托盘启动参数无效。");
            if (args[0] != "--status") FreeConsole();
            var path = Path.GetFullPath(args[1]);
            var options = TrayOptions.Read(path);
            if (args.Length == 3 && args[0] == "--manage" && (args[2] == "start" || args[2] == "stop" || args[2] == "restart"))
            {
                CollectorServiceControl.Manage(options, args[2]);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--status")
            {
                var status = options.ReadStatus();
                if (status == null || !status.Fresh) return 1;
                return 0;
            }
            if (args.Length == 2 && args[0] == "--settings")
            {
                using (var window = new CollectorSettingsForm(options)) window.ShowDialog();
                return 0;
            }
            if (args.Length != 2 || args[0] != "--tray") throw new ArgumentException("托盘启动参数无效。");
            bool first;
            using (var instance = new Mutex(true, @"Local\CemsCollectorTray-" + path.ToUpperInvariant().Replace('\\','_'), out first))
            {
                if (first) Application.Run(new CemsTray(options, path));
            }
            return 0;
        }
        catch (Exception error)
        {
            if (args.Length != 2 || args[0] != "--status")
                MessageBox.Show(error.GetBaseException().Message, "CEMS 采集", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    private void Refresh()
    {
        if (checking) return;
        checking = true;
        var worker = new BackgroundWorker();
        worker.DoWork += (_, args) =>
        {
            var service = CollectorServiceControl.Status(options);
            SampleStatus sample = null;
            try { if (service == ServiceControllerStatus.Running) sample = options.ReadStatus(); }
            catch (IOException) { }
            catch (WebException) { }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
            args.Result = Tuple.Create(service, sample);
        };
        worker.RunWorkerCompleted += (_, args) =>
        {
            worker.Dispose();
            if (ui.IsDisposed) return;
            checking = false;
            var result = args.Error == null ? args.Result as Tuple<ServiceControllerStatus, SampleStatus> : null;
            if (result != null && result.Item2 != null) lastSample = result.Item2;
            var running = result != null && result.Item1 == ServiceControllerStatus.Running;
            var fresh = running && lastSample != null && lastSample.Fresh;
            state = fresh ? (lastSample.Partial ? "部分点位缺失" : "采集正常")
                : result == null ? "无法读取服务状态"
                : result.Item1 == ServiceControllerStatus.Stopped ? "服务已停止"
                : running ? "数据未更新" : "服务正在切换";
            var label = lastSample == null ? "" : " · " + lastSample.Stamp.LocalDateTime.ToString("HH:mm:ss");
            tray.Text = "CEMS · " + state + label;
            statusItem.Text = state + label;
            tray.Icon = fresh ? (lastSample.Partial ? amber : green) : red;
        };
        worker.RunWorkerAsync();
    }

    private void OpenSettings()
    {
        RunElevated("--settings \"" + optionsPath + "\"", "采集配置");
    }

    private void Manage(string operation)
    {
        RunElevated("--manage \"" + optionsPath + "\" " + operation, "服务管理");
    }

    private static void RunElevated(string arguments, string caption)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath, arguments)
                { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception error)
        {
            if (error.NativeErrorCode != 1223) MessageBox.Show(error.Message, caption);
        }
    }

    private static void Open(string address)
    {
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Win32Exception error) { MessageBox.Show(error.Message, "打开看板"); }
    }

    private static Icon Indicator(Color color)
    {
        using (var image = new Bitmap(16, 16))
        using (var drawing = Graphics.FromImage(image))
        using (var brush = new SolidBrush(color))
        {
            drawing.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            drawing.FillEllipse(Brushes.White, 1, 1, 14, 14);
            drawing.FillEllipse(brush, 2, 2, 12, 12);
            var handle = image.GetHicon();
            try { return (Icon)Icon.FromHandle(handle).Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    protected override void ExitThreadCore()
    {
        timer.Dispose();
        tray.Visible = false;
        tray.ContextMenuStrip.Dispose();
        tray.Dispose();
        ui.Dispose();
        green.Dispose();
        amber.Dispose();
        red.Dispose();
        base.ExitThreadCore();
    }
}
#endif
