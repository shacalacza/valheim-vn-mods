using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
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
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class UpdaterPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "dev.valheim-vn.updater";
        public const string PluginName = "ValheimVN Updater";
        public const string PluginVersion = "1.1.0";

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
                bytes => manifestJson = bytes == null ? null : System.Text.Encoding.UTF8.GetString(bytes));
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

            foreach (ModEntry m in manifest.mods)
                if (m != null && !string.IsNullOrEmpty(m.guid))
                    State.Set(m.guid, m.version, State.Mods.ContainsKey(m.guid) ? State.Mods[m.guid].Status : ModStatus.Unknown);

            var plan = LoadPlan(stagingDir);
            int stagedCount = 0;
            int upToDateCount = 0;
            var stagedMods = new List<string>();

            foreach (ModEntry mod in manifest.mods)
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

    // ----------------------------------------------------------------------
    // In-game UI (client only): Valheim-style toast + F8 status panel.
    // Never built on a dedicated server (no local player there); any UI
    // failure is swallowed so it can never break the update logic.
    // ----------------------------------------------------------------------
    public class UpdaterUI : MonoBehaviour
    {
        private static readonly Color PanelBg = new Color(0.10f, 0.09f, 0.07f, 0.92f);
        private static readonly Color PanelBorder = new Color(0.62f, 0.52f, 0.34f, 0.95f);
        private static readonly Color GoldText = new Color(0.93f, 0.78f, 0.48f, 1f);
        private static readonly Color BodyText = new Color(0.94f, 0.91f, 0.85f, 1f);
        private static readonly Color DimText = new Color(0.72f, 0.70f, 0.64f, 1f);
        private static readonly Color OkText = new Color(0.55f, 0.88f, 0.55f, 1f);
        private static readonly Color WarnText = new Color(1f, 0.80f, 0.45f, 1f);
        private static readonly Color ErrText = new Color(1f, 0.55f, 0.50f, 1f);

        private GameObject _root;
        private GameObject _panel;
        private GameObject _toast;
        private Text _toastTitle;
        private Text _toastBody;
        private CanvasGroup _toastGroup;
        private Text _rowsText;
        private Text _footerText;
        private float _toastTimer;
        private bool _built;
        private bool _panelOpen;

        private void Awake()
        {
            UpdaterPlugin.Toast.Show = ShowToast;
        }

        private void Update()
        {
            try
            {
                if (!UpdaterPlugin.UiEnabled) return;
                if (!_built)
                {
                    if (Player.m_localPlayer == null) return; // dedicated server: never build
                    BuildUi();
                    _built = true;
                }
                UnityEngine.InputSystem.Keyboard kb = UnityEngine.InputSystem.Keyboard.current;
                if (kb != null && kb.f8Key.wasPressedThisFrame)
                {
                    _panelOpen = !_panelOpen;
                    if (_panel != null) _panel.SetActive(_panelOpen);
                    if (_panelOpen) RefreshPanel();
                }
                if (_toastTimer > 0f && _toastGroup != null)
                {
                    _toastTimer -= Time.unscaledDeltaTime;
                    float a = _toastTimer < 1f ? Mathf.Max(0f, _toastTimer) : 1f;
                    _toastGroup.alpha = a;
                    if (_toastTimer <= 0f && _toast != null) _toast.SetActive(false);
                }
            }
            catch { }
        }

        private void OnDestroy()
        {
            UpdaterPlugin.State.Changed -= RefreshPanel;
            UpdaterPlugin.Toast.Show = null;
        }

        private void ShowToast(string title, string body)
        {
            try
            {
                if (!UpdaterPlugin.UiEnabled || !_built) return;
                _toastTitle.text = title;
                _toastBody.text = body;
                _toast.SetActive(true);
                _toastGroup.alpha = 1f;
                _toastTimer = 12f;
            }
            catch { }
        }

        private void BuildUi()
        {
            EnsureEventSystem();
            _root = new GameObject("ValheimVNUpdaterUI");
            DontDestroyOnLoad(_root);

            Canvas canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 5000;
            CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            _root.AddComponent<GraphicRaycaster>();

            Font font = Font.CreateDynamicFontFromOSFont(new[] { "Arial", "Segoe UI" }, 16);

            // --- Toast (bottom center, above hotbar) ---
            _toast = MakeBox(_root.transform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
                new Vector2(0f, 150f), new Vector2(560f, 92f));
            _toastGroup = _toast.AddComponent<CanvasGroup>();
            _toastTitle = MakeText(_toast.transform, font, 19, GoldText, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -6f), new Vector2(520f, 34f));
            _toastBody = MakeText(_toast.transform, font, 16, BodyText, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -44f), new Vector2(520f, 44f));
            _toastBody.horizontalOverflow = HorizontalWrapMode.Wrap;
            _toast.SetActive(false);

            // --- Status panel (F8) ---
            _panel = MakeBox(_root.transform, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f),
                new Vector2(-24f, 0f), new Vector2(460f, 380f));
            Text title = MakeText(_panel.transform, font, 22, GoldText, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -14f), new Vector2(420f, 36f));
            title.text = "TRÌNH CẬP NHẬT VALHEIMVN";
            Text subtitle = MakeText(_panel.transform, font, 14, DimText, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -44f), new Vector2(420f, 24f));
            subtitle.text = "Các mod tự phát triển (dev.valheim-vn.*)";

            _rowsText = MakeText(_panel.transform, font, 16, BodyText, TextAnchor.UpperLeft,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -120f), new Vector2(412f, 180f));
            _rowsText.horizontalOverflow = HorizontalWrapMode.Wrap;

            MakeButton(_panel.transform, font, "Kiểm tra cập nhật", new Vector2(-118f, -318f),
                () => UpdaterPlugin.RequestCheck(this));
            MakeButton(_panel.transform, font, "Đóng", new Vector2(118f, -318f),
                () => { _panelOpen = false; _panel.SetActive(false); });

            _footerText = MakeText(_panel.transform, font, 13, DimText, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, 16f), new Vector2(420f, 24f));

            _panel.SetActive(false);
            UpdaterPlugin.State.Changed += RefreshPanel;
            RefreshPanel();
        }

        private void RefreshPanel()
        {
            try
            {
                if (!_built || _rowsText == null) return;
                var sb = new System.Text.StringBuilder();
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
                _footerText.text = "github.com/shacalacza/valheim-vn-mods · Kiểm tra cuối: "
                    + (UpdaterPlugin.State.LastCheck == DateTime.MinValue
                        ? "chưa có"
                        : UpdaterPlugin.State.LastCheck.ToString("dd/MM/yyyy HH:mm"));
            }
            catch { }
        }

        private static void EnsureEventSystem()
        {
            try
            {
                if (UnityEngine.Object.FindObjectOfType<UnityEngine.EventSystems.EventSystem>() != null) return;
                var go = new GameObject("ValheimVN EventSystem");
                go.AddComponent<UnityEngine.EventSystems.EventSystem>();
                go.AddComponent<UnityEngine.EventSystems.StandaloneInputModule>();
            }
            catch { }
        }

        private static GameObject MakeBox(Transform parent, Vector2 anchorMin, Vector2 anchorMax,
            Vector2 anchoredPos, Vector2 size)
        {
            var border = new GameObject("Border");
            border.transform.SetParent(parent, false);
            var brt = border.AddComponent<RectTransform>();
            brt.anchorMin = anchorMin; brt.anchorMax = anchorMax;
            brt.pivot = new Vector2(0.5f, 0.5f);
            brt.anchoredPosition = anchoredPos;
            brt.sizeDelta = size;
            Image bimg = border.AddComponent<Image>();
            bimg.color = PanelBorder;

            var inner = new GameObject("Inner");
            inner.transform.SetParent(border.transform, false);
            var irt = inner.AddComponent<RectTransform>();
            irt.anchorMin = Vector2.zero; irt.anchorMax = Vector2.one;
            irt.offsetMin = new Vector2(2f, 2f);
            irt.offsetMax = new Vector2(-2f, -2f);
            Image iimg = inner.AddComponent<Image>();
            iimg.color = PanelBg;
            return inner;
        }

        private static Text MakeText(Transform parent, Font font, int size, Color color,
            TextAnchor align, Vector2 anchorMin, Vector2 anchorMax, Vector2 anchoredPos, Vector2 sizeDelta)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = anchorMin; rt.anchorMax = anchorMax;
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = sizeDelta;
            Text t = go.AddComponent<Text>();
            t.font = font;
            t.fontSize = size;
            t.fontStyle = FontStyle.Bold;
            t.color = color;
            t.alignment = align;
            return t;
        }

        private static void MakeButton(Transform parent, Font font, string label, Vector2 anchoredPos, UnityAction onClick)
        {
            var go = new GameObject("Button");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f); rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = new Vector2(200f, 40f);
            Image img = go.AddComponent<Image>();
            img.color = new Color(0.22f, 0.18f, 0.12f, 0.95f);
            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(onClick);
            Text t = MakeText(go.transform, font, 16, GoldText, TextAnchor.MiddleCenter,
                new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(190f, 36f));
            t.text = label;
            t.raycastTarget = false;
        }
    }
}
