using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;

namespace Framework.Editor
{
    // ════════════════════════════════════════════════════════════════
    // 共享工具（内部使用，对外不暴露）
    // ════════════════════════════════════════════════════════════════

    /// <summary><see cref="AddrHelper.RegisterOrFixEntry"/> 对单个资源的处理结果，Editor 工具层内部使用。</summary>
    internal enum EntrySyncResult
    {
        /// <summary>已登记且地址正确，未做任何改动。</summary>
        Unchanged,

        /// <summary>原先未登记，已新建条目。</summary>
        Added,

        /// <summary>已登记但地址不对，已在原分组内修正。</summary>
        AddressFixed,
    }

    internal static class AddrHelper
    {
        // ── 唯一需要配置的常量 ────────────────────────────────────
        internal const string Root  = "Assets/ResourcesOut";
        internal const string Label = "remote";

        internal static readonly HashSet<string> SupportedExt = new HashSet<string>
        {
            ".prefab", ".unity", ".mat",  ".png",  ".jpg", ".jpeg",
            ".wav",    ".mp3",   ".ogg",  ".anim", ".controller",
            ".asset",  ".fbx",   ".obj", ".bytes",
        };

        /// <summary>AssetPath → 无扩展名相对地址。不在 Root 下返回 null。</summary>
        internal static string Address(string assetPath)
        {
            string prefix = Root + "/";
            if (!assetPath.StartsWith(prefix)) return null;
            string rel = assetPath.Substring(prefix.Length);
            string ext = Path.GetExtension(rel);
            return string.IsNullOrEmpty(ext) ? rel : rel.Substring(0, rel.Length - ext.Length);
        }

        /// <summary>一级子目录名 = 分组名。直属根目录的文件返回 null。</summary>
        internal static string GroupName(string assetPath)
        {
            string prefix = Root + "/";
            if (!assetPath.StartsWith(prefix)) return null;
            string rel   = assetPath.Substring(prefix.Length);
            int    slash = rel.IndexOf('/');
            return slash >= 0 ? rel.Substring(0, slash) : null;
        }

        /// <summary>
        /// 使单个资源的条目符合目录约定，是自动登记与全量同步共用的唯一登记入口。
        /// 已登记的资源留在当前分组，只修正地址——使用方可以把一个目录拆进多个分组；
        /// 目录同名分组只在确实需要新建条目时才获取或创建。
        /// </summary>
        /// <param name="settings">登记目标；返回值不是 <see cref="EntrySyncResult.Unchanged"/> 时由调用方标脏并保存。</param>
        /// <param name="guid">资源 GUID。</param>
        /// <param name="groupName">未登记时归入的分组名，见 <see cref="GroupName"/>。</param>
        /// <param name="address">期望地址，见 <see cref="Address"/>。</param>
        /// <param name="logTag">日志前缀，用于区分触发来源。</param>
        internal static EntrySyncResult RegisterOrFixEntry(
            AddressableAssetSettings settings, string guid, string groupName, string address, string logTag)
        {
            var existing = settings.FindAssetEntry(guid);
            if (existing == null)
            {
                var group = GetOrCreateRemoteGroup(settings, groupName);
                var entry = settings.CreateOrMoveEntry(guid, group, false, false);
                entry.address = address;
                entry.SetLabel(Label, true, true, false);
                Debug.Log($"[{logTag}] 注册 [{groupName}] {address}");
                return EntrySyncResult.Added;
            }

            if (existing.address == address) return EntrySyncResult.Unchanged;

            Debug.Log($"[{logTag}] 修正 [{existing.parentGroup.Name}] {existing.address}  →  {address}");
            existing.address = address;
            return EntrySyncResult.AddressFixed;
        }

