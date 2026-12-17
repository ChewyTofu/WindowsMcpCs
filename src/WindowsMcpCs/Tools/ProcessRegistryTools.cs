using System.Diagnostics;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Tools;

/// <summary>Port of process/service.py (list/kill).</summary>
internal static class ProcessService
{
    private const double CpuSampleSeconds = 0.25;

    private sealed record ProcInfo(int Pid, string Name, double Cpu,
        double MemMb);

    private static readonly HashSet<string> NoExeSuffix = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Secure System", "Memory Compression",
        "Idle", "System Idle Process",
    };

    private static string ImageName(Process process)
    {
        try
        {
            var path = WinNative.ProcessImagePath(process.Id);
            if (!string.IsNullOrEmpty(path))
                return Path.GetFileName(path);
        }
        catch { /* fall through */ }
        var name = process.ProcessName;
        if (name.Length == 0) return "Unknown";
        return NoExeSuffix.Contains(name) || name.Contains(' ')
            ? name
            : name + ".exe";
    }

    public static string ListProcesses(string? name, string sortBy, int limit)
    {
        if (limit < 1)
            throw new ArgumentException(
                $"limit must be at least 1, got {limit}");

        var candidates = new List<(Process Process, TimeSpan CpuStart)>();
        foreach (var process in Process.GetProcesses())
        {
            if (process.Id == 0) continue; // System Idle Process
            TimeSpan cpu = TimeSpan.Zero;
            try { cpu = process.TotalProcessorTime; }
            catch { /* access denied: cpu stays 0 */ }
            candidates.Add((process, cpu));
        }
        var started = Stopwatch.StartNew();
        Thread.Sleep(TimeSpan.FromSeconds(CpuSampleSeconds));
        var elapsed = started.Elapsed.TotalSeconds;

        var procs = new List<ProcInfo>();
        foreach (var (process, cpuStart) in candidates)
        {
            try
            {
                double memMb;
                try
                {
                    memMb = process.WorkingSet64 / (1024.0 * 1024.0);
                }
                catch
                {
                    memMb = 0;
                }
                double cpu;
                try
                {
                    cpu = (process.TotalProcessorTime - cpuStart)
                        .TotalSeconds / elapsed * 100.0;
                }
                catch
                {
                    cpu = 0;
                }
                procs.Add(new ProcInfo(process.Id, ImageName(process),
                    cpu, Math.Round(memMb, 1)));
            }
            catch
            {
                // Process exited during sampling.
            }
            finally
            {
                process.Dispose();
            }
        }

        if (!string.IsNullOrEmpty(name))
            procs = FilterByName(procs, name);
        procs = sortBy switch
        {
            "cpu" => procs.OrderByDescending(p => p.Cpu).ToList(),
            "name" => procs.OrderBy(p => p.Name.ToLowerInvariant(),
                StringComparer.Ordinal).ToList(),
            _ => procs.OrderByDescending(p => p.MemMb).ToList(),
        };
        procs = procs.Take(limit).ToList();
        if (procs.Count == 0)
            return $"No processes found" +
                   $"{(string.IsNullOrEmpty(name) ? "" : $" matching {name}")}.";
        var rows = procs.Select(p => new[]
        {
            p.Pid.ToString(),
            p.Name,
            $"{p.Cpu.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}%",
            $"{p.MemMb.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} MB",
        }).ToList();
        return $"Processes ({procs.Count} shown):\n" +
               TabulateSimple(["PID", "Name", "CPU%", "Memory"], rows);
    }

    /// <summary>tabulate tablefmt="simple": two-space column gaps, dashes
    /// under the header, numeric columns right-aligned.</summary>
    internal static string TabulateSimple(string[] headers,
        List<string[]> rows)
    {
        var widths = headers.Select((h, i) =>
            Math.Max(h.Length, rows.Max(r => r[i].Length))).ToArray();
        bool RightAlign(int col) => rows.All(r =>
            Regex.IsMatch(r[col], @"^-?[\d,]*\.?\d+%?$"));
        string FormatRow(string[] cells) => string.Join("  ",
            cells.Select((cell, i) => RightAlign(i)
                ? cell.PadLeft(widths[i])
                : cell.PadRight(widths[i]))).TrimEnd();
        var lines = new List<string>
        {
            FormatRow(headers),
            string.Join("  ", widths.Select(w => new string('-', w))),
        };
        lines.AddRange(rows.Select(FormatRow));
        return string.Join("\n", lines);
    }

    private static List<ProcInfo> FilterByName(List<ProcInfo> procs,
        string name)
    {
        var query = name.Trim().ToLowerInvariant();
        var stem = query.EndsWith(".exe") ? query[..^4] : query;
        var exact = procs.Where(p => stem.Length > 0 &&
            p.Name.ToLowerInvariant().Contains(stem)).ToList();
        if (exact.Count > 0) return exact;
        return procs.Where(p =>
            FuzzyPartialRatio(query, p.Name.ToLowerInvariant()) > 60)
            .ToList();
    }

    /// <summary>thefuzz fuzz.partial_ratio: best SequenceMatcher ratio of
    /// the shorter string against substrings of the longer, 0-100.</summary>
    internal static double FuzzyPartialRatio(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (longer.Contains(shorter)) return 100;
        var best = 0.0;
        for (var i = 0; i + shorter.Length <= longer.Length; i++)
        {
            var ratio = SequenceRatio(shorter,
                longer.Substring(i, shorter.Length));
            if (ratio > best) best = ratio;
            if (best >= 100) break;
        }
        return best;
    }

    /// <summary>difflib SequenceMatcher.ratio() * 100.</summary>
    internal static double SequenceRatio(string a, string b)
    {
        if (a.Length + b.Length == 0) return 100;
        var matches = MatchingBlocks(a, 0, a.Length, b, 0, b.Length);
        return 2.0 * matches / (a.Length + b.Length) * 100.0;
    }

    private static int MatchingBlocks(string a, int aLo, int aHi,
        string b, int bLo, int bHi)
    {
        // Longest contiguous matching block, then recurse on both sides.
        var bestI = aLo;
        var bestJ = bLo;
        var bestSize = 0;
        var j2len = new Dictionary<int, int>();
        for (var i = aLo; i < aHi; i++)
        {
            var newJ2Len = new Dictionary<int, int>();
            for (var j = bLo; j < bHi; j++)
            {
                if (a[i] != b[j]) continue;
                var k = (j > bLo && j2len.TryGetValue(j - 1, out var prev)
                    ? prev : 0) + 1;
                newJ2Len[j] = k;
                if (k > bestSize)
                {
                    bestI = i - k + 1;
                    bestJ = j - k + 1;
                    bestSize = k;
                }
            }
            j2len = newJ2Len;
        }
        if (bestSize == 0) return 0;
        return bestSize +
               MatchingBlocks(a, aLo, bestI, b, bLo, bestJ) +
               MatchingBlocks(a, bestI + bestSize, aHi,
                   b, bestJ + bestSize, bHi);
    }

    public static string KillProcess(string? name, int? pid, bool force)
    {
        if (pid == null && name == null)
            return "Error: Provide either pid or name parameter for kill mode.";
        var killed = new List<string>();
        if (pid != null)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(pid.Value);
            }
            catch (ArgumentException)
            {
                return $"No process with PID {pid} found.";
            }
            using (process)
            {
                var pname = ImageName(process);
                // psutil terminate() and kill() are both TerminateProcess
                // on Windows; only the wording differs.
                if (!WinNative.TerminateByPid(pid.Value))
                {
                    return process.HasExited
                        ? $"No process with PID {pid} found."
                        : $"Access denied to kill PID {pid}. Try running " +
                          "as administrator.";
                }
                killed.Add($"{pname} (PID {pid})");
            }
        }
        else
        {
            var wanted = name!.ToLowerInvariant();
            var targets = wanted.EndsWith(".exe")
                ? new HashSet<string> { wanted }
                : new HashSet<string> { wanted, wanted + ".exe" };
            foreach (var entry in WinNative.SnapshotProcesses())
            {
                if (!targets.Contains(entry.Name.ToLowerInvariant()))
                    continue;
                if (WinNative.TerminateByPid(entry.Pid))
                    killed.Add($"{entry.Name} (PID {entry.Pid})");
            }
        }
        if (killed.Count == 0)
            return $"No process matching \"{name}\" found or access denied.";
        return $"{(force ? "Force killed" : "Terminated")}: " +
               string.Join(", ", killed);
    }
}

