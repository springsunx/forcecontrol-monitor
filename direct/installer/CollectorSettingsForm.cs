#if WIN7
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class CollectorSettingsForm : Form
{
    private readonly TrayOptions options;
    private readonly string original;
    private readonly Dictionary<string, object> config;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly TextBox serial = new TextBox();
    private readonly NumericUpDown station = new NumericUpDown { Minimum = 1, Maximum = 247 };
    private readonly NumericUpDown baud = new NumericUpDown { Minimum = 300, Maximum = 115200, Increment = 100 };
    private readonly ComboBox parity = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox stopBits = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown poll = new NumericUpDown { Minimum = 1000, Maximum = 5000, Increment = 100 };
    private readonly TextBox site = new TextBox { MaxLength = 120 };
    private readonly CheckBox rts = new CheckBox { Text = "RTS", AutoSize = true };
    private readonly CheckBox dtr = new CheckBox { Text = "DTR", AutoSize = true };
    private readonly Label message = new Label { AutoSize = true };
    private readonly Button save = new Button { AutoSize = true };
    private bool saving;

    internal CollectorSettingsForm(TrayOptions options)
    {
        this.options = options;
        original = File.ReadAllText(options.ConfigPath);
        config = (Dictionary<string, object>)json.DeserializeObject(original);
        Text = "CEMS 采集配置";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ClientSize = new Size(440, 338);
        Font = SystemFonts.MessageBoxFont;

        serial.Text = Value("SerialPort", "COM1");
        station.Value = ReadNumber("Station", 1, station);
        baud.Value = ReadNumber("BaudRate", 9600, baud);
        poll.Value = ReadNumber("PollMs", 1000, poll);
        parity.Items.AddRange(new object[] { "N", "E", "O" });
        parity.SelectedItem = Value("Parity", "N");
        stopBits.Items.AddRange(new object[] { "1", "2" });
        stopBits.SelectedItem = Value("StopBits", "1");
        site.Text = Value("SiteName", "CEMS");
        rts.Checked = Value("RtsEnable", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
        dtr.Checked = Value("DtrEnable", "false").Equals("true", StringComparison.OrdinalIgnoreCase);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 2 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(grid, "站点名称", site);
        AddRow(grid, "串口", serial);
        AddRow(grid, "从站地址", station);
        AddRow(grid, "波特率", baud);
        AddRow(grid, "校验位", parity);
        AddRow(grid, "停止位", stopBits);
        AddRow(grid, "轮询间隔（毫秒）", poll);
        var signals = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        signals.Controls.AddRange(new Control[] { rts, dtr });
        AddRow(grid, "串口控制线", signals);
        message.Text = "运行中的服务会重启，读数验证失败时恢复原配置。";
        grid.Controls.Add(message, 0, grid.RowCount++);
        grid.SetColumnSpan(message, 2);
        save.Text = "保存配置";
        save.Click += (_, __) => StartSave(grid);
        var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        buttons.Controls.AddRange(new Control[] { close, save });
        grid.Controls.Add(buttons, 0, grid.RowCount++);
        grid.SetColumnSpan(buttons, 2);
        AcceptButton = save;
        CancelButton = close;
        Controls.Add(grid);
        FormClosing += (_, args) => { if (saving) args.Cancel = true; };
    }

    private static void AddRow(TableLayoutPanel grid, string name, Control editor)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        grid.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        grid.Controls.Add(editor, 1, row);
    }

    private string Value(string key, string fallback)
    {
        object value;
        return config.TryGetValue(key, out value) && value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : fallback;
    }

    private decimal ReadNumber(string key, decimal fallback, NumericUpDown control)
    {
        decimal value;
        return decimal.TryParse(Value(key, ""), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            ? Math.Min(control.Maximum, Math.Max(control.Minimum, value)) : fallback;
    }

    private void StartSave(TableLayoutPanel grid)
    {
        var port = serial.Text.Trim().ToUpperInvariant();
        if (!Regex.IsMatch(port, "^COM[1-9][0-9]*$") || parity.SelectedItem == null || stopBits.SelectedItem == null)
        {
            MessageBox.Show(this, "请填写有效的串口，并选择校验位和停止位。", Text);
            return;
        }
        config["SerialPort"] = port;
        config["Station"] = (int)station.Value;
        config["BaudRate"] = (int)baud.Value;
        config["Parity"] = (string)parity.SelectedItem;
        config["StopBits"] = int.Parse((string)stopBits.SelectedItem, CultureInfo.InvariantCulture);
        config["PollMs"] = (int)poll.Value;
        config["RtsEnable"] = rts.Checked;
        config["DtrEnable"] = dtr.Checked;
        config["SiteName"] = site.Text.Trim();
        var updated = CollectorConfigFile.ReadableJson(json.Serialize(config));
        saving = true;
        grid.Enabled = false;
        var worker = new BackgroundWorker();
        worker.DoWork += (_, args) => args.Result = CollectorConfiguration.Save(options, original, updated);
        worker.RunWorkerCompleted += (_, args) =>
        {
            worker.Dispose();
            saving = false;
            grid.Enabled = true;
            if (args.Error != null)
            {
                MessageBox.Show(this, args.Error.GetBaseException().Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            MessageBox.Show(this, (bool)args.Result ? "已应用配置并收到新的仪表读数。" : "配置已保存，下次启动服务时生效。", Text);
            Close();
        };
        worker.RunWorkerAsync();
    }
}

internal static class CollectorConfiguration
{
    internal static bool Save(TrayOptions options, string original, string config)
    {
        var directory = Path.GetDirectoryName(options.ConfigPath);
        var collector = Path.Combine(directory, "SerialCollector.exe");
        var staging = Path.Combine(directory, "serial-" + Guid.NewGuid().ToString("N") + ".pending");
        var backup = Path.Combine(directory, "serial.previous.json");
        using (var gate = new Mutex(false, CollectorConfigFile.MutexName(options.ConfigPath)))
        {
            var acquired = false;
            try
            {
                try { acquired = gate.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new InvalidOperationException("另一个配置窗口正在保存，请稍后重试。");
                if (File.ReadAllText(options.ConfigPath) != original)
                    throw new InvalidOperationException("配置已被修改，请关闭窗口后重新打开。");
                File.WriteAllText(staging, config);
                Check(collector, staging, directory);
                DirectConfig.Load(staging).PersistDashboard();
                return CollectorServiceControl.Apply(options, staging, backup);
            }
            finally
            {
                try { File.Delete(staging); }
                finally { if (acquired) gate.ReleaseMutex(); }
            }
        }
    }

    private static void Check(string collector, string staged, string directory)
    {
        var start = new ProcessStartInfo(collector, "--check \"" + staged + "\"")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        using (var process = Process.Start(start))
        {
            if (!process.WaitForExit(8000))
            {
                process.Kill();
                throw new IOException("采集程序校验配置超时。");
            }
            if (process.ExitCode != 0) throw new InvalidDataException("采集程序拒绝此配置。\n" + process.StandardError.ReadToEnd());
        }
    }

}
#endif