        /// <summary>获取或自动创建远端分组（目录名即分组名，若分组已存在但路径仍为默认 Local 则自动修正为 Remote）。</summary>
        internal static AddressableAssetGroup GetOrCreateRemoteGroup(
            AddressableAssetSettings settings, string groupName)
        {
            var group = settings.FindGroup(groupName);
            if (group != null)
            {
                EnsureRemotePaths(settings, group);
                return group;
            }

            group = CreateBundledGroup(settings, groupName,
                AddressableAssetSettings.kRemoteBuildPath, AddressableAssetSettings.kRemoteLoadPath);
            Debug.Log($"[Addressables] 自动创建远端分组 [{groupName}]");
            return group;
        }

        /// <summary>
        /// 把已存在分组的构建/加载路径修正为 Remote 并标脏 schema，随下一次 SaveAssets 落盘；
        /// 路径已正确或分组没有 <see cref="BundledAssetGroupSchema"/> 时不做改动。
        /// </summary>
        internal static void EnsureRemotePaths(AddressableAssetSettings settings, AddressableAssetGroup group)
        {
            var schema = group.GetSchema<BundledAssetGroupSchema>();
            if (schema == null) return;

            if (schema.BuildPath.GetName(settings) == AddressableAssetSettings.kRemoteBuildPath &&
                schema.LoadPath.GetName(settings) == AddressableAssetSettings.kRemoteLoadPath) return;

            schema.BuildPath.SetVariableByName(settings, AddressableAssetSettings.kRemoteBuildPath);
            schema.LoadPath.SetVariableByName(settings, AddressableAssetSettings.kRemoteLoadPath);
            EditorUtility.SetDirty(schema);
            Debug.Log($"[Addressables] 修正远端分组 [{group.Name}] 构建/加载路径为 Remote");
        }

        /// <summary>
        /// 新建 PackTogether 打包的分组（BundledAssetGroupSchema + ContentUpdateGroupSchema），
        /// 构建/加载路径指向给定 Profile 变量，并保证路径随下一次 SaveAssets 落盘。
        /// </summary>
        /// <param name="settings">目标 Addressables Settings。</param>
        /// <param name="groupName">分组名。</param>
        /// <param name="buildPathVariable">构建路径 Profile 变量名，如 <see cref="AddressableAssetSettings.kRemoteBuildPath"/>。</param>
        /// <param name="loadPathVariable">加载路径 Profile 变量名，如 <see cref="AddressableAssetSettings.kRemoteLoadPath"/>。</param>
        internal static AddressableAssetGroup CreateBundledGroup(
            AddressableAssetSettings settings, string groupName,
            string buildPathVariable, string loadPathVariable)
        {
            var group = settings.CreateGroup(groupName, false, false, true, null);
            var schema = group.AddSchema<BundledAssetGroupSchema>();
            schema.BuildPath.SetVariableByName(settings, buildPathVariable);
            schema.LoadPath.SetVariableByName(settings, loadPathVariable);
            schema.BundleMode = BundledAssetGroupSchema.BundlePackingMode.PackTogether;
            // schema 是独立资产：AddSchema 内部已按默认 Local 路径落盘一次，且 Validate 换掉了 BuildPath/LoadPath 实例，
            // 新实例没有挂 OnValueChanged 标脏回调。不显式标脏，后续 SaveAssets 不会重写它，上面的设置只留在内存，
            // 编辑器重启或 batchmode 退出后分组退回 Local 路径。
            EditorUtility.SetDirty(schema);
            group.AddSchema<ContentUpdateGroupSchema>();
            return group;
        }
    }

    // ════════════════════════════════════════════════════════════════
    /// <summary>
    /// Addressables 管理工具（菜单：Framework →）
    ///
    /// 约定：Assets/ResourcesOut/[GroupName]/路径/文件.ext
    ///         → 分组 GroupName，地址 GroupName/路径/文件（无扩展名）
    ///   新增目录 = 自动创建同名分组，无需修改任何代码。
    ///
    /// 菜单说明：
    ///   Register Assets (Sync)   日常使用：全量同步 ResourcesOut 到 Addressables
    ///   Validate Addressables    排查问题：打印所有分组与条目，检查地址规范
    /// </summary>
    // ════════════════════════════════════════════════════════════════
    public static class AddressablesSetup
    {
        private const string HotUpdateRemoteProfileName = "HotUpdateRemote";
        private const string FullPackageLocalProfileName = "FullPackageLocal";

