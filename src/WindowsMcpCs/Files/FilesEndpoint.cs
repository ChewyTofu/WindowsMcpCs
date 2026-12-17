using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Files;

/// <summary>
/// Raw binary file transfer over HTTP, gated like the FileSystem tool
/// (py tools/files_endpoint.py). GET /files?path=... streams a file
/// out and PUT /files?path=... streams a request body into a file,
/// without base64. Several files move in one request through
/// POST /files/batch/download (JSON {"paths": [...]}) and
/// POST /files/batch/upload; both bundle bodies are a one-line JSON
/// manifest ({"files": [{"path", "size", "sha256"}, ...]}) followed by
/// the raw file bytes concatenated in manifest order. Authorization is
/// evaluated once per file: reads as FileSystem.read, writes as
/// FileSystem.write (including prompt, delay, and the prompt-open
/// gate). Authentication is the server's normal HTTP middleware, and
/// the restricted account's ACL is the path boundary.
/// </summary>
public sealed class FilesEndpoint(AuthorizationGate gate, bool enabled)
{
    private const int Chunk = 1024 * 1024;
    private const int MaxBatchFiles = 200;
    private const int MaxManifestBytes = 1024 * 1024;

    private static void Log(string message) =>
        ConsoleLog.Log("files", message);

    private static async Task Error(HttpContext ctx, int status,
        string code, string reason, string? path = null,
        JsonObject? extra = null)
    {
        Log($"FAIL {code} status={status} path={path} reason={reason}");
        var payload = new JsonObject
        {
            ["code"] = code,
            ["reason"] = reason,
        };
        if (extra != null)
            foreach (var (key, value) in extra)
                payload[key] = value?.DeepClone();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(
            payload.ToJsonString(ToolResult.CompactJson));
    }

