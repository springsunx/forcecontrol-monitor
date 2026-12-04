using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

internal static class HistoryDate
{
    internal const long Day = 24 * DurableStore.Hour;
    private const long BeijingOffset = 8 * DurableStore.Hour;
    private static readonly DateTime BeijingEpoch = new DateTime(1970, 1, 1, 8, 0, 0);

    internal static long Midnight(long time) { return time - (time + BeijingOffset) % Day; }
    internal static string Label(long time) { return BeijingEpoch.AddMilliseconds(time).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }

    internal static bool TryStart(string value, string format, out long start)
    {
        DateTime date;
        start = 0;
        if (!DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date) ||
            date.Year < 1970 || date.Year >= 9999) return false;
        start = (long)(date - BeijingEpoch).TotalMilliseconds;
        return start >= 0;
    }

    internal static long NextMonth(long month) { return (long)(BeijingEpoch.AddMilliseconds(month).AddMonths(1) - BeijingEpoch).TotalMilliseconds; }
}

internal sealed partial class DurableStore
{
    internal string[] AvailableHistoryDates(long start, long end, string field)
    {
        if (start >= end) return new string[0];
        return ReadMinutes(start, end, new[] { field }).Where(row => row.Value[0].HasValue)
            .Select(row => HistoryDate.Label(row.Key)).Distinct().OrderBy(date => date).ToArray();
    }

    internal object HistoricalDateBounds(long end)
    {
        lock (gate)
        {
            var first = HistoryEdge(end, "ASC");
            var last = HistoryEdge(end, "DESC");
            return new { first = first.HasValue ? HistoryDate.Label(first.Value) : null,
                last = last.HasValue ? HistoryDate.Label(last.Value) : null };
        }
    }

    private long? HistoryEdge(long end, string order)
    {
        var sql = "SELECT stamp FROM (" +
            "SELECT (SELECT minute_ms FROM minute_samples WHERE minute_ms<? ORDER BY minute_ms " + order + " LIMIT 1) AS stamp " +
            "UNION ALL SELECT (SELECT sampled_ms FROM samples WHERE sampled_ms<? AND valid=1 ORDER BY sampled_ms " + order + " LIMIT 1)) " +
            "WHERE stamp IS NOT NULL ORDER BY stamp " + order + " LIMIT 1";
        var statement = Prepare(sql);
        try
        {
            Check(Sqlite.BindLong(statement, 1, end));
            Check(Sqlite.BindLong(statement, 2, end));
            return Step(statement, 100, 101) == 100 ? (long?)Sqlite.ColumnLong(statement, 0) : null;
        }
        finally { Sqlite.Finalize(statement); }
    }

    internal object HistoricalRange(long start, long end, bool daily, DashboardConfiguration display)
    {
        var fields = new[] { display.HourlyField, display.EmissionFlow }.Concat(display.Parameters.Select(p => p.Field))
            .Where(field => !string.IsNullOrEmpty(field)).Distinct().ToArray();
        var flow = Array.IndexOf(fields, display.EmissionFlow);
        var series = new List<object>();
        var count = 0;
        var massCount = 0;
        var concentrationSum = 0.0;
        var massSum = 0.0;
        for (var day = start; day < end; day += HistoryDate.Day)
        {
            var stop = Math.Min(day + HistoryDate.Day, end);
            var source = ReadMinutes(day, stop, fields);
            var dayHours = new List<HistoryHour>();
            for (var hour = day; hour < stop; hour += Hour)
            {
                var record = SummarizeHour(source, hour, fields.Length, flow);
                if (record.Values[0].HasValue) { count++; concentrationSum += record.Values[0].Value; }
                if (record.Mass.HasValue) { massCount++; massSum += record.Mass.Value; }
                if (daily) dayHours.Add(record);
                else series.Add(HistoryBin(hour, new[] { record }, fields));
            }
            if (daily) series.Add(HistoryBin(day, dayHours.ToArray(), fields));
        }
        return new { start, end, daily, hours = (end - start) / Hour, validHours = count, massHours = massCount,
            mean = count > 0 ? (double?)(concentrationSum / count) : null, total = massCount > 0 ? (double?)massSum : null, series };
    }

    private HistoryHour SummarizeHour(Dictionary<long, double?[]> source, long start, int fields, int flow)
    {
        var samples = new int[fields];
        var totals = new double[fields];
        var massCount = 0;
        var mass = 0.0;
        for (var time = start; time < start + Hour; time += Minute)
        {
            double?[] row;
            if (!source.TryGetValue(time, out row)) continue;
            for (var i = 0; i < fields; i++)
                if (row[i].HasValue) { samples[i]++; totals[i] += row[i].Value; }
            if (flow >= 0 && row[0].HasValue && row[flow].HasValue)
            {
                mass += row[0].Value * row[flow].Value / (60 * 1000000.0);
                massCount++;
            }
        }
        var values = totals.Select((value, i) => samples[i] >= minMinutes ? (double?)(value / samples[i]) : null).ToArray();
        return new HistoryHour { Values = values, Minutes = samples[0], Mass = massCount >= minMinutes ? (double?)mass : null };
    }

    private static object HistoryBin(long time, HistoryHour[] hours, string[] fields)
    {
        var values = fields.Select((field, i) => new { field, mean = hours.Select(record => record.Values[i]).Average() })
            .ToDictionary(entry => entry.field, entry => entry.mean);
        var masses = hours.Select(record => record.Mass).Where(mass => mass.HasValue).ToArray();
        return new { time, span = hours.Length, count = hours.Count(record => record.Values[0].HasValue), minutes = hours[0].Minutes,
            concentration = values[fields[0]], mass = masses.Length > 0 ? masses.Sum() : null, values };
    }

    private sealed class HistoryHour
    {
        internal double?[] Values;
        internal int Minutes;
        internal double? Mass;
    }
}
