// Hash IDs for agent documents (C# module inside WindowsMcpCs).
//
// The original document is JSON: "order" lists section IDs in document
// order and "sections" maps each ID to {level, title, body}. The hash
// belongs to the whole section; the title only represents it. Clean
// markdown with no hashes is rendered (output) from that JSON.
// String replacement (define) inside title/body is written
// "[[h:a1b2c3]]" -- the h: prefix keeps it apart from the common
// wiki-link "[[...]]" notation.
// An ID is a stable random 6-character lowercase hex string assigned
// once; it is not a content hash, so editing text never changes it.
//
// Registry layout (only inside muse-local-setup-log):
//   hash-registry/config.json                 repository name -> root path
//   hash-registry/<repository>/agent/registry.json
//   hash-registry/<repository>/user/registry.json
// Each registry.json is a cache of where every existing hash lives:
// define (id -> substitution string), section (id -> repository name,
// document file path relative to that repository root, section index
// in the document order, title, lines, characters) and order (section
// IDs in document order). Location and index are plain values, never
// define IDs, so get can open the document and return the section body
// directly. User documents carry no hashes; check enforces that.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HashId;

public sealed class HashIdException(string message) : Exception(message);

internal sealed record SectionItem(string Id, string Repository, string Document,
    string Title, int Index, int Lines, int Characters, string Body,
    string Format = "json");

internal sealed record JsonSection(string Id, int Level, string Title, string Body);

internal sealed record JsonDocument(string Audience, List<JsonSection> Sections);

public static partial class HashIdTool
{
    private static readonly string[] Audiences = ["agent", "user"];
    private static readonly HashSet<string> SkipDirs = new(StringComparer.Ordinal)
    {
        ".git", ".idea", ".venv", ".venv-windows-mcp", "node_modules",
        "build", "__pycache__", ".vs", "bin", "obj",
    };

