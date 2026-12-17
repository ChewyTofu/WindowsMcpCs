using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WindowsMcpCs.Mcp;

/// <summary>One MCP content block: text, image, or audio.</summary>
public sealed record ContentBlock(string Type, string? Text = null,
    string? Data = null, string? MimeType = null)
{
    public static ContentBlock OfText(string text) => new("text", Text: text);
    public static ContentBlock OfImage(byte[] png) =>
        new("image", Data: Convert.ToBase64String(png), MimeType: "image/png");
    public static ContentBlock OfImage(byte[] data, string mimeType) =>
        new("image", Data: Convert.ToBase64String(data), MimeType: mimeType);
    public static ContentBlock OfAudio(byte[] data, string mimeType) =>
        new("audio", Data: Convert.ToBase64String(data), MimeType: mimeType);

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["type"] = Type };
        if (Text != null) o["text"] = Text;
        if (Data != null) o["data"] = Data;
        if (MimeType != null) o["mimeType"] = MimeType;
        return o;
    }
}

public sealed class ToolResult
{
    public List<ContentBlock> Content { get; } = [];
    public bool IsError { get; set; }

    /// <summary>structuredContent payload, when the tool returned a dict.</summary>
    public JsonNode? Structured { get; set; }

    /// <summary>Machine-readable error code when the text is a JSON error.</summary>
    public string? ErrorCode { get; set; }

    public static ToolResult Text(string text) =>
        new() { Content = { ContentBlock.OfText(text) } };

    public static ToolResult Error(string text) =>
        new() { IsError = true, Content = { ContentBlock.OfText(text) } };

    internal static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Serialize like py json.dumps(ensure_ascii=False) with default
    /// separators (", " and ": "), which is what the Python gate,
    /// Batch expectation check, and /files manifest produce.
    /// </summary>
    internal static string PyJson(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null";
            case JsonObject obj:
                return "{" + string.Join(", ", obj.Select(kv =>
                    $"{JsonSerializer.Serialize(kv.Key, CompactJson)}: {PyJson(kv.Value)}")) + "}";
            case JsonArray arr:
                return "[" + string.Join(", ", arr.Select(PyJson)) + "]";
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonSerializer.Serialize(text, CompactJson);
            case JsonValue value when value.TryGetValue<bool>(out var flag):
                return flag ? "true" : "false";
            default:
                return node.ToJsonString(CompactJson);
        }
    }

    /// <summary>
    /// A dict return in the Python server: FastMCP sends structuredContent
    /// plus a text block holding the same JSON (indent=2 style).
    /// </summary>
    public static ToolResult StructuredResult(JsonNode structured,
        string? text = null) => new()
    {
        Structured = structured,
        Content =
        {
            ContentBlock.OfText(
                text ?? structured.ToJsonString(IndentedJson)),
        },
    };

    /// <summary>
    /// Structured error: text is compact JSON {"code":...,"message":...}
    /// (py ToolError(json.dumps({...})) shape, ensure_ascii=False).
    /// </summary>
    public static ToolResult ErrorCodeResult(string code, string message,
        JsonObject? extra = null)
    {
        var payload = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };
        if (extra != null)
            foreach (var (key, value) in extra)
                payload[key] = value?.DeepClone();
        return new ToolResult
        {
            IsError = true,
            ErrorCode = code,
            Content = { ContentBlock.OfText(PyJson(payload)) },
        };
    }

    public string PlainText() =>
        string.Join("\n", Content.Where(c => c.Type == "text").Select(c => c.Text));

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["content"] = new JsonArray(
                Content.Select(c => (JsonNode)c.ToJson()).ToArray()),
            ["isError"] = IsError,
        };
        if (Structured != null)
            o["structuredContent"] = Structured.DeepClone();
        return o;
    }
}