        // ─── 全量同步（主要工具） ─────────────────────────────────
        /// <summary>
        /// 幂等操作：扫描 ResourcesOut，使 Addressables 与磁盘完全一致。
        ///   • 新文件       → 注册为独立条目，分组 = 一级目录名（按需自动创建）
        ///   • 地址不规范   → 自动修正为无扩展名相对路径，条目留在当前分组
        ///   • 路径非远端   → 已存在的目录同名分组，构建/加载路径修正为 Remote
        ///   • 文件已删除   → 移除对应条目
        /// 初次使用、批量导入、或自动注册失效时执行。
        /// </summary>
        [MenuItem("Framework/Register Assets (Sync ResourcesOut)")]
        public static void RegisterAssets()
        {
            var settings = GetOrInitSettings();
            if (settings == null) return;

            SyncAssets(settings);
        }

        /// <summary>
        /// 对给定 Settings 执行一次全量同步并落盘；<see cref="RegisterAssets"/> 传入工程默认 Settings。
        /// </summary>
        /// <param name="settings">同步目标，不得为空，须已持久化为资产。</param>
        internal static void SyncAssets(AddressableAssetSettings settings)
        {
            int added = 0, updated = 0, removed = 0, skipped = 0;

            // ── Step 1：收集磁盘上所有受支持的资产 ───────────────
            var toRegister = new Dictionary<string, (string groupName, string address)>();
            foreach (string guid in AssetDatabase.FindAssets("", new[] { AddrHelper.Root }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (AssetDatabase.IsValidFolder(path)) continue;

                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (!AddrHelper.SupportedExt.Contains(ext)) continue;

                string address   = AddrHelper.Address(path);
                string groupName = AddrHelper.GroupName(path);
                if (address == null || groupName == null) continue;

                toRegister[guid] = (groupName, address);
            }

            // ── Step 2：移除已不存在文件所对应的旧条目 ───────────
            var directoryGroups = new HashSet<string>();
            foreach (var v in toRegister.Values) directoryGroups.Add(v.groupName);
            var managed = new HashSet<string>(directoryGroups) { "Framework" };

            foreach (var group in settings.groups)
            {
                if (group == null || !managed.Contains(group.Name)) continue;
                var stale = new List<AddressableAssetEntry>();
                foreach (var entry in group.entries)
                    if (!toRegister.ContainsKey(entry.guid)) stale.Add(entry);
                foreach (var entry in stale)
                {
                    Debug.Log($"[Addressables] 移除 [{group.Name}] {entry.address}");
                    settings.RemoveAssetEntry(entry.guid);
                    removed++;
                }
            }

            // ── Step 3：纠偏已存在的目录同名分组 ─────────────────
            // 条目都已登记的分组不会经过 Step 4 的建组路径，Local 路径只能在这里修正；缺少的分组不在此创建。
            foreach (string groupName in directoryGroups)
            {
                var group = settings.FindGroup(groupName);
                if (group != null) AddrHelper.EnsureRemotePaths(settings, group);
            }

            // ── Step 4：注册或修正条目 ────────────────────────────
            foreach (var kv in toRegister)
            {
                switch (AddrHelper.RegisterOrFixEntry(
                    settings, kv.Key, kv.Value.groupName, kv.Value.address, "Addressables"))
                {
                    case EntrySyncResult.Added:        added++;   break;
                    case EntrySyncResult.AddressFixed: updated++; break;
                    default:                           skipped++; break;
                }
            }

            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
            Debug.Log($"[Addressables] 同步完成  新增:{added}  修正:{updated}  移除:{removed}  跳过:{skipped}");
        }

        // ─── 验证（排查工具） ─────────────────────────────────────
        /// <summary>
        /// 深度校验入口（历史菜单保留，行为升级为完整规则引擎）：
        /// 地址规范、remote/local 路径、label、场景混包、隐式依赖重复打包、
        /// 体积阈值、同步漂移。规则说明见 Resource/ADDRESSABLES_GUIDE.md。
        /// </summary>
        [MenuItem("Framework/Validate Addressables")]
        public static void ValidateAddressables()
        {
            AddressablesValidator.RunAndReport();
        }

        // ─── Profile 方案（A 方案：整包本地化） ───────────────────────
        public static void SetupBuildProfiles()
        {
            var settings = GetOrInitSettings();
            if (settings == null) return;

            var profileSettings = settings.profileSettings;
            string baseProfileId = settings.activeProfileId;

            string hotUpdateProfileId = EnsureProfile(profileSettings, HotUpdateRemoteProfileName, baseProfileId);
            string fullPackageProfileId = EnsureProfile(profileSettings, FullPackageLocalProfileName, baseProfileId);

            // FullPackageLocal：让所有使用 Remote 变量的分组在整包模式下变为“随包本地加载”
            profileSettings.SetValue(
                fullPackageProfileId,
                AddressableAssetSettings.kRemoteBuildPath,
                $"[{AddressableAssetSettings.kLocalBuildPath}]");
            profileSettings.SetValue(
                fullPackageProfileId,
                AddressableAssetSettings.kRemoteLoadPath,
                $"[{AddressableAssetSettings.kLocalLoadPath}]");

            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();

            Debug.Log(
                "[Addressables] Profile 初始化完成：\n" +
                "  - HotUpdateRemote（日常热更）\n" +
                "  - FullPackageLocal（整包内置全部 remote 资源）\n" +
                "整包构建前切 FullPackageLocal，构建后切回 HotUpdateRemote。");
        }

        public static void SwitchToHotUpdateRemote()
        {
            SwitchActiveProfile(HotUpdateRemoteProfileName);
        }

        public static void SwitchToFullPackageLocal()
        {
            SwitchActiveProfile(FullPackageLocalProfileName);
        }

        public static void PrepareFullPackage()
        {
            SetupBuildProfiles();
            SwitchToFullPackageLocal();

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError("[Addressables] Prepare Full Package 失败：Addressables Settings 不存在");
                return;
            }

            // 构建 Addressables 前先过深度校验：Error 级问题（路径错配/场景混包等）直接终止，
            // 与玩家构建的 AddressablesBuildCheck 门禁保持同一标准。
            if (!AddressablesValidator.ValidateForBuild(out string errorSummary))
            {
                Debug.LogError($"[Addressables] Prepare Full Package 终止：{errorSummary}");
                throw new System.InvalidOperationException(errorSummary);
            }

            try
            {
                AddressableAssetSettings.BuildPlayerContent();
                Debug.Log("[Addressables] Prepare Full Package 完成：已 Setup Profiles + 切换 FullPackageLocal + Build Addressables");
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[Addressables] Prepare Full Package 失败：{ex.Message}");
                throw;
            }
        }

