using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace WindowsMcpCs.Files;

/// <summary>
/// Raw binary transfer on the same process/port as MCP, wire-compatible
/// with the Python /files endpoint and the existing VM client:
///   GET  /files?path=&lt;abs&gt;                    download one file
///   PUT  /files?path=&lt;abs&gt;&amp;overwrite=true   upload, x-sha256 header
///   POST /files/batch/upload?overwrite=true
///        body: manifest JSON line {"files":[{path,size,sha256}]}
///              then each file's raw bytes concatenated
///   POST /files/batch/download  body {"paths":[...]}
///        response: manifest JSON line, then raw bytes concatenated
/// Overwrite is refused unless allowed; writes are atomic (temp + move);
/// SHA-256 is verified on upload.
/// </summary>
public static class FilesEndpoint
{
    public static async Task Handle(HttpContext ctx)
    {
        try
        {
            switch ((ctx.Request.Method, ctx.Request.Path.Value))
            {
                case ("GET", "/files"): await Download(ctx); break;
                case ("PUT", "/files"): await Upload(ctx); break;
                case ("POST", "/files/batch/upload"): await BatchUpload(ctx); break;
                case ("POST", "/files/batch/download"): await BatchDownload(ctx); break;
                default:
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.WriteAsync("unknown /files route");
                    break;
            }
        }
        catch (Exception ex)
        {
            if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 500;
            await ctx.Response.WriteAsync(ex.Message);
        }
    }

    private static string Sha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static bool Overwrite(HttpContext ctx) =>
        ctx.Request.Query["overwrite"].ToString() is "true" or "1";

    private static async Task Download(HttpContext ctx)
    {
        var path = ctx.Request.Query["path"].ToString();
        if (!File.Exists(path))
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.WriteAsync($"not found: {path}");
            return;
        }
        var data = await File.ReadAllBytesAsync(path);
        ctx.Response.Headers["x-sha256"] = Sha256(data);
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength = data.Length;
        await ctx.Response.Body.WriteAsync(data);
    }

    private static async Task Upload(HttpContext ctx)
    {
        var path = ctx.Request.Query["path"].ToString();
        if (File.Exists(path) && !Overwrite(ctx))
        {
            ctx.Response.StatusCode = 409;
            await ctx.Response.WriteAsync($"exists and overwrite not allowed: {path}");
            return;
        }
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms);
        var data = ms.ToArray();
        var expected = ctx.Request.Headers["x-sha256"].ToString();
        if (expected.Length > 0 && !string.Equals(expected, Sha256(data),
                StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsync("sha256 mismatch");
            return;
        }
        WriteAtomic(path, data);
        await WriteJson(ctx, new JsonObject
        { ["path"] = path, ["size"] = data.Length, ["sha256"] = Sha256(data) });
    }

    private static async Task BatchUpload(HttpContext ctx)
    {
        var body = ctx.Request.Body;
        var line = await ReadLine(body)
                   ?? throw new ArgumentException("missing manifest line");
        var manifest = JsonNode.Parse(line) as JsonObject
                       ?? throw new ArgumentException("manifest must be a JSON object");
        var entries = manifest["files"] as JsonArray
                      ?? throw new ArgumentException("manifest needs files array");
        var summary = new JsonArray();
        foreach (var entry in entries)
        {
            var path = entry!["path"]!.GetValue<string>();
            var size = entry["size"]!.GetValue<long>();
            var sha = entry["sha256"]?.GetValue<string>() ?? "";
            var data = await ReadExact(body, (int)size)
                       ?? throw new EndOfStreamException($"truncated upload: {path}");
            if (sha.Length > 0 && !string.Equals(sha, Sha256(data),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"sha256 mismatch: {path}");
            if (File.Exists(path) && !Overwrite(ctx))
                throw new IOException($"exists and overwrite not allowed: {path}");
            WriteAtomic(path, data);
            summary.Add(new JsonObject
            { ["path"] = path, ["size"] = data.Length, ["sha256"] = Sha256(data) });
        }
        await WriteJson(ctx, new JsonObject { ["files"] = summary });
    }

    private static async Task BatchDownload(HttpContext ctx)
    {
        var request = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject
                      ?? throw new ArgumentException("body must be a JSON object");
        var paths = (request["paths"] as JsonArray
                     ?? throw new ArgumentException("body needs paths array"))
            .Select(p => p!.GetValue<string>()).ToList();
        var files = new List<(string Path, byte[] Data)>();
        foreach (var path in paths)
            files.Add((path, await File.ReadAllBytesAsync(path)));
        var manifest = new JsonObject
        {
            ["files"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject
            {
                ["path"] = f.Path, ["size"] = f.Data.Length,
                ["sha256"] = Sha256(f.Data),
            }).ToArray()),
        };
        ctx.Response.ContentType = "application/octet-stream";
        await ctx.Response.Body.WriteAsync(
            Encoding.UTF8.GetBytes(manifest.ToJsonString() + "\n"));
        foreach (var f in files)
            await ctx.Response.Body.WriteAsync(f.Data);
    }

    private static void WriteAtomic(string path, byte[] data)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (dir != null) Directory.CreateDirectory(dir);
        var tmp = full + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, full, overwrite: true);
    }

    private static async Task<string?> ReadLine(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one.AsMemory(0, 1));
            if (n == 0) return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
            if (one[0] == (byte)'\n') break;
            bytes.Add(one[0]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static async Task<byte[]?> ReadExact(Stream stream, int count)
    {
        var buf = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await stream.ReadAsync(buf.AsMemory(read, count - read));
            if (n == 0) return read == 0 ? null : throw new EndOfStreamException();
            read += n;
        }
        return buf;
    }

    private static async Task WriteJson(HttpContext ctx, JsonObject payload)
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(payload.ToJsonString());
    }
}
