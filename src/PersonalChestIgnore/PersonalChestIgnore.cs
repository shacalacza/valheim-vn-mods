using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace PersonalChestIgnore
{
    // Keeps private chests out of the automatic storage systems
    // (OdinStorage terminal incl. UI Enhanced, CraftingStorageLink pulls,
    // QuickStackStore). Private chests remain fully usable by hand.
    //
    // 1.1.0 hardening: the terminal deposit paths enumerate containers
    // outside StorageScanner.NearbyChests (OdinBridge.GetNearbyChests in
    // OdinStorageUIEnhanced, MultiUserChest.ContainerHandler in the base
    // terminal) and write via ZNetView.ClaimOwnership, bypassing the
    // manual-open gate. This version therefore also:
    //  - treats a container as personal when MultiUserChest says the local
    //    player may not open it (CanOpenContainer == false), not only on
    //    prefab/vanilla-privacy matches,
    //  - filters OdinBridge.GetNearbyChests and TransferAcrossChests targets,
    //  - denies MultiUserChest.ContainerHandler.AddItemToChest into
    //    personal chests for non-owners,
    //  - refuses non-owner ZNetView.ClaimOwnership() calls on personal
    //    chests (single choke point for every automated transfer).
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency("com.nicolai.odinstorage", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("dev.valheim.odinstorage.ui.enhanced", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.custom.valheim.craftingstoragelink", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("goldenrevolver.quick_stack_store", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("org.bepinex.mod.multiuserchest", BepInDependency.DependencyFlags.SoftDependency)]
    public class PersonalChestIgnorePlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "dev.valheim-vn.personal-chest-ignore";
        public const string PluginName = "Personal Chest Ignore";
        public const string PluginVersion = "1.1.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> IgnorePersonalChests;
        internal static ConfigEntry<bool> IgnoreInOdinStorage;
        internal static ConfigEntry<bool> IgnoreInCraftingStorageLink;
        internal static ConfigEntry<bool> IgnoreInQuickStackArea;
        internal static ConfigEntry<bool> MatchPrivacySettingPrivate;
        internal static ConfigEntry<bool> BlockOwnershipClaim;
        internal static ConfigEntry<bool> LogBlockedTransfers;

        private Harmony _harmony;
        private static int _hooks;

        private static MethodInfo _mucCanOpen;
        private static Type _mucRequestChestAddType;

        private void Awake()
        {
            Log = Logger;

            IgnorePersonalChests = Config.Bind("General", "IgnorePersonalChests", true,
                "Bo qua Ruong ca nhan (Personal Chest) khoi he thong kho chung, che tao, va cat do khu vuc.");
            IgnoreInOdinStorage = Config.Bind("Targets", "IgnoreInOdinStorage", true,
                "Bo qua Ruong ca nhan trong OdinStorage / OdinStorage UI Enhanced (nut O).");
            IgnoreInCraftingStorageLink = Config.Bind("Targets", "IgnoreInCraftingStorageLink", true,
                "Bo qua Ruong ca nhan khi Che tao, Xay dung [G], Lo nung, va Ban Phu phep Epic Loot.");
            IgnoreInQuickStackArea = Config.Bind("Targets", "IgnoreInQuickStackArea", true,
                "Bo qua Ruong ca nhan khi Cat nhanh / Lay lai do khu vuc cua QuickStackStore.");
            BlockOwnershipClaim = Config.Bind("Targets", "BlockOwnershipClaim", true,
                "Chan nguoi khong so huu nhan quyen so huu (ClaimOwnership) tren ruong ca nhan: terminal khong the gui do vao ruong cua nguoi khac.");
            MatchPrivacySettingPrivate = Config.Bind("Detection", "MatchPrivacySettingPrivate", true,
                "Coi moi ruong co che do Rieng tu (Container.PrivacySetting.Private) la Ruong ca nhan (ngoai prefab piece_chest_private).");
            LogBlockedTransfers = Config.Bind("Diagnostics", "LogBlockedTransfers", true,
                "Ghi log moi lan chan thao tac tu dong lien quan ruong ca nhan (muc Info).");

            _harmony = new Harmony(PluginGuid);
            ResolveMultiUserChestApi();
            ApplyPatches();

            Log.LogInfo(string.Format("{0} {1} initialized ({2} storage hooks active).", PluginName, PluginVersion, _hooks));
        }

        private void OnDestroy()
        {
            if (_harmony != null) _harmony.UnpatchSelf();
        }

        private void ApplyPatches()
        {
            // 1. OdinStorage: OdinStorage.StorageScanner.NearbyChests(Vector3, float)
            Assembly odinAsm = FindAssembly("OdinStorage");
            if (odinAsm != null)
            {
                Type scanner = odinAsm.GetType("OdinStorage.StorageScanner");
                MethodInfo nearby = scanner != null
                    ? AccessTools.Method(scanner, "NearbyChests", new[] { typeof(Vector3), typeof(float) })
                    : null;
                if (nearby != null)
                {
                    _harmony.Patch(nearby, null, new HarmonyMethod(typeof(PersonalChestIgnorePlugin), "OdinNearbyChestsPostfix"));
                    _hooks++;
                    Log.LogInfo("Patched OdinStorage.StorageScanner.NearbyChests");
                }
            }

            // 2. OdinStorageUIEnhanced bridge: its own container enumeration
            //    feeds terminal display, deposit, withdraw and cleanup.
            Assembly uiAsm = FindAssembly("OdinStorageUIEnhanced");
            if (uiAsm != null)
            {
                Type bridge = uiAsm.GetType("OdinStorageUIEnhanced.OdinBridge");
                if (bridge != null)
                {
                    Patch(bridge, "GetNearbyChests", new[] { typeof(Vector3), typeof(float) },
                        postfixName: "OdinBridgeChestsPostfix");
                    Patch(bridge, "TransferAcrossChests", null,
                        prefixName: "OdinBridgeTransferPrefix");
                }
            }

            // 3. MultiUserChest handler used by the base OdinStorage deposit.
            Assembly mucAsm = FindAssembly("MultiUserChest");
            if (mucAsm != null)
            {
                Type handler = mucAsm.GetType("MultiUserChest.ContainerHandler");
                if (handler != null)
                    Patch(handler, "AddItemToChest", null, prefixName: "MucAddPrefix");
            }

            // 4. CraftingStorageLink (also backs EpicLootStorageBridge, BuildStorageHelper, Smelters, Hammer)
            Assembly cslAsm = FindAssembly("CraftingStorageLink");
            if (cslAsm != null)
            {
                Type cslPlugin = cslAsm.GetType("CraftingStorageLink.CraftingStorageLinkPlugin");
                MethodInfo isElig = cslPlugin != null
                    ? AccessTools.Method(cslPlugin, "IsEligibleContainer", new[] { typeof(Player), typeof(Container) })
                    : null;
                if (isElig != null)
                {
                    _harmony.Patch(isElig, new HarmonyMethod(typeof(PersonalChestIgnorePlugin), "CslIsEligiblePrefix"), null);
                    _hooks++;
                    Log.LogInfo("Patched CraftingStorageLinkPlugin.IsEligibleContainer");
                }
            }

            // 5. QuickStackStore: QuickStackStore.AreaStackRestockHelper.CheckContainerPrivacy(Container, long)
            Assembly qsAsm = FindAssembly("QuickStackStore");
            if (qsAsm != null)
            {
                Type helper = qsAsm.GetType("QuickStackStore.AreaStackRestockHelper");
                MethodInfo checkPrivacy = helper != null
                    ? AccessTools.Method(helper, "CheckContainerPrivacy", new[] { typeof(Container), typeof(long) })
                    : null;
                if (checkPrivacy != null)
                {
                    _harmony.Patch(checkPrivacy, new HarmonyMethod(typeof(PersonalChestIgnorePlugin), "QsCheckPrivacyPrefix"), null);
                    _hooks++;
                    Log.LogInfo("Patched QuickStackStore.AreaStackRestockHelper.CheckContainerPrivacy");
                }
            }

            // 6. Ownership-claim guard: single choke point. Every automated
            //    transfer into a chest claims its ZNetView first; refusing
            //    the claim for non-owners stops all of them at once.
            Patch(typeof(ZNetView), "ClaimOwnership", null, prefixName: "ClaimOwnershipPrefix");
        }

        private void Patch(Type type, string methodName, Type[] args,
            string prefixName = null, string postfixName = null)
        {
            if (type == null) return;
            MethodInfo target = args == null
                ? AccessTools.Method(type, methodName)
                : AccessTools.Method(type, methodName, args);
            if (target == null)
            {
                Log.LogWarning($"Method not found: {type.FullName}::{methodName}");
                return;
            }
            try
            {
                _harmony.Patch(target,
                    prefixName == null ? null : new HarmonyMethod(typeof(PersonalChestIgnorePlugin), prefixName),
                    postfixName == null ? null : new HarmonyMethod(typeof(PersonalChestIgnorePlugin), postfixName));
                _hooks++;
                Log.LogInfo($"Patched {target.DeclaringType.FullName}.{target.Name}");
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Failed to patch {target.DeclaringType.FullName}.{target.Name}: {ex.Message}");
            }
        }

        private static Assembly FindAssembly(string simpleName)
        {
            return AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
        }

        private static void ResolveMultiUserChestApi()
        {
            try
            {
                Assembly mucAsm = FindAssembly("MultiUserChest");
                if (mucAsm == null) return;
                Type guiPatch = mucAsm.GetType("MultiUserChest.Patches.InventoryGuiPatch");
                if (guiPatch != null)
                {
                    _mucCanOpen = guiPatch.GetMethod("CanOpenContainer",
                        BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Container) }, null);
                    if (_mucCanOpen != null)
                        Log.LogInfo("MultiUserChest access check hooked (CanOpenContainer).");
                }
                _mucRequestChestAddType = mucAsm.GetType("MultiUserChest.RequestChestAdd");
            }
            catch (Exception ex)
            {
                Log.LogWarning($"MultiUserChest API resolve failed: {ex.Message}");
            }
        }

        // Structural privacy (prefab / vanilla privacy flag). Unchanged from 1.0.0.
        internal static bool IsPersonalChest(Container c)
        {
            if (c == null) return false;
            if (MatchPrivacySettingPrivate != null && MatchPrivacySettingPrivate.Value
                && c.m_privacy == Container.PrivacySetting.Private)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(c.name)
                && c.name.StartsWith("piece_chest_private", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(c.m_name)
                && string.Equals(c.m_name, "$piece_chestprivate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        // Personal *for the local player*: structural privacy, or the local
        // player may not open the container under MultiUserChest rules.
        // This is exactly the manual-open gate, so "cannot open by hand"
        // and "invisible to automation" stay consistent. On a dedicated
        // server (no local player) only structural privacy applies.
        internal static bool IsPersonalForLocalPlayer(Container c)
        {
            if (c == null) return false;
            if (IsPersonalChest(c)) return true;
            if (_mucCanOpen != null && Player.m_localPlayer != null)
            {
                try
                {
                    object r = _mucCanOpen.Invoke(null, new object[] { c });
                    if (r is bool canOpen && !canOpen) return true;
                }
                catch { }
            }
            return false;
        }

        private static FieldInfo _pieceCreatorField;

        private static long GetCreatorId(Container c)
        {
            try
            {
                Piece piece = c.GetComponent<Piece>();
                if (piece == null) return 0L;
                if (_pieceCreatorField == null)
                    _pieceCreatorField = AccessTools.Field(typeof(Piece), "m_creator");
                if (_pieceCreatorField == null) return 0L;
                object v = _pieceCreatorField.GetValue(piece);
                return v is long id ? id : 0L;
            }
            catch { return 0L; }
        }

        private static bool IsLocalPlayerCreator(Container c)
        {
            Player lp = Player.m_localPlayer;
            if (lp == null) return false;
            long creator = GetCreatorId(c);
            return creator != 0L && creator == lp.GetPlayerID();
        }

        private static bool IsLocalPlayerAdminOrHost()
        {
            try { return ZNet.instance != null && ZNet.instance.LocalPlayerIsAdminOrHost(); }
            catch { return false; }
        }

        private static bool MasterOn()
        {
            return IgnorePersonalChests != null && IgnorePersonalChests.Value;
        }

        // --- OdinStorage base scanner -------------------------------------

        private static void OdinNearbyChestsPostfix(ref IEnumerable<Container> __result)
        {
            if (__result == null) return;
            if (!MasterOn()) return;
            if (IgnoreInOdinStorage == null || !IgnoreInOdinStorage.Value) return;
            __result = FilterContainers(__result);
        }

        private static IEnumerable<Container> FilterContainers(IEnumerable<Container> source)
        {
            foreach (Container c in source)
            {
                if (c == null || IsPersonalForLocalPlayer(c)) continue;
                yield return c;
            }
        }

        // --- OdinStorageUIEnhanced bridge ---------------------------------

        private static void OdinBridgeChestsPostfix(ref List<Container> __result)
        {
            try
            {
                if (!MasterOn() || IgnoreInOdinStorage == null || !IgnoreInOdinStorage.Value) return;
                if (__result == null) return;
                int removed = __result.RemoveAll(c => c == null || IsPersonalForLocalPlayer(c));
                if (removed > 0 && LogBlockedTransfers != null && LogBlockedTransfers.Value)
                    Log.LogInfo($"OdinStorageUIEnhanced: filtered {removed} private chest(s) out of terminal scan.");
            }
            catch { }
        }

        private static void OdinBridgeTransferPrefix(List<Container> chests)
        {
            try
            {
                if (!MasterOn() || IgnoreInOdinStorage == null || !IgnoreInOdinStorage.Value) return;
                if (chests == null) return;
                int removed = chests.RemoveAll(c => c == null || IsPersonalForLocalPlayer(c));
                if (removed > 0 && LogBlockedTransfers != null && LogBlockedTransfers.Value)
                    Log.LogInfo($"OdinStorageUIEnhanced: blocked transfer targeting {removed} private chest(s).");
            }
            catch { }
        }

        // --- MultiUserChest deposit handler --------------------------------

        private static bool MucAddPrefix(Container container, ref object __result)
        {
            try
            {
                if (!MasterOn()) return true;
                if (container == null || !IsPersonalForLocalPlayer(container)) return true;
                if (IsLocalPlayerCreator(container) || IsLocalPlayerAdminOrHost()) return true;
                if (Player.m_localPlayer == null && !(ZNet.instance != null && ZNet.instance.IsServer()))
                    return true;
                if (_mucRequestChestAddType != null)
                {
                    try { __result = Activator.CreateInstance(_mucRequestChestAddType); }
                    catch { __result = null; }
                }
                if (LogBlockedTransfers != null && LogBlockedTransfers.Value)
                    Log.LogInfo($"MultiUserChest: blocked AddItemToChest into private chest '{container.name}'.");
                return false;
            }
            catch { return true; }
        }

        // --- Ownership-claim guard -----------------------------------------

        private static bool ClaimOwnershipPrefix(ZNetView __instance)
        {
            try
            {
                if (!MasterOn()) return true;
                if (BlockOwnershipClaim == null || !BlockOwnershipClaim.Value) return true;
                if (__instance == null || __instance.IsOwner()) return true;
                Container c = __instance.GetComponent<Container>();
                if (c == null) return true;
                if (!IsPersonalForLocalPlayer(c)) return true;
                if (IsLocalPlayerAdminOrHost()) return true;

                Player lp = Player.m_localPlayer;
                if (lp != null)
                {
                    if (IsLocalPlayerCreator(c)) return true;
                }
                else if (ZNet.instance != null && ZNet.instance.IsServer())
                {
                    // Dedicated server: automated claims on personal chests
                    // (e.g. smelter feeding) are never legitimate here.
                    // Player-initiated claims happen on the player's client.
                }
                else
                {
                    return true;
                }

                if (LogBlockedTransfers != null && LogBlockedTransfers.Value)
                    Log.LogInfo($"Blocked non-owner ownership claim on private chest '{c.name}'.");
                return false;
            }
            catch { return true; }
        }

        // --- CraftingStorageLink / QuickStackStore (unchanged gates) -------

        private static bool CslIsEligiblePrefix(Container container, ref bool __result)
        {
            if (IgnorePersonalChests == null || !IgnorePersonalChests.Value) return true;
            if (IgnoreInCraftingStorageLink == null || !IgnoreInCraftingStorageLink.Value) return true;
            if (IsPersonalForLocalPlayer(container))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool QsCheckPrivacyPrefix(Container container, ref bool __result)
        {
            if (IgnorePersonalChests == null || !IgnorePersonalChests.Value) return true;
            if (IgnoreInQuickStackArea == null || !IgnoreInQuickStackArea.Value) return true;
            if (IsPersonalForLocalPlayer(container))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }
}
