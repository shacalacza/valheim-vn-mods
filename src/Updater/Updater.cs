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
        public const string PluginVersion = "1.3.3";

        private static ManualLogSource Log;
        private static ConfigEntry<bool> Enabled;
        private static ConfigEntry<string> ManifestUrl;
        private static ConfigEntry<bool> ShowUi;
        private static ConfigEntry<string> EnforceModeCfg;
        private static ConfigEntry<int> ReportGraceSeconds;
        private static ConfigEntry<bool> KickNoReportCfg;
        private static ConfigEntry<bool> ReportToServer;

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
            EnforceModeCfg = Config.Bind("Enforcement", "EnforceMode", "Kick",
                "Server-side enforcement for outdated clients: Off / Warn / Kick. Kick disconnects clients whose managed mods are staged or missing (they relaunch once to apply).");
            ReportGraceSeconds = Config.Bind("Enforcement", "ReportGraceSeconds", 60,
                "Seconds the server waits for a client's version report after connect before warning.");
            KickNoReportCfg = Config.Bind("Enforcement", "KickNoReport", false,
                "Also kick clients that never report (no updater installed). Default false: warn only.");
            ReportToServer = Config.Bind("Enforcement", "ReportToServer", true,
                "Report installed mod statuses to the server after each update check.");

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
            public string Changelog;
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

            public static void Set(string guid, string version, ModStatus status, string changelog = null)
            {
                ModUiState s = Get(guid);
                if (!string.IsNullOrEmpty(version)) s.Version = version;
                if (!string.IsNullOrEmpty(changelog)) s.Changelog = changelog;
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

        // Opens the status panel automatically (staged updates / server
        // enforcement notices). Argument is an optional notice text.
        internal static Action<string> UiOpenPanel;

        // ------------------------------------------------------------------
        // Manifest / plan data (hand-parsed; see ParseManifest)
        // ------------------------------------------------------------------

        internal class ModEntry
        {
            public string guid;
            public string version;
            public string changelog;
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
                    changelog = ExtractString(obj, "changelog"),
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

        // ------------------------------------------------------------------
        // Version report + server enforcement (1.3.0)
        //
        // Client: after each check, the per-mod status is reported to the
        // server over routed RPC once the player is in-world.
        // Server: compares statuses (staged/missing = outdated) and, in
        // Kick mode, sends a Vietnamese notice then disconnects the peer.
        // Unknown/error states never kick (fail-open: a GitHub outage or a
        // failed download must not lock players out). Clients without the
        // updater never report; they are only kicked if KickNoReport is on.
        // ------------------------------------------------------------------

        private static bool _rpcReady;
        private static string _pendingReport;
        private static readonly Dictionary<long, DateTime> _peerFirstSeen = new Dictionary<long, DateTime>();
        private static readonly HashSet<long> _peerReported = new HashSet<long>();
        private static readonly HashSet<long> _noReportWarned = new HashSet<long>();
        private static readonly Dictionary<long, float> _pendingKicks = new Dictionary<long, float>();
        private static float _serverPollAt;

        private void Update()
        {
            try
            {
                EnsureRpc();

                if (_pendingReport != null && Player.m_localPlayer != null
                    && ZNet.instance != null && !ZNet.instance.IsServer()
                    && ZRoutedRpc.instance != null)
                {
                    ZRoutedRpc.instance.InvokeRoutedRPC(
                        "ValheimVNUpdater_Report", new object[] { _pendingReport });
                    Log.LogInfo("Reported mod versions to server.");
                    _pendingReport = null;
                }

                if (ZNet.instance != null && ZNet.instance.IsServer())
                    ServerPoll();
            }
            catch { }
        }

        private void EnsureRpc()
        {
            if (_rpcReady) return;
            try
            {
                ZRoutedRpc rpc = ZRoutedRpc.instance;
                if (rpc == null) return;
                rpc.Register<string>("ValheimVNUpdater_Report", OnClientReport);
                rpc.Register<string>("ValheimVNUpdater_Notice", OnServerNotice);
                _rpcReady = true;
                Log.LogInfo("Version-report RPC registered.");
            }
            catch (Exception ex)
            {
                Log.LogWarning($"RPC register failed: {ex.Message}");
            }
        }

        internal static string FriendlyName(string guid)
        {
            if (guid == "dev.valheim-vn.personal-chest-ignore") return "Bảo vệ rương riêng tư";
            if (guid == "dev.valheim-vn.updater") return "Trình cập nhật ValheimVN";
            return guid;
        }

        private static string BuildStagedNotice(List<string> stagedMods)
        {
            var parts = new List<string>();
            foreach (string guid in stagedMods)
            {
                if (guid == "dev.valheim-vn.updater.patcher") continue;
                ModUiState s;
                string cl = (State.Mods.TryGetValue(guid, out s) && !string.IsNullOrEmpty(s.Changelog)) ? s.Changelog : null;
                parts.Add(cl != null ? FriendlyName(guid) + ": " + cl : FriendlyName(guid) + " đã sẵn sàng");
            }
            return parts.Count > 0 ? string.Join(" • ", parts.ToArray()) : "Hệ thống cập nhật";
        }

        private static void BuildReport()
        {
            try
            {
                if (ReportToServer == null || !ReportToServer.Value) return;
                if (ZNet.instance != null && ZNet.instance.IsServer()) return;
                var sb = new StringBuilder();
                foreach (ModUiState s in State.Mods.Values)
                {
                    string st = s.Status == ModStatus.Current ? "current"
                        : s.Status == ModStatus.Staged ? "staged"
                        : s.Status == ModStatus.Error ? "error" : "unknown";
                    if (sb.Length > 0) sb.Append(';');
                    sb.Append(s.Guid).Append('|').Append(st).Append('|').Append(s.Version ?? "");
                }
                if (sb.Length > 0) _pendingReport = sb.ToString();
            }
            catch { }
        }

        private static string EnforceMode()
        {
            try
            {
                string m = EnforceModeCfg != null ? EnforceModeCfg.Value : "Kick";
                if (string.Equals(m, "Off", StringComparison.OrdinalIgnoreCase)) return "Off";
                if (string.Equals(m, "Warn", StringComparison.OrdinalIgnoreCase)) return "Warn";
                return "Kick";
            }
            catch { return "Kick"; }
        }

        private static int GraceSeconds()
        {
            try { return ReportGraceSeconds != null ? Math.Max(5, ReportGraceSeconds.Value) : 60; }
            catch { return 60; }
        }

        private static void OnClientReport(long senderPeerId, string payload)
        {
            try
            {
                if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
                _peerReported.Add(senderPeerId);
                ZNetPeer peer = null;
                try { peer = ZNet.instance.GetPeer(senderPeerId); } catch { }
                string who = peer != null && !string.IsNullOrEmpty(peer.m_playerName)
                    ? peer.m_playerName : ("peer " + senderPeerId);

                var outdated = new List<string>();
                var uncertain = new List<string>();
                if (!string.IsNullOrEmpty(payload))
                {
                    foreach (string entry in payload.Split(';'))
                    {
                        string[] parts = entry.Split('|');
                        if (parts.Length < 2) continue;
                        string guid = parts[0], status = parts[1];
                        if (status == "staged" || status == "missing") outdated.Add(guid);
                        else if (status != "current") uncertain.Add(guid);
                    }
                }

                if (outdated.Count == 0)
                {
                    Log.LogInfo($"[Enforce] {who}: mods current"
                        + (uncertain.Count > 0 ? $" (uncertain: {string.Join(",", uncertain.ToArray())})" : "") + ".");
                    return;
                }

                string list = string.Join(", ", outdated.ToArray());
                string mode = EnforceMode();
                if (mode == "Off")
                {
                    Log.LogInfo($"[Enforce] {who}: outdated ignored (Off): {list}");
                    return;
                }
                if (mode == "Warn")
                {
                    Log.LogWarning($"[Enforce] {who}: outdated mods (warn only): {list}");
                    return;
                }
                Log.LogWarning($"[Enforce] {who}: outdated mods, kicking: {list}");
                SendNotice(senderPeerId, "Một số mod chưa cập nhật. Hãy đóng game và mở lại để áp dụng bản cập nhật, rồi vào lại server.");
                _pendingKicks[senderPeerId] = Time.realtimeSinceStartup + 5f;
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[Enforce] report handling failed: {ex.Message}");
            }
        }

        private static void OnServerNotice(long senderPeerId, string text)
        {
            try
            {
                if (ZNet.instance != null && ZNet.instance.IsServer()) return;
                Toast.Show?.Invoke("Máy chủ yêu cầu cập nhật", text);
                UiOpenPanel?.Invoke(text);
                Log.LogWarning("Server notice: " + text);
            }
            catch { }
        }

        private static void SendNotice(long peerId, string text)
        {
            try
            {
                if (ZRoutedRpc.instance == null) return;
                ZRoutedRpc.instance.InvokeRoutedRPC(peerId, "ValheimVNUpdater_Notice", new object[] { text });
            }
            catch { }
        }

        private static void ServerPoll()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _serverPollAt) return;
            _serverPollAt = now + 1f;

            List<ZNetPeer> peers;
            try { peers = ZNet.instance.GetPeers(); }
            catch { return; }
            if (peers == null) return;

            var alive = new HashSet<long>();
            string mode = EnforceMode();
            foreach (ZNetPeer peer in peers)
            {
                if (peer == null) continue;
                alive.Add(peer.m_uid);
                if (!_peerFirstSeen.ContainsKey(peer.m_uid))
                    _peerFirstSeen[peer.m_uid] = DateTime.Now;

                if (mode == "Off" || _peerReported.Contains(peer.m_uid)) continue;
                double age = (DateTime.Now - _peerFirstSeen[peer.m_uid]).TotalSeconds;
                if (age <= GraceSeconds()) continue;

                string who = !string.IsNullOrEmpty(peer.m_playerName) ? peer.m_playerName : ("peer " + peer.m_uid);
                bool kickNoReport = false;
                try { kickNoReport = KickNoReportCfg != null && KickNoReportCfg.Value; } catch { }
                if (mode == "Kick" && kickNoReport)
                {
                    Log.LogWarning($"[Enforce] {who}: no version report within grace; kicking.");
                    SendNotice(peer.m_uid,
                        "Chưa nhận được báo cáo phiên bản mod. Hãy đóng game và mở lại (Updater sẽ tự kiểm tra cập nhật), rồi vào lại server.");
                    _pendingKicks[peer.m_uid] = now + 5f;
                    _peerReported.Add(peer.m_uid); // avoid repeated notices
                }
                else if (_noReportWarned.Add(peer.m_uid))
                {
                    Log.LogWarning($"[Enforce] {who}: no version report yet (grace {GraceSeconds()}s passed).");
                }
            }

            // Cleanup departed peers.
            var gone = new List<long>();
            foreach (long id in _peerFirstSeen.Keys)
                if (!alive.Contains(id)) gone.Add(id);
            foreach (long id in gone)
            {
                _peerFirstSeen.Remove(id);
                _peerReported.Remove(id);
                _noReportWarned.Remove(id);
                _pendingKicks.Remove(id);
            }

            // Execute due kicks.
            var due = new List<long>();
            foreach (KeyValuePair<long, float> kv in _pendingKicks)
                if (now >= kv.Value) due.Add(kv.Key);
            foreach (long id in due)
            {
                _pendingKicks.Remove(id);
                try
                {
                    ZNetPeer peer = ZNet.instance.GetPeer(id);
                    if (peer != null)
                    {
                        Log.LogWarning($"[Enforce] disconnecting outdated peer {id}.");
                        ZNet.instance.Disconnect(peer);
                    }
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"[Enforce] disconnect failed for peer {id}: {ex.Message}");
                }
            }
        }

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
                    State.Set(m.guid, m.version, State.Mods.ContainsKey(m.guid) ? State.Mods[m.guid].Status : ModStatus.Unknown, m.changelog);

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
                    string notice = BuildStagedNotice(stagedMods);
                    Toast.Show?.Invoke("Có bản cập nhật mới", notice + " Hãy đóng game và mở lại để áp dụng.");
                    UiOpenPanel?.Invoke(notice + " Hãy đóng game và mở lại để áp dụng.");
                }
            }
            else
            {
                Log.LogInfo($"UpToDate: all {upToDateCount} managed file(s) current.");
            }

            BuildReport();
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
        private Text _noticeText;
        private bool _pendingOpen;
        private string _pendingNotice;
        private string _pendingTitle;
        private string _pendingBody;
        private static System.Reflection.MethodInfo _legacyGetKeyDown;
        private static bool _legacyTried;

        private void Awake()
        {
            UpdaterPlugin.Toast.Show = ShowToast;
            UpdaterPlugin.UiOpenPanel = OpenPanelAuto;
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
                    if (_pendingOpen)
                    {
                        _pendingOpen = false;
                        string n = _pendingNotice;
                        _pendingNotice = null;
                        DoOpenPanel(n);
                    }
                    return;
                }

                if (F8Pressed())
                {
                    _panelOpen = !_panelOpen;
                    if (_panel != null) _panel.SetActive(_panelOpen);
                    if (!_panelOpen && _noticeText != null) _noticeText.gameObject.SetActive(false);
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
            UpdaterPlugin.UiOpenPanel = null;
            if (_panelOpen)
            {
                try { Jotunn.Managers.GUIManager.BlockInput(false); } catch { }
            }
        }

        private void OpenPanelAuto(string notice)
        {
            try
            {
                if (!_built)
                {
                    _pendingOpen = true;
                    _pendingNotice = notice;
                    return;
                }
                DoOpenPanel(notice);
            }
            catch { }
        }

        private void DoOpenPanel(string notice)
        {
            if (_noticeText != null)
            {
                _noticeText.gameObject.SetActive(!string.IsNullOrEmpty(notice));
                _noticeText.text = notice ?? "";
            }
            _panelOpen = true;
            if (_panel != null) _panel.SetActive(true);
            try { Jotunn.Managers.GUIManager.BlockInput(true); } catch { }
            RefreshPanel();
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
                new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-259f, -425f), 470f, 440f, false);
            _panel.name = "ValheimVNUpdaterPanel";

            Jotunn.Managers.GUIManager.Instance.CreateText("TRÌNH CẬP NHẬT VALHEIMVN", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -34f),
                norseBold, 24, GoldText, true, OutlineBlack, 430f, 38f, false);
            Jotunn.Managers.GUIManager.Instance.CreateText("Các mod tự phát triển (dev.valheim-vn.*)", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -62f),
                averia, 15, DimText, true, OutlineBlack, 430f, 24f, false);

            GameObject notice = Jotunn.Managers.GUIManager.Instance.CreateText("", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -92f),
                averiaBold, 16, new Color(1f, 0.80f, 0.45f, 1f), true, OutlineBlack, 412f, 44f, true);
            _noticeText = notice.GetComponent<Text>();
            _noticeText.horizontalOverflow = HorizontalWrapMode.Wrap;
            notice.SetActive(false);

            GameObject rows = Jotunn.Managers.GUIManager.Instance.CreateText("", _panel.transform,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -140f),
                averia, 17, BodyText, true, OutlineBlack, 422f, 150f, true);
            _rowsText = rows.GetComponent<Text>();

            GameObject checkBtn = Jotunn.Managers.GUIManager.Instance.CreateButton("Kiểm tra cập nhật", _panel.transform,
                new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(-118f, 54f), 210f, 42f);
            Button cb = checkBtn.GetComponent<Button>();
            if (cb != null) cb.onClick.AddListener(() => UpdaterPlugin.RequestCheck(this));

            GameObject closeBtn = Jotunn.Managers.GUIManager.Instance.CreateButton("Đóng", _panel.transform,
                new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(118f, 54f), 210f, 42f);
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

        private readonly System.Collections.Generic.List<GameObject> _rowObjs =
            new System.Collections.Generic.List<GameObject>();

        private void RefreshPanel()
        {
            try
            {
                if (!_built || _panel == null) return;
                foreach (GameObject o in _rowObjs) if (o != null) Destroy(o);
                _rowObjs.Clear();

                Jotunn.Managers.GUIManager gui = Jotunn.Managers.GUIManager.Instance;
                Font averia = gui.AveriaSerif;
                Font averiaBold = gui.AveriaSerifBold;
                Transform parent = _panel.transform;
                float y = -122f;
                int shown = 0;
                var notes = new System.Collections.Generic.List<string>();

                var mods = new System.Collections.Generic.List<UpdaterPlugin.ModUiState>(UpdaterPlugin.State.Mods.Values);
                mods.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));
                foreach (UpdaterPlugin.ModUiState s in mods)
                {
                    if (s.Guid == "dev.valheim-vn.updater.patcher") continue;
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
                    GameObject row = gui.CreateText(
                        UpdaterPlugin.FriendlyName(s.Guid) + ver + "\n" + status, parent,
                        new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, y),
                        averia, 17, BodyText, true, OutlineBlack, 412f, 48f, false);
                    _rowObjs.Add(row);
                    y -= 56f;
                    shown++;
                    if (s.Status == UpdaterPlugin.ModStatus.Staged && !string.IsNullOrEmpty(s.Changelog))
                        notes.Add(UpdaterPlugin.FriendlyName(s.Guid) + ": " + s.Changelog);
                }

                if (shown == 0)
                {
                    GameObject empty = gui.CreateText("Chưa có dữ liệu. Nhấn \"Kiểm tra cập nhật\".", parent,
                        new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, y),
                        averia, 16, BodyText, true, OutlineBlack, 412f, 28f, false);
                    _rowObjs.Add(empty);
                    y -= 56f;
                }

                if (notes.Count > 0)
                {
                    y -= 6f;
                    GameObject head = gui.CreateText("GHI CHÚ PHIÊN BẢN", parent,
                        new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, y),
                        averiaBold, 15, GoldText, true, OutlineBlack, 412f, 26f, false);
                    _rowObjs.Add(head);
                    y -= 30f;
                    foreach (string note in notes)
                    {
                        GameObject noteGo = gui.CreateText("• " + note, parent,
                            new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, y),
                            averia, 16, BodyText, true, OutlineBlack, 412f, 52f, true);
                        _rowObjs.Add(noteGo);
                        y -= 56f;
                    }
                }

                if (_footerText != null)
                {
                    _footerText.text = "Kiểm tra cuối: "
                        + (UpdaterPlugin.State.LastCheck == DateTime.MinValue
                            ? "chưa có"
                            : UpdaterPlugin.State.LastCheck.ToString("dd/MM/yyyy HH:mm"));
                }
            }
            catch { }
        }
    }
}