    [GeneratedRegex("^[0-9a-f]{6}$")] private static partial Regex IdRe();
    [GeneratedRegex(@"^(#{1,6})\s+(.*\S)\s*$")] private static partial Regex HeadingAnyRe();
    [GeneratedRegex(@"\[\[h:([0-9a-f]{6})\]\]")] private static partial Regex RefRe();

    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var root = "hash-registry";
            var rest = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--registry-root" && i + 1 < args.Length) root = args[++i];
                else rest.Add(args[i]);
            }
            if (rest.Count == 0) throw new HashIdException(
                "usage: HashId [--registry-root <dir>] <update|check|new-id|get|define|expand|substitute|assign|convert|render> ...");
            var cmd = rest[0];
            var a = rest.Skip(1).ToList();
            return cmd switch
            {
                "update" => CmdUpdate(root),
                "check" => CmdCheck(root),
                "new-id" => CmdNewId(root),
                "get" => CmdGet(root, Need(a, 0, "id")),
                "define" => CmdDefine(root, a),
                "expand" => CmdExpandSubstitute(root, a, expand: true),
                "substitute" => CmdExpandSubstitute(root, a, expand: false),
                "assign" => CmdAssign(root, a),
                "convert" => CmdConvert(root, a, freshIds: false),
                "render" => CmdRender(root, a),
                _ => throw new HashIdException($"unknown command {cmd}"),
            };
        }
        catch (HashIdException ex)
        {
            Console.Error.WriteLine($"ERROR {ex.Message}");
            return 1;
        }
    }

    private static string Need(List<string> a, int i, string name) =>
        i < a.Count ? a[i] : throw new HashIdException($"missing argument: {name}");

    private static string Opt(List<string> a, string name, string fallback)
    {
        var i = a.IndexOf(name);
        return i >= 0 && i + 1 < a.Count ? a[i + 1] : fallback;
    }

    internal static string NewId(HashSet<string> taken)
    {
        for (var i = 0; i < 100000; i++)
        {
            var candidate = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            if (IdRe().IsMatch(candidate) && !taken.Contains(candidate)) return candidate;
        }
        throw new HashIdException("could not generate a non-duplicate id");
    }

    private static string RegistryPath(string root, string repo, string audience) =>
        Path.Combine(root, repo, audience, "registry.json");

    private static JsonObject LoadRegistry(string path)
    {
        if (!File.Exists(path))
            return new JsonObject { ["define"] = new JsonObject(), ["section"] = new JsonObject(), ["order"] = new JsonArray() };
        var data = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsObject();
        data["define"] ??= new JsonObject();
        data["section"] ??= new JsonObject();
        data["order"] ??= new JsonArray();
        return data;
    }

    private static void SaveRegistry(string path, JsonObject data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var sorted = SortNode(data);
        File.WriteAllText(path,
            sorted.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }) + "\n", new UTF8Encoding(false));
    }

    private static JsonNode SortNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var outObj = new JsonObject();
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
                outObj[kv.Key] = kv.Value is null ? null : SortNode(kv.Value);
            return outObj;
        }
        if (node is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr) outArr.Add(item is null ? null : SortNode(item));
            return outArr;
        }
        return node.DeepClone();
    }

    private static Dictionary<string, string> LoadConfig(string root)
    {
        var cfgFile = Path.Combine(root, "config.json");
        if (!File.Exists(cfgFile)) throw new HashIdException($"missing config: {cfgFile}");
        var cfg = JsonNode.Parse(File.ReadAllText(cfgFile, Encoding.UTF8))!.AsObject();
        var repos = new Dictionary<string, string>();
        if (cfg["repositories"] is not JsonObject repositories)
            throw new HashIdException($"config needs a repositories object: {cfgFile}");
        foreach (var kv in repositories)
        {
            var rel = kv.Value!.GetValue<string>();
            repos[kv.Key] = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
        }
        return repos;
    }

    private static Dictionary<(string, string), JsonObject> AllRegistries(
        string root, Dictionary<string, string> repos) =>
        repos.Keys.SelectMany(repo => Audiences.Select(aud =>
            ((repo, aud), LoadRegistry(RegistryPath(root, repo, aud)))))
            .ToDictionary(x => x.Item1, x => x.Item2);

    private static HashSet<string> TakenIds(Dictionary<(string, string), JsonObject> regs)
    {
        var taken = new HashSet<string>();
        foreach (var reg in regs.Values)
        {
            foreach (var k in reg["define"]!.AsObject()) taken.Add(k.Key);
            foreach (var k in reg["section"]!.AsObject()) taken.Add(k.Key);
        }
        return taken;
    }

    private static string? AudienceOf(string text)
    {
        var head = string.Join("\n", text.Split('\n').Take(12));
        if (head.Contains("대상: 에이전트용") || head.Contains("Audience: this document is for agents")) return "agent";
        if (head.Contains("대상: 사용자용") || head.Contains("Audience: this document is for users")) return "user";
        return null;
    }

    private static IEnumerable<string> IterMarkdown(string repoRoot) =>
        Directory.EnumerateFiles(repoRoot, "*.md", SearchOption.AllDirectories)
            .Where(p => !Path.GetRelativePath(repoRoot, p)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => SkipDirs.Contains(part)))
            .OrderBy(p => p, StringComparer.Ordinal);

    private static IEnumerable<string> IterHashJson(string repoRoot) =>
        Directory.EnumerateFiles(repoRoot, "*.hash.json", SearchOption.AllDirectories)
            .Where(p => !Path.GetRelativePath(repoRoot, p)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => SkipDirs.Contains(part)))
            .OrderBy(p => p, StringComparer.Ordinal);

    private static List<string> SplitLinesKeepEnds(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') { lines.Add(text[start..(i + 1)]); start = i + 1; }
        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }

    private sealed record ScanResult(
        Dictionary<(string, string), List<SectionItem>> Found,
        List<string> Problems, int Skipped, HashSet<string> ReferencedIds);

    private static ScanResult Scan(Dictionary<string, string> repos)
    {
        var found = repos.Keys.SelectMany(r => Audiences.Select(a => (r, a)))
            .ToDictionary(k => k, _ => new List<SectionItem>());
        var problems = new List<string>();
        var skipped = 0;
        var seen = new Dictionary<string, string>();
        var referenced = new HashSet<string>();
        foreach (var (repo, repoRoot) in repos)
        {
            if (!Directory.Exists(repoRoot))
            {
                problems.Add($"repository root missing: {repo} -> {repoRoot}");
                continue;
            }
            foreach (var path in IterMarkdown(repoRoot))
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                var aud = AudienceOf(text);
                if (aud is null) { skipped++; continue; }
                var rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
                if (aud == "user")
                {
                    foreach (Match m in RefRe().Matches(text))
                        problems.Add($"user document carries hash [[h:{m.Groups[1].Value}]]: {repo}/{rel}");
                    continue;
                }
            }
            foreach (var path in IterHashJson(repoRoot))
            {
                var rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
                JsonDocument doc;
                try { doc = LoadJsonDocument(path); }
                catch (HashIdException ex)
                {
                    problems.Add($"{ex.Message}: {repo}/{rel}");
                    continue;
                }
                if (doc.Audience == "user")
                {
                    problems.Add($"user document carries hashes: {repo}/{rel}");
                    continue;
                }
                var pair = Regex.Replace(rel, @"\.ko\.hash\.json$|\.hash\.json$", "");
                var key = $"{repo}/{pair}";
                for (var i = 0; i < doc.Sections.Count; i++)
                {
                    var sec = doc.Sections[i];
                    var rendered = RenderSection(sec, null);
                    if (seen.TryGetValue(sec.Id, out var prev) && prev != key)
                        problems.Add($"duplicate id [{sec.Id}]: {prev} and {repo}/{rel}");
                    seen.TryAdd(sec.Id, key);
                    foreach (Match m in RefRe().Matches(sec.Title + sec.Body))
                        referenced.Add(m.Groups[1].Value);
                    found[(repo, "agent")].Add(new SectionItem(sec.Id, repo, rel,
                        sec.Title, i,
                        rendered.Count(c => c == '\n') + (rendered.EndsWith('\n') ? 0 : 1),
                        rendered.Length, rendered, "json"));
                }
            }
        }
        return new ScanResult(found, problems, skipped, referenced);
    }

    private static Dictionary<(string, string), JsonObject> BuildRegistries(
        string root, Dictionary<string, string> repos,
        Dictionary<(string, string), List<SectionItem>> found,
        HashSet<string>? referencedIds = null)
    {
        var regs = AllRegistries(root, repos);
        foreach (var ((repo, aud), items) in found)
        {
            var reg = regs[(repo, aud)];
            reg["section"] = new JsonObject();
            reg["order"] = new JsonArray();
            foreach (var item in items)
            {
                var section = reg["section"]!.AsObject();
                if (section.ContainsKey(item.Id))
                {
                    // ko/en pair shares the id; get returns the Korean side.
                    var existing = section[item.Id]!["document"]!
                        .GetValue<string>();
                    if (!item.Document.Contains(".ko.") ||
                        existing.Contains(".ko.")) continue;
                }
                // Plain location cache: repository, document file path
                // and section index, readable without any define lookup.
                section[item.Id] = new JsonObject
                {
                    ["repository"] = item.Repository,
                    ["document"] = item.Document,
                    ["index"] = item.Index,
                    ["title"] = item.Title,
                    ["lines"] = item.Lines,
                    ["characters"] = item.Characters,
                    ["format"] = item.Format,
                };
                if (!reg["order"]!.AsArray().Any(
                        n => n!.GetValue<string>() == item.Id))
                    reg["order"]!.AsArray().Add(item.Id);
            }
            // Drop auto-generated defines from the old format (repository
            // names, document paths, section titles stored as define
            // strings). Explicit substitution defines stay: they are
            // referenced as [[h:id]] in a document, or their value is
            // none of those location strings.
            var locationStrings = items
                .SelectMany(i => new[] { i.Repository, i.Document, i.Title })
                .ToHashSet(StringComparer.Ordinal);
            var define = reg["define"]!.AsObject();
            foreach (var id in define.Select(kv => kv.Key).ToList())
            {
                var value = define[id]!.GetValue<string>();
                if ((locationStrings.Contains(value) ||
                     value.EndsWith(".hash.json", StringComparison.Ordinal)) &&
                    referencedIds?.Contains(id) != true)
                    define.Remove(id);
            }
        }
        return regs;
    }

    private static int CmdUpdate(string root)
    {
        var repos = LoadConfig(root);
        var scan = Scan(repos);
        if (scan.Problems.Count > 0)
        {
            foreach (var p in scan.Problems) Console.Error.WriteLine($"ERROR {p}");
            return 1;
        }
        var regs = BuildRegistries(root, repos, scan.Found, scan.ReferencedIds);
        foreach (var ((repo, aud), reg) in regs)
            SaveRegistry(RegistryPath(root, repo, aud), reg);
        var total = regs.Values.Sum(r => r["section"]!.AsObject().Count);
        Console.WriteLine($"updated: {total} sections, {scan.Skipped} unmarked documents skipped");
        return 0;
    }

    private static int CmdCheck(string root)
    {
        var repos = LoadConfig(root);
        var scan = Scan(repos);
        var problems = scan.Problems;
        var byDoc = new Dictionary<string, HashSet<string>>();
        foreach (var items in scan.Found.Values)
            foreach (var it in items)
            {
                var key = $"{it.Repository}/{it.Document}";
                if (!byDoc.TryGetValue(key, out var set)) byDoc[key] = set = [];
                set.Add(it.Id);
            }
        foreach (var (doc, ids) in byDoc.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            string pair;
            if (doc.EndsWith(".ko.hash.json")) pair = doc[..^13] + ".hash.json";
            else if (doc.EndsWith(".hash.json")) pair = doc[..^10] + ".ko.hash.json";
            else if (doc.EndsWith(".ko.md")) pair = doc[..^6] + ".md";
            else if (doc.EndsWith(".md")) pair = doc[..^3] + ".ko.md";
            else continue;
            if (byDoc.TryGetValue(pair, out var pairIds))
                foreach (var missing in ids.Except(pairIds).OrderBy(x => x, StringComparer.Ordinal))
                    problems.Add($"ko/en sync: [{missing}] in {doc} not in {pair}");
        }
        var regs = AllRegistries(root, repos);
        var known = TakenIds(regs);
        foreach (var (repo, repoRoot) in repos)
        {
            if (!Directory.Exists(repoRoot)) continue;
            foreach (var path in IterMarkdown(repoRoot).Concat(IterHashJson(repoRoot)))
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                if (!path.EndsWith(".hash.json") && AudienceOf(text) != "agent") continue;
                var rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
                foreach (Match m in RefRe().Matches(text))
                    if (!known.Contains(m.Groups[1].Value))
                        problems.Add($"unknown reference [[h:{m.Groups[1].Value}]]: {repo}/{rel}");
            }
        }
        var expected = BuildRegistries(root, repos, scan.Found, scan.ReferencedIds);
        foreach (var (key, reg) in regs)
        {
            var exp = expected[key];
            if (!JsonNode.DeepEquals(reg["section"], exp["section"]) ||
                !JsonNode.DeepEquals(reg["order"], exp["order"]))
                problems.Add($"stale registry: {key.Item1}/{key.Item2} (run update)");
        }
        foreach (var p in problems) Console.Error.WriteLine($"ERROR {p}");
        Console.WriteLine($"check: {problems.Count} problems, {scan.Skipped} unmarked documents skipped");
        return problems.Count > 0 ? 1 : 0;
    }

    private static int CmdGet(string root, string id)
    {
        var repos = LoadConfig(root);
        foreach (var ((repo, _), reg) in AllRegistries(root, repos))
        {
            var section = reg["section"]!.AsObject();
            var define = reg["define"]!.AsObject();
            if (section.TryGetPropertyValue(id, out var secNode))
            {
                // Cached location: document file path + section index.
                var doc = secNode!["document"]!.GetValue<string>();
                var index = secNode["index"]?.GetValue<int>() ?? -1;
                var defines = DefineMap(root, repos);
                var jsonDoc = LoadJsonDocument(Path.Combine(repos[repo], doc));
                var sec = (index >= 0 && index < jsonDoc.Sections.Count &&
                           jsonDoc.Sections[index].Id == id)
                    ? jsonDoc.Sections[index]
                    : jsonDoc.Sections.FirstOrDefault(x => x.Id == id)
                    ?? throw new HashIdException($"section [{id}] not in {repo}/{doc} (run update)");
                var rendered = RenderSection(sec, defines);
                Console.Out.Write(rendered.EndsWith('\n') ? rendered : rendered + "\n");
                return 0;
            }
            if (define.TryGetPropertyValue(id, out var value))
            {
                Console.WriteLine(value!.GetValue<string>());
                return 0;
            }
        }
        throw new HashIdException($"unknown id {id}");
    }

    private static int CmdNewId(string root)
    {
        var repos = LoadConfig(root);
        Console.WriteLine(NewId(TakenIds(AllRegistries(root, repos))));
        return 0;
    }

    private static int CmdDefine(string root, List<string> a)
    {
        var repos = LoadConfig(root);
        var repo = Opt(a, "--repo", "");
        var audience = Opt(a, "--audience", "agent");
        var givenId = Opt(a, "--id", "");
        var positional = a.Where((x, i) => !x.StartsWith("--") &&
            (i == 0 || a[i - 1] is not ("--repo" or "--audience" or "--id"))).ToList();
        var text = Need(positional, 0, "text");
        if (!repos.ContainsKey(repo)) throw new HashIdException($"unknown repository {repo}");
        var regs = AllRegistries(root, repos);
        var taken = TakenIds(regs);
        var reg = regs[(repo, audience)];
        var define = reg["define"]!.AsObject();
        foreach (var kv in define)
            if (kv.Value!.GetValue<string>() == text) { Console.WriteLine(kv.Key); return 0; }
        var did = givenId.Length > 0 ? givenId : NewId(taken);
        if (!IdRe().IsMatch(did) || taken.Contains(did))
            throw new HashIdException($"id {did} invalid or already used");
        define[did] = text;
        SaveRegistry(RegistryPath(root, repo, audience), reg);
        Console.WriteLine(did);
        return 0;
    }

    private static Dictionary<string, string> DefineMap(string root, Dictionary<string, string> repos)
    {
        var outMap = new Dictionary<string, string>();
        foreach (var reg in AllRegistries(root, repos).Values)
            foreach (var kv in reg["define"]!.AsObject())
                outMap[kv.Key] = kv.Value!.GetValue<string>();
        return outMap;
    }

    private static int CmdExpandSubstitute(string root, List<string> a, bool expand)
    {
        var repos = LoadConfig(root);
        var defines = DefineMap(root, repos);
        var file = Need(a.Where(x => !x.StartsWith("--")).ToList(), 0, "file");
        if (expand && file.EndsWith(".hash.json"))
        {
            Console.Out.Write(RenderDocument(LoadJsonDocument(file), defines));
            return 0;
        }
        var text = File.ReadAllText(file, Encoding.UTF8);
        string outText;
        if (expand)
        {
            outText = ExpandRefs(text, defines);
        }
        else
        {
            outText = text;
            foreach (var (did, value) in defines.OrderByDescending(kv => kv.Value.Length))
                if (value.Length > 0) outText = outText.Replace(value, $"[[h:{did}]]");
        }
        if (a.Contains("--write")) File.WriteAllText(file, outText, new UTF8Encoding(false));
        else Console.Out.Write(outText);
        return 0;
    }

    // ---- JSON document: order + sections, clean markdown rendered ----

    private static string ExpandRefs(string text, Dictionary<string, string>? defines)
    {
        string Replace(Match m)
        {
            if (defines != null && defines.TryGetValue(m.Groups[1].Value, out var v))
                return v;
            throw new HashIdException($"unknown reference [[h:{m.Groups[1].Value}]]");
        }
        return RefRe().Replace(text, Replace);
    }

    private static string RenderSection(JsonSection sec,
        Dictionary<string, string>? defines)
    {
        var title = defines == null ? sec.Title : ExpandRefs(sec.Title, defines);
        var body = defines == null ? sec.Body : ExpandRefs(sec.Body, defines);
        return sec.Level == 0
            ? body
            : new string('#', sec.Level) + " " + title + "\n" + body;
    }

    private static string RenderDocument(JsonDocument doc,
        Dictionary<string, string>? defines) =>
        string.Concat(doc.Sections.Select(s => RenderSection(s, defines)));

    private static JsonDocument LoadJsonDocument(string path)
    {
        JsonObject data;
        try
        {
            data = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsObject();
        }
        catch (Exception ex) when (ex is not HashIdException)
        {
            throw new HashIdException($"invalid hash document {path}: {ex.Message}");
        }
        if (data["format"]?.GetValue<string>() != "hash-document/1")
            throw new HashIdException($"invalid hash document {path}: format must be hash-document/1");
        var audience = data["audience"]?.GetValue<string>() ?? "agent";
        if (data["order"] is not JsonArray order ||
            data["sections"] is not JsonObject sections)
            throw new HashIdException($"invalid hash document {path}: needs order and sections");
        var ids = order.Select(n => n!.GetValue<string>()).ToList();
        if (ids.Any(id => !IdRe().IsMatch(id)) ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Count ||
            !ids.ToHashSet(StringComparer.Ordinal).SetEquals(sections.Select(kv => kv.Key)))
            throw new HashIdException(
                $"invalid hash document {path}: order and sections must hold the same unique ids");
        var result = new List<JsonSection>();
        foreach (var id in ids)
        {
            var sec = sections[id]!.AsObject();
            var level = sec["level"]!.GetValue<int>();
            if (level is < 0 or > 6)
                throw new HashIdException($"invalid hash document {path}: level {level} for [{id}]");
            result.Add(new JsonSection(id, level,
                sec["title"]?.GetValue<string>() ?? "",
                sec["body"]?.GetValue<string>() ?? ""));
        }
        return new JsonDocument(audience, result);
    }

    private static void SaveJsonDocument(string path, JsonDocument doc)
    {
        var sections = new JsonObject();
        foreach (var sec in doc.Sections)
            sections[sec.Id] = new JsonObject
            {
                ["level"] = sec.Level,
                ["title"] = sec.Title,
                ["body"] = sec.Body,
            };
        var data = new JsonObject
        {
            ["format"] = "hash-document/1",
            ["audience"] = doc.Audience,
            ["order"] = new JsonArray(doc.Sections
                .Select(s => (JsonNode)JsonValue.Create(s.Id)).ToArray()),
            ["sections"] = sections,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, data.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n", new UTF8Encoding(false));
    }

    private static List<(int Level, string Title, string Body)>
        SplitMarkdown(string text)
    {
        var lines = SplitLinesKeepEnds(text);
        var heads = new List<int>();
        var inFence = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].TrimStart().StartsWith("```")) { inFence = !inFence; continue; }
            if (inFence) continue;
            if (HeadingAnyRe().IsMatch(lines[i].TrimEnd('\n', '\r'))) heads.Add(i);
        }
        var result = new List<(int, string, string)>();
        var first = heads.Count > 0 ? heads[0] : lines.Count;
        if (first > 0)
            result.Add((0, "", string.Concat(lines.Take(first))));
        for (var h = 0; h < heads.Count; h++)
        {
            var i = heads[h];
            var end = h + 1 < heads.Count ? heads[h + 1] : lines.Count;
            var trimmed = lines[i].TrimEnd('\n', '\r');
            var any = HeadingAnyRe().Match(trimmed);
            result.Add((any.Groups[1].Value.Length,
                any.Groups[2].Value,
                string.Concat(lines.Skip(i + 1).Take(end - i - 1))));
        }
        if (result.Count == 0) result.Add((0, "", text));
        return result;
    }

    // convert: markdown -> JSON original, reusing ids from
    // --pair <json> by section position (ko/en same hash), or
    // ids already in the output JSON by position. assign: same output
    // but every section gets a fresh id. --substitute also replaces
    // define strings in title/body with [[h:id]].
    private static int CmdConvert(string root, List<string> a, bool freshIds)
    {
        var repos = LoadConfig(root);
        var taken = TakenIds(AllRegistries(root, repos));
        var positional = a.Where((x, i) => !x.StartsWith("--") &&
            (i == 0 || a[i - 1] != "--pair")).ToList();
        var mdFile = Need(positional, 0, "markdown file");
        var jsonFile = Need(positional, 1, "json file");
        var text = File.ReadAllText(mdFile, Encoding.UTF8);
        if (AudienceOf(text) == "user")
            throw new HashIdException(
                $"user document carries no hashes, not converting: {mdFile}");
        var reuse = new List<string?>();
        var pairFile = Opt(a, "--pair", "");
        if (!freshIds && pairFile.Length > 0)
            reuse = LoadJsonDocument(pairFile).Sections
                .Select(s => (string?)s.Id).ToList();
        else if (!freshIds && File.Exists(jsonFile))
            reuse = LoadJsonDocument(jsonFile).Sections
                .Select(s => (string?)s.Id).ToList();
        var defines = a.Contains("--substitute")
            ? DefineMap(root, repos) : null;
        string Prepare(string value)
        {
            var outValue = value;
            if (defines != null)
                foreach (var (did, defined) in
                         defines.OrderByDescending(kv => kv.Value.Length))
                    if (defined.Length > 0)
                        outValue = outValue.Replace(defined, $"[[h:{did}]]");
            return outValue;
        }
        var parts = SplitMarkdown(text);
        var sections = new List<JsonSection>();
        for (var i = 0; i < parts.Count; i++)
        {
            var (level, title, body) = parts[i];
            string id;
            if (!freshIds && i < reuse.Count && reuse[i] != null) id = reuse[i]!;
            else { id = NewId(taken); }
            if (sections.Any(s => s.Id == id))
                throw new HashIdException($"duplicate id [{id}] in {mdFile}");
            taken.Add(id);
            sections.Add(new JsonSection(id, level, Prepare(title), Prepare(body)));
        }
        SaveJsonDocument(jsonFile, new JsonDocument("agent", sections));
        Console.WriteLine(
            $"converted {mdFile} -> {jsonFile}: {sections.Count} sections");
        return 0;
    }

    // render: JSON original -> clean markdown on stdout (no hashes).
    private static int CmdRender(string root, List<string> a)
    {
        var file = Need(a.Where(x => !x.StartsWith("--")).ToList(), 0, "json file");
        var doc = LoadJsonDocument(file);
        Dictionary<string, string>? defines = null;
        try { defines = DefineMap(root, LoadConfig(root)); }
        catch (HashIdException)
        {
            // Rendering without a registry is fine when nothing is referenced.
            if (doc.Sections.Any(s => RefRe().IsMatch(s.Title + s.Body)))
                throw;
        }
        Console.Out.Write(RenderDocument(doc, defines));
        return 0;
    }

    private static int CmdAssign(string root, List<string> a) =>
        CmdConvert(root, a, freshIds: true);
}
