using System.Text.Json.Nodes;

namespace WindowsMcpCs.Mcp;

/// <summary>One MCP content block: text or image.</summary>
public sealed record ContentBlock(string Type, string? Text = null,
    string? Data = null, string? MimeType = null)
{
    public static ContentBlock OfText(string text) => new("text", Text: text);
    public static ContentBlock OfImage(byte[] png) =>
        new("image", Data: Convert.ToBase64String(png), MimeType: "image/png");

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
    public bool IsError { get; private set; }

    public static ToolResult Text(string text) =>
        new() { Content = { ContentBlock.OfText(text) } };

    public static ToolResult Error(string text) =>
        new() { IsError = true, Content = { ContentBlock.OfText(text) } };

    public string PlainText() =>
        string.Join("\n", Content.Where(c => c.Type == "text").Select(c => c.Text));

    public JsonObject ToJson() => new()
    {
        ["content"] = new JsonArray(Content.Select(c => (JsonNode)c.ToJson()).ToArray()),
        ["isError"] = IsError,
    };
}