    private sealed class Progress(string direction, string path,
        long? total, string prefix = "")
    {
        private long _done;
        private long _nextPercent = 10;
        private long _nextBytes = 10 * 1024 * 1024;

        public void Add(long count)
        {
            _done += count;
            if (total is > 0)
            {
                var percent = Math.Min(100, _done * 100 / total.Value);
                if (percent >= _nextPercent)
                {
                    Log($"{prefix}{direction} {percent}% " +
                        $"({ConsoleLog.HumanBytes(_done)}/{ConsoleLog.HumanBytes(total)}) {path}");
                    _nextPercent = (percent / 10 + 1) * 10;
                }
            }
            else if (_done >= _nextBytes)
            {
                Log($"{prefix}{direction} {ConsoleLog.HumanBytes(_done)} so far {path}");
                _nextBytes += 10 * 1024 * 1024;
            }
        }
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream))
            .ToLowerInvariant();
    }

    private static string BatchId() =>
        Guid.NewGuid().ToString("N")[..4];

    private static bool Overwrite(HttpContext ctx) =>
        ctx.Request.Query["overwrite"].ToString().ToLowerInvariant()
            is "1" or "true" or "yes";

    /// <summary>Authorize one file; on denial write the 403 response
    /// (structured denial JSON) and return false.</summary>
    private async Task<bool> Check(HttpContext ctx, bool write,
        string path, bool overwrite)
    {
        var decision = await gate.AuthorizeFileAsync(write, path,
            overwrite, ctx.RequestAborted);
        if (decision.Allowed) return true;
        var payloadText = decision.ErrorResult?.PlainText() ?? "";
        JsonObject payload;
        try
        {
            payload = JsonNode.Parse(payloadText) as JsonObject
                      ?? new JsonObject();
        }
        catch
        {
            payload = new JsonObject
            {
                ["code"] = "AUTHORIZATION_DENIED",
                ["reason"] = payloadText,
            };
        }
        Log($"denied {payload["code"]?.GetValue<string>() ?? "AUTHORIZATION_DENIED"} {path} reason={payload["reason"]?.GetValue<string>() ?? ""}");
        ctx.Response.StatusCode = 403;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(
            payload.ToJsonString(ToolResult.CompactJson));
        return false;
    }

    private async Task<bool> AuthorizeAll(HttpContext ctx, bool write,
        List<string> paths, bool overwrite)
    {
        foreach (var path in paths)
            if (!await Check(ctx, write, path, overwrite))
                return false;
        return true;
    }

    public async Task Handle(HttpContext ctx)
    {
        try
        {
            switch ((ctx.Request.Method, ctx.Request.Path.Value))
            {
                case ("GET", "/files"):
                case ("PUT", "/files"):
                    await Single(ctx);
                    break;
                case ("POST", "/files/batch/download"):
                    await BatchDownload(ctx);
                    break;
                case ("POST", "/files/batch/upload"):
                    await BatchUpload(ctx);
                    break;
                default:
                    ctx.Response.StatusCode = 405;
                    await ctx.Response.WriteAsync("Method Not Allowed");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Client went away mid-transfer.
        }
        catch (Exception ex)
        {
            if (!ctx.Response.HasStarted)
                await Error(ctx, 500, "WRITE_FAILED", ex.Message);
        }
    }

    private async Task StreamFile(HttpContext ctx, string path, long size,
        string digest, string prefix = "")
    {
        var progress = new Progress("download", path, size, prefix);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open,
                FileAccess.Read, FileShare.Read, Chunk,
                useAsync: true);
            var buffer = new byte[Chunk];
            int read;
            while ((read = await stream.ReadAsync(buffer,
                       ctx.RequestAborted)) > 0)
            {
                progress.Add(read);
                await ctx.Response.Body.WriteAsync(
                    buffer.AsMemory(0, read), ctx.RequestAborted);
            }
            Log($"{prefix}download done {ConsoleLog.HumanBytes(size)} sha256={digest[..12]}… {path}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"{prefix}download FAIL READ_FAILED {path} reason={ex.Message}");
            throw;
        }
    }

    private async Task BatchDownload(HttpContext ctx)
    {
        if (!enabled)
        {
            await Error(ctx, 403, "FILESYSTEM_DISABLED",
                "the FileSystem tool is excluded");
            return;
        }
        JsonNode? payload;
        try
        {
            payload = await JsonNode.ParseAsync(ctx.Request.Body,
                cancellationToken: ctx.RequestAborted);
        }
        catch
        {
            await Error(ctx, 400, "INVALID_JSON",
                "request body must be JSON");
            return;
        }
        var rawPaths = (payload as JsonObject)?["paths"] as JsonArray;
        if (rawPaths == null || rawPaths.Count == 0 ||
            rawPaths.Count > MaxBatchFiles ||
            rawPaths.Any(p => p is not JsonValue v ||
                              !v.TryGetValue<string>(out var s) ||
                              s.Length == 0))
        {
            await Error(ctx, 400, "PATHS_REQUIRED",
                $"'paths' must be a list of 1-{MaxBatchFiles} file paths");
            return;
        }
        var paths = rawPaths
            .Select(p => NormalizePath(p!.GetValue<string>())).ToList();
        if (!await AuthorizeAll(ctx, write: false, paths, overwrite: false))
            return;
        var entries = new List<(string Path, long Size, string Sha256)>();
        foreach (var path in paths)
        {
            try
            {
                if (!File.Exists(path))
                {
                    await Error(ctx, 404, "NOT_FOUND",
                        $"not a file: {path}", path);
                    return;
                }
                entries.Add((path, new FileInfo(path).Length,
                    Sha256File(path)));
            }
            catch (UnauthorizedAccessException)
            {
                await Error(ctx, 403, "PERMISSION_DENIED",
                    $"cannot read: {path}", path);
                return;
            }
            catch (IOException ex)
            {
                await Error(ctx, 500, "READ_FAILED", ex.Message, path);
                return;
            }
        }
        var batch = BatchId();
        var total = entries.Sum(e => e.Size);
        Log($"batch #{batch} download start files={entries.Count} total={ConsoleLog.HumanBytes(total)}");
        var manifest = Encoding.UTF8.GetBytes(ToolResult.PyJson(new JsonObject
        {
            ["files"] = new JsonArray(entries.Select(e => (JsonNode)
                new JsonObject
                {
                    ["path"] = e.Path,
                    ["size"] = e.Size,
                    ["sha256"] = e.Sha256,
                }).ToArray()),
        }) + "\n");
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength = manifest.Length + total;
        ctx.Response.Headers["X-Files-Batch"] = batch;
        await ctx.Response.Body.WriteAsync(manifest, ctx.RequestAborted);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var prefix = $"batch #{batch} {i + 1}/{entries.Count} ";
            Log($"{prefix}download start {ConsoleLog.HumanBytes(entry.Size)} sha256={entry.Sha256[..12]}… {entry.Path}");
            await StreamFile(ctx, entry.Path, entry.Size, entry.Sha256,
                prefix);
        }
        Log($"batch #{batch} download done files={entries.Count} total={ConsoleLog.HumanBytes(total)}");
    }

    private sealed class BodyReader(Stream stream)
    {
        private readonly List<byte> _buffer = [];
        private bool _exhausted;

        private async Task<bool> Fill(CancellationToken ct)
        {
            if (_exhausted) return false;
            var chunk = new byte[Chunk];
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                _exhausted = true;
                return false;
            }
            _buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            return true;
        }

        public async Task<byte[]?> ReadLine(int limit, CancellationToken ct)
        {
            while (true)
            {
                var index = _buffer.IndexOf((byte)'\n');
                if (index >= 0)
                {
                    var line = _buffer.Take(index).ToArray();
                    _buffer.RemoveRange(0, index + 1);
                    return line;
                }
                if (_buffer.Count > limit) return null;
                if (!await Fill(ct)) return null;
            }
        }

        /// <summary>Copy exactly count bytes to sink; returns bytes copied.</summary>
        public async Task<long> CopyExactly(long count, Stream sink,
            IncrementalHash hash, Progress progress, CancellationToken ct)
        {
            long remaining = count;
            long copied = 0;
            while (remaining > 0)
            {
                if (_buffer.Count == 0)
                {
                    if (!await Fill(ct)) return copied;
                    continue;
                }
                var take = (int)Math.Min(remaining, _buffer.Count);
                var chunk = _buffer.Take(take).ToArray();
                _buffer.RemoveRange(0, take);
                await sink.WriteAsync(chunk, ct);
                hash.AppendData(chunk);
                progress.Add(take);
                remaining -= take;
                copied += take;
            }
            return copied;
        }

        public async Task<bool> HasTrailing(CancellationToken ct)
        {
            if (_buffer.Count > 0) return true;
            return await Fill(ct) && _buffer.Count > 0;
        }
    }

    private async Task BatchUpload(HttpContext ctx)
    {
        if (!enabled)
        {
            await Error(ctx, 403, "FILESYSTEM_DISABLED",
                "the FileSystem tool is excluded");
            return;
        }
        var overwrite = Overwrite(ctx);
        var reader = new BodyReader(ctx.Request.Body);
        var line = await reader.ReadLine(MaxManifestBytes,
            ctx.RequestAborted);
        if (line == null)
        {
            await Error(ctx, 400, "MANIFEST_REQUIRED",
                "first line must be a JSON manifest");
            return;
        }
        var entries = new List<(string Path, long Size, string Sha256)>();
        try
        {
            var manifest = JsonNode.Parse(Encoding.UTF8.GetString(line))
                           as JsonObject
                           ?? throw new ArgumentException(
                               "manifest must be an object");
            var rawFiles = manifest["files"] as JsonArray
                           ?? throw new ArgumentException(
                               "manifest needs a files array");
            foreach (var item in rawFiles)
            {
                var obj = item as JsonObject
                          ?? throw new ArgumentException(
                              "manifest entries must be objects");
                var path = obj["path"] is JsonValue pv &&
                           pv.TryGetValue<string>(out var pathText)
                    ? NormalizePath(pathText)
                    : throw new ArgumentException(
                        "manifest entry path must be a string");
                var size = obj["size"] switch
                {
                    JsonValue sv when sv.TryGetValue<long>(out var l) => l,
                    JsonValue sv when sv.TryGetValue<string>(out var st) &&
                                      long.TryParse(st, out var parsed) =>
                        parsed,
                    _ => throw new ArgumentException(
                        "manifest entry size must be an integer"),
                };
                var sha = obj["sha256"] is JsonValue hv &&
                          hv.TryGetValue<string>(out var shaText)
                    ? shaText.Trim().ToLowerInvariant()
                    : throw new ArgumentException(
                        "manifest entry sha256 is required");
                if (sha.Length == 0)
                    throw new ArgumentException(
                        "manifest entry sha256 is required");
                entries.Add((path, size, sha));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            await Error(ctx, 400, "INVALID_MANIFEST",
                $"invalid manifest: {ex.Message}");
            return;
        }
        if (entries.Count == 0 || entries.Count > MaxBatchFiles)
        {
            await Error(ctx, 400, "INVALID_MANIFEST",
                $"manifest must list 1-{MaxBatchFiles} files");
            return;
        }
        if (entries.Any(e => e.Size < 0))
        {
            await Error(ctx, 400, "INVALID_MANIFEST",
                "file sizes must not be negative");
            return;
        }
        if (entries.Select(e => e.Path).Distinct(
                StringComparer.Ordinal).Count() != entries.Count)
        {
            await Error(ctx, 400, "INVALID_MANIFEST",
                "manifest paths must be unique");
            return;
        }
        if (!await AuthorizeAll(ctx, write: true,
                entries.Select(e => e.Path).ToList(), overwrite))
            return;
        foreach (var entry in entries)
        {
            var parent = Path.GetDirectoryName(entry.Path) ?? "";
            if (!Directory.Exists(parent))
            {
                await Error(ctx, 400, "PARENT_NOT_FOUND",
                    $"parent does not exist: {parent}", entry.Path);
                return;
            }
            if (Directory.Exists(entry.Path))
            {
                await Error(ctx, 400, "IS_DIRECTORY",
                    $"path is a directory: {entry.Path}", entry.Path);
                return;
            }
            if (File.Exists(entry.Path) && !overwrite)
            {
                await Error(ctx, 409, "ALREADY_EXISTS",
                    "file exists; pass overwrite=true to replace it",
                    entry.Path);
                return;
            }
        }
        var batch = BatchId();
        var total = entries.Sum(e => e.Size);
        Log($"batch #{batch} upload start files={entries.Count} total={ConsoleLog.HumanBytes(total)}");
        var temps = new List<((string Path, long Size, string Sha256) Entry,
            string TempPath, string Actual)>();
        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var prefix = $"batch #{batch} {i + 1}/{entries.Count} ";
                var progress = new Progress("upload", entry.Path,
                    entry.Size, prefix);
                Log($"{prefix}upload start {ConsoleLog.HumanBytes(entry.Size)} {entry.Path}");
                var tempPath = TempPathFor(entry.Path);
                long size;
                string actual;
                using (var hash = IncrementalHash.CreateHash(
                           HashAlgorithmName.SHA256))
                await using (var sink = new FileStream(tempPath,
                                 FileMode.CreateNew, FileAccess.Write,
                                 FileShare.None, Chunk, useAsync: true))
                {
                    temps.Add((entry, tempPath, ""));
                    size = await reader.CopyExactly(entry.Size, sink, hash,
                        progress, ctx.RequestAborted);
                    await sink.FlushAsync(ctx.RequestAborted);
                    sink.Flush(flushToDisk: true);
                    actual = Convert.ToHexString(hash.GetHashAndReset())
                        .ToLowerInvariant();
                }
                temps[^1] = (entry, tempPath, actual);
                if (size != entry.Size)
                {
                    await Error(ctx, 400, "SIZE_MISMATCH",
                        $"expected {entry.Size} bytes, received {size}",
                        entry.Path);
                    return;
                }
                if (actual != entry.Sha256)
                {
                    await Error(ctx, 400, "SHA256_MISMATCH",
                        "uploaded bytes do not match the manifest sha256",
                        entry.Path,
                        new JsonObject
                        {
                            ["expected"] = entry.Sha256,
                            ["actual"] = actual,
                        });
                    return;
                }
                Log($"{prefix}upload done {ConsoleLog.HumanBytes(size)} sha256={actual[..12]}… {entry.Path}");
            }
            if (await reader.HasTrailing(ctx.RequestAborted))
            {
                await Error(ctx, 400, "TRAILING_DATA",
                    "extra bytes after the last file");
                return;
            }
            // Every file is staged and verified; only now replace
            // destinations (all-or-nothing staging).
            foreach (var (entry, tempPath, _) in temps)
            {
                if (overwrite)
                {
                    File.Move(tempPath, entry.Path, overwrite: true);
                }
                else if (!TryHardLink(tempPath, entry.Path))
                {
                    await Error(ctx, 409, "ALREADY_EXISTS",
                        "file exists; pass overwrite=true to replace it",
                        entry.Path);
                    return;
                }
                else
                {
                    File.Delete(tempPath);
                }
            }
            temps = [];
        }
        catch (UnauthorizedAccessException)
        {
            await Error(ctx, 403, "PERMISSION_DENIED",
                "cannot write a destination file");
            return;
        }
        catch (IOException ex)
        {
            await Error(ctx, 500, "WRITE_FAILED", ex.Message);
            return;
        }
        finally
        {
            foreach (var (_, tempPath, _) in temps)
            {
                try { File.Delete(tempPath); } catch { /* staged temp */ }
            }
        }
        Log($"batch #{batch} upload done files={entries.Count} total={ConsoleLog.HumanBytes(total)}");
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(new JsonObject
        {
            ["files"] = new JsonArray(entries.Select((e, i) => (JsonNode)
                new JsonObject
                {
                    ["path"] = e.Path,
                    ["size"] = e.Size,
                    ["sha256"] = e.Sha256,
                }).ToArray()),
        }.ToJsonString(ToolResult.CompactJson));
    }

    private async Task Single(HttpContext ctx)
    {
        if (!enabled)
        {
            await Error(ctx, 403, "FILESYSTEM_DISABLED",
                "the FileSystem tool is excluded");
            return;
        }
        var rawPath = ctx.Request.Query["path"].ToString();
        if (string.IsNullOrEmpty(rawPath))
        {
            await Error(ctx, 400, "PATH_REQUIRED",
                "query parameter 'path' is required");
            return;
        }
        var path = NormalizePath(rawPath);

        if (ctx.Request.Method == "GET")
        {
            if (!await Check(ctx, write: false, path, overwrite: false))
                return;
            long fileSize;
            string digest;
            try
            {
                if (!File.Exists(path))
                {
                    await Error(ctx, 404, "NOT_FOUND",
                        $"not a file: {path}", path);
                    return;
                }
                fileSize = new FileInfo(path).Length;
                digest = Sha256File(path);
            }
            catch (UnauthorizedAccessException)
            {
                await Error(ctx, 403, "PERMISSION_DENIED",
                    $"cannot read: {path}", path);
                return;
            }
            catch (IOException ex)
            {
                await Error(ctx, 500, "READ_FAILED", ex.Message, path);
                return;
            }
            Log($"download start {ConsoleLog.HumanBytes(fileSize)} sha256={digest[..12]}… {path}");
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength = fileSize;
            ctx.Response.Headers["X-Sha256"] = digest;
            ctx.Response.Headers["Content-Disposition"] =
                $"attachment; filename=\"{Path.GetFileName(path)}\"";
            await StreamFile(ctx, path, fileSize, digest);
            return;
        }

        // PUT
        var overwrite = Overwrite(ctx);
        if (!await Check(ctx, write: true, path, overwrite)) return;
        var parent = Path.GetDirectoryName(path) ?? "";
        if (!Directory.Exists(parent))
        {
            await Error(ctx, 400, "PARENT_NOT_FOUND",
                $"parent does not exist: {parent}", path);
            return;
        }
        if (Directory.Exists(path))
        {
            await Error(ctx, 400, "IS_DIRECTORY",
                $"path is a directory: {path}", path);
            return;
        }
        if (File.Exists(path) && !overwrite)
        {
            await Error(ctx, 409, "ALREADY_EXISTS",
                "file exists; pass overwrite=true to replace it", path);
            return;
        }
        var expectedHeader = ctx.Request.Headers["x-sha256"].ToString()
            .Trim().ToLowerInvariant();
        var expected = expectedHeader.Length > 0 ? expectedHeader : null;
        var total = ctx.Request.ContentLength;
        var progress = new Progress("upload", path, total);
        Log($"upload start {ConsoleLog.HumanBytes(total)} {path}");
        string? tempPath = null;
        long size = 0;
        string actual;
        try
        {
            tempPath = TempPathFor(path);
            using var hash = IncrementalHash.CreateHash(
                HashAlgorithmName.SHA256);
            await using (var sink = new FileStream(tempPath,
                             FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, Chunk, useAsync: true))
            {
                var buffer = new byte[Chunk];
                int read;
                while ((read = await ctx.Request.Body.ReadAsync(buffer,
                           ctx.RequestAborted)) > 0)
                {
                    await sink.WriteAsync(buffer.AsMemory(0, read),
                        ctx.RequestAborted);
                    hash.AppendData(buffer, 0, read);
                    size += read;
                    progress.Add(read);
                }
                await sink.FlushAsync(ctx.RequestAborted);
                sink.Flush(flushToDisk: true);
            }
            actual = Convert.ToHexString(hash.GetHashAndReset())
                .ToLowerInvariant();
            if (expected != null && expected != actual)
            {
                await Error(ctx, 400, "SHA256_MISMATCH",
                    "uploaded bytes do not match the x-sha256 header",
                    path,
                    new JsonObject
                    {
                        ["expected"] = expected,
                        ["actual"] = actual,
                    });
                return;
            }
            if (overwrite)
            {
                File.Move(tempPath, path, overwrite: true);
            }
            else if (!TryHardLink(tempPath, path))
            {
                await Error(ctx, 409, "ALREADY_EXISTS",
                    "file exists; pass overwrite=true to replace it", path);
                return;
            }
            else
            {
                File.Delete(tempPath);
            }
            tempPath = null;
        }
        catch (UnauthorizedAccessException)
        {
            await Error(ctx, 403, "PERMISSION_DENIED",
                $"cannot write: {path}", path);
            return;
        }
        catch (IOException ex)
        {
            await Error(ctx, 500, "WRITE_FAILED", ex.Message, path);
            return;
        }
        finally
        {
            if (tempPath != null)
            {
                try { File.Delete(tempPath); } catch { /* staged temp */ }
            }
        }
        Log($"upload done {ConsoleLog.HumanBytes(size)} sha256={actual[..12]}… {path}");
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(new JsonObject
        {
            ["path"] = path,
            ["size"] = size,
            ["sha256"] = actual,
        }.ToJsonString(ToolResult.CompactJson));
    }

    /// <summary>Normalize like pathlib Path: separators unified, no
    /// trailing slash (except root). Relative paths stay relative.</summary>
    internal static string NormalizePath(string path)
    {
        var normalized = path.Replace('/', Path.DirectorySeparatorChar);
        if (normalized.Length > 1)
            normalized = normalized.TrimEnd(Path.DirectorySeparatorChar);
        return normalized;
    }

    private static string TempPathFor(string path)
    {
        var parent = Path.GetDirectoryName(path) ?? ".";
        var name = Path.GetFileName(path);
        return Path.Combine(parent,
            $".{name}.{Guid.NewGuid():N}.tmp");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode,
        SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFileName,
        string existingFileName, IntPtr securityAttributes);

    /// <summary>Hard-link then unlink: atomic and refuses to replace a
    /// file that appeared after the existence check (py os.link).</summary>
    private static bool TryHardLink(string tempPath, string path)
    {
        if (OperatingSystem.IsWindows())
            return CreateHardLinkW(path, tempPath, IntPtr.Zero);
        // Non-Windows fallback (tests): exclusive move.
        try
        {
            File.Move(tempPath, path, overwrite: false);
            // Caller deletes tempPath; it no longer exists there.
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
