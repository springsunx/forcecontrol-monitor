using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class DirectHistory
{
    public List<object> minuteTrend { get; private set; }
    public List<object> hourly { get; private set; }

    internal DirectHistory(List<object> minutes, List<object> hours)
    {
        minuteTrend = minutes;
        hourly = hours;
    }
}

internal sealed partial class DurableStore : IDisposable
{
    internal static readonly string[] LiveFields = {
        "thcMeasured", "thcStandard", "thcConverted", "methaneMeasured", "methaneStandard", "methaneConverted",
        "nmhcMeasured", "nmhcStandard", "nmhcConverted", "oxygen", "temperature", "pressure", "velocity", "flow", "humidity"
    };
    internal static readonly string[] Fields = LiveFields.Concat(new[] { "nmhcEmissionRate", "dataFlag" }).ToArray();
    internal static readonly string[] HistoryFields = {
        "thcMeasured", "methaneMeasured", "nmhcMeasured", "nmhcEmissionRate",
        "thcStandard", "methaneStandard", "nmhcStandard", "flow"
    };
    internal static readonly string[] MinuteFields = LiveFields.Concat(new[] { "nmhcEmissionRate" }).ToArray();
    internal const long Minute = 60000, Hour = 60 * Minute;
    private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly object gate = new object();
    private IntPtr db;
    private readonly int minSeconds, minMinutes;
    private readonly string[] customFields;
    private readonly DashboardConfiguration dashboard;
    internal string[] StoredMinuteFields { get; private set; }

    internal DurableStore(string path, int minimumSeconds, int minimumMinutes, DirectConfig config = null)
    {
        minSeconds = minimumSeconds; minMinutes = minimumMinutes;
        dashboard = config == null ? null : config.Dashboard;
        customFields = config == null ? new string[0] : config.OutputFields().Except(MinuteFields).ToArray();
        StoredMinuteFields = MinuteFields.Concat(customFields).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        var result = Sqlite.Open(Utf8(Path.GetFullPath(path)), out db, 6 | 0x10000, IntPtr.Zero);
        try
        {
            Check(result);
            Check(Sqlite.BusyTimeout(db, 4000));
            Execute("PRAGMA journal_mode=WAL");
            Execute("PRAGMA synchronous=FULL");
            Execute("CREATE TABLE IF NOT EXISTS samples (sampled_ms INTEGER PRIMARY KEY, valid INTEGER NOT NULL, " +
                string.Join(", ", Fields.Select(x => x + " REAL").ToArray()) + ")");
            Execute("CREATE TABLE IF NOT EXISTS minute_samples (minute_ms INTEGER PRIMARY KEY, " +
                string.Join(", ", MinuteFields.Select(x => x + " REAL").ToArray()) + ")");
            if (customFields.Length != 0)
                Execute("CREATE TABLE IF NOT EXISTS minute_point_values (minute_ms INTEGER NOT NULL, point TEXT NOT NULL, value REAL NOT NULL, PRIMARY KEY (minute_ms, point))");
        }
        catch { Dispose(); throw; }
    }

