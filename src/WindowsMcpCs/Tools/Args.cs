using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Argument readers shared by tool implementations. The dispatcher has
/// already validated arguments against tool-definitions.json (with the
/// original pydantic-style coercions), but these readers keep the same
/// coercions so direct/internal calls behave identically: numeric strings
/// for numbers, "true"/"false" strings for booleans (py as_bool), and
/// JSON-string arrays where the original schema allowed array|string.
/// Invalid values throw ArgumentException instead of silently defaulting.
/// </summary>
public static class Args
{
    public static bool Has(JsonObject a, string k) =>
        a.TryGetPropertyValue(k, out var v) && v != null;

    public static JsonNode? Node(JsonObject a, string k) =>
        a.TryGetPropertyValue(k, out var v) ? v : null;

    public static string? Str(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static string? StrOr(JsonObject a, string key, string? def) =>
        Has(a, key) ? Str(a, key) ?? throw new ArgumentException(
            $"{key} must be a string") : def;

    public static string ReqStr(JsonObject a, string key) =>
        Str(a, key) ?? throw new ArgumentException(
            $"missing required argument: {key}");

    /// <summary>py desktop.utils.as_bool: only bool or "true"/"false".</summary>
    public static bool Bool(JsonObject a, string key, bool fallback = false)
    {
        if (!Has(a, key)) return fallback;
        return ParseBool(a[key], key);
    }

    public static bool BoolOr(JsonObject a, string key, bool def) =>
        Bool(a, key, def);

    /// <summary>Null when omitted, so callers can tell an explicit
    /// false from no argument at all.</summary>
    public static bool? BoolOrNull(JsonObject a, string key) =>
        Has(a, key) ? ParseBool(a[key], key) : null;

    internal static bool ParseBool(JsonNode? node, string name)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s))
            {
                var normalized = s.Trim().ToLowerInvariant();
                if (normalized == "true") return true;
                if (normalized == "false") return false;
            }
        }
        throw new ArgumentException($"{name} must be true or false");
    }

    public static double Num(JsonObject a, string key, double fallback) =>
        DoubleOr(a, key, fallback);

    public static double Double(JsonObject a, string key, double fallback) =>
        DoubleOr(a, key, fallback);

    public static double DoubleOr(JsonObject a, string key, double def)
    {
        if (!Has(a, key)) return def;
        return ParseDouble(a[key], key);
    }

    internal static double ParseDouble(JsonNode? node, string name)
    {
        if (node is JsonValue v)
        {
            // bool is not a number (py/pydantic reject it for numeric fields
            // declared without bool; JsonValue bool TryGetValue<double>
            // already fails, but be explicit).
            if (v.TryGetValue<bool>(out _))
                throw new ArgumentException($"{name} must be a number");
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.GetValueKind() == System.Text.Json.JsonValueKind.Number &&
                double.TryParse(v.ToJsonString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var nd))
                return nd;
            if (v.TryGetValue<string>(out var s) &&
                double.TryParse(s.Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed) &&
                double.IsFinite(parsed))
                return parsed;
        }
        throw new ArgumentException($"{name} must be a number");
    }

    public static int Int(JsonObject a, string key, int fallback) =>
        IntOr(a, key, fallback);

    public static int IntOr(JsonObject a, string key, int def)
    {
        if (!Has(a, key)) return def;
        return ParseInt(a[key], key);
    }

    internal static int ParseInt(JsonNode? node, string name)
    {
        var l = ParseLong(node, name);
        if (l is >= int.MinValue and <= int.MaxValue) return (int)l;
        throw new ArgumentException($"{name} is out of range");
    }

    /// <summary>Integer of any JSON backing type. A JsonValue created
    /// from a C# int does NOT answer TryGetValue&lt;long&gt;/&lt;double&gt;,
    /// so every numeric backing type is tried explicitly; window
    /// handles above Int32 range survive as long/IntPtr.</summary>
    internal static long ParseLong(JsonNode? node, string name)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out _))
                throw new ArgumentException($"{name} must be an integer");
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d))
            {
                if (double.IsFinite(d) && d == Math.Truncate(d) &&
                    d is >= long.MinValue and <= long.MaxValue)
                    return (long)d;
                throw new ArgumentException($"{name} must be an integer");
            }
            if (v.GetValueKind() == System.Text.Json.JsonValueKind.Number)
            {
                var text = v.ToJsonString();
                if (long.TryParse(text, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var nl))
                    return nl;
                if (double.TryParse(text, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var nd) &&
                    double.IsFinite(nd) && nd == Math.Truncate(nd) &&
                    nd is >= long.MinValue and <= long.MaxValue)
                    return (long)nd;
                throw new ArgumentException($"{name} must be an integer");
            }
            if (v.TryGetValue<string>(out var s))
            {
                // pydantic accepts "1.0" for int? No: it rejects fractional
                // strings; integral float strings are accepted by lax mode
                // only via float parsing in some versions. Keep strict.
                if (long.TryParse(s.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var sl))
                    return sl;
                throw new ArgumentException($"{name} must be an integer");
            }
        }
        throw new ArgumentException($"{name} must be an integer");
    }

    /// <summary>Window handle argument as IntPtr (nint).</summary>
    internal static IntPtr ParseIntPtr(JsonNode? node, string name) =>
        new(ParseLong(node, name));

    /// <summary>Exactly [x, y] ints, or the JSON string "[x,y]".</summary>
    public static (int X, int Y)? Loc(JsonObject a, string key = "loc")
    {
        if (!Has(a, key)) return null;
        var list = IntListValue(a[key], key);
        if (list == null || list.Count != 2)
            throw new ArgumentException(
                $"{key} must be [x, y] with exactly 2 integers");
        return (list[0], list[1]);
    }

    public static List<(int X, int Y)> Locs(JsonObject a, string key)
    {
        var list = new List<(int, int)>();
        if (!Has(a, key)) return list;
        var node = a[key];
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            try { node = JsonNode.Parse(s); }
            catch (JsonException)
            {
                throw new ArgumentException(
                    $"{key} must be a JSON array of [x, y] pairs");
            }
        }
        if (node is not JsonArray arr)
            throw new ArgumentException(
                $"{key} must be an array of [x, y] pairs");
        foreach (var item in arr)
        {
            var pair = IntListValue(item, key);
            if (pair == null || pair.Count != 2)
                throw new ArgumentException(
                    $"{key} entries must be [x, y] with exactly 2 integers");
            list.Add((pair[0], pair[1]));
        }
        return list;
    }

    /// <summary>Array of strings or a JSON-string array; missing/null -> null.</summary>
    public static List<string>? StrList(JsonObject a, string key)
    {
        if (!Has(a, key)) return null;
        var node = a[key];
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            try { node = JsonNode.Parse(s); }
            catch (JsonException)
            {
                throw new ArgumentException(
                    $"{key} must be a JSON array of strings");
            }
        }
        if (node is not JsonArray arr)
            throw new ArgumentException($"{key} must be an array of strings");
        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonValue iv && iv.TryGetValue<string>(out var text))
                list.Add(text);
            else
                throw new ArgumentException(
                    $"{key} must be an array of strings");
        }
        return list;
    }

    /// <summary>Ints (integral doubles / numeric strings ok) or JSON-string array.</summary>
    public static List<int>? IntList(JsonObject a, string key)
    {
        if (!Has(a, key)) return null;
        return IntListValue(a[key], key)
            ?? throw new ArgumentException(
                $"{key} must be a JSON array of integers");
    }

    internal static List<int>? IntListValue(JsonNode? node, string name)
    {
        if (node == null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            try { node = JsonNode.Parse(s); }
            catch (JsonException)
            {
                throw new ArgumentException(
                    $"{name} must be a JSON array of integers");
            }
        }
        if (node is not JsonArray arr) return null;
        var list = new List<int>();
        foreach (var item in arr) list.Add(ParseInt(item, name));
        return list;
    }
}
