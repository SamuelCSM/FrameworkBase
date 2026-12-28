using System;
using System.IO;
using System.Text.RegularExpressions;
using Framework.Data;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Framework.Tests
{
    /// <summary>随包配置库首次安装单测：复制成功但打不开的库不得报告就绪，也不得留在持久化目录。</summary>
    public sealed class ConfigDatabaseReadyTests
    {
        private string _root;
        private string _packagedPath;
        private string _installedPath;
        private ConfigManager _manager;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "fw_config_ready_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _packagedPath = Path.Combine(_root, "packaged.db");
            _installedPath = Path.Combine(_root, "installed", "config.db");
            _manager = new ConfigManager();
            _manager.Initialize(_installedPath);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_root, true);

        [Test]
        public void 随包库打不开时不报告就绪()
        {
            File.WriteAllText(_packagedPath, new string('x', 4096));
            LogAssert.Expect(LogType.Error, new Regex("执行标量查询失败"));
            LogAssert.Expect(LogType.Error, new Regex("Invalid database file"));

            Assert.IsFalse(Install());
            Assert.IsFalse(File.Exists(_installedPath), "打不开的库不能留在持久化目录");
        }

        [Test]
        public void 随包库可读时安装并报告就绪()
        {
            using (var db = new SQLiteHelper(_packagedPath))
                db.Execute("CREATE TABLE sample (Id INTEGER PRIMARY KEY)");

            Assert.IsTrue(Install());
            Assert.IsTrue(File.Exists(_installedPath));
        }

        // 随包路径以绝对路径传入，Path.Combine 会忽略 StreamingAssets 前缀；编辑器下复制同步完成，可直接取结果
        private bool Install() => _manager.EnsureDatabaseReadyAsync(_packagedPath).GetAwaiter().GetResult();
    }
}