    internal static long Now() { return (DateTime.UtcNow.Ticks - Epoch.Ticks) / TimeSpan.TicksPerMillisecond; }
    internal static string Iso(long ms) { return Epoch.AddMilliseconds(ms).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture); }
    private static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }

    internal void Store(long stamp, IDictionary<string, double?> values, bool valid)
    {
        var sql = "INSERT OR IGNORE INTO samples VALUES (" + string.Join(",", Enumerable.Repeat("?", Fields.Length + 2).ToArray()) + ")";
        lock (gate)
        {
            var s = Prepare(sql);
            try
            {
                Check(Sqlite.BindLong(s, 1, stamp));
                Check(Sqlite.BindLong(s, 2, valid ? 1 : 0));
                for (var i = 0; i < Fields.Length; i++)
                {
                    double? value;
                    values.TryGetValue(Fields[i], out value);
                    Check(value.HasValue ? Sqlite.BindDouble(s, i + 3, value.Value) : Sqlite.BindNull(s, i + 3));
                }
                Step(s, 101);
            }
            finally { Sqlite.Finalize(s); }
        }
    }

    internal object Live()
    {
        lock (gate)
        {
            var s = Prepare("SELECT * FROM samples ORDER BY sampled_ms DESC LIMIT 1");
            try
            {
                if (Step(s, 100, 101) == 101) return null;
                var values = new Dictionary<string, double?>();
                for (var i = 0; i < LiveFields.Length; i++) values.Add(LiveFields[i], Value(s, i + 2));
                return new { sampledAt = Iso(Sqlite.ColumnLong(s, 0)), values };
            }
            finally { Sqlite.Finalize(s); }
        }
    }

    internal void StoreMinute(long minute, double?[] values)
    {
        var sql = "INSERT OR IGNORE INTO minute_samples VALUES (" + string.Join(",", Enumerable.Repeat("?", MinuteFields.Length + 1).ToArray()) + ")";
        lock (gate)
        {
            if (customFields.Length != 0) Execute("BEGIN IMMEDIATE");
            try
            {
                var statement = Prepare(sql);
                try
                {
                    Check(Sqlite.BindLong(statement, 1, minute));
                    for (var i = 0; i < MinuteFields.Length; i++)
                        Check(values[i].HasValue ? Sqlite.BindDouble(statement, i + 2, values[i].Value) : Sqlite.BindNull(statement, i + 2));
                    Step(statement, 101);
                }
                finally { Sqlite.Finalize(statement); }
                if (customFields.Length != 0)
                {
                    for (var i = 0; i < customFields.Length; i++)
                    {
                        var value = values[MinuteFields.Length + i];
                        if (!value.HasValue) continue;
                        statement = Prepare("INSERT OR IGNORE INTO minute_point_values (minute_ms, point, value) VALUES (?, ?, ?)");
                        try
                        {
                            Check(Sqlite.BindLong(statement, 1, minute));
                            Check(Sqlite.BindText(statement, 2, Utf8(customFields[i]), -1, new IntPtr(-1)));
                            Check(Sqlite.BindDouble(statement, 3, value.Value));
                            Step(statement, 101);
                        }
                        finally { Sqlite.Finalize(statement); }
                    }
                    Execute("COMMIT");
                }
            }
            catch
            {
                if (customFields.Length != 0) Execute("ROLLBACK");
                throw;
            }
        }
    }

    private Dictionary<long, double?[]> ReadMinutes(long begin, long end, string[] reported)
    {
        var standardFields = reported.Where(MinuteFields.Contains).ToArray();
        var legacyFields = standardFields.Where(Fields.Contains).ToArray();
        var index = reported.Select((name, position) => new { name, position }).ToDictionary(item => item.name, item => item.position);
        var averages = string.Join(", ", legacyFields.Select(f =>
            "CASE WHEN COUNT(DISTINCT CASE WHEN " + f + " IS NOT NULL THEN sampled_ms / 1000 END) >= ? THEN AVG(" + f + ") END").ToArray());
        var minutes = new Dictionary<long, double?[]>();
        lock (gate)
        {
            if (legacyFields.Length != 0)
            {
                var s = Prepare("SELECT sampled_ms / 60000 * 60000 AS minute, " + averages +
                    " FROM samples WHERE valid=1 AND sampled_ms>=? AND sampled_ms<? GROUP BY minute");
                try
                {
                    for (var i = 0; i < legacyFields.Length; i++) Check(Sqlite.BindLong(s, i + 1, minSeconds));
                    Check(Sqlite.BindLong(s, legacyFields.Length + 1, begin));
                    Check(Sqlite.BindLong(s, legacyFields.Length + 2, end));
                    while (Step(s, 100, 101) == 100)
                    {
                        var row = new double?[reported.Length];
                        for (var i = 0; i < legacyFields.Length; i++) row[index[legacyFields[i]]] = Value(s, i + 1);
                        minutes.Add(Sqlite.ColumnLong(s, 0), row);
                    }
                }
                finally { Sqlite.Finalize(s); }
            }
            if (standardFields.Length != 0)
            {
                var s = Prepare("SELECT minute_ms, " + string.Join(", ", standardFields) +
                    " FROM minute_samples WHERE minute_ms>=? AND minute_ms<?");
                try
                {
                    Check(Sqlite.BindLong(s, 1, begin));
                    Check(Sqlite.BindLong(s, 2, end));
                    while (Step(s, 100, 101) == 100)
                    {
                        var stamp = Sqlite.ColumnLong(s, 0);
                        double?[] row;
                        if (!minutes.TryGetValue(stamp, out row)) minutes.Add(stamp, row = new double?[reported.Length]);
                        for (var i = 0; i < standardFields.Length; i++)
                        {
                            var position = index[standardFields[i]];
                            row[position] = Value(s, i + 1) ?? row[position];
                        }
                    }
                }
                finally { Sqlite.Finalize(s); }
            }
            if (reported.Any(customFields.Contains))
            {
                var s = Prepare("SELECT minute_ms, point, value FROM minute_point_values WHERE minute_ms>=? AND minute_ms<?");
                try
                {
                    Check(Sqlite.BindLong(s, 1, begin));
                    Check(Sqlite.BindLong(s, 2, end));
                    while (Step(s, 100, 101) == 100)
                    {
                        int column;
                        if (!index.TryGetValue(Marshal.PtrToStringAnsi(Sqlite.ColumnText(s, 1)), out column)) continue;
                        var stamp = Sqlite.ColumnLong(s, 0);
                        double?[] row;
                        if (!minutes.TryGetValue(stamp, out row)) minutes.Add(stamp, row = new double?[reported.Length]);
                        row[column] = Value(s, 2);
                    }
                }
                finally { Sqlite.Finalize(s); }
            }
        }
        return minutes;
    }

    internal DirectHistory History(long now)
    {
        var hour = now - now % Hour;
        var end = now - now % Minute;
        var begin = hour - 12 * Hour;
        var reported = HistoryFields.Concat(dashboard == null ? new string[0] : dashboard.TrendFields()).Distinct().ToArray();
        var index = reported.Select((name, position) => new { name, position }).ToDictionary(item => item.name, item => item.position);
        var minutes = ReadMinutes(begin, end, reported);
        var missing = new double?[reported.Length];
        Func<long, double?[]> minute = at => { double?[] row; return minutes.TryGetValue(at, out row) ? row : missing; };
        var hourly = new List<object>();
        var minuteTrend = new List<object>();
        var minuteNames = new[] { "thcMeasured", "methaneMeasured", "nmhcMeasured", "thcStandard", "methaneStandard", "nmhcStandard" }
            .Concat(dashboard == null ? new string[0] : dashboard.MinuteTrendFields()).Distinct();
        for (var at = hour; at < end; at += Minute)
        {
            var v = minute(at);
            var result = new Dictionary<string, object> { { "startAt", Iso(at) } };
            foreach (var key in minuteNames) result.Add(key, v[index[key]]);
            minuteTrend.Add(result);
        }
        var hourNames = HistoryFields.Where(key => key != "flow")
            .Concat(dashboard == null ? new string[0] : dashboard.HourlyFields()).Distinct();
        var concentrationKey = dashboard == null ? "nmhcStandard" : dashboard.HourlyField;
        var flowKey = dashboard == null ? "flow" : dashboard.EmissionFlow;
        var measuredKey = dashboard == null ? concentrationKey : dashboard.FieldForBasis(concentrationKey, "measured");
        var standardKey = dashboard == null ? concentrationKey : dashboard.FieldForBasis(concentrationKey, "standard");
        var hasTwoMasses = !string.IsNullOrEmpty(flowKey) && measuredKey != standardKey;
        for (var at = begin; at < hour; at += Hour)
        {
            var rows = Enumerable.Range(0, 60).Select(i => minute(at + i * Minute)).ToArray();
            Func<int, double?> mean = i =>
            {
                var valid = rows.Select(r => r[i]).Where(x => x.HasValue).ToArray();
                return valid.Length >= minMinutes ? valid.Average() : null;
            };
            Func<string, double?> mass = key =>
            {
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(flowKey)) return null;
                var concentration = index[key];
                var flow = index[flowKey];
                var masses = rows.Select(row => row[concentration] * row[flow] / (60 * 1000000.0)).Where(value => value.HasValue).ToArray();
                return masses.Length >= minMinutes ? masses.Sum() : null;
            };
            var result = new Dictionary<string, object> { { "startAt", Iso(at) } };
            foreach (var key in hourNames) result.Add(key, mean(index[key]));
            var emissionKg = mass(concentrationKey);
            result.Add("nmhcEmissionKg", emissionKg);
            if (hasTwoMasses)
                result.Add("emissionKgByBasis", new
                {
                    measured = measuredKey == concentrationKey ? emissionKg : mass(measuredKey),
                    standard = standardKey == concentrationKey ? emissionKg : mass(standardKey),
                });
            hourly.Add(result);
        }
        return new DirectHistory(minuteTrend, hourly);
    }

    private static double? Value(IntPtr statement, int column)
    {
        if (Sqlite.ColumnType(statement, column) == 5) return null;
        var value = Sqlite.ColumnDouble(statement, column);
        return RegisterPoint.Finite(value) ? (double?)value : null;
    }

    private void Execute(string sql)
    {
        var s = Prepare(sql);
        try { while (Step(s, 100, 101) == 100) { } }
        finally { Sqlite.Finalize(s); }
    }

    private IntPtr Prepare(string sql)
    {
        IntPtr result;
        Check(Sqlite.Prepare(db, Utf8(sql), -1, out result, IntPtr.Zero));
        return result;
    }

    private int Step(IntPtr statement, int first, int second = -1)
    {
        var result = Sqlite.Step(statement);
        if (result != first && result != second) Throw(result);
        return result;
    }

    private void Check(int result) { if (result != 0) Throw(result); }
    private void Throw(int result)
    {
        var message = db != IntPtr.Zero ? Marshal.PtrToStringAnsi(Sqlite.Error(db)) : "SQLite could not open the database";
        throw new IOException("SQLite " + result + ": " + message);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (db == IntPtr.Zero) return;
            Sqlite.Close(db);
            db = IntPtr.Zero;
        }
    }

    private static class Sqlite
    {
#if NET
        private const string Library = "libsqlite3.so.0";
#else
        private const string Library = "sqlite3.dll";
#endif
        private const CallingConvention Abi = CallingConvention.Cdecl;
        [DllImport(Library, EntryPoint="sqlite3_open_v2", CallingConvention=Abi)] internal static extern int Open(byte[] path, out IntPtr database, int flags, IntPtr vfs);
        [DllImport(Library, EntryPoint="sqlite3_close_v2", CallingConvention=Abi)] internal static extern int Close(IntPtr database);
        [DllImport(Library, EntryPoint="sqlite3_errmsg", CallingConvention=Abi)] internal static extern IntPtr Error(IntPtr database);
        [DllImport(Library, EntryPoint="sqlite3_busy_timeout", CallingConvention=Abi)] internal static extern int BusyTimeout(IntPtr database, int ms);
        [DllImport(Library, EntryPoint="sqlite3_prepare_v2", CallingConvention=Abi)] internal static extern int Prepare(IntPtr database, byte[] sql, int count, out IntPtr statement, IntPtr tail);
        [DllImport(Library, EntryPoint="sqlite3_finalize", CallingConvention=Abi)] internal static extern int Finalize(IntPtr statement);
        [DllImport(Library, EntryPoint="sqlite3_step", CallingConvention=Abi)] internal static extern int Step(IntPtr statement);
        [DllImport(Library, EntryPoint="sqlite3_bind_int64", CallingConvention=Abi)] internal static extern int BindLong(IntPtr statement, int pos, long value);
        [DllImport(Library, EntryPoint="sqlite3_bind_double", CallingConvention=Abi)] internal static extern int BindDouble(IntPtr statement, int pos, double value);
        [DllImport(Library, EntryPoint="sqlite3_bind_text", CallingConvention=Abi)] internal static extern int BindText(IntPtr statement, int pos, byte[] value, int byteCount, IntPtr destructor);
        [DllImport(Library, EntryPoint="sqlite3_bind_null", CallingConvention=Abi)] internal static extern int BindNull(IntPtr statement, int pos);
        [DllImport(Library, EntryPoint="sqlite3_column_type", CallingConvention=Abi)] internal static extern int ColumnType(IntPtr statement, int pos);
        [DllImport(Library, EntryPoint="sqlite3_column_int64", CallingConvention=Abi)] internal static extern long ColumnLong(IntPtr statement, int pos);
        [DllImport(Library, EntryPoint="sqlite3_column_double", CallingConvention=Abi)] internal static extern double ColumnDouble(IntPtr statement, int pos);
        [DllImport(Library, EntryPoint="sqlite3_column_text", CallingConvention=Abi)] internal static extern IntPtr ColumnText(IntPtr statement, int pos);
    }
}