/// <summary>
/// Port of registry/service.py: same PowerShell provider scripts, literal
/// paths, stored-value formatting (ExpandString unexpanded, Binary as .reg
/// hex, DWord/QWord unsigned).
/// </summary>
internal static class RegistryService
{
    private static readonly HashSet<string> AllowedTypes =
    [
        "String", "ExpandString", "Binary", "DWord", "MultiString", "QWord",
    ];

    private static readonly Dictionary<string, string> Hives = new()
    {
        ["HKLM"] = "HKEY_LOCAL_MACHINE",
        ["HKCU"] = "HKEY_CURRENT_USER",
        ["HKCR"] = "HKEY_CLASSES_ROOT",
        ["HKU"] = "HKEY_USERS",
        ["HKCC"] = "HKEY_CURRENT_CONFIG",
    };

    private static readonly Regex HivePrefix = new(
        @"^(?<hive>HKLM|HKCU|HKCR|HKU|HKCC|HKEY_LOCAL_MACHINE|" +
        @"HKEY_CURRENT_USER|HKEY_CLASSES_ROOT|HKEY_USERS|" +
        @"HKEY_CURRENT_CONFIG):?(?=[\\/]|$)",
        RegexOptions.IgnoreCase);

    private static readonly string[] RegistryPrefixes =
        ["hklm:", "hkcu:", "registry::", @"microsoft.powershell.core\registry::"];

