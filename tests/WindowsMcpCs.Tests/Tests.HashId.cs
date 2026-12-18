using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// HashId JSON-document tests: markdown -> JSON original (order +
/// sections keyed by hash) -> markdown with heading hash comments
/// round-trip identity, notation never entering title/body, ko/en
/// sharing hashes via --pair, define stored as [[h:id]] in JSON and
/// kept visible as [[h:id]] in rendered markdown, user-document
/// conversion, registry update/check/get over
/// JSON documents. No desktop required.
/// </summary>
public static class HashIdTests
{
    private static int _failures;

    private static void Check(string name, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")} hashid: {name} {detail}");
        if (!condition) _failures++;
    }

    private static (int Code, string Out) RunHash(params string[] args)
    {
        var oldOut = Console.Out;
        var oldError = Console.Error;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        Console.SetError(writer);
        try
        {
            var code = global::HashId.HashIdTool.Run(args);
            return (code, writer.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }

    public static int Run()
    {
        _failures = 0;
        var tmp = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            "windowsmcpcs-hashid-tests-" + Guid.NewGuid().ToString("N")));
        try
        {
            var root = tmp.FullName;
            var repo = Path.Combine(root, "repo");
            Directory.CreateDirectory(repo);
            var registry = Path.Combine(root, "hash-registry");
            Directory.CreateDirectory(registry);
            File.WriteAllText(Path.Combine(registry, "config.json"),
                "{\"repositories\":{\"repo\":\"../repo\"}}");
            string[] Reg(params string[] rest) =>
                ["--registry-root", registry, .. rest];

            var md = "# Title\n\nintro line\n\n## First\n\nbody one\n\n" +
                     "```\n## not a heading\n```\n\n## Second\n\nbody two\n";
            var koMd = Path.Combine(repo, "doc.ko.md");
            var koJson = Path.Combine(repo, "doc.ko.hash.json");
            File.WriteAllText(koMd, md, new UTF8Encoding(false));

            var (convertCode, _) = RunHash(Reg("convert", koMd, koJson));
            Check("convert markdown to json", convertCode == 0 && File.Exists(koJson));
            var doc = JsonNode.Parse(File.ReadAllText(koJson))!.AsObject();
            var order = doc["order"]!.AsArray()
                .Select(n => n!.GetValue<string>()).ToList();
            Check("json order and sections",
                doc["format"]!.GetValue<string>() == "hash-document/1" &&
                order.Count == 3 &&
                doc["sections"]!.AsObject().Count == 3,
                string.Join(",", order));

            var (renderCode, rendered) = RunHash(Reg("render", koJson));
            var clean = md
                .Replace("# Title\n", $"<!-- h:{order[0]} -->\n# Title\n")
                .Replace("## First\n", $"<!-- h:{order[1]} -->\n## First\n")
                .Replace("## Second\n", $"<!-- h:{order[2]} -->\n## Second\n");
            Check("render carries heading hash comments",
                renderCode == 0 && rendered == clean,
                rendered == clean ? "" : $"rendered=[{rendered}]");

            // Round-trip: rendered markdown converts back to the same
            // hashes, notation never enters title/body, and a second
            // round-trip is identical (no accumulation).
            File.WriteAllText(koMd, rendered, new UTF8Encoding(false));
            var (backCode, _) = RunHash(Reg("convert", koMd, koJson));
            var backDoc = JsonNode.Parse(File.ReadAllText(koJson))!.AsObject();
            var backOrder = backDoc["order"]!.AsArray()
                .Select(n => n!.GetValue<string>()).ToList();
            Check("round-trip keeps hashes, notation not in json",
                backCode == 0 && backOrder.SequenceEqual(order) &&
                !File.ReadAllText(koJson).Contains("<!-- h:"),
                string.Join(",", backOrder));
            var (_, renderedAgain) = RunHash(Reg("render", koJson));
            Check("round-trip markdown-json-markdown identity",
                renderedAgain == rendered);

            // Title changed by hand: heading hash still wins.
            File.WriteAllText(koMd,
                rendered.Replace("## First", "## Renamed"),
                new UTF8Encoding(false));
            var (renameCode, _) = RunHash(Reg("convert", koMd, koJson));
            var renameDoc = JsonNode.Parse(File.ReadAllText(koJson))!.AsObject();
            var renameOrder = renameDoc["order"]!.AsArray()
                .Select(n => n!.GetValue<string>()).ToList();
            Check("hash kept when title changed",
                renameCode == 0 && renameOrder.SequenceEqual(order) &&
                renameDoc["sections"]!.AsObject()[order[1]]!["title"]!
                    .GetValue<string>() == "Renamed",
                string.Join(",", renameOrder));
            File.WriteAllText(koMd, rendered, new UTF8Encoding(false));
            RunHash(Reg("convert", koMd, koJson));

            // ko/en same section, same hash via --pair
            var enMd = Path.Combine(repo, "doc.md");
            var enJson = Path.Combine(repo, "doc.hash.json");
            File.WriteAllText(enMd,
                "# Title EN\n\nintro\n\n## First EN\n\none\n\n## Second EN\n\ntwo\n",
                new UTF8Encoding(false));
            var (pairCode, _) = RunHash(Reg("convert", enMd, enJson, "--pair", koJson));
            var enDoc = JsonNode.Parse(File.ReadAllText(enJson))!.AsObject();
            var enOrder = enDoc["order"]!.AsArray()
                .Select(n => n!.GetValue<string>()).ToList();
            Check("ko/en share hashes via pair",
                pairCode == 0 && enOrder.SequenceEqual(order),
                string.Join(",", enOrder));

            // define substitution uses [[h:id]] and renders back clean
            var (defineCode, defineOut) = RunHash(Reg(
                "define", "--repo", "repo", "body one"));
            var defineId = defineOut.Trim();
            Check("define", defineCode == 0 && defineId.Length == 6, defineId);
            var (subCode, _) = RunHash(Reg(
                "convert", koMd, koJson, "--substitute"));
            var subText = File.ReadAllText(koJson);
            Check("substitute notation [[h:id]]",
                subCode == 0 && subText.Contains($"[[h:{defineId}]]") &&
                !subText.Contains($"[[{defineId}]]"));
            var (_, renderedSub) = RunHash(Reg("render", koJson));
            var cleanSub = clean.Replace("body one", $"[[h:{defineId}]]");
            Check("render keeps define hash visible, value not expanded",
                renderedSub == cleanSub,
                renderedSub == cleanSub ? "" : renderedSub);

            // Round-trip with define reference: identical, and the
            // notation never accumulates in title/body.
            File.WriteAllText(koMd, renderedSub, new UTF8Encoding(false));
            var (subBackCode, _) = RunHash(Reg("convert", koMd, koJson));
            var (_, renderedSub2) = RunHash(Reg("render", koJson));
            Check("define reference round-trip identity",
                subBackCode == 0 && renderedSub2 == renderedSub);

            // Unknown hash reference: check reports it as a problem.
            File.WriteAllText(koMd,
                renderedSub.Replace($"[[h:{defineId}]]", "[[h:ffffff]]"),
                new UTF8Encoding(false));
            RunHash(Reg("convert", koMd, koJson));
            RunHash(Reg("update"));
            var (unknownRefCode, unknownRefOut) = RunHash(Reg("check"));
            Check("check reports unknown hash reference",
                unknownRefCode != 0 &&
                unknownRefOut.Contains("unknown reference [[h:ffffff]]"),
                unknownRefOut.Trim());
            File.WriteAllText(koMd, renderedSub, new UTF8Encoding(false));
            RunHash(Reg("convert", koMd, koJson));
            RunHash(Reg("update"));

            // Notation inside code is literal, not notation.
            var codeMd = Path.Combine(repo, "code.ko.md");
            var codeJson = Path.Combine(repo, "code.ko.hash.json");
            File.WriteAllText(codeMd,
                "# Code\n\n`[[h:ffffff]]`\n\n" +
                "```\n## not a heading <!-- h:ffffff -->\n```\n",
                new UTF8Encoding(false));
            var (codeCode, _) = RunHash(Reg("convert", codeMd, codeJson));
            Check("notation in code ignored",
                codeCode == 0 &&
                File.ReadAllText(codeJson).Contains("[[h:ffffff]]"));
            File.Delete(codeMd);
            File.Delete(codeJson);

            // registry update/check/get over JSON documents
            File.Delete(koMd);
            File.Delete(enMd);
            var (updateCode, updateOut) = RunHash(Reg("update"));
            Check("update from json documents",
                updateCode == 0 && updateOut.Contains("updated: 3 sections"),
                updateOut.Trim());
            var (checkCode, checkOut) = RunHash(Reg("check"));
            Check("check json documents",
                checkCode == 0 && checkOut.Contains("0 problems"),
                checkOut.Trim());
            var (getCode, getOut) = RunHash(Reg("get", order[2]));
            Check("get section title and body",
                getCode == 0 && getOut.Contains($"<!-- h:{order[2]} -->\n## Second") &&
                getOut.Contains("body two"),
                getOut.Trim());

            // registry caches plain location only per hash
            var regPath = Path.Combine(registry, "repo", "agent", "registry.json");
            var reg = JsonNode.Parse(File.ReadAllText(regPath))!.AsObject();
            var entry = reg["section"]!.AsObject()[order[2]]!.AsObject();
            Check("registry caches repository and document only",
                entry["repository"]!.GetValue<string>() == "repo" &&
                entry["document"]!.GetValue<string>() == "doc.ko.hash.json" &&
                entry.Count == 2 && !entry.ContainsKey("index") &&
                !reg.ContainsKey("order"),
                entry.ToJsonString());
            Check("registry define holds no location strings",
                reg["define"]!.AsObject().All(kv =>
                    kv.Value!.GetValue<string>() is not ("repo" or "doc.ko.hash.json" or "Second")));

            // unknown hash is an explicit error
            var (unknownCode, _) = RunHash(Reg("get", "ffffff"));
            Check("get unknown hash errors", unknownCode != 0);

            // registry regeneration from scratch rebuilds the cache
            File.Delete(regPath);
            var (regenCode, _) = RunHash(Reg("update"));
            var (getAgainCode, getAgainOut) = RunHash(Reg("get", order[2]));
            Check("registry regeneration restores get body",
                regenCode == 0 && File.Exists(regPath) &&
                getAgainCode == 0 && getAgainOut.Contains("body two"),
                getAgainOut.Trim());

            // check reports a section whose body is empty in both pair
            // documents, with no sync or stale-registry noise. Restore
            // the define lost with the deleted registry first.
            var (restoreDefineCode, _) = RunHash(Reg(
                "define", "--repo", "repo", "--id", defineId, "body one"));
            foreach (var path in new[] { koJson, enJson })
            {
                var pairDoc = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                pairDoc["order"]!.AsArray().Add("abc123");
                pairDoc["sections"]!.AsObject()["abc123"] = new JsonObject
                {
                    ["level"] = 2,
                    ["title"] = "Empty",
                    ["body"] = " \n",
                };
                File.WriteAllText(path, pairDoc.ToJsonString(),
                    new UTF8Encoding(false));
            }
            var (emptyUpdateCode, _) = RunHash(Reg("update"));
            var (emptyCheckCode, emptyCheckOut) = RunHash(Reg("check"));
            Check("check reports empty section",
                restoreDefineCode == 0 && emptyUpdateCode == 0 &&
                emptyCheckCode != 0 &&
                emptyCheckOut.Contains("empty section [abc123]") &&
                emptyCheckOut.Contains("2 problems"),
                emptyCheckOut.Trim());

            // heading-less first section: standalone hash comment
            var preMd = Path.Combine(repo, "pre.ko.md");
            var preJson = Path.Combine(repo, "pre.ko.hash.json");
            File.WriteAllText(preMd, "preamble\n\n# Head\n\nbody\n",
                new UTF8Encoding(false));
            RunHash(Reg("convert", preMd, preJson));
            var (_, preRendered) = RunHash(Reg("render", preJson));
            File.WriteAllText(preMd, preRendered, new UTF8Encoding(false));
            var (preBackCode, _) = RunHash(Reg("convert", preMd, preJson));
            var (_, preRendered2) = RunHash(Reg("render", preJson));
            Check("heading-less section round-trip identity",
                preBackCode == 0 && preRendered2 == preRendered &&
                !File.ReadAllText(preJson).Contains("<!-- h:"),
                preRendered.Replace("\n", "|"));
            File.Delete(preMd);
            File.Delete(preJson);

            // user documents convert too, with heading hashes
            var userMd = Path.Combine(repo, "user.ko.md");
            var userJson = Path.Combine(repo, "user.ko.hash.json");
            File.WriteAllText(userMd,
                "# User\n\n> 대상: 사용자용 문서입니다.\n\n## A\n\nx\n",
                new UTF8Encoding(false));
            var (userCode, _) = RunHash(Reg("convert", userMd, userJson));
            var (_, userRendered) = RunHash(Reg("render", userJson));
            Check("user document converts with heading hashes",
                userCode == 0 && userRendered.Contains("<!-- h:") &&
                userRendered.Contains("# User"));
            File.Delete(userMd);
            File.Delete(userJson);

            // assign gives fresh ids
            File.WriteAllText(enMd, "# T\n\n## A\n\nx\n",
                new UTF8Encoding(false));
            var (assignCode, _) = RunHash(Reg(
                "assign", enMd, Path.Combine(repo, "fresh.hash.json")));
            Check("assign fresh ids convert", assignCode == 0);
        }
        finally
        {
            try { tmp.Delete(recursive: true); } catch { }
        }
        return _failures;
    }
}