internal sealed class MinuteAccumulator
{
    private readonly DurableStore store;
    private readonly int minimumSeconds;
    private readonly double[] sums;
    private readonly int[] counts;
    private readonly int[] distinctSeconds;
    private readonly ulong[] seenSeconds;
    private long minute = -1;

    internal MinuteAccumulator(DurableStore store, int minimumSeconds)
    {
        this.store = store;
        this.minimumSeconds = minimumSeconds;
        var fields = store.StoredMinuteFields.Length;
        sums = new double[fields];
        counts = new int[fields];
        distinctSeconds = new int[fields];
        seenSeconds = new ulong[fields];
    }

    internal void Add(long stamp, IDictionary<string, double?> values)
    {
        FinishBefore(stamp);
        var start = stamp - stamp % DurableStore.Minute;
        if (minute >= 0 && start < minute) return;
        minute = start;
        var second = 1UL << (int)((stamp - start) / 1000);
        for (var i = 0; i < sums.Length; i++)
        {
            double? value;
            if (!values.TryGetValue(store.StoredMinuteFields[i], out value) || !value.HasValue) continue;
            sums[i] += value.Value;
            counts[i]++;
            if ((seenSeconds[i] & second) != 0) continue;
            seenSeconds[i] |= second;
            distinctSeconds[i]++;
        }
    }

    internal void FinishBefore(long now)
    {
        if (minute < 0 || now < minute + DurableStore.Minute) return;
        var row = new double?[sums.Length];
        for (var i = 0; i < row.Length; i++)
            if (distinctSeconds[i] >= minimumSeconds) row[i] = sums[i] / counts[i];
        store.StoreMinute(minute, row);
        Array.Clear(sums, 0, sums.Length);
        Array.Clear(counts, 0, counts.Length);
        Array.Clear(distinctSeconds, 0, distinctSeconds.Length);
        Array.Clear(seenSeconds, 0, seenSeconds.Length);
        minute = -1;
    }
}
