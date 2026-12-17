using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Port of filesystem/service.py + views.py and the path resolution in
/// tools/filesystem.py. Error strings are returned as normal results,
/// exactly as the original returns them.
/// </summary>
internal static class FileSystemService
{
    public const int MaxReadSize = 10 * 1024 * 1024;
    public const int MaxResults = 500;

    // ---------- path resolution (tools/filesystem.py _resolve_path) ----------

    public static string ResolvePathArg(string path, string defaultDir)
    {
        if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);
            path = path == "~" ? home : Path.Combine(home, path[2..]);
        }
        if (!IsAbsolute(path))
        {
            // Drive-relative "C:foo" joins under the default dir, as
            // ntpath.join does.
            if (path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]))
                path = path[2..].TrimStart('\\', '/');
            path = Path.Combine(defaultDir, path);
        }
        return path;
    }

    private static bool IsAbsolute(string path) =>
        path.StartsWith("\\\\") ||
        (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' &&
         (path[2] == '\\' || path[2] == '/')) ||
        path.StartsWith("\\") || path.StartsWith("/");

    internal static string Absolute(string path) =>
        path.Length == 0
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(path);

    /// <summary>Path.resolve(): absolute, links in every component followed.</summary>
    internal static string ResolveFully(string path)
    {
        var full = Absolute(path);
        for (var i = 0; i < 40; i++)
        {
            var root = Path.GetPathRoot(full) ?? "";
            var segments = full[root.Length..]
                .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            var changed = false;
            for (var s = 0; s < segments.Length; s++)
            {
                current = Path.Combine(current, segments[s]);
                var target = RawLinkTarget(current);
                if (target == null) continue;
                var targetAbs = IsAbsolute(target)
                    ? target
                    : Path.Combine(Path.GetDirectoryName(current) ?? root, target);
                var rest = segments[(s + 1)..];
                full = Absolute(rest.Length == 0
                    ? targetAbs
                    : Path.Combine(new[] { targetAbs }.Concat(rest).ToArray()));
                changed = true;
                break;
            }
            if (!changed) return full;
        }
        return full;
    }

    /// <summary>Normalize while keeping a trailing link unresolved.</summary>
    internal static string NormalizePreserveLink(string path)
    {
        var target = Absolute(path);
        if (IsLink(target))
        {
            var parent = Path.GetDirectoryName(target);
            return parent == null
                ? target
                : Path.Combine(ResolveFully(parent), Path.GetFileName(target));
        }
        return ResolveFully(target);
    }

    internal static bool IsLink(string path) =>
        ReparseTag(path) is 0xA000000C or 0xA0000003 ||
        RawLinkTarget(path) != null;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint access,
        uint share, IntPtr security, uint disposition, uint flags,
        IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(IntPtr handle,
        int infoClass, out FileAttributeTagInfo info, uint size);

    /// <summary>Reparse tag: 0xA000000C symlink, 0xA0000003 junction.</summary>
    private static uint ReparseTag(string path)
    {
        var handle = CreateFileW(path, 0, 0x7, IntPtr.Zero, 3,
            0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */ |
            0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, IntPtr.Zero);
        if (handle == new IntPtr(-1)) return 0;
        try
        {
            return GetFileInformationByHandleEx(handle, 9,
                out var info, (uint)Marshal.SizeOf<FileAttributeTagInfo>())
                ? info.ReparseTag
                : 0;
        }
        finally
        {
            WinNative.CloseHandle(handle);
        }
    }

    internal static string? RawLinkTarget(string path)
    {
        try
        {
            var target = new FileInfo(path).LinkTarget ??
                         new DirectoryInfo(path).LinkTarget;
            return target == null ? null : StripNtPrefix(target);
        }
        catch
        {
            return null;
        }
    }

    internal static string StripNtPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\")) return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\")) return path[4..];
        if (path.StartsWith(@"\??\")) return path[4..];
        return path;
    }

    private static bool ExistsFollow(string path) =>
        File.Exists(path) || Directory.Exists(path);

    private static bool Lexists(string path) => ExistsFollow(path) || IsLink(path);

    private static void RemoveLink(string path)
    {
        // Deleting the link itself never touches the target. Junctions go
        // through RemoveDirectory, symlinks through DeleteFile.
        if (IsJunction(path))
        {
            Directory.Delete(path, recursive: false);
            return;
        }
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Directory.Delete(path, recursive: false);
        }
    }

    private static bool PathEq(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsAncestorOf(string ancestor, string path)
    {
        var a = ancestor.TrimEnd('\\');
        var p = path.TrimEnd('\\');
        return p.Length > a.Length &&
               p.StartsWith(a, StringComparison.OrdinalIgnoreCase) &&
               (a.EndsWith(':') || p[a.Length] == '\\');
    }

    private static string PermissionDenied(string? path = null)
    {
        var msg = path == null
            ? "Error: Permission denied."
            : $"Error: Permission denied: {path}";
        if (!WinNative.IsElevated())
            msg += "\n\nHINT: This operation may require an elevated " +
                   "(Administrator) terminal.";
        return msg;
    }

    // ---------- read ----------

    public static string ReadFile(string path, int? offset, int? limit,
        string encoding)
    {
        var filePath = ResolveFully(path);
        if (!ExistsFollow(filePath) && !IsLink(filePath))
            return $"Error: File not found: {filePath}";
        if (!File.Exists(filePath))
            return $"Error: Path is not a file: {filePath}";
        if (limit is < 1) return "Error: limit must be at least 1.";
        if (offset is < 1) return "Error: offset must be at least 1.";
        var size = new FileInfo(filePath).Length;
        if (offset == null && limit == null && size > MaxReadSize)
            return $"Error: File too large ({PyText.Grouped(size)} bytes). " +
                   $"Maximum is {PyText.Grouped(MaxReadSize)} bytes. Use " +
                   "offset/limit parameters or the PowerShell tool for large files.";
        try
        {
            var codec = PyCodec.Lookup(encoding);
            codec = BomEncoding(filePath, codec);
            if (offset != null || limit != null)
                return ReadRange(filePath, codec, offset, limit);
            var bytes = File.ReadAllBytes(filePath);
            var content = codec.Decode(bytes);
            content = content.Replace("\r\n", "\n").Replace("\r", "\n");
            return $"File: {filePath}\n{content}";
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied(filePath);
        }
        catch (Exception e)
        {
            return $"Error reading file: {e.Message}";
        }
    }

    private static PyCodec BomEncoding(string filePath, PyCodec codec)
    {
        if (codec.LookupName != "utf-8") return codec;
        var head = ReadHead(filePath, 3);
        if (head.StartsWith(PyCodec.Utf8Bom)) return PyCodec.Lookup("utf-8-sig");
        if (head.StartsWith(PyCodec.Utf16LeBom) ||
            head.StartsWith(PyCodec.Utf16BeBom))
            return PyCodec.Lookup("utf-16");
        return codec;
    }

    private static byte[] ReadHead(string path, int count)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[count];
            var read = fs.Read(buf, 0, count);
            return buf[..read];
        }
        catch
        {
            return [];
        }
    }

    private static string ReadRange(string filePath, PyCodec codec,
        int? offset, int? limit)
    {
        var start = (offset ?? 1) - 1;
        var end = limit == null ? long.MaxValue : (long)start + limit.Value;
        var selected = new StringBuilder();
        long selectedSize = 0;
        long total = 0;
        var inLine = false;
        var skipNextLf = false;

        bool LineSelected() => start < total && total <= end;
        string? AppendSelected(char c)
        {
            if (!LineSelected()) return null;
            selectedSize++;
            if (selectedSize > MaxReadSize)
                return $"Error: The requested lines add up to more than " +
                       $"{PyText.Grouped(MaxReadSize)} characters. Use a " +
                       "smaller limit or the PowerShell tool.";
            selected.Append(c);
            return null;
        }

        using var stream = File.OpenRead(filePath);
        foreach (var text in codec.DecodeStream(stream))
        {
            foreach (var c in text)
            {
                if (c == '\r')
                {
                    if (!inLine) { total++; inLine = true; }
                    if (AppendSelected('\n') is { } err) return err;
                    inLine = false;
                    skipNextLf = true;
                }
                else if (c == '\n')
                {
                    if (skipNextLf) { skipNextLf = false; continue; }
                    if (!inLine) { total++; inLine = true; }
                    if (AppendSelected('\n') is { } err) return err;
                    inLine = false;
                }
                else
                {
                    skipNextLf = false;
                    if (!inLine) { total++; inLine = true; }
                    if (AppendSelected(c) is { } err) return err;
                }
            }
        }
        var lastShown = Math.Min(end, total);
        return $"File: {filePath}\nLines {start + 1}-{lastShown} of {total}:\n{selected}";
    }

    // ---------- write ----------

    public static string WriteFile(string path, string content, bool append,
        string encoding)
    {
        var filePath = ResolveFully(path);
        try
        {
            var parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            var codec = PyCodec.Lookup(encoding);
            if (append) codec = AppendEncoding(filePath, codec);
            // Text mode turns '\n' into '\r\n'; normalize CRLF first so it
            // is not saved as '\r\r\n'. A lone '\r' stays as-is.
            var text = content.Replace("\r\n", "\n").Replace("\n", "\r\n");
            var bytes = codec.Encode(text);
            using (var fs = new FileStream(filePath,
                       append ? FileMode.Append : FileMode.Create,
                       FileAccess.Write, FileShare.None))
            {
                if (codec.Preamble.Length > 0)
                    fs.Write(codec.Preamble, 0, codec.Preamble.Length);
                fs.Write(bytes, 0, bytes.Length);
            }
            var action = append ? "Appended to" : "Written to";
            var size = new FileInfo(filePath).Length;
            return $"{action} {filePath} ({PyText.Grouped(size)} bytes)";
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied(filePath);
        }
        catch (Exception e)
        {
            return $"Error writing file: {e.Message}";
        }
    }

    private static PyCodec AppendEncoding(string filePath, PyCodec codec)
    {
        if (codec.LookupName != "utf-8" || !File.Exists(filePath))
            return codec;
        var head = ReadHead(filePath, 3);
        if (head.StartsWith(PyCodec.Utf8Bom)) return PyCodec.Lookup("utf-8");
        if (head.StartsWith(PyCodec.Utf16LeBom))
            return PyCodec.Lookup("utf-16-le");
        if (head.StartsWith(PyCodec.Utf16BeBom))
            return PyCodec.Lookup("utf-16-be");
        return codec;
    }

    // ---------- copy / move / delete ----------

    private static string? KindMismatch(string src, string dst, string verb)
    {
        if (!ExistsFollow(dst) ||
            Directory.Exists(src) == Directory.Exists(dst))
            return null;
        if (Directory.Exists(dst))
            return $"Error: Destination is a directory: {dst}. A file cannot " +
                   $"replace a directory; to {verb} the file into it, use " +
                   $"{Path.Combine(dst, Path.GetFileName(src))} as the destination.";
        return $"Error: Destination is a file: {dst}. A directory cannot " +
               "replace a file.";
    }

    public static string CopyPath(string source, string destination,
        bool overwrite)
    {
        var src = ResolveFully(source);
        var dst = NormalizePreserveLink(destination);
        var dstIsLink = IsLink(dst);
        var dstExists = dstIsLink || ExistsFollow(dst);

        if (!ExistsFollow(src))
            return $"Error: Source not found: {src}";
        if (PathEq(src, dst) || IsAncestorOf(dst, src) ||
            (Directory.Exists(src) && IsAncestorOf(src, dst)))
            return "Error: Source and destination paths overlap.";
        if (KindMismatch(src, dst, "copy") is { } mismatch) return mismatch;
        if (dstExists && !overwrite)
            return $"Error: Destination already exists: {dst}. Set " +
                   "overwrite=True to replace.";
        try
        {
            if (File.Exists(src))
            {
                var parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                if (dstIsLink && overwrite) RemoveLink(dst);
                CopyFileWithMetadata(src, dst);
                return $"Copied file: {src} -> {dst}";
            }
            if (Directory.Exists(src))
            {
                if (dstExists && overwrite)
                {
                    if (dstIsLink) RemoveLink(dst);
                    else RmTree(dst);
                }
                CopyTree(src, dst);
                return $"Copied directory: {src} -> {dst}";
            }
            return $"Error: Unsupported file type: {src}";
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied();
        }
        catch (Exception e)
        {
            return $"Error copying: {e.Message}";
        }
    }

    public static string MovePath(string source, string destination,
        bool overwrite)
    {
        var src = NormalizePreserveLink(source);
        var dst = NormalizePreserveLink(destination);
        var srcIsLink = IsLink(src);
        var dstIsLink = IsLink(dst);
        var srcExists = srcIsLink || ExistsFollow(src);
        var dstExists = dstIsLink || ExistsFollow(dst);

        if (!srcExists)
            return $"Error: Source not found: {src}";

        // Case-only rename on a case-insensitive file system.
        var rawDst = Absolute(destination);
        var srcParent = Path.GetDirectoryName(src) ?? "";
        if (PathEq(src, dst) &&
            Path.GetFileName(rawDst) != Path.GetFileName(src) &&
            string.Equals(Path.GetFileName(rawDst), Path.GetFileName(src),
                StringComparison.OrdinalIgnoreCase) &&
            PathEq(ResolveFully(Path.GetDirectoryName(rawDst) ?? ""), srcParent))
        {
            try
            {
                var renamed = Path.Combine(srcParent, Path.GetFileName(rawDst));
                if (!MoveFileExW(src, renamed, 0))
                    throw new IOException(
                        $"[WinError {Marshal.GetLastWin32Error()}] rename failed");
                return $"Moved: {src} -> {renamed}";
            }
            catch (Exception e)
            {
                return $"Error moving: {e.Message}";
            }
        }

        var linkTarget = srcIsLink ? ResolveFully(src) : src;
        if (PathEq(src, dst) || IsAncestorOf(dst, src) ||
            PathEq(dst, linkTarget) || IsAncestorOf(dst, linkTarget) ||
            ((Directory.Exists(src) || IsJunction(src)) &&
             (IsAncestorOf(src, dst) || IsAncestorOf(linkTarget, dst))))
            return "Error: Source and destination paths overlap.";
        if (KindMismatch(src, dst, "move") is { } mismatch) return mismatch;
        if (dstExists && !overwrite)
            return $"Error: Destination already exists: {dst}. Set " +
                   "overwrite=True to replace.";
        try
        {
            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            if (dstExists && overwrite)
            {
                if (dstIsLink) RemoveLink(dst);
                else if (Directory.Exists(dst)) RmTree(dst);
                else File.Delete(dst);
            }
            MoveAny(src, dst, srcIsLink);
            return $"Moved: {src} -> {dst}";
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied();
        }
        catch (Exception e)
        {
            return $"Error moving: {e.Message}";
        }
    }

    private static void MoveAny(string src, string dst, bool srcIsLink)
    {
        if (MoveFileExW(src, dst, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != 17) // ERROR_NOT_SAME_DEVICE: fall through to copy+delete
            throw new IOException(
                $"[WinError {error}] {new System.ComponentModel.Win32Exception(error).Message}");
        if (srcIsLink)
        {
            // shutil.move recreates the link at the destination.
            var target = RawLinkTarget(src)!;
            var isDir = Directory.Exists(src);
            if (!CreateSymbolicLinkW(dst, target, isDir ? 1u : 0u))
                throw new IOException(
                    $"[WinError {Marshal.GetLastWin32Error()}] cannot recreate link");
            RemoveLink(src);
        }
        else if (Directory.Exists(src))
        {
            CopyTree(src, dst);
            RmTree(src);
        }
        else
        {
            CopyFileWithMetadata(src, dst);
            File.Delete(src);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string existing, string @new,
        uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateSymbolicLinkW(string link, string target,
        uint flags);

    public static string DeletePath(string path, bool recursive)
    {
        var target = Absolute(path);
        try
        {
            if (IsLink(target) && !IsJunction(target))
            {
                RemoveLink(target);
                return $"Deleted file: {target}";
            }
            if (IsJunction(target))
            {
                Directory.Delete(target, recursive: false);
                return $"Deleted directory: {target}";
            }
            if (!ExistsFollow(target))
                return $"Error: Path not found: {target}";
            if (File.Exists(target))
            {
                File.Delete(target);
                return $"Deleted file: {target}";
            }
            if (Directory.Exists(target))
            {
                if (!recursive)
                {
                    if (Directory.EnumerateFileSystemEntries(target).Any())
                        return $"Error: Directory is not empty: {target}. Set " +
                               "recursive=True to delete non-empty directories.";
                    Directory.Delete(target, recursive: false);
                }
                else
                {
                    RmTree(target);
                }
                return $"Deleted directory: {target}";
            }
            return $"Error: Unsupported file type: {target}";
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied(target);
        }
        catch (Exception e)
        {
            return $"Error deleting: {e.Message}";
        }
    }

    /// <summary>Junction (mount-point reparse tag).</summary>
    internal static bool IsJunction(string path) =>
        ReparseTag(path) == 0xA0000003;

    private static bool IsSymlink(string path) =>
        ReparseTag(path) == 0xA000000C;

    /// <summary>Remove a tree including read-only entries; links inside are
    /// removed themselves, never followed.</summary>
    internal static void RmTree(string path)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (IsLink(entry))
            {
                RemoveLink(entry);
            }
            else if (Directory.Exists(entry))
            {
                RmTree(entry);
            }
            else
            {
                ClearReadOnly(entry);
                File.Delete(entry);
            }
        }
        ClearReadOnly(path);
        Directory.Delete(path, recursive: false);
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* the delete below reports the real error */ }
    }

    private static void CopyFileWithMetadata(string src, string dst)
    {
        var srcInfo = new FileInfo(src);
        using (var input = File.OpenRead(src))
        using (var output = new FileStream(dst, FileMode.Create,
                   FileAccess.Write, FileShare.None))
            input.CopyTo(output);
        File.SetLastWriteTimeUtc(dst, srcInfo.LastWriteTimeUtc);
        File.SetLastAccessTimeUtc(dst, srcInfo.LastAccessTimeUtc);
        var attrs = srcInfo.Attributes;
        File.SetAttributes(dst,
            (attrs & FileAttributes.ReadOnly) != 0
                ? FileAttributes.ReadOnly
                : FileAttributes.Normal);
    }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var entry in Directory.EnumerateFileSystemEntries(src))
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(dst, name);
            if (Directory.Exists(entry))
                CopyTree(ResolveFully(entry), target);
            else if (File.Exists(entry))
                CopyFileWithMetadata(ResolveFully(entry), target);
            else
                throw new FileNotFoundException(
                    $"[Errno 2] No such file or directory: '{entry}'");
        }
        var srcInfo = new DirectoryInfo(src);
        Directory.SetLastWriteTimeUtc(dst, srcInfo.LastWriteTimeUtc);
        Directory.SetLastAccessTimeUtc(dst, srcInfo.LastAccessTimeUtc);
    }

    // ---------- list / search ----------

    private static bool IsHidden(string path)
    {
        if (Path.GetFileName(path).StartsWith('.')) return true;
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Hidden) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHiddenBelow(string root, string entry,
        Dictionary<string, bool> cache)
    {
        var rel = Path.GetRelativePath(root, entry);
        if (rel == ".") return false;
        var current = root;
        foreach (var part in rel.Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!cache.TryGetValue(current, out var hidden))
                cache[current] = hidden = IsHidden(current);
            if (hidden) return true;
        }
        return false;
    }

    private static bool Enters(string entry)
    {
        if (!Directory.Exists(entry)) return false;
        if (!IsLink(entry)) return true;
        // A volume mounted into a folder is a junction whose target is a
        // volume; the walk goes into it.
        var target = RawLinkTarget(entry) ?? "";
        return target.StartsWith(@"\\?\Volume{",
            StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith(@"Volume{", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Entries below root matching pattern, without descending
    /// into symlinks/junctions (the junction itself is still yielded).</summary>
    internal static IEnumerable<string> Walk(string root, string pattern,
        bool recursive)
    {
        var segments = PatternSegments(pattern);
        if (pattern.Length == 0)
            throw new InvalidOperationException("Unacceptable pattern: ''");
        if (pattern.EndsWith('/') || pattern.EndsWith('\\') ||
            IsAbsolute(pattern) || segments.Contains(".."))
        {
            foreach (var hit in GlobFallback(root, pattern, recursive))
                yield return hit;
            yield break;
        }
        var fullPattern = recursive ? "**/" + pattern : pattern;
        var patternSegs = PatternSegments(fullPattern);
        if (segments.All(s => s == "**"))
            yield return root;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current).ToList();
            }
            catch
            {
                continue;
            }
            foreach (var entry in entries)
            {
                var rel = Path.GetRelativePath(root, entry);
                if (PathGlobMatch(rel, patternSegs))
                    yield return entry;
                if (Enters(entry))
                    pending.Push(entry);
            }
        }
    }

    private static IEnumerable<string> GlobFallback(string root, string pattern,
        bool recursive)
    {
        if (IsAbsolute(pattern))
            throw new InvalidOperationException(
                "Non-relative patterns are unsupported");
        var dirsOnly = pattern.EndsWith('/') || pattern.EndsWith('\\');
        var trimmed = pattern.TrimEnd('/', '\\');
        if (trimmed.Length == 0) yield break;
        var segments = PatternSegments(trimmed);
        if (!segments.Contains(".."))
        {
            foreach (var hit in Walk(root, trimmed, recursive))
                if (!dirsOnly || Directory.Exists(hit))
                    yield return hit;
            yield break;
        }
        // Segment-by-segment glob that may step to parents with "..".
        var effective = recursive
            ? new[] { "**" }.Concat(segments).ToArray()
            : segments;
        foreach (var hit in GlobSegments(root, effective, 0))
            if (!dirsOnly || Directory.Exists(hit))
                yield return hit;
    }

    private static IEnumerable<string> GlobSegments(string current,
        string[] segments, int index)
    {
        if (index == segments.Length)
        {
            yield return current;
            yield break;
        }
        var segment = segments[index];
        if (segment == "**")
        {
            foreach (var hit in GlobSegments(current, segments, index + 1))
                yield return hit;
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current)
                    .Where(Enters).ToList();
            }
            catch
            {
                yield break;
            }
            foreach (var entry in entries)
                foreach (var hit in GlobSegments(entry, segments, index))
                    yield return hit;
            yield break;
        }
        if (segment == "..")
        {
            var parent = Path.GetDirectoryName(current.TrimEnd('\\'));
            if (parent != null)
                foreach (var hit in GlobSegments(parent, segments, index + 1))
                    yield return hit;
            yield break;
        }
        if (segment == ".")
        {
            foreach (var hit in GlobSegments(current, segments, index + 1))
                yield return hit;
            yield break;
        }
        if (!segment.Any(c => c is '*' or '?' or '['))
        {
            var child = Path.Combine(current, segment);
            if (Lexists(child))
                foreach (var hit in GlobSegments(child, segments, index + 1))
                    yield return hit;
            yield break;
        }
        List<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(current).ToList();
        }
        catch
        {
            yield break;
        }
        foreach (var child in children)
            if (FnMatch(Path.GetFileName(child), segment))
                foreach (var hit in GlobSegments(child, segments, index + 1))
                    yield return hit;
    }

    internal static string[] PatternSegments(string pattern) =>
        pattern.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Path.full_match: ** crosses directories, other segments
    /// match one path segment, case-insensitively on Windows.</summary>
    internal static bool PathGlobMatch(string relativePath,
        string[] patternSegments)
    {
        var parts = relativePath.Split(['\\', '/'],
            StringSplitOptions.RemoveEmptyEntries);
        return MatchSegments(parts, 0, patternSegments, 0);
    }

    private static bool MatchSegments(string[] parts, int pi,
        string[] pattern, int qi)
    {
        while (qi < pattern.Length)
        {
            if (pattern[qi] == "**")
            {
                for (var skip = pi; skip <= parts.Length; skip++)
                    if (MatchSegments(parts, skip, pattern, qi + 1))
                        return true;
                return false;
            }
            if (pi >= parts.Length || !FnMatch(parts[pi], pattern[qi]))
                return false;
            pi++;
            qi++;
        }
        return pi == parts.Length;
    }

    /// <summary>fnmatch.fnmatch on Windows: case-insensitive, * ? [seq]
    /// [!seq] wildcards.</summary>
    internal static bool FnMatch(string name, string pattern)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*':
                    regex.Append(".*");
                    break;
                case '?':
                    regex.Append('.');
                    break;
                case '[':
                {
                    var j = i + 1;
                    if (j < pattern.Length && pattern[j] == '!') j++;
                    if (j < pattern.Length && pattern[j] == ']') j++;
                    while (j < pattern.Length && pattern[j] != ']') j++;
                    if (j >= pattern.Length)
                    {
                        regex.Append("\\[");
                        break;
                    }
                    var stuff = pattern[(i + 1)..j].Replace("\\", "\\\\");
                    if (stuff.StartsWith('!'))
                        stuff = "^" + stuff[1..];
                    else if (stuff.StartsWith('^'))
                        stuff = "\\" + stuff;
                    regex.Append('[').Append(stuff).Append(']');
                    i = j;
                    break;
                }
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        regex.Append('$');
        return Regex.IsMatch(name, regex.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }

    internal static string FormatSize(long sizeBytes)
    {
        if (sizeBytes < 1024) return $"{sizeBytes} B";
        var value = (double)sizeBytes;
        foreach (var unit in new[] { "KB", "MB" })
        {
            value /= 1024;
            if (Math.Round(value, 1) < 1024)
                return $"{value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} {unit}";
        }
        return $"{(value / 1024).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} GB";
    }

    private static string EntryString(string entry, string display)
    {
        var isDir = Directory.Exists(entry);
        long size = 0;
        if (!isDir)
        {
            try { size = new FileInfo(entry).Length; }
            catch { size = 0; }
        }
        var type = isDir ? "DIR " : "FILE";
        var sizeStr = isDir ? "" : FormatSize(size);
        return $"  [{type}] {display}  {sizeStr}";
    }

    private static string RelativeDisplay(string root, string entry)
    {
        var rel = Path.GetRelativePath(root, entry);
        if (rel.StartsWith("..\\") || rel == "..")
            throw new InvalidOperationException(
                $"{PyText.Repr(entry)} is not in the subpath of {PyText.Repr(root)}");
        return rel;
    }

    public static string ListDirectory(string path, string? pattern,
        bool recursive, bool showHidden)
    {
        var dirPath = ResolveFully(path);
        if (!ExistsFollow(dirPath))
            return $"Error: Directory not found: {dirPath}";
        if (!Directory.Exists(dirPath))
            return $"Error: Path is not a directory: {dirPath}";
        try
        {
            IEnumerable<string> iterator = recursive
                ? Walk(dirPath, string.IsNullOrEmpty(pattern) ? "*" : pattern,
                    recursive: true)
                : Directory.EnumerateFileSystemEntries(dirPath);
            var sorted = iterator
                .OrderBy(e => Directory.Exists(e) ? 0 : 1)
                .ThenBy(e => Path.GetFileName(e).ToLowerInvariant(),
                    StringComparer.Ordinal)
                .ToList();
            var entries = new List<string>();
            var count = 0;
            var hiddenCache = new Dictionary<string, bool>();
            foreach (var entry in sorted)
            {
                if (!string.IsNullOrEmpty(pattern) && !recursive &&
                    !FnMatch(Path.GetFileName(entry), pattern))
                    continue;
                if (!showHidden && IsHiddenBelow(dirPath, entry, hiddenCache))
                    continue;
                count++;
                if (count > MaxResults)
                {
                    entries.Add($"... (truncated, {MaxResults}+ items)");
                    break;
                }
                var rel = recursive
                    ? RelativeDisplay(dirPath, entry)
                    : Path.GetFileName(entry);
                entries.Add(EntryString(entry, rel));
            }
            if (entries.Count == 0)
            {
                var filter = string.IsNullOrEmpty(pattern)
                    ? "" : $" matching \"{pattern}\"";
                return $"Directory {dirPath} is empty{filter}.";
            }
            var header = $"Directory: {dirPath}";
            if (!string.IsNullOrEmpty(pattern))
                header += $" (filter: {pattern})";
            return header + "\n" + string.Join("\n", entries);
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied(dirPath);
        }
        catch (Exception e)
        {
            return $"Error listing directory: {e.Message}";
        }
    }

    public static string SearchFiles(string path, string pattern, bool recursive)
    {
        var root = ResolveFully(path);
        if (!ExistsFollow(root))
            return $"Error: Search path not found: {root}";
        if (!Directory.Exists(root))
            return $"Error: Search path is not a directory: {root}";
        try
        {
            IEnumerable<string> iterator;
            if (recursive)
                iterator = Walk(root, pattern, recursive: true);
            else if (pattern.Contains("**"))
                iterator = Walk(root, pattern, recursive: false);
            else if (pattern.Length == 0 || pattern.EndsWith('/') ||
                     pattern.EndsWith('\\') || IsAbsolute(pattern) ||
                     PatternSegments(pattern).Contains(".."))
                iterator = Walk(root, pattern, recursive: false);
            else
            {
                // root.glob(pattern): segment-by-segment, no ** recursion.
                iterator = GlobSegments(root, PatternSegments(pattern), 0);
            }
            var sorted = iterator
                .OrderBy(e => Path.GetFileName(e).ToLowerInvariant(),
                    StringComparer.Ordinal)
                .ToList();
            var results = new List<string>();
            var count = 0;
            foreach (var match in sorted)
            {
                count++;
                if (count > MaxResults)
                {
                    results.Add($"... (truncated, {MaxResults}+ matches)");
                    break;
                }
                results.Add(EntryString(match, RelativeDisplay(root, match)));
            }
            if (results.Count == 0)
                return $"No matches found for \"{pattern}\" in {root}";
            return $"Search: \"{pattern}\" in {root} " +
                   $"({Math.Min(count, MaxResults)} matches)\n" +
                   string.Join("\n", results);
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied(root);
        }
        catch (Exception e)
        {
            return $"Error searching: {e.Message}";
        }
    }

    // ---------- info ----------

    public static string GetFileInfo(string path)
    {
        var target = Absolute(path);
        var isLink = IsLink(target);
        if (!isLink) target = ResolveFully(target);
        if (!isLink && !ExistsFollow(target))
            return $"Error: Path not found: {target}";
        try
        {
            var type = IsSymlink(target) ? "Symlink"
                : IsJunction(target) ? "Junction"
                : Directory.Exists(target) ? "Directory"
                : File.Exists(target) ? "File"
                : "Other";
            var info = new FileInfo(target);
            long size;
            try { size = info.Length; }
            catch { size = 0; }
            if (Directory.Exists(target) && !isLink) size = 0;
            var readOnly = IsReadOnly(target);
            var lines = new List<string>
            {
                $"Path: {target}",
                $"Type: {type}",
                $"Size: {FormatSize(size)} ({PyText.Grouped(size)} bytes)",
                $"Created: {info.CreationTime:yyyy-MM-dd HH:mm:ss}",
                $"Modified: {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}",
                $"Accessed: {info.LastAccessTime:yyyy-MM-dd HH:mm:ss}",
                $"Read-only: {(readOnly ? "True" : "False")}",
            };
            if (Directory.Exists(target))
            {
                try
                {
                    var items = Directory.EnumerateFileSystemEntries(target)
                        .ToList();
                    var dirs = items.Count(Directory.Exists);
                    var files = items.Count(File.Exists);
                    lines.Add($"Contents: {files} files, {dirs} directories");
                }
                catch (UnauthorizedAccessException) { }
            }
            if (File.Exists(target))
                lines.Add($"Extension: {PythonSuffix(target) ?? "(none)"}");
            if (isLink)
                lines.Add($"Link target: {RawLinkTarget(target)}");
            return string.Join("\n", lines);
        }
        catch (UnauthorizedAccessException)
        {
            return PermissionDenied(target);
        }
        catch (Exception e)
        {
            return $"Error getting file info: {e.Message}";
        }
    }

    private static bool IsReadOnly(string path)
    {
        // os.access(W_OK): read-only attribute blocks writes to files;
        // directories stay writable unless ACLs say otherwise.
        try
        {
            if (File.Exists(path) &&
                (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                return true;
        }
        catch { return true; }
        return false;
    }

    private static string? PythonSuffix(string path)
    {
        var name = Path.GetFileName(path);
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return null;
        return name[dot..];
    }
}
