using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Framework.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;

namespace Framework.Tests
{
    /// <summary>
    /// Addressables 分组建组与资源登记单测：在临时目录建一份独立的持久化 Settings，工程默认 Settings 在用例期间不落盘。
    /// 分组路径的断言以磁盘上的 schema 资产为准——内存值正确但没落盘时，编辑器重启或 batchmode 退出后就会丢失。
    /// </summary>
    public class AddressablesGroupSetupTests
    {
        private const string TempRoot = "Assets/__AddressablesGroupSetupTests";

        // 登记逻辑只认 ResourcesOut 下的资源，受管资源只能建在真实根目录里；目录名即它对应的分组名。
        private const string ManagedGroup = "__AddressablesGroupSetupTests";
        private const string ManagedFolder = AddrHelper.Root + "/" + ManagedGroup;
        private const string ManagedAssetPath = ManagedFolder + "/Unit/Soldier.bytes";
        private const string ManagedAddress = ManagedGroup + "/Unit/Soldier";

        private AddressableAssetSettings _settings;

        // 工程默认 Settings 的资产后处理器会把工程内新导入的任何分组资产收进自己的分组列表，
        // 临时分组因此会进入工程 Settings 的内存状态。用例期间由 ProjectSettingsSaveBlocker 拦住它的落盘，
        // TearDown 只需还原内存；磁盘文件始终不变，不需要事后写回。
        private AddressableAssetSettings _projectSettings;
        private List<AddressableAssetGroup> _projectGroups;
        private string _projectSettingsPath;
        private string _projectSettingsText;
        private bool _createdResourcesRoot;

        [SetUp]
        public void SetUp()
        {
            AssetDatabase.DeleteAsset(TempRoot);
            AssetDatabase.DeleteAsset(ManagedFolder);
            _createdResourcesRoot = false;

            _projectSettings = AddressableAssetSettingsDefaultObject.Settings;
            if (_projectSettings != null)
            {
                _projectGroups = new List<AddressableAssetGroup>(_projectSettings.groups);
                _projectSettingsPath = AssetDatabase.GetAssetPath(_projectSettings);
                _projectSettingsText = File.ReadAllText(_projectSettingsPath);
                ProjectSettingsSaveBlocker.BlockedPath = _projectSettingsPath;
            }

            _settings = AddressableAssetSettings.Create(TempRoot, "TestSettings", true, true);
            Assert.IsNotNull(_settings, "临时 Addressables Settings 创建失败");
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                _settings = null;
                AssetDatabase.DeleteAsset(TempRoot);
                AssetDatabase.DeleteAsset(_createdResourcesRoot ? AddrHelper.Root : ManagedFolder);
                if (_projectSettings != null) RestoreProjectSettings();
            }
            finally
            {
                ProjectSettingsSaveBlocker.BlockedPath = null;
                _projectSettings = null;
            }
        }

        /// <summary>丢弃工程 Settings 在用例期间的内存改动。须在解除落盘拦截之前调用，否则脏状态会随下一次保存写盘。</summary>
        private void RestoreProjectSettings()
        {
            _projectSettings.groups.Clear();
            _projectSettings.groups.AddRange(_projectGroups);
            EditorUtility.ClearDirty(_projectSettings);
            AssetDatabase.ImportAsset(_projectSettingsPath, ImportAssetOptions.ForceUpdate);

            Assert.IsFalse(EditorUtility.IsDirty(_projectSettings), "工程默认 Settings 仍有未保存的改动");
            Assert.AreEqual(_projectSettingsText, File.ReadAllText(_projectSettingsPath), "用例改动了工程默认 Settings 文件");
        }

        /// <summary>用例期间把工程默认 Settings 从保存列表中剔除；未设置路径时不影响任何保存。</summary>
        private sealed class ProjectSettingsSaveBlocker : AssetModificationProcessor
        {
            internal static string BlockedPath;

            private static string[] OnWillSaveAssets(string[] paths) =>
                BlockedPath == null ? paths : paths.Where(path => path != BlockedPath).ToArray();
        }

        [Test]
        public void 新建远端分组一次运行即把Remote路径写入磁盘()
        {
            AddressableAssetGroup group = AddrHelper.GetOrCreateRemoteGroup(_settings, "Battle");
            AssetDatabase.SaveAssets();

            AssertPersistedPaths(group,
                AddressableAssetSettings.kRemoteBuildPath, AddressableAssetSettings.kRemoteLoadPath);
        }

