// Hash IDs for agent documents (C# module inside WindowsMcpCs).
//
// The original document is JSON: "order" lists section IDs in document
// order and "sections" maps each ID to {level, title, body}. The hash
// belongs to the whole section; the title only represents it.
// Rendered markdown carries each section hash as an HTML comment
// line immediately before its heading, "<!-- h:a1b2c3 -->" then
// "## Title" (a standalone comment line for the heading-less first
// section), so GitHub heading anchors stay clean, a person can
// edit the markdown and convert it back without losing hashes, and
// GitHub renders the original text with the comment invisible.
// String replacement (define) is written "[[h:a1b2c3]]" in both
// JSON and rendered markdown: the hash itself stays visible and
// the value is looked up in the registry or with get/expand, never
// expanded into the markdown. Convert strips the heading notation
// from the title and keeps only the hash, so repeated round-trips
// never accumulate notation. Notation inside fenced code blocks or
// inline code is not notation.
// An ID is a stable random 6-character lowercase hex string assigned
// once; it is not a content hash, so editing text never changes it.
//
// Registry layout (only inside muse-local-setup-log):
//   hash-registry/config.json                 repository name -> root path
//   hash-registry/<repository>/agent/registry.json
//   hash-registry/<repository>/user/registry.json
// Each registry.json is a cache of where every existing hash lives:
// define (id -> substitution string) and section (id -> repository
// name and document file path relative to that repository root).
// Nothing else is cached: title and body live in the document itself.
// The location is a plain value, never a define ID, so get can open
// the document and return the section by its hash key directly.
// Every managed document, user documents included, carries section
// hashes; template copy blocks inside documents stay unpolluted
// because notation inside code blocks is never notation.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HashId;

public sealed class HashIdException(string message) : Exception(message);