        private static string EnsureProfile(
            AddressableAssetProfileSettings profileSettings,
            string profileName,
            string baseProfileId)
        {
            string profileId = profileSettings.GetProfileId(profileName);
            if (!string.IsNullOrEmpty(profileId))
                return profileId;

            profileId = profileSettings.AddProfile(profileName, baseProfileId);
            Debug.Log($"[Addressables] 创建 Profile: {profileName}");
            return profileId;
        }

        private static void SwitchActiveProfile(string profileName)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogWarning("[Addressables] Settings 不存在，请先执行 Setup Profiles");
                return;
            }

            string profileId = settings.profileSettings.GetProfileId(profileName);
            if (string.IsNullOrEmpty(profileId))
            {
                Debug.LogWarning($"[Addressables] 未找到 Profile: {profileName}，请先执行 Setup Profiles");
                return;
            }

            settings.activeProfileId = profileId;
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
            Debug.Log($"[Addressables] 已切换 Active Profile -> {profileName}");
        }

        // ─── 内部：初始化 Settings 并确保 Framework 分组存在 ──────
        private static AddressableAssetSettings GetOrInitSettings()
        {
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                // 干净工作副本可能已有 Settings 资产，但缺少 DefaultObject 包装器或 EditorBuildSettings 引用。
                // 先尝试加载现有资产，再显式赋给 Settings 属性，由 Addressables 官方 API 创建并持久化 DefaultObject.asset。
                settings = AssetDatabase.LoadAssetAtPath<AddressableAssetSettings>(
                    AddressableAssetSettingsDefaultObject.DefaultAssetPath);
                if (settings == null)
                {
                    settings = AddressableAssetSettings.Create(
                        AddressableAssetSettingsDefaultObject.kDefaultConfigFolder,
                        AddressableAssetSettingsDefaultObject.kDefaultConfigAssetName,
                        true,
                        true);
                }
                AddressableAssetSettingsDefaultObject.Settings = settings;
                Debug.Log("[Addressables] Settings 与 DefaultObject 持久化初始化完成");
            }

            // 确保 Framework 本地分组存在（唯一的特殊分组，随包内置）
            if (settings.FindGroup("Framework") == null)
            {
                AddrHelper.CreateBundledGroup(settings, "Framework",
                    AddressableAssetSettings.kLocalBuildPath, AddressableAssetSettings.kLocalLoadPath);
                Debug.Log("[Addressables] 创建本地分组 [Framework]");
            }

            return settings;
        }
    }

    // ════════════════════════════════════════════════════════════════
    /// <summary>
    /// 资产导入自动注册（AssetPostprocessor，无菜单，自动触发）
    ///
    /// 文件放入 Assets/ResourcesOut/ 子目录 → Unity 导入时自动：
    ///   • 未登记 → 按一级目录名获取（或创建）分组，注册为独立条目，地址 = 无扩展名相对路径，打上 remote label
    ///   • 已登记 → 留在当前分组，仅在地址不对时修正地址，不新建分组、不改分组路径
    /// 无需手动勾选 Addressable，无需手动跑菜单。
    /// </summary>
    // ════════════════════════════════════════════════════════════════
    public class AddressableAutoRegistrar : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(
            string[] importedAssets, string[] deletedAssets,
            string[] movedAssets,    string[] movedFromAssetPaths)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null) return;

            bool dirty = false;
            foreach (string path in importedAssets) dirty |= TryRegister(settings, path);
            foreach (string path in movedAssets)    dirty |= TryRegister(settings, path);

            if (dirty) { EditorUtility.SetDirty(settings); AssetDatabase.SaveAssets(); }
        }

        /// <summary>
        /// 导入或移动后登记单个资源；不受管的路径（文件夹、不支持的扩展名、不在一级子目录下）直接忽略。
        /// </summary>
        /// <param name="settings">登记目标，不得为空。</param>
        /// <param name="assetPath">已完成导入的资源路径。</param>
        /// <returns>true 表示条目有改动，调用方须标脏并保存 <paramref name="settings"/>。</returns>
        internal static bool TryRegister(AddressableAssetSettings settings, string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return false;

            string ext = Path.GetExtension(assetPath).ToLowerInvariant();
            if (!AddrHelper.SupportedExt.Contains(ext)) return false;

            string address   = AddrHelper.Address(assetPath);
            string groupName = AddrHelper.GroupName(assetPath);
            if (address == null || groupName == null) return false;

            string guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid)) return false;

            return AddrHelper.RegisterOrFixEntry(settings, guid, groupName, address, "AutoRegister")
                != EntrySyncResult.Unchanged;
        }
    }
}