        [Test]
        public void 已存在的Local分组被修正为Remote并写入磁盘()
        {
            AddressableAssetGroup group = CreateLocalGroup("BattleArt");

            AddressableAssetGroup fixedGroup = AddrHelper.GetOrCreateRemoteGroup(_settings, "BattleArt");
            AssetDatabase.SaveAssets();

            Assert.AreSame(group, fixedGroup);
            AssertPersistedPaths(group,
                AddressableAssetSettings.kRemoteBuildPath, AddressableAssetSettings.kRemoteLoadPath);
        }

        [Test]
        public void 重复获取同名分组幂等不新建分组()
        {
            AddressableAssetGroup first = AddrHelper.GetOrCreateRemoteGroup(_settings, "Battle");
            int groupCount = _settings.groups.Count;

            AddressableAssetGroup second = AddrHelper.GetOrCreateRemoteGroup(_settings, "Battle");
            AssetDatabase.SaveAssets();

            Assert.AreSame(first, second);
            Assert.AreEqual(groupCount, _settings.groups.Count);
            AssertPersistedPaths(second,
                AddressableAssetSettings.kRemoteBuildPath, AddressableAssetSettings.kRemoteLoadPath);
        }

        [Test]
        public void 已登记在其他分组的资源重新导入不新建分组且留在原分组()
        {
            string guid = CreateManagedAsset();
            AddressableAssetGroup owner = RegisterInOtherGroup(guid, ManagedAddress);
            int groupCount = _settings.groups.Count;

            bool changed = AddressableAutoRegistrar.TryRegister(_settings, ManagedAssetPath);

            Assert.IsFalse(changed, "条目无需改动时不应要求保存 Settings");
            Assert.AreEqual(groupCount, _settings.groups.Count);
            AssertStaysInOtherGroup(guid, owner);
        }

        [Test]
        public void 已登记但地址不对的资源只修正地址不新建分组()
        {
            string guid = CreateManagedAsset();
            AddressableAssetGroup owner = RegisterInOtherGroup(guid, "Wrong/Address");
            int groupCount = _settings.groups.Count;

            bool changed = AddressableAutoRegistrar.TryRegister(_settings, ManagedAssetPath);

            Assert.IsTrue(changed, "地址被修正后应要求保存 Settings");
            Assert.AreEqual(groupCount, _settings.groups.Count);
            AssertStaysInOtherGroup(guid, owner);
        }

        [Test]
        public void 已登记在其他分组的资源重新导入不改写目录同名分组的路径()
        {
            string guid = CreateManagedAsset();
            RegisterInOtherGroup(guid, ManagedAddress);
            AddressableAssetGroup sameName = CreateLocalGroup(ManagedGroup);

            AddressableAutoRegistrar.TryRegister(_settings, ManagedAssetPath);
            AssetDatabase.SaveAssets();

            AssertPersistedPaths(sameName,
                AddressableAssetSettings.kLocalBuildPath, AddressableAssetSettings.kLocalLoadPath);
        }

        [Test]
        public void 未登记的资源导入时建立目录同名分组并登记()
        {
            string guid = CreateManagedAsset();

            bool changed = AddressableAutoRegistrar.TryRegister(_settings, ManagedAssetPath);
            AssetDatabase.SaveAssets();

            Assert.IsTrue(changed);
            AssertRegisteredInManagedGroup(guid);
        }

        [Test]
        public void 全量同步对已登记在其他分组的资源只修正地址不新建分组()
        {
            string guid = CreateManagedAsset();
            AddressableAssetGroup owner = RegisterInOtherGroup(guid, "Wrong/Address");

            // 工程自身 ResourcesOut 下的资源也会登记进临时 Settings，分组总数随工程内容变化，不作断言。
            AddressablesSetup.SyncAssets(_settings);

            AssertStaysInOtherGroup(guid, owner);
        }

        [Test]
        public void 全量同步为未登记的资源建立目录同名分组并登记()
        {
            string guid = CreateManagedAsset();

            AddressablesSetup.SyncAssets(_settings);

            AssertRegisteredInManagedGroup(guid);
        }

        [Test]
        public void 全量同步把已有条目的Local目录同名分组修正为Remote()
        {
            string guid = CreateManagedAsset();
            AddressableAssetGroup group = CreateLocalGroup(ManagedGroup);
            _settings.CreateOrMoveEntry(guid, group, false, false).address = ManagedAddress;

            AddressablesSetup.SyncAssets(_settings);

            Assert.AreSame(group, _settings.FindAssetEntry(guid).parentGroup);
            AssertPersistedPaths(group,
                AddressableAssetSettings.kRemoteBuildPath, AddressableAssetSettings.kRemoteLoadPath);
        }