    internal static bool HasDotSegment(string path) =>
        path.Split(['\\', '/']).Any(seg => seg is "." or "..");

    internal static string? RegistryPath(string path)
    {
        if (HasDotSegment(path)) return null;
        var p = path;
        var match = HivePrefix.Match(path);
        if (match.Success)
        {
            var hive = match.Groups["hive"].Value.ToUpperInvariant();
            var rest = p[match.Length..];
            if (hive is "HKLM" or "HKCU")
                p = rest.Length > 0 ? $"{hive}:{rest}" : $@"{hive}:\";
            else
                p = $"Registry::{Hives.GetValueOrDefault(hive, hive)}{rest}";
        }
        if (!RegistryPrefixes.Any(prefix =>
                p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return null;
        return p;
    }

    internal static bool IsHiveRoot(string psPath)
    {
        var p = psPath.Replace('/', '\\').TrimEnd('\\');
        var low = p.ToLowerInvariant();
        if (low is "hklm:" or "hkcu:") return true;
        foreach (var prefix in new[]
                 { @"microsoft.powershell.core\registry::", "registry::" })
        {
            if (low.StartsWith(prefix))
                return !p[prefix.Length..].Trim('\\').Contains('\\');
        }
        return false;
    }

    private static string NotARegistryPath(string path) =>
        HasDotSegment(path)
            ? $"Error: {PyText.Repr(path)} has a \".\" or \"..\" segment. " +
              "Name the key directly, without relative segments."
            : $"Error: {PyText.Repr(path)} is not a registry path. Start it " +
              "with a hive, e.g. \"HKCU:\\Software\\MyApp\" or " +
              "\"HKLM:\\SOFTWARE\\Microsoft\".";

    private const string StoredValue =
        "$kind = $key.GetValueKind($name); " +
        "$value = $key.GetValue($name, $null, 'DoNotExpandEnvironmentNames'); " +
        "switch ($kind) { " +
        "'DWord' { $value = [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$value), 0) } " +
        "'QWord' { $value = [BitConverter]::ToUInt64([BitConverter]::GetBytes([long]$value), 0) } }; " +
        "if ($value -is [byte[]]) { " +
        "$length = $value.Count; $bytes = $value; " +
        "if ($byteLimit -and $length -gt $byteLimit) { $bytes = $value[0..($byteLimit - 1)] }; " +
        "$value = 'hex:' + (($bytes | ForEach-Object { $_.ToString('x2') }) -join ','); " +
        "if ($bytes.Count -lt $length) { $value += \",... ($length bytes)\" } }; ";

    private static async Task<(string, long)> Run(string command) =>
        await PowerShellRunner.ExecuteAsync(command);

    public static async Task<string> GetValue(string path, string name)
    {
        var psPath = RegistryPath(path);
        if (psPath == null) return NotARegistryPath(path);
        var qPath = PowerShellRunner.PsQuote(psPath);
        var qName = PowerShellRunner.PsQuote(name);
        var command =
            $"$key = Get-Item -LiteralPath {qPath} -ErrorAction Stop; " +
            $"$name = {qName}; $names = $key.GetValueNames(); " +
            $"if ($name -eq '(default)' -and $names -notcontains $name) {{ $name = '' }}; " +
            $"if ($names -notcontains $name) {{ throw ('Property ' + {qName} + " +
            $"' does not exist at path ' + {qPath} + '.') }}; " +
            StoredValue +
            "if ($kind -eq 'MultiString') { $value = $value -join \"`n\" }; " +
            "Write-Output \"$kind\"; Write-Output \"$value\"";
        var (response, status) = await Run(command);
        if (status != 0)
            return $"Error reading registry: {response.Trim()}";
        var newline = response.IndexOf('\n');
        var kind = newline < 0 ? response : response[..newline];
        var value = newline < 0 ? "" : response[(newline + 1)..];
        if (value.EndsWith('\n')) value = value[..^1];
        if (value.EndsWith('\r')) value = value[..^1];
        return $"Registry value [{path}] \"{name}\" (type: {kind.Trim()}) = {value}";
    }

    internal static List<int> ParseBinary(string value)
    {
        var text = value.Trim();
        var numberBase = 10;
        if (text.StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
            numberBase = 16;
        }
        var result = new List<int>();
        foreach (var token in Regex.Split(text, @"[\s,]+"))
        {
            if (token.Length == 0) continue;
            var digits = token;
            var tokenBase = numberBase;
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                digits = token[2..];
                tokenBase = 16;
            }
            int parsed;
            try
            {
                parsed = Convert.ToInt32(digits, tokenBase);
            }
            catch
            {
                throw new ArgumentException($"{PyText.Repr(token)} is not a byte");
            }
            if (parsed is < 0 or > 255)
                throw new ArgumentException(
                    $"{PyText.Repr(token)} is outside 0-255");
            result.Add(parsed);
        }
        return result;
    }

    internal static string ValueExpression(string value, string regType)
    {
        if (regType == "Binary")
            return "([byte[]]@(" +
                   string.Join(",", ParseBinary(value)) + "))";
        if (regType == "MultiString")
            return "([string[]]@(" +
                   string.Join(",", SplitLines(value)
                       .Select(PowerShellRunner.PsQuote)) + "))";
        return PowerShellRunner.PsQuote(value);
    }

    /// <summary>Python str.splitlines().</summary>
    internal static List<string> SplitLines(string value)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or
                '\x1e' or '\x85' or '\u2028' or '\u2029')
            {
                lines.Add(value[start..i]);
                if (c == '\r' && i + 1 < value.Length && value[i + 1] == '\n')
                    i++;
                start = i + 1;
            }
        }
        if (start < value.Length) lines.Add(value[start..]);
        else if (value.Length == 0) { /* no lines */ }
        return lines;
    }

    public static async Task<string> SetValue(string path, string name,
        string value, string regType)
    {
        if (!AllowedTypes.Contains(regType))
            return $"Error: invalid registry type '{regType}'. Allowed: " +
                   string.Join(", ", AllowedTypes.OrderBy(t => t,
                       StringComparer.Ordinal));
        var psPath = RegistryPath(path);
        if (psPath == null) return NotARegistryPath(path);
        var qPath = PowerShellRunner.PsQuote(psPath);
        var qName = PowerShellRunner.PsQuote(name);
        string qValue;
        try
        {
            qValue = ValueExpression(value, regType);
        }
        catch (ArgumentException e)
        {
            return $"Error: invalid {regType} value {PyText.Repr(value)}: {e.Message}";
        }
        var command =
            $"if (-not (Test-Path -LiteralPath {qPath})) {{ New-Item -Path {qPath} -Force | Out-Null }}; " +
            $"Set-ItemProperty -LiteralPath {qPath} -Name {qName} -Value {qValue} -Type {regType} -Force";
        var (response, status) = await Run(command);
        if (status != 0)
            return $"Error writing registry: {response.Trim()}";
        return $"Registry value [{path}] \"{name}\" set to \"{value}\" " +
               $"(type: {regType}).";
    }

    public static async Task<string> DeleteEntry(string path, string? name)
    {
        var psPath = RegistryPath(path);
        if (psPath == null) return NotARegistryPath(path);
        var qPath = PowerShellRunner.PsQuote(psPath);
        if (name != null)
        {
            if (name.Length == 0)
                return "Error: name must not be empty. Omit name to delete " +
                       "the whole key.";
            var qName = PowerShellRunner.PsQuote(name);
            var command =
                $"$key = Get-Item -LiteralPath {qPath} -ErrorAction Stop; " +
                "try { " +
                $"$name = {qName}; $names = $key.GetValueNames(); " +
                "if ($name -eq '(default)' -and $names -notcontains $name) { $name = '' }; " +
                $"if ($names -notcontains $name) {{ throw ('Property ' + {qName} + " +
                $"' does not exist at path ' + {qPath} + '.') }}; " +
                "$writable = $key.OpenSubKey('', $true); " +
                $"if ($null -eq $writable) {{ throw ('Cannot open registry key ' + {qPath} + ' for writing.') }}; " +
                "try { $writable.DeleteValue($name, $true) } finally { $writable.Close() } " +
                "} finally { $key.Close() }";
            var (response, status) = await Run(command);
            if (status != 0)
                return $"Error deleting registry value: {response.Trim()}";
            return $"Registry value [{path}] \"{name}\" deleted.";
        }
        if (IsHiveRoot(psPath))
            return $"Error: {PyText.Repr(path)} is a whole hive. Name the " +
                   "key under it to delete.";
        var (resp, stat) = await Run(
            $"Remove-Item -LiteralPath {qPath} -Recurse -Force");
        if (stat != 0)
            return $"Error deleting registry key: {resp.Trim()}";
        return $"Registry key [{path}] deleted.";
    }

    private const int ListItemLimit = 256;

    public static async Task<string> ListKey(string path)
    {
        var psPath = RegistryPath(path);
        if (psPath == null) return NotARegistryPath(path);
        var qPath = PowerShellRunner.PsQuote(psPath);
        var command =
            $"$FormatEnumerationLimit = {ListItemLimit}; $byteLimit = {ListItemLimit}; " +
            $"$key = Get-Item -LiteralPath {qPath} -ErrorAction Stop; " +
            "$listed = [ordered]@{}; " +
            "foreach ($name in $key.GetValueNames()) { " +
            StoredValue +
            "$label = if ($name) { $name } else { '(default)' }; " +
            "$listed[\"$label ($kind)\"] = $value }; " +
            "$values = if ($listed.Count) { ([pscustomobject]$listed " +
            "| Format-List | Out-String -Width ([int]::MaxValue)).Trim() } else { '' }; " +
            $"$subkeys = (Get-ChildItem -LiteralPath {qPath} -ErrorAction SilentlyContinue | " +
            "Select-Object -ExpandProperty PSChildName) -join \"`n\"; " +
            "if ($values) { Write-Output \"Values:`n$values\" }; " +
            "if ($subkeys) { Write-Output \"`nSub-Keys:`n$subkeys\" }; " +
            "if (-not $values -and -not $subkeys) { Write-Output 'No values or sub-keys found.' }";
        var (response, status) = await Run(command);
        if (status != 0)
            return $"Error listing registry: {response.Trim()}";
        return $"Registry key [{path}]:\n{response.Trim()}";
    }
}
