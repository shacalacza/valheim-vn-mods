using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Mono.Cecil;

// ValheimVN Updater - preloader swapper.
//
// Runs in BepInEx's preloader phase (before any plugin assembly is loaded),
// so target DLLs are never locked. Applies the staged update plan written
// by the Updater plugin: for every entry it verifies the staged file's
// SHA256, backs up the current target next to itself, then replaces it.
// Any failure skips that entry and keeps the installed file untouched;
// this class must never throw (a broken swapper must not brick startup).
public static class Swapper
{
    private static bool _done;

    // BepInEx patcher convention: static Initialize() runs once before
    // game assemblies are patched (and long before plugins load).
    public static void Initialize()
    {
        if (_done) return;
        _done = true;
        try
        {
            string root = FindBepInExRoot();
            if (root == null) return;
            Action<string> log = msg =>
            {
                try { Console.WriteLine("[ValheimVN Swapper] " + msg); } catch { }
                try
                {
                    string dir = Path.Combine(root, "cache", "valheimvn-updates");
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "swapper.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine);
                }
                catch { }
            };
            RunSwap(root, log);
        }
        catch { /* never break startup */ }
    }

    // BepInEx patcher convention: patch delegate (no-op; we only swap files).
    public static void Patch(ref AssemblyDefinition assembly)
    {
    }

    // BepInEx patcher convention: report the patcher as active.
    public static IEnumerable<string> TargetDLLs()
    {
        return new[] { "assembly_valheim" };
    }

    internal static string FindBepInExRoot()
    {
        try
        {
            string loc = typeof(Swapper).Assembly.Location;
            string dir = string.IsNullOrEmpty(loc) ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(loc);
            for (int i = 0; i < 6 && dir != null; i++)
            {
                if (string.Equals(Path.GetFileName(dir), "BepInEx", StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(Path.Combine(dir, "patchers")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
        return null;
    }

    // Core swap logic, isolated for standalone testing.
    // Returns the number of files applied.
    public static int RunSwap(string bepinexRoot, Action<string> log)
    {
        log = log ?? (m => { });
        int applied = 0;
        string stagingDir = Path.Combine(bepinexRoot, "cache", "valheimvn-updates");
        string planPath = Path.Combine(stagingDir, "plan.json");
        if (!File.Exists(planPath)) return 0;

        List<PlanEntry> entries;
        try
        {
            entries = ParsePlan(File.ReadAllText(planPath));
        }
        catch (Exception ex)
        {
            log($"plan.json unreadable ({ex.Message}); discarding plan.");
            try { File.Delete(planPath); } catch { }
            return 0;
        }

        string rootFull = Path.GetFullPath(bepinexRoot);
        var remaining = new List<PlanEntry>();
        foreach (PlanEntry e in entries)
        {
            if (!TryApply(rootFull, stagingDir, e, log))
                remaining.Add(e);
            else
                applied++;
        }

        try
        {
            if (remaining.Count == 0)
            {
                File.Delete(planPath);
            }
            else
            {
                File.WriteAllText(planPath, WritePlan(remaining));
            }
        }
        catch (Exception ex)
        {
            log($"failed to rewrite plan.json: {ex.Message}");
        }
        return applied;
    }

    private static bool TryApply(string rootFull, string stagingDir, PlanEntry e, Action<string> log)
    {
        try
        {
            if (e == null || string.IsNullOrEmpty(e.target) || string.IsNullOrEmpty(e.staged)
                || string.IsNullOrEmpty(e.sha256))
            {
                log("skipping malformed plan entry.");
                return false;
            }
            string stagedName = Path.GetFileName(e.staged);
            string stagedPath = Path.Combine(stagingDir, stagedName);
            string targetPath = Path.GetFullPath(Path.Combine(rootFull, e.target.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                log($"refusing target outside BepInEx root: {e.target}");
                return false;
            }
            if (!File.Exists(stagedPath))
            {
                log($"staged file missing for {e.target}; keeping installed file.");
                return false;
            }
            string actual = Sha256File(stagedPath);
            if (!string.Equals(actual, e.sha256, StringComparison.OrdinalIgnoreCase))
            {
                log($"hash mismatch for staged {stagedName} (want {e.sha256}, got {actual}); refusing swap.");
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
            string shortSha = e.sha256.Length >= 8 ? e.sha256.Substring(0, 8) : e.sha256;
            if (File.Exists(targetPath))
            {
                string backup = targetPath + ".bak-" + shortSha;
                if (!File.Exists(backup))
                {
                    try { File.Copy(targetPath, backup); } catch { }
                }
            }
            string tmp = targetPath + ".new-swap";
            File.Copy(stagedPath, tmp, true);
            if (File.Exists(targetPath)) File.Delete(targetPath);
            File.Move(tmp, targetPath);
            try { File.Delete(stagedPath); } catch { }
            log($"applied update: {e.target} (sha256 {shortSha})");
            return true;
        }
        catch (Exception ex)
        {
            log($"swap failed for '{e?.target}': {ex.Message}");
            return false;
        }
    }

    internal static string Sha256File(string path)
    {
        using (FileStream fs = File.OpenRead(path))
        using (SHA256 sha = SHA256.Create())
        {
            byte[] h = sha.ComputeHash(fs);
            return BitConverter.ToString(h).Replace("-", "").ToLowerInvariant();
        }
    }

    // --- plan.json (de)serialization (field-order tolerant, no JSON lib) ---

    internal class PlanEntry
    {
        public string target;
        public string staged;
        public string sha256;
    }

    private static List<PlanEntry> ParsePlan(string json)
    {
        var list = new List<PlanEntry>();
        // Extract each {...} object inside "files": [ ... ]
        int start = json.IndexOf("\"files\"", StringComparison.Ordinal);
        int arrStart = start >= 0 ? json.IndexOf('[', start) : json.IndexOf('[', 0);
        if (arrStart < 0) return list;
        int depth = 0;
        int objStart = -1;
        for (int i = arrStart; i < json.Length; i++)
        {
            char c = json[i];
            if (c == '{')
            {
                if (depth == 0) objStart = i;
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0 && objStart >= 0)
                {
                    string obj = json.Substring(objStart, i - objStart + 1);
                    list.Add(new PlanEntry
                    {
                        target = ExtractString(obj, "target"),
                        staged = ExtractString(obj, "staged"),
                        sha256 = ExtractString(obj, "sha256"),
                    });
                    objStart = -1;
                }
            }
        }
        return list;
    }

    private static string ExtractString(string obj, string key)
    {
        string pat = "\"" + key + "\"";
        int i = obj.IndexOf(pat, StringComparison.Ordinal);
        if (i < 0) return null;
        int colon = obj.IndexOf(':', i + pat.Length);
        if (colon < 0) return null;
        int q1 = obj.IndexOf('"', colon);
        if (q1 < 0) return null;
        int q2 = obj.IndexOf('"', q1 + 1);
        if (q2 < 0) return null;
        return obj.Substring(q1 + 1, q2 - q1 - 1);
    }

    private static string WritePlan(List<PlanEntry> entries)
    {
        var parts = new List<string>();
        foreach (PlanEntry e in entries)
        {
            parts.Add("    { \"target\": \"" + Escape(e.target) + "\", \"staged\": \"" + Escape(e.staged)
                + "\", \"sha256\": \"" + Escape(e.sha256) + "\" }");
        }
        return "{ \"files\": [\n" + string.Join(",\n", parts) + "\n] }\n";
    }

    private static string Escape(string s)
    {
        if (s == null) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