        /// <summary>
        /// 在 ResourcesOut 下建一个受管资源并返回其 GUID，临时 Settings 中保持未登记。
        /// 导入会触发真实的自动登记，在工程默认 Settings 里建出同名分组资产，这里随即删除。
        /// </summary>
        private string CreateManagedAsset()
        {
            _createdResourcesRoot = !AssetDatabase.IsValidFolder(AddrHelper.Root);
            Directory.CreateDirectory(Path.GetDirectoryName(ManagedAssetPath));
            File.WriteAllText(ManagedAssetPath, "test");
            AssetDatabase.Refresh();

            if (_projectSettings != null)
            {
                AddressableAssetGroup projectGroup = _projectSettings.FindGroup(ManagedGroup);
                if (projectGroup != null) _projectSettings.RemoveGroup(projectGroup);
            }

            string guid = AssetDatabase.AssetPathToGUID(ManagedAssetPath);
            Assert.IsFalse(string.IsNullOrEmpty(guid), "受管测试资源导入失败");
            Assert.IsNull(_settings.FindAssetEntry(guid), "受管测试资源不应预先登记在临时 Settings");
            return guid;
        }

        /// <summary>模拟使用方自定义拆组：把资源登记到与目录名不同的分组。</summary>
        private AddressableAssetGroup RegisterInOtherGroup(string guid, string address)
        {
            AddressableAssetGroup owner = AddrHelper.GetOrCreateRemoteGroup(_settings, ManagedGroup + "_Common");
            _settings.CreateOrMoveEntry(guid, owner, false, false).address = address;
            return owner;
        }

        private AddressableAssetGroup CreateLocalGroup(string groupName)
        {
            AddressableAssetGroup group = _settings.CreateGroup(groupName, false, false, true, null);
            group.AddSchema<BundledAssetGroupSchema>();
            AssertPersistedPaths(group,
                AddressableAssetSettings.kLocalBuildPath, AddressableAssetSettings.kLocalLoadPath);
            return group;
        }

        private void AssertStaysInOtherGroup(string guid, AddressableAssetGroup owner)
        {
            Assert.IsNull(_settings.FindGroup(ManagedGroup), "不应按目录名新建分组");

            AddressableAssetEntry entry = _settings.FindAssetEntry(guid);
            Assert.AreSame(owner, entry.parentGroup, "条目应留在原分组");
            Assert.AreEqual(ManagedAddress, entry.address);
        }

        private void AssertRegisteredInManagedGroup(string guid)
        {
            AddressableAssetGroup group = _settings.FindGroup(ManagedGroup);
            Assert.IsNotNull(group, "未登记的资源应建立目录同名分组");
            AssertPersistedPaths(group,
                AddressableAssetSettings.kRemoteBuildPath, AddressableAssetSettings.kRemoteLoadPath);

            AddressableAssetEntry entry = _settings.FindAssetEntry(guid);
            Assert.IsNotNull(entry, "资源未登记");
            Assert.AreSame(group, entry.parentGroup);
            Assert.AreEqual(ManagedAddress, entry.address);
            CollectionAssert.AreEquivalent(new[] { AddrHelper.Label }, entry.labels);
        }

        /// <summary>读取 schema 资产的 YAML 文本，核对构建/加载路径引用的 Profile 变量 ID。</summary>
        private void AssertPersistedPaths(AddressableAssetGroup group, string buildVariable, string loadVariable)
        {
            var schema = group.GetSchema<BundledAssetGroupSchema>();
            Assert.IsNotNull(schema, $"分组 {group.Name} 缺少 BundledAssetGroupSchema");

            string schemaPath = AssetDatabase.GetAssetPath(schema);
            Assert.IsFalse(string.IsNullOrEmpty(schemaPath), "schema 未持久化为资产");
            string yaml = File.ReadAllText(schemaPath);

            Assert.AreEqual(VariableId(buildVariable), ReadPathId(yaml, "m_BuildPath"),
                $"{group.Name} 磁盘上的构建路径不是 {buildVariable}");
            Assert.AreEqual(VariableId(loadVariable), ReadPathId(yaml, "m_LoadPath"),
                $"{group.Name} 磁盘上的加载路径不是 {loadVariable}");
        }

        private string VariableId(string variableName)
        {
            var data = _settings.profileSettings.GetProfileDataByName(variableName);
            Assert.IsNotNull(data, $"临时 Settings 缺少 Profile 变量 {variableName}");
            return data.Id;
        }

        private static string ReadPathId(string yaml, string field)
        {
            Match match = Regex.Match(yaml, field + @":\s*\r?\n\s*m_Id:\s*(\S+)");
            Assert.IsTrue(match.Success, $"schema YAML 中找不到 {field}.m_Id");
            return match.Groups[1].Value;
        }
    }
}
