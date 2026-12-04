using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
#if NET
using System.Text.Json;
#else
using System.Web.Script.Serialization;
#endif

public sealed class PollutantDisplay
{
    public string Name { get; set; }
    public string Unit { get; set; }
    public int Decimals { get; set; }
    public string Measured { get; set; }
    public string Standard { get; set; }
    public string Converted { get; set; }
    public PollutantDisplay() { Unit = "mg/m³"; Decimals = 2; }
    internal IEnumerable<string> Fields() { return new[] { Measured, Standard, Converted }.Where(field => !string.IsNullOrEmpty(field)); }
}

public sealed class ParameterDisplay
{
    public string Name { get; set; }
    public string Unit { get; set; }
    public string Field { get; set; }
    public int Decimals { get; set; }
    public ParameterDisplay() { Unit = ""; Decimals = 2; }
}

public sealed class DashboardConfiguration
{
    public PollutantDisplay[] Pollutants { get; set; }
    public ParameterDisplay[] Parameters { get; set; }
    public string[] MinuteTrend { get; set; }
    public string AverageField { get; set; }
    public string HourlyField { get; set; }
    public string EmissionFlow { get; set; }

    public DashboardConfiguration()
    {
        Pollutants = new PollutantDisplay[0];
        Parameters = new ParameterDisplay[0];
        MinuteTrend = new string[0];
    }

    internal static DashboardConfiguration ForLegacy(IDictionary<string, RegisterPoint> points)
    {
        var config = new DashboardConfiguration();
        config.Pollutants = new[]
        {
            DefaultPollutant(points, "总烃", "thc"),
            DefaultPollutant(points, "甲烷", "methane"),
            DefaultPollutant(points, "非甲烷总烃", "nmhc"),
        }.Where(p => p.Fields().Any()).ToArray();
        config.Parameters = new[]
        {
            new ParameterDisplay { Field = "temperature", Name = "烟气温度", Unit = "°C" },
            new ParameterDisplay { Field = "velocity", Name = "烟气流速", Unit = "m/s" },
            new ParameterDisplay { Field = "pressure", Name = "烟气压强", Unit = "kPa" },
            new ParameterDisplay { Field = "flow", Name = "烟气流量", Unit = "Nm³/h", Decimals = 0 },
            new ParameterDisplay { Field = "humidity", Name = "烟气湿度", Unit = "%" },
        }.Where(p => points.ContainsKey(p.Field)).ToArray();
        config.MinuteTrend = config.Pollutants.Select(p => p.Standard ?? p.Measured ?? p.Converted).ToArray();
        config.AverageField = config.HourlyField = config.MinuteTrend.FirstOrDefault(key =>
            key.StartsWith("nmhc", StringComparison.Ordinal)) ?? config.MinuteTrend.LastOrDefault();
        if (config.HourlyField == "nmhcStandard" && points.ContainsKey("flow")) config.EmissionFlow = "flow";
        return config;
    }

    private static PollutantDisplay DefaultPollutant(IDictionary<string, RegisterPoint> points, string name, string prefix)
    {
        return new PollutantDisplay
        {
            Name = name,
            Measured = points.ContainsKey(prefix + "Measured") ? prefix + "Measured" : null,
            Standard = points.ContainsKey(prefix + "Standard") ? prefix + "Standard" : null,
            Converted = points.ContainsKey(prefix + "Converted") ? prefix + "Converted" : null,
        };
    }

    internal IEnumerable<string> DisplayedFields()
    {
        return Pollutants.SelectMany(p => p.Fields()).Concat(Parameters.Select(p => p.Field)).Distinct();
    }
    internal IEnumerable<string> TrendFields()
    {
        return MinuteTrendFields().Concat(HourlyFields()).Concat(new[] { EmissionFlow })
            .Where(field => !string.IsNullOrEmpty(field)).Distinct();
    }

    internal IEnumerable<string> MinuteTrendFields() { return MinuteTrend.SelectMany(BasisFields).Distinct(); }
    internal IEnumerable<string> HourlyFields() { return BasisFields(HourlyField).Where(field => !string.IsNullOrEmpty(field)).Distinct(); }

    private IEnumerable<string> BasisFields(string field)
    {
        return new[] { field, FieldForBasis(field, "measured"), FieldForBasis(field, "standard") };
    }

