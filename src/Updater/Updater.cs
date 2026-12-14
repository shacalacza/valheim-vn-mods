using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Networking;
using UnityEngine.UI;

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
    //
    // UI (client only, Vietnamese, Valheim style):
    //  - toast notification when updates are staged / applied,
    //  - F8 status panel listing each managed mod and its state.
    //
    // 1.1.1: hand-rolled manifest/plan parser (JsonUtility silently
    // returned empty DTOs for nested private classes) and panel root
    // toggling (border-only boxes were visible when hidden).
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class UpdaterPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "dev.valheim-vn.updater";
        public const string PluginName = "ValheimVN Updater";
        public const string PluginVersion = "1.2.0";

        private static ManualLogSource Log;
        private static ConfigEntry<bool> Enabled;
        private static ConfigEntry<string> ManifestUrl;
        private static ConfigEntry<bool> ShowUi;

        private const int ManifestTimeoutSec = 15;
        private const int DownloadTimeoutSec = 120;
        private const long MaxFileBytes = 128L * 1024 * 1024;

        private static bool _checking;
        private static bool _appliedToastShown;

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "If true, check the update manifest on startup and stage any changed dev mods.");
            ManifestUrl = Config.Bind("General", "ManifestUrl",
                "https://raw.githubusercontent.com/shacalacza/valheim-vn-mods/main/manifest.json",
                "URL of the update manifest (schema 1).");
            ShowUi = Config.Bind("General", "ShowUi", true,
                "Hien thi thong bao va bang trang thai cap nhat (phim F8) trong game.");

            try { gameObject.AddComponent<UpdaterUI>(); }
            catch (Exception ex) { Log.LogWarning($"UI init failed: {ex.Message}"); }

            if (!Enabled.Value)
            {
                Log.LogInfo("Updater disabled by config.");
                return;
            }
            StartCoroutine(RunCheck());
        }

        internal static bool UiEnabled { get { return ShowUi == null || ShowUi.Value; } }

        internal static void RequestCheck(MonoBehaviour runner)
        {
            if (_checking || runner == null) return;
            if (!Enabled.Value) return;
            runner.StartCoroutine(RunCheck());
        }

        // ------------------------------------------------------------------
        // Shared UI state
        // ------------------------------------------------------------------

        internal enum ModStatus { Unknown, Current, Downloading, Staged, Error }

        internal class ModUiState
        {
            public string Guid;
            public string Version;
            public ModStatus Status = ModStatus.Unknown;
        }

        internal static class State
        {
            public static readonly Dictionary<string, ModUiState> Mods =
                new Dictionary<string, ModUiState>(StringComparer.OrdinalIgnoreCase);
            public static DateTime LastCheck = DateTime.MinValue;
            public static Action Changed;

            public static ModUiState Get(string guid)
            {
                ModUiState s;
                if (!Mods.TryGetValue(guid, out s))
                {
                    s = new ModUiState { Guid = guid };
                    Mods[guid] = s;
                }
                return s;
            }

            public static void Set(string guid, string version, ModStatus status)
            {
                ModUiState s = Get(guid);
                if (!string.IsNullOrEmpty(version)) s.Version = version;
                s.Status = status;
                Notify();
            }

            public static void Notify()
            {
                try { Changed?.Invoke(); } catch { }
            }
        }

        internal static class Toast
        {
            public static Action<string, string> Show; // (title, body)
        }

        // ------------------------------------------------------------------
        // Manifest / plan data (hand-parsed; see ParseManifest)
        // ------------------------------------------------------------------

        internal class ModEntry
        {
            public string guid;
            public string version;
            public List<ManifestFile> files = new List<ManifestFile>();
        }

        internal class ManifestFile
        {
            public string path;
            public string sha256;
            public long size;
            public string url;
        }

        internal class PlanEntry
        {
            public string target;   // relative to BepInEx root, '/' separators
            public string staged;   // file name inside staging dir
            public string sha256;
        }

        internal static List<ModEntry> ParseManifest(string json, out int schema, out bool killSwitch)
        {
            schema = ExtractInt(json, "schema", -1);
            killSwitch = ExtractBool(json, "kill_switch", false);
            var mods = new List<ModEntry>();
            foreach (string obj in ExtractArrayObjects(json, "mods"))
            {
                var mod = new ModEntry
                {
                    guid = ExtractString(obj, "guid"),
                    version = ExtractString(obj, "version"),
                };
                foreach (string fobj in ExtractArrayObjects(obj, "files"))
                {
                    mod.files.Add(new ManifestFile
                    {
                        path = ExtractString(fobj, "path"),
                        sha256 = ExtractString(fobj, "sha256"),
                        size = ExtractLong(fobj, "size", -1),
                        url = ExtractString(fobj, "url"),
                    });
                }
                mods.Add(mod);
            }
            return mods;
        }

        // Returns the top-level object substrings of the array named arrayKey.
        internal static List<string> ExtractArrayObjects(string json, string arrayKey)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(json)) return result;
            int keyIdx = json.IndexOf("\"" + arrayKey + "\"", StringComparison.Ordinal);
            int arrStart = keyIdx >= 0 ? json.IndexOf('[', keyIdx) : json.IndexOf('[', 0);
            if (arrStart < 0) return result;
            int depth = 0;
            int objStart = -1;
            bool inStr = false;
            for (int i = arrStart; i < json.Length; i++)
            {
                char c = json[i];
                if (inStr)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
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
                        result.Add(json.Substring(objStart, i - objStart + 1));
                        objStart = -1;
                    }
                }
                else if (c == ']' && depth == 0)
                {
                    break;
                }
            }
            return result;
        }

        internal static string ExtractString(string obj, string key)
        {
            if (obj == null) return null;
            string pat = "\"" + key + "\"";
            int i = obj.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return null;
            int colon = obj.IndexOf(':', i + pat.Length);
            if (colon < 0) return null;
            int q1 = obj.IndexOf('"', colon);
            if (q1 < 0) return null;
            var sb = new StringBuilder();
            for (int p = q1 + 1; p < obj.Length; p++)
            {
                char c = obj[p];
                if (c == '\\' && p + 1 < obj.Length)
                {
                    char n = obj[++p];
                    sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n == 'r' ? '\r' : n);
                }
                else if (c == '"')
                {
                    return sb.ToString();
                }
                else
                {
                    sb.Append(c);
                }
            }
            return null;
        }

        private static int ExtractInt(string obj, string key, int fallback)
        {
            long v = ExtractLong(obj, key, fallback);
            return v < int.MinValue || v > int.MaxValue ? fallback : (int)v;
        }

        private static long ExtractLong(string obj, string key, long fallback)
        {
            if (obj == null) return fallback;
            string pat = "\"" + key + "\"";
            int i = obj.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return fallback;
            int colon = obj.IndexOf(':', i + pat.Length);
            if (colon < 0) return fallback;
            int p = colon + 1;
            while (p < obj.Length && char.IsWhiteSpace(obj[p])) p++;
            int start = p;
            if (p < obj.Length && obj[p] == '-') p++;
            while (p < obj.Length && char.IsDigit(obj[p])) p++;
            if (p == start) return fallback;
            long v;
            return long.TryParse(obj.Substring(start, p - start), out v) ? v : fallback;
        }

        private static bool ExtractBool(string obj, string key, bool fallback)
        {
            if (obj == null) return fallback;
            string pat = "\"" + key + "\"";
            int i = obj.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return fallback;
            int colon = obj.IndexOf(':', i + pat.Length);
            if (colon < 0) return fallback;
            string rest = obj.Substring(colon + 1).TrimStart();
            if (rest.StartsWith("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (rest.StartsWith("false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        // ------------------------------------------------------------------
        // Main flow
        // ------------------------------------------------------------------

        private static IEnumerator RunCheck()
        {
            if (_checking) yield break;
            _checking = true;
            try
            {
                IEnumerator inner = RunCheckInner();
                while (inner.MoveNext()) yield return inner.Current;
            }
            finally
            {
                _checking = false;
                State.LastCheck = DateTime.Now;
                State.Notify();
            }
        }

        private static IEnumerator RunCheckInner()
        {
            yield return new WaitForSecondsRealtime(3f);
            MaybeShowAppliedToast();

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
            yield return Fetch(ManifestUrl.Value, ManifestTimeoutSec,
                bytes => manifestJson = bytes == null ? null : Encoding.UTF8.GetString(bytes));
            if (manifestJson == null)
            {
                Log.LogWarning("Manifest fetch failed; continuing with installed mods.");
                yield break;
            }

            List<ModEntry> mods;
            int schema;
            bool killSwitch;
            try
            {
                mods = ParseManifest(manifestJson, out schema, out killSwitch);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Manifest parse failed ({ex.Message}); skipping update check.");
                yield break;
            }

            if (schema != 1)
            {
                Log.LogWarning($"Unsupported manifest schema ({schema}); skipping update check.");
                yield break;
            }
            if (killSwitch)
            {
                Log.LogInfo("Manifest kill_switch is ON; updates disabled.");
                yield break;
            }
            if (mods == null || mods.Count == 0)
            {
                Log.LogWarning($"Manifest contained no mods (bytes={manifestJson.Length}); skipping.");
                yield break;
            }

            foreach (ModEntry m in mods)
                if (m != null && !string.IsNullOrEmpty(m.guid))
                    State.Set(m.guid, m.version, State.Mods.ContainsKey(m.guid) ? State.Mods[m.guid].Status : ModStatus.Unknown);

            var plan = LoadPlan(stagingDir);
            int stagedCount = 0;
            int upToDateCount = 0;
            var stagedMods = new List<string>();

            foreach (ModEntry mod in mods)
            {
                if (mod == null || mod.files == null) continue;
                foreach (ManifestFile file in mod.files)
                {
                    bool staged = false;
                    yield return ProcessFile(mod, file, bepinexRoot, pluginRoot, patcherRoot, stagingDir, plan,
                        result => { staged = result; });
                    if (staged)
                    {
                        stagedCount++;
                        if (!stagedMods.Contains(mod.guid)) stagedMods.Add(mod.guid);
                    }
                    else upToDateCount++;
                }
            }

            SavePlan(stagingDir, plan);

            if (stagedCount > 0)
            {
                Log.LogInfo($"UpToDate: {upToDateCount} file(s) current. {stagedCount} update(s) staged - restart the game/server to apply them.");
                if (UiEnabled)
                {
                    string names = string.Join(", ", stagedMods.ToArray());
                    Toast.Show?.Invoke("Có bản cập nhật mới",
                        names + " đã sẵn sàng. Khởi động lại game để áp dụng.");
                }
            }
            else
            {
                Log.LogInfo($"UpToDate: all {upToDateCount} managed file(s) current.");
            }
        }

        private static void MaybeShowAppliedToast()
        {
            if (_appliedToastShown || !UiEnabled) return;
            _appliedToastShown = true;
            try
            {
                string root = GetBepInExRoot();
                if (root == null) return;
                string logPath = Path.Combine(root, "cache", "valheimvn-updates", "swapper.log");
                if (!File.Exists(logPath)) return;
                if ((DateTime.Now - File.GetLastWriteTime(logPath)).TotalMinutes > 3) return;
                string tail = File.ReadAllText(logPath);
                if (tail.IndexOf("applied update", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Toast.Show?.Invoke("Đã cập nhật xong",
                        "Các mod đã được cập nhật lên phiên bản mới nhất.");
                }
            }
            catch { }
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

            if (!string.IsNullOrEmpty(mod.guid))
                State.Set(mod.guid, mod.version, ModStatus.Downloading);
            Log.LogInfo($"Update available: {mod.guid} {mod.version} ({file.path}) - downloading...");
            byte[] data = null;
            yield return Fetch(file.url, DownloadTimeoutSec, bytes => data = bytes);

            bool staged = false;
            try
            {
                staged = FinalizeStage(mod, file, target, data, stagingDir, plan, bepinexRoot);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Update processing failed for '{file.path}': {ex.Message}");
                if (!string.IsNullOrEmpty(mod.guid))
                    State.Set(mod.guid, mod.version, ModStatus.Error);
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
            {
                if (!string.IsNullOrEmpty(mod.guid))
                    State.Set(mod.guid, mod.version, ModStatus.Current);
                return false; // up to date
            }
            return true;
        }

        // Synchronous verify + write staging (no yields allowed in here).
        private static bool FinalizeStage(ModEntry mod, ManifestFile file, string target,
            byte[] data, string stagingDir, List<PlanEntry> plan, string bepinexRoot)
        {
            if (data == null)
            {
                Log.LogWarning($"Download failed for {file.path}; keeping installed version.");
                if (!string.IsNullOrEmpty(mod.guid)) State.Set(mod.guid, mod.version, ModStatus.Error);
                return false;
            }
            if (data.LongLength > MaxFileBytes)
            {
                Log.LogWarning($"Download for {file.path} exceeds size cap; refusing.");
                if (!string.IsNullOrEmpty(mod.guid)) State.Set(mod.guid, mod.version, ModStatus.Error);
                return false;
            }
            string actual = Sha256Bytes(data);
            if (!string.Equals(actual, file.sha256, StringComparison.OrdinalIgnoreCase))
            {
                Log.LogWarning($"Hash mismatch for {file.path} (want {file.sha256}, got {actual}); refusing staged file.");
                if (!string.IsNullOrEmpty(mod.guid)) State.Set(mod.guid, mod.version, ModStatus.Error);
                return false;
            }

            Directory.CreateDirectory(stagingDir);
            string stagedName = Sanitize(mod.guid) + "__" + Path.GetFileName(target);
            string stagedPath = Path.Combine(stagingDir, stagedName);
            string partPath = stagedPath + ".part";
            File.WriteAllBytes(partPath, data);
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
            File.Move(partPath, stagedPath);

            string rel = ToRelativeSlash(bepinexRoot, target);
            plan.RemoveAll(p => string.Equals(p.target, rel, StringComparison.OrdinalIgnoreCase));
            plan.Add(new PlanEntry { target = rel, staged = stagedName, sha256 = file.sha256 });
            Log.LogInfo($"Staged update for {file.path} (sha256 {Short(file.sha256)}). It will be applied on next restart.");
            if (!string.IsNullOrEmpty(mod.guid))
                State.Set(mod.guid, mod.version, ModStatus.Staged);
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
                DirectoryInfo parent = Directory.GetParent(SafeFullPath(Paths.PluginPath));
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
                    string json = File.ReadAllText(path);
                    foreach (string obj in ExtractArrayObjects(json, "files"))
                    {
                        list.Add(new PlanEntry
                        {
                            target = ExtractString(obj, "target"),
                            staged = ExtractString(obj, "staged"),
                            sha256 = ExtractString(obj, "sha256"),
                        });
                    }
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
                var parts = new List<string>();
                foreach (PlanEntry e in plan)
                {
                    parts.Add("    { \"target\": \"" + EscapeJson(e.target) + "\", \"staged\": \""
                        + EscapeJson(e.staged) + "\", \"sha256\": \"" + EscapeJson(e.sha256) + "\" }");
                }
                File.WriteAllText(path, "{ \"files\": [\n" + string.Join(",\n", parts) + "\n] }\n");
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Failed to save update plan: {ex.Message}");
            }
        }

        private static string EscapeJson(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }

    // ----------------------------------------------------------------------
    // In-game UI (client only): native Valheim message toasts + F8 status
    // panel built from Jotunn GUIManager wood panels and the game's own
    // Averia/Norse fonts (same approach as OdinStorageUIEnhanced).
    // Never built on a dedicated server (no local player there); any UI
    // failure is swallowed so it can never break the update logic.
    // ----------------------------------------------------------------------
    public class UpdaterUI : MonoBehaviour
    {
        private static readonly Color GoldText = new Color(0.93f, 0.78f, 0.48f, 1f);
        private static readonly Color BodyText = new Color(0.94f, 0.91f, 0.85f, 1f);
        private static readonly Color DimText = new Color(0.72f, 0.70f, 0.64f, 1f);
        private static readonly Color OutlineBlack = new Color(0f, 0f, 0f, 0.9f);

        private GameObject _panel;
        private Text _rowsText;
        private Text _footerText;
        private bool _built;
        private bool _panelOpen;
        private string _pendingTitle;
        private string _pendingBody;
        private static System.Reflection.MethodInfo _legacyGetKeyDown;
        private static bool _legacyTried;

        private void Awake()
        {
            UpdaterPlugin.Toast.Show = ShowToast;
        }

        private void Update()
        {
            try
            {
                if (!UpdaterPlugin.UiEnabled) return;

                // Flush a queued toast as soon as a player exists.
                if (_pendingTitle != null && Player.m_localPlayer != null)
                {
                    string t = _pendingTitle, b = _pendingBody;
                    _pendingTitle = null; _pendingBody = null;
                    ShowToastNow(t, b);
                }

                if (!_built)
                {
                    if (Player.m_localPlayer == null) return; // dedicated server: never build
                    if (Jotunn.Managers.GUIManager.Instance == null
                        || Jotunn.Managers.GUIManager.CustomGUIFront == null)
                        return; // Jotunn GUI canvas not ready yet; retry next frame
                    BuildPanel();
                    _built = true;
                    return;
                }

                if (F8Pressed())
                {
                    _panelOpen = !_panelOpen;
                    if (_panel != null) _panel.SetActive(_panelOpen);
                    try { Jotunn.Managers.GUIManager.BlockInput(_panelOpen); } catch { }
                    if (_panelOpen) RefreshPanel();
                }
            }
            catch { }
        }

        private void OnDestroy()
        {
            UpdaterPlugin.State.Changed -= RefreshPanel;
            UpdaterPlugin.Toast.Show = null;
            if (_panelOpen)
            {
                try { Jotunn.Managers.GUIManager.BlockInput(false); } catch { }
            }
        }

        private void ShowToast(string title, string body)
        {
            try
            {
                if (!UpdaterPlugin.UiEnabled) return;
                if (Player.m_localPlayer == null)
                {
                    _pendingTitle = title;
                    _pendingBody = body;
                    return;
                }
                ShowToastNow(title, body);
            }
            catch { }
        }

        private static void ShowToastNow(string title, string body)
        {
            try
            {
                Player lp = Player.m_localPlayer;
                if (lp == null) return;
                lp.Message(MessageHud.MessageType.Center, title + "\n" + body, 0, null, false);
            }
            catch { }
        }

        private static bool F8Pressed()
        {
            try
            {
                UnityEngine.InputSystem.Keyboard kb = UnityEngine.InputSystem.Keyboard.current;
                if (kb != null && kb.f8Key.wasPressedThisFrame) return true;
            }
            catch { }
            try
            {
                if (!_legacyTried)
                {
                    _legacyTried = true;
                    foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type t = asm.GetType("UnityEngine.Input");
                        if (t == null) continue;
                        _legacyGetKeyDown = t.GetMethod("GetKeyDown", new[] { typeof(KeyCode) });
                        if (_legacyGetKeyDown != null) break;
                    }
                }
                if (_legacyGetKeyDown != null)
                {
                    object r = _legacyGetKeyDown.Invoke(null, new object[] { KeyCode.F8 });
                    if (r is bool b && b) return true;
                }
            }
            catch { }
            return false;
        }

        private void BuildPanel()
        {
            Transform front = Jotunn.Managers.GUIManager.CustomGUIFront.transform;
            Font averia = Jotunn.Managers.GUIManager.Instance.AveriaSerif;
            Font averiaBold = Jotunn.Managers.GUIManager.Instance.AveriaSerifBold;
            Font norseBold = Jotunn.Managers.GUIManager.Instance.NorseBold;

            _panel = Jotunn.Managers.GUIManager.Instance.CreateWoodpanel(front,
                new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-24f, -140f), 470f, 390f, false);
            _panel.name = "ValheimVNUpdaterPanel";

            Jotunn.Managers.GUIManager.Instance.CreateText("TRÌNH CẬP NHẬT VALHEIMVN", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -34f),
                norseBold, 24, GoldText, true, OutlineBlack, 430f, 38f, false);
            Jotunn.Managers.GUIManager.Instance.CreateText("Các mod tự phát triển (dev.valheim-vn.*)", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -62f),
                averia, 15, DimText, true, OutlineBlack, 430f, 24f, false);

            GameObject rows = Jotunn.Managers.GUIManager.Instance.CreateText("", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -86f),
                averia, 17, BodyText, true, OutlineBlack, 422f, 190f, true);
            _rowsText = rows.GetComponent<Text>();

            GameObject checkBtn = Jotunn.Managers.GUIManager.Instance.CreateButton("Kiểm tra cập nhật", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(-118f, -322f), 210f, 42f);
            Button cb = checkBtn.GetComponent<Button>();
            if (cb != null) cb.onClick.AddListener(() => UpdaterPlugin.RequestCheck(this));

            GameObject closeBtn = Jotunn.Managers.GUIManager.Instance.CreateButton("Đóng", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(118f, -322f), 210f, 42f);
            Button xb = closeBtn.GetComponent<Button>();
            if (xb != null) xb.onClick.AddListener(() =>
            {
                _panelOpen = false;
                _panel.SetActive(false);
                try { Jotunn.Managers.GUIManager.BlockInput(false); } catch { }
            });

            GameObject footer = Jotunn.Managers.GUIManager.Instance.CreateText("", _panel.transform,
                new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, 18f),
                averia, 13, DimText, true, OutlineBlack, 420f, 24f, false);
            _footerText = footer.GetComponent<Text>();

            _panel.SetActive(false);
            UpdaterPlugin.State.Changed += RefreshPanel;
            RefreshPanel();
        }

        private void RefreshPanel()
        {
            try
            {
                if (!_built || _rowsText == null) return;
                var sb = new StringBuilder();
                foreach (UpdaterPlugin.ModUiState s in UpdaterPlugin.State.Mods.Values)
                {
                    string status;
                    switch (s.Status)
                    {
                        case UpdaterPlugin.ModStatus.Current: status = "✓ Đã cập nhật"; break;
                        case UpdaterPlugin.ModStatus.Downloading: status = "↓ Đang tải xuống…"; break;
                        case UpdaterPlugin.ModStatus.Staged: status = "● Sẵn sàng — khởi động lại để áp dụng"; break;
                        case UpdaterPlugin.ModStatus.Error: status = "✗ Lỗi — thử Kiểm tra lại"; break;
                        default: status = "Chưa kiểm tra"; break;
                    }
                    string ver = string.IsNullOrEmpty(s.Version) ? "" : "  v" + s.Version;
                    sb.AppendLine(s.Guid + ver);
                    sb.AppendLine("    " + status);
                }
                if (UpdaterPlugin.State.Mods.Count == 0)
                    sb.AppendLine("Chưa có dữ liệu. Nhấn \"Kiểm tra cập nhật\".");
                _rowsText.text = sb.ToString();
                if (_footerText != null)
                {
                    _footerText.text = "github.com/shacalacza/valheim-vn-mods · Kiểm tra cuối: "
                        + (UpdaterPlugin.State.LastCheck == DateTime.MinValue
                            ? "chưa có"
                            : UpdaterPlugin.State.LastCheck.ToString("dd/MM/yyyy HH:mm"));
                }
            }
            catch { }
        }
    }
}
