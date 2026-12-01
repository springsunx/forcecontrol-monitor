using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal sealed class ForceControlReader : IDisposable
{
    private const string Unit1 = @"Area1\Unit1\";
    private const string Unit2 = @"Area1\Unit2\";
    private static readonly TimeSpan StationOffset = TimeSpan.FromHours(8);
    private static readonly TimeSpan MaximumStatusAge = TimeSpan.FromSeconds(2);
    private const int HistoryHours = 12;
    private const int MinimumMinutesPerHour = 45;
    private static readonly string[,] LivePoints = {
        { "thcMeasured", Unit1 + "AI_DUST_5A.PV" },
        { "thcStandard", Unit2 + "AI_DUST_R_5A.PV" },
        { "thcConverted", Unit2 + "AI_DUST_C_5A.PV" },
        { "methaneMeasured", Unit1 + "AI_SO2_5A.PV" },
        { "methaneStandard", Unit2 + "AI_SO2_R_5A.PV" },
        { "methaneConverted", Unit2 + "AI_SO2_C_5A.PV" },
        { "nmhcMeasured", Unit1 + "AI_NOX_5A.PV" },
        { "nmhcStandard", Unit2 + "AI_NOX_R_5A.PV" },
        { "nmhcConverted", Unit2 + "AI_NOX_C_5A.PV" },
        { "oxygen", Unit1 + "AI_O2_5A.PV" },
        { "temperature", Unit1 + "AI_TEMP_5A.PV" },
        { "pressure", Unit1 + "AI_PRES_5A.PV" },
        { "velocity", Unit1 + "AI_VELO_5A.PV" },
        { "flow", Unit1 + "AI_FLOW_H_5A.PV" },
        { "humidity", Unit1 + "AI_HUMM_5A.PV" },
    };
    private static readonly string[] HistoryPoints = {
        Unit1 + "AI_DUST_5A.PV", Unit1 + "AI_SO2_5A.PV", Unit1 + "AI_NOX_5A.PV", Unit2 + "F_NOX_5A.PV",
    };

    private readonly Form form;
    private readonly dynamic client;
    private readonly Dictionary<DateTime, double?[]> minuteValues = new Dictionary<DateTime, double?[]>();
    private DateTime archivedUntil = DateTime.MinValue;

    public ForceControlReader()
    {
        var sdk = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DbCommFC7.exe"));
        var formType = sdk.GetType("dbcommfc7.DBCOMTEST", true);
        form = (Form)Activator.CreateInstance(formType);
        try
        {
            form.ShowInTaskbar = false;
            form.Opacity = 0;
            form.Show();
            Application.DoEvents();
            client = formType.GetField("axDbCommOcxFC71", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(form);
            client.OpenLocalConnect();
            var ready = Stopwatch.StartNew();
            while (ready.ElapsedMilliseconds < 10000)
            {
                Application.DoEvents();
                if (client.IsConnected() && client.GetAllTagCount() > 0) return;
                Thread.Sleep(200);
            }
            throw new InvalidOperationException("The local ForceControl database did not become ready");
        }
        catch
        {
            form.Dispose();
            throw;
        }
    }

    public object ReadLive()
    {
        Application.DoEvents();
        if (!client.IsConnected()) throw new InvalidOperationException("The local ForceControl connection closed");
        var values = new Dictionary<string, double?>();
        for (var i = 0; i < LivePoints.GetLength(0); i++)
        {
            var row = client.GetData(LivePoints[i, 1]) as Array;
            values.Add(LivePoints[i, 0], row != null && row.Length > 0 ? Number(row.GetValue(row.GetLowerBound(0))) : null);
        }
        if (values.Values.All(value => !value.HasValue)) throw new InvalidOperationException("The configured ForceControl points returned no numeric values");
        return new { sampledAt = DateTime.UtcNow.ToString("o"), values };
    }

    public object ReadHistory(AgentConfig config)
    {
        Application.DoEvents();
        if (!client.IsConnected()) throw new InvalidOperationException("The local ForceControl connection closed");
        var stationTime = DateTimeOffset.UtcNow.ToOffset(StationOffset).DateTime;
        var hour = Truncate(stationTime, TimeSpan.TicksPerHour);
        var end = Truncate(stationTime, TimeSpan.TicksPerMinute);
        if (end == archivedUntil) return null;
        var beginning = hour.AddHours(-HistoryHours);
        if (end < archivedUntil)
        {
            archivedUntil = DateTime.MinValue;
            minuteValues.Clear();
        }
        var nextStart = archivedUntil == DateTime.MinValue ? beginning : archivedUntil.AddMinutes(-2);
        var start = nextStart < beginning ? beginning : nextStart;
        while (start < end)
        {
            var stop = start.AddHours(3);
            if (stop > end) stop = end;
            ReadRange(start, stop, config);
            start = stop;
        }
        archivedUntil = end;
        foreach (var old in minuteValues.Keys.Where(stamp => stamp < beginning).ToArray()) minuteValues.Remove(old);

        var minutes = new List<object>();
        for (var stamp = hour; stamp < end; stamp = stamp.AddMinutes(1))
        {
            var values = ValuesAt(stamp);
            minutes.Add(new { startAt = Iso(stamp), thcMeasured = values[0], methaneMeasured = values[1], nmhcMeasured = values[2] });
        }
        var hours = new List<object>();
        for (var stamp = beginning; stamp < hour; stamp = stamp.AddHours(1))
        {
            var values = Enumerable.Range(0, 60).Select(minute => ValuesAt(stamp.AddMinutes(minute))).ToArray();
            hours.Add(new {
                startAt = Iso(stamp), thcMeasured = HourAverage(values, 0), methaneMeasured = HourAverage(values, 1),
                nmhcMeasured = HourAverage(values, 2), nmhcEmissionRate = HourAverage(values, 3),
            });
        }
        return new { minuteTrend = minutes, hourly = hours };
    }

    private void ReadRange(DateTime start, DateTime end, AgentConfig config)
    {
        var length = (int)(end - start).TotalMinutes;
        var flags = ReadTrace(Unit1 + "DataFlag.PV", start - MaximumStatusAge, end).ToArray();
        var values = Enumerable.Range(0, length).Select(_ => new double?[HistoryPoints.Length]).ToArray();
        for (var i = 0; i < HistoryPoints.Length; i++)
        {
            var accumulated = new MinuteAccumulator[length];
            var trace = ReadTrace(HistoryPoints[i], start, end);
            foreach (var sample in SamplesWithNormalStatus(trace, flags, config.NormalDataFlag))
            {
                var minute = (int)(sample.Time - start).TotalMinutes;
                accumulated[minute].Add(sample.Value, sample.Time.Second);
            }
            for (var minute = 0; minute < length; minute++)
                values[minute][i] = accumulated[minute].Average(config.MinimumSecondsPerMinute);
        }
        for (var minute = 0; minute < length; minute++) minuteValues[start.AddMinutes(minute)] = values[minute];
    }

    internal static IEnumerable<TraceSample> SamplesWithNormalStatus(IEnumerable<TraceSample> trace, IEnumerable<TraceSample> flags, int normalFlag)
    {
        // If conflicting markers share a timestamp, reject measurements at that status.
        var ordered = flags.OrderBy(flag => flag.Time).ThenBy(flag => flag.Value != normalFlag).ToArray();
        var latest = -1;
        foreach (var sample in trace.OrderBy(row => row.Time))
        {
            while (latest + 1 < ordered.Length && ordered[latest + 1].Time <= sample.Time) latest++;
            if (latest >= 0 && ordered[latest].Value == normalFlag && sample.Time - ordered[latest].Time <= MaximumStatusAge)
                yield return sample;
        }
    }

    private IEnumerable<TraceSample> ReadTrace(string point, DateTime start, DateTime end)
    {
        Application.DoEvents();
        var rows = client.GetHisTrace(start, end, ref point) as Array;
        if (rows == null || rows.Rank != 2 || rows.GetLength(1) < 3) yield break;
        var column = rows.GetLowerBound(1);
        for (var i = rows.GetLowerBound(0); i <= rows.GetUpperBound(0); i++)
        {
            var rawTime = rows.GetValue(i, column);
            var milliseconds = Number(rows.GetValue(i, column + 1));
            var value = Number(rows.GetValue(i, column + 2));
            if (!(rawTime is DateTime) || !milliseconds.HasValue || milliseconds < 0 || milliseconds >= 1000 || !value.HasValue) continue;
            var time = Truncate((DateTime)rawTime, TimeSpan.TicksPerSecond).AddMilliseconds(milliseconds.Value);
            if (time >= start && time < end) yield return new TraceSample { Time = time, Value = value.Value };
        }
    }

    private double?[] ValuesAt(DateTime stamp)
    {
        double?[] values;
        return minuteValues.TryGetValue(stamp, out values) ? values : new double?[HistoryPoints.Length];
    }

    private static double? HourAverage(double?[][] minutes, int point)
    {
        var values = minutes.Select(row => row[point]).Where(value => value.HasValue).ToArray();
        return values.Length >= MinimumMinutesPerHour ? values.Average() : null;
    }

    private static DateTime Truncate(DateTime time, long ticks)
    {
        return new DateTime(time.Ticks - time.Ticks % ticks, DateTimeKind.Unspecified);
    }

    private static string Iso(DateTime time)
    {
        return new DateTimeOffset(time, StationOffset).UtcDateTime.ToString("o");
    }

    private static double? Number(object value)
    {
        double result;
        return value != null && double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && !double.IsNaN(result) && !double.IsInfinity(result) ? (double?)result : null;
    }

    public void Dispose()
    {
        try { client.CloseConnect(); }
        finally { form.Dispose(); }
    }

    internal struct TraceSample
    {
        public DateTime Time;
        public double Value;
    }

    private struct MinuteAccumulator
    {
        private double sum;
        private int count;
        private ulong seconds;

        public void Add(double value, int second)
        {
            sum += value;
            count++;
            seconds |= 1UL << second;
        }

        public double? Average(int minimumSeconds)
        {
            var bits = seconds;
            var distinct = 0;
            while (bits != 0)
            {
                bits &= bits - 1;
                distinct++;
            }
            return distinct >= minimumSeconds ? (double?)(sum / count) : null;
        }
    }
}
