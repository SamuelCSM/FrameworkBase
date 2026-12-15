using System.Collections.Generic;
using System.IO;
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
    /// Addressables 分组建组单测：在临时目录建一份独立的持久化 Settings，工程默认 Settings 每个用例后还原，
    /// 断言以磁盘上的 schema 资产为准——内存值正确但没落盘时，编辑器重启或 batchmode 退出后就会丢失。
    /// </summary>
    public class AddressablesGroupSetupTests
    {
        private const string TempRoot = "Assets/__AddressablesGroupSetupTests";

        private AddressableAssetSettings _settings;

        // 工程默认 Settings 的资产后处理器会把工程内新导入的任何分组资产收进自己的分组列表，
        // 临时分组因此会被写进工程 Settings。SetUp 记下其分组列表与文件原文，TearDown 原样还原。
        private AddressableAssetSettings _projectSettings;
        private List<AddressableAssetGroup> _projectGroups;
        private string _projectSettingsPath;
        private byte[] _projectSettingsBytes;

        [SetUp]
        public void SetUp()
        {
            AssetDatabase.DeleteAsset(TempRoot);

            _projectSettings = AddressableAssetSettingsDefaultObject.Settings;
            if (_projectSettings != null)
            {
                _projectGroups = new List<AddressableAssetGroup>(_projectSettings.groups);
                _projectSettingsPath = AssetDatabase.GetAssetPath(_projectSettings);
                _projectSettingsBytes = File.ReadAllBytes(_projectSettingsPath);
            }

            _settings = AddressableAssetSettings.Create(TempRoot, "TestSettings", true, true);
            Assert.IsNotNull(_settings, "临时 Addressables Settings 创建失败");
        }

        [TearDown]
        public void TearDown()
        {
            _settings = null;
            AssetDatabase.DeleteAsset(TempRoot);

            if (_projectSettings == null) return;
            _projectSettings.groups.Clear();
            _projectSettings.groups.AddRange(_projectGroups);
            File.WriteAllBytes(_projectSettingsPath, _projectSettingsBytes);
            AssetDatabase.ImportAsset(_projectSettingsPath, ImportAssetOptions.ForceUpdate);
            _projectSettings = null;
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
            AddressableAssetGroup group = _settings.CreateGroup("BattleArt", false, false, true, null);
            group.AddSchema<BundledAssetGroupSchema>();
            AssertPersistedPaths(group,
                AddressableAssetSettings.kLocalBuildPath, AddressableAssetSettings.kLocalLoadPath);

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
