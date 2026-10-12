using System.Globalization;

namespace AstroCore.Serial;

/// <summary>
/// Reads the "KEY:value|KEY:value" field list that AstroCore devices use for multi-value
/// lines: APA's STATUS and GET CONFIG replies, CloudSensor's "T " telemetry. Look fields up
/// by key, never by position, so firmware can add fields without breaking an older plugin.
///
/// Each '|' segment splits at its first ':', so values may contain ':' themselves. A segment
/// without ':' is a bare word (APA's leading "IDLE"/"MOVING") and is skipped. Keys are
/// case-sensitive; a repeated key keeps its last value.
/// </summary>
public static class LineFields
{
    /// <summary>Parses the fields after any line prefix, e.g. "MS:2025|NARROW_DIE:26.59".</summary>
    public static Dictionary<string, string> Parse(string fields)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var segment in fields.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = segment.IndexOf(':');
            if (colon <= 0) continue;
            map[segment[..colon]] = segment[(colon + 1)..];
        }
        return map;
    }

    /// <summary>
    /// Reads a number in invariant culture. "nan" (any case), which firmware sends for a
    /// sensor that is not fitted or failed, gives <see cref="double.NaN"/> and returns true.
    /// A missing key or an unparsable value returns false.
    /// </summary>
    public static bool TryGetDouble(this IReadOnlyDictionary<string, string> fields, string key, out double value)
    {
        value = double.NaN;
        if (!fields.TryGetValue(key, out var s)) return false;
        if (s.Equals("nan", StringComparison.OrdinalIgnoreCase)) return true;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Reads an integer in invariant culture. Missing, "nan" or unparsable returns false.</summary>
    public static bool TryGetLong(this IReadOnlyDictionary<string, string> fields, string key, out long value)
    {
        value = 0;
        return fields.TryGetValue(key, out var s)
            && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