internal sealed record SectionItem(string Id, string Repository, string Document,
    string Title, string Body, int Level);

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
    [GeneratedRegex(@"^(.*\S)\s+<!-- h:([0-9a-f]{6}) -->$")] private static partial Regex HeadingHashRe();
    [GeneratedRegex(@"^<!-- h:([0-9a-f]{6}) -->\s*$")] private static partial Regex StandaloneHashRe();
    [GeneratedRegex(@"(`+)(.+?)\1", RegexOptions.Singleline)] private static partial Regex InlineCodeRe();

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
            return new JsonObject { ["define"] = new JsonObject(), ["section"] = new JsonObject() };
        var data = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsObject();
        data["define"] ??= new JsonObject();
        data["section"] ??= new JsonObject();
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
                var rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
                var jsonPath = Regex.Replace(path, @"\.md$", ".hash.json");
                if (aud is null && !File.Exists(jsonPath))
                {
                    skipped++;
                    continue;
                }
                // Markdown beside its JSON original must carry the
                // same section hashes in the same order, so a hand
                // edit that drops or changes a heading hash is
                // caught instead of silently reassigning sections.
                if (File.Exists(jsonPath))
                {
                    try
                    {
                        var marked = SplitMarkdown(text)
                            .Select(part => part.Id).ToList();
                        var expected = LoadJsonDocument(jsonPath).Sections
                            .Select(sec => (string?)sec.Id).ToList();
                        if (!marked.SequenceEqual(expected))
                            problems.Add(
                                $"markdown heading hashes differ from json: {repo}/{rel}");
                    }
                    catch (HashIdException) { /* reported in json scan */ }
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
                var mdPath = Regex.Replace(path, @"\.hash\.json$", ".md");
                var aud = File.Exists(mdPath)
                    ? AudienceOf(File.ReadAllText(mdPath, Encoding.UTF8)) ?? "agent"
                    : doc.Audience;
                var pair = Regex.Replace(rel, @"\.ko\.hash\.json$|\.hash\.json$", "");
                var key = $"{repo}/{pair}";
                foreach (var sec in doc.Sections)
                {
                    if (seen.TryGetValue(sec.Id, out var prev) && prev != key)
                        problems.Add($"duplicate id [{sec.Id}]: {prev} and {repo}/{rel}");
                    seen.TryAdd(sec.Id, key);
                    foreach (Match m in RefRe().Matches(sec.Title + sec.Body))
                        referenced.Add(m.Groups[1].Value);
                    found[(repo, aud)].Add(
                        new SectionItem(sec.Id, repo, rel, sec.Title, sec.Body, sec.Level));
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
            reg.Remove("order");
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
                // Plain location cache: repository and document file
                // path only, readable without any define lookup.
                section[item.Id] = new JsonObject
                {
                    ["repository"] = item.Repository,
                    ["document"] = item.Document,
                };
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
        // Empty leaf sections are problems; a heading whose body is
        // only deeper subsections is a parent, not empty.
        foreach (var docItems in scan.Found.Values
                     .SelectMany(items => items)
                     .GroupBy(it => $"{it.Repository}/{it.Document}"))
        {
            var list = docItems.ToList();
            for (var i = 0; i < list.Count; i++)
                if (string.IsNullOrWhiteSpace(list[i].Body) &&
                    (i + 1 >= list.Count || list[i + 1].Level <= list[i].Level))
                    problems.Add(
                        $"empty section [{list[i].Id}]: {list[i].Repository}/{list[i].Document}");
        }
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
                _ = AudienceOf(text);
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
            if (!JsonNode.DeepEquals(reg["section"], exp["section"]))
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
                // Cached location: document file path. The section is
                // found by its hash key inside that document.
                var doc = secNode!["document"]!.GetValue<string>();
                var defines = DefineMap(root, repos);
                var jsonDoc = LoadJsonDocument(Path.Combine(repos[repo], doc));
                var sec = jsonDoc.Sections.FirstOrDefault(x => x.Id == id)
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
            outText = MapOutsideCode(text, t => ExpandRefs(t, defines));
        }
        else
        {
            outText = MapOutsideCode(text, t =>
            {
                foreach (var (did, value) in defines.OrderByDescending(kv => kv.Value.Length))
                    if (value.Length > 0)
                        t = t.Replace(value, $"[[h:{did}]]");
                return t;
            });
        }
        if (a.Contains("--write")) File.WriteAllText(file, outText, new UTF8Encoding(false));
        else Console.Out.Write(outText);
        return 0;
    }

    // ---- JSON document: order + sections, markdown rendered ----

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

    // Apply a transform only outside fenced code blocks and inline
    // code spans, where hash notation is literal text, not notation.
    private static string MapOutsideCode(string text, Func<string, string> map)
    {
        var lines = SplitLinesKeepEnds(text);
        var outText = new StringBuilder();
        var plain = new StringBuilder();
        void Flush()
        {
            if (plain.Length == 0) return;
            var chunk = plain.ToString();
            plain.Clear();
            var last = 0;
            foreach (Match m in InlineCodeRe().Matches(chunk))
            {
                outText.Append(map(chunk[last..m.Index]));
                outText.Append(m.Value);
                last = m.Index + m.Length;
            }
            outText.Append(map(chunk[last..]));
        }
        var inFence = false;
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```"))
            {
                Flush();
                outText.Append(line);
                inFence = !inFence;
            }
            else if (inFence) outText.Append(line);
            else plain.Append(line);
        }
        Flush();
        return outText.ToString();
    }

    private static string RenderSection(JsonSection sec,
        Dictionary<string, string>? defines)
    {
        // Define references stay visible as [[h:id]]; only the
        // explicit expand command resolves them to values.
        if (defines != null)
            foreach (Match m in RefRe().Matches(sec.Title + sec.Body))
                if (!defines.ContainsKey(m.Groups[1].Value))
                    throw new HashIdException(
                        $"unknown reference [[h:{m.Groups[1].Value}]]");
        var title = sec.Title;
        var body = sec.Body;
        return sec.Level == 0
            ? $"<!-- h:{sec.Id} -->\n" + body
            : $"<!-- h:{sec.Id} -->\n" +
              new string('#', sec.Level) + " " + title + "\n" + body;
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

    private static List<(int Level, string Title, string Body, string? Id)>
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
        var result = new List<(int, string, string, string?)>();
        // A standalone hash comment immediately before a heading is
        // that section's notation and belongs to neither body.
        string? MarkerBefore(int head) =>
            head > 0 && StandaloneHashRe().IsMatch(
                lines[head - 1].TrimEnd('\n', '\r'))
                ? StandaloneHashRe().Match(
                    lines[head - 1].TrimEnd('\n', '\r')).Groups[1].Value
                : null;
        int Boundary(int head) => MarkerBefore(head) != null ? head - 1 : head;
        var first = heads.Count > 0 ? Boundary(heads[0]) : lines.Count;
        if (first > 0)
        {
            var standalone = StandaloneHashRe().Match(
                lines[0].TrimEnd('\n', '\r'));
            result.Add(standalone.Success
                ? (0, "", string.Concat(lines.Skip(1).Take(first - 1)),
                    standalone.Groups[1].Value)
                : (0, "", string.Concat(lines.Take(first)), null));
        }
        for (var h = 0; h < heads.Count; h++)
        {
            var i = heads[h];
            var end = h + 1 < heads.Count ? Boundary(heads[h + 1]) : lines.Count;
            var trimmed = lines[i].TrimEnd('\n', '\r');
            var any = HeadingAnyRe().Match(trimmed);
            var title = any.Groups[2].Value;
            var id = MarkerBefore(i);
            var hashMatch = HeadingHashRe().Match(title);
            if (hashMatch.Success)
            {
                title = hashMatch.Groups[1].Value;
                id ??= hashMatch.Groups[2].Value;
            }
            result.Add((any.Groups[1].Value.Length,
                title,
                string.Concat(lines.Skip(i + 1).Take(end - i - 1)),
                id));
        }
        if (result.Count == 0) result.Add((0, "", text, null));
        return result;
    }

    // convert: markdown -> JSON original. A heading-end hash
    // comment in the markdown wins and is kept even when the title
    // changed; otherwise ids are reused from --pair <json> by
    // section position (ko/en same hash), or ids already in the
    // output JSON by position. assign: same output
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
        var reuse = new List<string?>();
        var pairFile = Opt(a, "--pair", "");
        if (!freshIds && pairFile.Length > 0)
            reuse = LoadJsonDocument(pairFile).Sections
                .Select(s => (string?)s.Id).ToList();
        else if (!freshIds && File.Exists(jsonFile))
            reuse = LoadJsonDocument(jsonFile).Sections
                .Select(s => (string?)s.Id).ToList();
        var defines = DefineMap(root, repos);
        string Prepare(string value)
        {
            var outValue = value;
            if (a.Contains("--substitute"))
                outValue = MapOutsideCode(outValue, chunk =>
                {
                    foreach (var (did, defined) in
                             defines.OrderByDescending(kv => kv.Value.Length))
                        if (defined.Length > 0)
                            chunk = chunk.Replace(defined, $"[[h:{did}]]");
                    return chunk;
                });
            return outValue;
        }
        var parts = SplitMarkdown(text);
        var sections = new List<JsonSection>();
        for (var i = 0; i < parts.Count; i++)
        {
            var (level, title, body, markedId) = parts[i];
            string id;
            if (!freshIds && markedId != null) id = markedId;
            else if (!freshIds && i < reuse.Count && reuse[i] != null) id = reuse[i]!;
            else { id = NewId(taken); }
            if (sections.Any(s => s.Id == id))
                throw new HashIdException($"duplicate id [{id}] in {mdFile}");
            taken.Add(id);
            sections.Add(new JsonSection(id, level, Prepare(title), Prepare(body)));
        }
        SaveJsonDocument(jsonFile,
            new JsonDocument(AudienceOf(text) ?? "agent", sections));
        Console.WriteLine(
            $"converted {mdFile} -> {jsonFile}: {sections.Count} sections");
        return 0;
    }

    // render: JSON original -> markdown on stdout, headings
    // carrying their hash comments, define references as [[h:id]].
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
