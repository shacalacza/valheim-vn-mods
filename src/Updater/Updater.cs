using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Networking;

namespace ValheimVN.Updater
{
    // ValheimVN Updater.
    //
    // On startup this plugin fetches the update manifest from the
    // valheim-vn-mods GitHub repo, compares every managed file's SHA256
    // against the installed copy, and downloads + verifies any that
    // differ into a staging folder (BepInEx/cache/valheimvn-updates).
    // It NEVER overwrites a loaded DLL: the companion preloader patcher
    // (ValheimVNUpdater.Patcher) applies the staged plan at the next
    // boot, before any plugin assembly is loaded.
    //
    // Fail-open by design: network errors, bad manifests, hash mismatches
    // and disk problems are logged and skipped; the game always starts
    // with whatever is installed.
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class UpdaterPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "dev.valheim-vn.updater";
        public const string PluginName = "ValheimVN Updater";
        public const string PluginVersion = "1.0.0";

        private static ManualLogSource Log;
        private static ConfigEntry<bool> Enabled;
        private static ConfigEntry<string> ManifestUrl;

        private const int ManifestTimeoutSec = 15;
        private const int DownloadTimeoutSec = 120;
        private const long MaxFileBytes = 128L * 1024 * 1024;

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "If true, check the update manifest on startup and stage any changed dev mods.");
            ManifestUrl = Config.Bind("General", "ManifestUrl",
                "https://raw.githubusercontent.com/shacalacza/valheim-vn-mods/main/manifest.json",
                "URL of the update manifest (schema 1).");

            if (!Enabled.Value)
            {
                Log.LogInfo("Updater disabled by config.");
                return;
            }
            StartCoroutine(Run());
        }

        // ------------------------------------------------------------------
        // Manifest DTOs (JsonUtility)
        // ------------------------------------------------------------------

        [Serializable]
        private class Manifest
        {
            public int schema;
            public bool kill_switch;
            public ModEntry[] mods;
        }

        [Serializable]
        private class ModEntry
        {
            public string guid;
            public string version;
            public ManifestFile[] files;
        }

        [Serializable]
        private class ManifestFile
        {
            public string path;
            public string sha256;
            public long size;
            public string url;
        }

        [Serializable]
        private class PlanFile
        {
            public PlanEntry[] files;
        }

        [Serializable]
        private class PlanEntry
        {
            public string target;   // relative to BepInEx root, '/' separators
            public string staged;   // file name inside staging dir
            public string sha256;
        }

        // ------------------------------------------------------------------
        // Main flow
        // ------------------------------------------------------------------

        private static IEnumerator Run()
        {
            yield return new WaitForSecondsRealtime(3f);

            string bepinexRoot = GetBepInExRoot();
            string pluginRoot = SafeFullPath(Paths.PluginPath);
            string patcherRoot = SafeFullPath(Path.Combine(bepinexRoot ?? "", "patchers"));
            if (bepinexRoot == null || pluginRoot == null)
            {
                Log.LogWarning("Could not resolve BepInEx paths; skipping update check.");
                yield break;
            }
            string stagingDir = Path.Combine(bepinexRoot, "cache", "valheimvn-updates");

            Log.LogInfo("Checking for updates...");
            string manifestJson = null;
            yield return Fetch(ManifestUrl.Value, ManifestTimeoutSec, bytes => manifestJson = bytes == null ? null : System.Text.Encoding.UTF8.GetString(bytes));
            if (manifestJson == null)
            {
                Log.LogWarning("Manifest fetch failed; continuing with installed mods.");
                yield break;
            }

            Manifest manifest;
            try
            {
                manifest = JsonUtility.FromJson<Manifest>(manifestJson);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Manifest parse failed ({ex.Message}); skipping update check.");
                yield break;
            }

            if (manifest == null || manifest.schema != 1)
            {
                Log.LogWarning($"Unsupported manifest schema ({manifest?.schema}); skipping update check.");
                yield break;
            }
            if (manifest.kill_switch)
            {
                Log.LogInfo("Manifest kill_switch is ON; updates disabled.");
                yield break;
            }
            if (manifest.mods == null || manifest.mods.Length == 0)
            {
                Log.LogInfo("Manifest has no mods; nothing to do.");
                yield break;
            }

            var plan = LoadPlan(stagingDir);
            int stagedCount = 0;
            int upToDateCount = 0;

            foreach (ModEntry mod in manifest.mods)
            {
                if (mod == null || mod.files == null) continue;
                foreach (ManifestFile file in mod.files)
                {
                    bool staged = false;
                    yield return ProcessFile(mod, file, bepinexRoot, pluginRoot, patcherRoot, stagingDir, plan,
                        result => { staged = result; });
                    if (staged) stagedCount++;
                    else upToDateCount++;
                }
            }

            SavePlan(stagingDir, plan);

            if (stagedCount > 0)
                Log.LogInfo($"UpToDate: {upToDateCount} file(s) current. {stagedCount} update(s) staged - restart the game/server to apply them.");
            else
                Log.LogInfo($"UpToDate: all {upToDateCount} managed file(s) current.");
        }

        private static IEnumerator ProcessFile(ModEntry mod, ManifestFile file,
            string bepinexRoot, string pluginRoot, string patcherRoot, string stagingDir, List<PlanEntry> plan,
            Action<bool> reportStaged)
        {
            string target;
            if (!TryPrepare(mod, file, bepinexRoot, pluginRoot, patcherRoot, out target))
            {
                reportStaged(false);
                yield break;
            }

            Log.LogInfo($"Update available: {mod.guid} {mod.version} ({file.path}) - downloading...");
            byte[] data = null;
            yield return Fetch(file.url, DownloadTimeoutSec, bytes => data = bytes);

            bool staged = false;
            try
            {
                staged = FinalizeStage(mod, file, target, data, stagingDir, plan);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Update processing failed for '{file.path}': {ex.Message}");
            }
            reportStaged(staged);
        }

        // Synchronous validation + up-to-date check (no yields allowed in here).
        private static bool TryPrepare(ModEntry mod, ManifestFile file,
            string bepinexRoot, string pluginRoot, string patcherRoot, out string target)
        {
            target = null;
            if (file == null || string.IsNullOrEmpty(file.path) || string.IsNullOrEmpty(file.sha256)
                || string.IsNullOrEmpty(file.url))
            {
                Log.LogWarning($"Skipping malformed manifest entry (mod {mod?.guid}).");
                return false;
            }
            target = ResolveTarget(bepinexRoot, pluginRoot, patcherRoot, file.path);
            if (target == null)
            {
                Log.LogWarning($"Skipping '{file.path}': target outside plugins/patchers folder or invalid.");
                return false;
            }
            if (File.Exists(target) && IsReparsePoint(target))
            {
                Log.LogWarning($"Skipping '{file.path}': managed by symlink (Vortex) - update that the normal way.");
                return false;
            }
            string currentHash = File.Exists(target) ? Sha256File(target) : null;
            if (string.Equals(currentHash, file.sha256, StringComparison.OrdinalIgnoreCase))
                return false; // up to date
            return true;
        }

        // Synchronous verify + write staging (no yields allowed in here).
        private static bool FinalizeStage(ModEntry mod, ManifestFile file, string target,
            byte[] data, string stagingDir, List<PlanEntry> plan)
        {
            if (data == null)
            {
                Log.LogWarning($"Download failed for {file.path}; keeping installed version.");
                return false;
            }
            if (data.LongLength > MaxFileBytes)
            {
                Log.LogWarning($"Download for {file.path} exceeds size cap; refusing.");
                return false;
            }
            string actual = Sha256Bytes(data);
            if (!string.Equals(actual, file.sha256, StringComparison.OrdinalIgnoreCase))
            {
                Log.LogWarning($"Hash mismatch for {file.path} (want {file.sha256}, got {actual}); refusing staged file.");
                return false;
            }

            Directory.CreateDirectory(stagingDir);
            string stagedName = Sanitize(mod.guid) + "__" + Path.GetFileName(target);
            string stagedPath = Path.Combine(stagingDir, stagedName);
            string partPath = stagedPath + ".part";
            File.WriteAllBytes(partPath, data);
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
            File.Move(partPath, stagedPath);

            string rel = ToRelativeSlash(Path.GetDirectoryName(Path.GetDirectoryName(stagingDir)), target);
            // stagingDir is <root>/cache/valheimvn-updates; root is two levels up.
            plan.RemoveAll(p => string.Equals(p.target, rel, StringComparison.OrdinalIgnoreCase));
            plan.Add(new PlanEntry { target = rel, staged = stagedName, sha256 = file.sha256 });
            Log.LogInfo($"Staged update for {file.path} (sha256 {Short(file.sha256)}). It will be applied on next restart.");
            return true;
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static IEnumerator Fetch(string url, int timeoutSec, Action<byte[]> done)
        {
            byte[] result = null;
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = timeoutSec;
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success)
                {
                    result = req.downloadHandler.data;
                }
                else
                {
                    Log.LogWarning($"GET {url} failed: {req.error}");
                }
            }
            done(result);
        }

        private static string GetBepInExRoot()
        {
            try
            {
                string pluginPath = Paths.PluginPath;
                DirectoryInfo parent = Directory.GetParent(SafeFullPath(pluginPath));
                return parent != null ? parent.FullName : null;
            }
            catch { return null; }
        }

        private static string SafeFullPath(string p)
        {
            try { return string.IsNullOrEmpty(p) ? null : Path.GetFullPath(p); }
            catch { return null; }
        }

        private static string ResolveTarget(string bepinexRoot, string pluginRoot, string patcherRoot, string manifestPath)
        {
            try
            {
                string rel = manifestPath.Replace('\\', '/');
                const string prefix = "BepInEx/";
                if (rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    rel = rel.Substring(prefix.Length);
                string full = Path.GetFullPath(Path.Combine(bepinexRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!IsUnder(full, pluginRoot) && !IsUnder(full, patcherRoot)) return null;
                string ext = Path.GetExtension(full).ToLowerInvariant();
                if (ext != ".dll" && ext != ".cfg") return null;
                return full;
            }
            catch { return null; }
        }

        private static bool IsUnder(string full, string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return full.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return false; }
        }

        private static string ToRelativeSlash(string root, string full)
        {
            string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rel = full.StartsWith(r, StringComparison.OrdinalIgnoreCase)
                ? full.Substring(r.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : Path.GetFileName(full);
            return rel.Replace('\\', '/');
        }

        private static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "mod";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '-');
            return s;
        }

        private static string Short(string sha)
        {
            return string.IsNullOrEmpty(sha) ? "" : (sha.Length >= 8 ? sha.Substring(0, 8) : sha);
        }

        private static string Sha256File(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string Sha256Bytes(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
            }
        }

        private static List<PlanEntry> LoadPlan(string stagingDir)
        {
            var list = new List<PlanEntry>();
            try
            {
                string path = Path.Combine(stagingDir, "plan.json");
                if (File.Exists(path))
                {
                    PlanFile pf = JsonUtility.FromJson<PlanFile>(File.ReadAllText(path));
                    if (pf != null && pf.files != null) list.AddRange(pf.files);
                }
            }
            catch { }
            return list;
        }

        private static void SavePlan(string stagingDir, List<PlanEntry> plan)
        {
            try
            {
                Directory.CreateDirectory(stagingDir);
                string path = Path.Combine(stagingDir, "plan.json");
                if (plan.Count == 0)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }
                var pf = new PlanFile { files = plan.ToArray() };
                File.WriteAllText(path, JsonUtility.ToJson(pf));
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Failed to save update plan: {ex.Message}");
            }
        }
    }
}