    internal static string NormalizeOrigin(string value)
    {
        Uri uri;
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || !uri.IsWellFormedOriginalString() ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            (uri.HostNameType != UriHostNameType.Dns && uri.HostNameType != UriHostNameType.IPv4 && uri.HostNameType != UriHostNameType.IPv6) ||
            uri.UserInfo.Length != 0) return null;
        var suffix = value.IndexOfAny(new[] { '/', '?', '#' }, value.IndexOf("://", StringComparison.Ordinal) + 3);
        if (suffix >= 0 && (suffix != value.Length - 1 || value[suffix] != '/')) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal bool HasBothBases()
    {
        return Pollutants.Any(p => !string.IsNullOrEmpty(p.Measured) && !string.IsNullOrEmpty(p.Standard) && p.Measured != p.Standard);
    }

    internal string FieldForBasis(string field, string basis)
    {
        if (string.IsNullOrEmpty(field)) return field;
        var pollutant = Pollutants.FirstOrDefault(p => p.Measured == field || p.Standard == field);
        if (pollutant == null || string.IsNullOrEmpty(pollutant.Measured) || string.IsNullOrEmpty(pollutant.Standard)) return field;
        return basis == "measured" ? pollutant.Measured : pollutant.Standard;
    }

    internal DashboardConfiguration WithBasis(string basis)
    {
        return new DashboardConfiguration
        {
            Pollutants = Pollutants, Parameters = Parameters, EmissionFlow = EmissionFlow,
            MinuteTrend = MinuteTrend.Select(field => FieldForBasis(field, basis)).Distinct().ToArray(),
            AverageField = FieldForBasis(AverageField, basis), HourlyField = FieldForBasis(HourlyField, basis),
        };
    }
    internal string NameOf(string field)
    {
        var pollutant = Pollutants.FirstOrDefault(p => p.Fields().Contains(field));
        if (pollutant != null) return pollutant.Name;
        var parameter = Parameters.FirstOrDefault(p => p.Field == field);
        return parameter == null ? field : parameter.Name;
    }
    internal string UnitOf(string field)
    {
        var pollutant = Pollutants.FirstOrDefault(p => p.Fields().Contains(field));
        if (pollutant != null) return pollutant.Unit;
        var parameter = Parameters.FirstOrDefault(p => p.Field == field);
        return parameter == null ? "" : parameter.Unit;
    }

    internal void Validate(IDictionary<string, RegisterPoint> points)
    {
        if (Pollutants == null || Parameters == null || MinuteTrend == null ||
            Pollutants.Length > 24 || Parameters.Length > 48 || MinuteTrend.Length > 8 ||
            Pollutants.Any(p => p == null || !ValidDisplay(p.Name, p.Unit, p.Decimals) || !p.Fields().Any()) ||
            Parameters.Any(p => p == null || !ValidDisplay(p.Name, p.Unit, p.Decimals) || string.IsNullOrEmpty(p.Field)))
            throw new InvalidDataException("Dashboard rows require a name, unit, decimals (0-6) and at least one configured point.");
        var fields = new HashSet<string>(DisplayedFields(), StringComparer.Ordinal);
        if (fields.Count == 0 || fields.Contains("dataFlag") || fields.Any(key => !points.ContainsKey(key)) ||
            MinuteTrend.Any(key => !fields.Contains(key)) ||
            MinuteTrend.Distinct().Count() != MinuteTrend.Length ||
            (!string.IsNullOrEmpty(AverageField) && !MinuteTrend.Contains(AverageField)) ||
            (!string.IsNullOrEmpty(HourlyField) && !fields.Contains(HourlyField)))
            throw new InvalidDataException("Dashboard rows and charts must reference configured display points.");
        if (MinuteTrend.Select(UnitOf).Distinct().Count() > 1)
            throw new InvalidDataException("The minute trend requires points with a shared unit.");
        if (!string.IsNullOrEmpty(EmissionFlow) && (UnitOf(EmissionFlow) != "Nm³/h" ||
            UnitOf(HourlyField) != "mg/m³" || !fields.Contains(EmissionFlow)))
            throw new InvalidDataException("Hourly mass requires a concentration in mg/m³ and a flow in Nm³/h.");
    }

