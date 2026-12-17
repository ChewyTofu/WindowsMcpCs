using System.Text.Json.Nodes;

namespace WindowsMcpCs.Tools;

internal static class Args
{
    public static string? Str(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static string ReqStr(JsonObject a, string key) =>
        Str(a, key) ?? throw new ArgumentException($"missing required argument: {key}");

    public static bool Bool(JsonObject a, string key, bool fallback = false) =>
        a[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    public static double Num(JsonObject a, string key, double fallback) =>
        a[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;

    public static int Int(JsonObject a, string key, int fallback) =>
        (int)Num(a, key, fallback);

    public static (int X, int Y)? Loc(JsonObject a, string key = "loc")
    {
        if (a[key] is not JsonArray arr || arr.Count < 2) return null;
        return ((int)arr[0]!.GetValue<double>(), (int)arr[1]!.GetValue<double>());
    }

    public static List<(int X, int Y)> Locs(JsonObject a, string key)
    {
        var list = new List<(int, int)>();
        if (a[key] is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonArray pair && pair.Count >= 2)
                    list.Add(((int)pair[0]!.GetValue<double>(),
                              (int)pair[1]!.GetValue<double>()));
        return list;
    }

    public static List<string> StrList(JsonObject a, string key)
    {
        var list = new List<string>();
        if (a[key] is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) list.Add(s);
        return list;
    }
}