    private static bool ValidDisplay(string name, string unit, int decimals)
    {
        return !string.IsNullOrWhiteSpace(name) && name.Length <= 80 && unit != null && unit.Length <= 24 && decimals >= 0 && decimals <= 6;
    }
}

public sealed class CollectorAlarm
{
    public bool Enabled { get; set; }
    public string Field { get; set; }
    public double Short { get; set; }
    public double Long { get; set; }
    public CollectorAlarm() { Enabled = true; Field = "nmhcMeasured"; Short = 30; Long = 40; }
    internal static bool ValidThresholds(double lower, double upper)
    {
        return RegisterPoint.Finite(lower) && RegisterPoint.Finite(upper) && lower >= 0 && upper > lower;
    }
}

internal static class CollectorConfigFile
{
    internal static string MutexName(string path) { return @"Global\CemsConfig-" + Path.GetFullPath(path).ToUpperInvariant().Replace('\\','_'); }
    internal static Dictionary<string, object> Parse(string text)
    {
#if NET
        return JsonSerializer.Deserialize<Dictionary<string, object>>(text);
#else
        return new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>;
#endif
    }
    internal static bool Has(Dictionary<string, object> document, string key)
    {
        return document != null && document.Keys.Any(name => name.Equals(key, StringComparison.OrdinalIgnoreCase));
    }
    internal static void Put(Dictionary<string, object> document, string key, object value)
    {
        var old = document.Keys.FirstOrDefault(name => name.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (old != null && old != key) document.Remove(old);
        document[key] = value;
    }
    internal static bool ReadThresholds(string text, out double lower, out double upper)
    {
        lower = upper = 0;
        try
        {
            var data = Parse(text);
            object first, second;
            return data != null && data.TryGetValue("short", out first) && data.TryGetValue("long", out second) &&
                Number(first, out lower) && Number(second, out upper) && CollectorAlarm.ValidThresholds(lower, upper);
        }
#if NET
        catch (JsonException) { return false; }
#endif
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool Number(object value, out double number)
    {
        number = 0;
#if NET
        return value is JsonElement && ((JsonElement)value).ValueKind == JsonValueKind.Number &&
            ((JsonElement)value).TryGetDouble(out number);
#else
        if (!(value is int || value is long || value is decimal || value is double)) return false;
        number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        return true;
#endif
    }

    internal static void Update(string path, Action<Dictionary<string, object>> edit)
    {
        using (var gate = new Mutex(false, MutexName(path)))
        {
            var acquired = false;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                try { acquired = gate.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("Another configuration update is in progress.");
                var original = File.ReadAllText(path);
                var document = Parse(original);
                if (document == null) throw new InvalidDataException("The collector configuration must be a JSON object.");
                edit(document);
#if NET
                var updated = JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
#else
                var updated = ReadableJson(SerialCollector.Json(document));
#endif
                File.WriteAllText(temporary, updated + Environment.NewLine);
                if (original != File.ReadAllText(path)) throw new IOException("The collector configuration changed while being saved.");
                File.Replace(temporary, path, null);
            }
            finally
            {
                try { File.Delete(temporary); }
                finally { if (acquired) gate.ReleaseMutex(); }
            }
        }
    }

#if !NET
    internal static string ReadableJson(string compact)
    {
        var output = new System.Text.StringBuilder();
        var depth = 0;
        var quoted = false;
        var escape = false;
        Action line = () => output.Append(Environment.NewLine).Append(' ', depth * 2);
        for (var index = 0; index < compact.Length; index++)
        {
            var character = compact[index];
            if (quoted)
            {
                output.Append(character);
                if (escape) escape = false;
                else if (character == '\\') escape = true;
                else if (character == '"') quoted = false;
            }
            else if (character == '"') { output.Append(character); quoted = true; }
            else if (character == '{' || character == '[')
            {
                output.Append(character);
                depth++;
                if (compact[index + 1] != '}' && compact[index + 1] != ']') line();
            }
            else if (character == '}' || character == ']')
            {
                depth--;
                if (compact[index - 1] != '{' && compact[index - 1] != '[') line();
                output.Append(character);
            }
            else if (character == ',') { output.Append(character); line(); }
            else if (character == ':') output.Append(": ");
            else output.Append(character);
        }
        return output.ToString();
    }
#endif
}
