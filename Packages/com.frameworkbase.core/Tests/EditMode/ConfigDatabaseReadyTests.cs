using System;
using System.IO;
using System.Text.RegularExpressions;
using Framework.Data;
using Framework.HotUpdate;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Framework.Tests
{
    /// <summary>随包配置库安装单测：打不开的库不得报告就绪；换了安装包要更新，同一个安装包不得覆盖热更装上的库。</summary>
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
            // 是否更新取决于本地热更版本，不能读到本机真实的热更记录
            VersionManager.TestPersistentVersionPathOverride = Path.Combine(_root, "version.json");
            _manager = new ConfigManager();
            _manager.Initialize(_installedPath);
        }

        [TearDown]
        public void TearDown()
        {
            VersionManager.TestPersistentVersionPathOverride = null;
            Directory.Delete(_root, true);
        }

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

        [Test]
        public void 表结构不变但内容更换的新安装包会更新配置库()
        {
            WriteDatabase(_packagedPath, 1);
            Install();
            WriteDatabase(_packagedPath, 2);

            Assert.IsTrue(Install());
            Assert.AreEqual(2, ReadValue());
        }

        [Test]
        public void 没有基线记录的旧库与安装包不同时更新()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_installedPath));
            WriteDatabase(_installedPath, 1);
            WriteDatabase(_packagedPath, 2);
            // 安卓包内文件没有可靠时间，更新不能依赖文件新旧
            File.SetLastWriteTimeUtc(_packagedPath, DateTime.UtcNow.AddDays(-1));

            Assert.IsTrue(Install());
            Assert.AreEqual(2, ReadValue());
        }

        [Test]
        public void 同一个安装包再次启动时保留热更装上的库()
        {
            WriteDatabase(_packagedPath, 1);
            Install();
            WriteDatabase(_installedPath, 9);

            Assert.IsTrue(Install());
            Assert.AreEqual(9, ReadValue());
        }

        [Test]
        public void 本地热更版本高于新安装包时保留热更装上的库()
        {
            WriteDatabase(_packagedPath, 1);
            Install();
            WriteDatabase(_installedPath, 9);
            WriteDatabase(_packagedPath, 2);
            VersionManager.SaveLocalVersion(new UpdateInfo { ResourceVersion = int.MaxValue });

            Assert.IsTrue(Install());
            Assert.AreEqual(9, ReadValue());
        }

        [Test]
        public void 更新时清掉属于旧安装包的热更备份()
        {
            WriteDatabase(_packagedPath, 1);
            Install();
            File.Copy(_installedPath, _installedPath + ConfigDatabaseInstaller.BackupSuffix);
            WriteDatabase(_packagedPath, 2);
            Install();

            _manager.RestoreLastConfirmedDatabaseIfAny();
            Assert.AreEqual(2, ReadValue());
        }

        [TestCase("old", "new", "old", false, ExpectedResult = true)]
        [TestCase("", "new", "old", false, ExpectedResult = true)]
        [TestCase("new", "new", "hot", false, ExpectedResult = false)]
        [TestCase("old", "new", "hot", true, ExpectedResult = false)]
        [TestCase("", "new", "new", false, ExpectedResult = false)]
        public bool 换包时是否更换配置库(string recorded, string packaged, string current, bool hotUpdateIsNewer)
            => PackagedConfigBaseline.ShouldReplace(recorded, packaged, current, hotUpdateIsNewer);

        private static void WriteDatabase(string path, int value)
        {
            File.Delete(path);
            using (var db = new SQLiteHelper(path))
            {
                db.Execute("CREATE TABLE sample (Id INTEGER PRIMARY KEY)");
                db.Execute("INSERT INTO sample (Id) VALUES (" + value + ")");
            }
        }

        private int ReadValue()
        {
            using (var db = new SQLiteHelper(_installedPath)) return db.ExecuteScalar<int>("SELECT Id FROM sample");
        }

        // 随包路径以绝对路径传入，Path.Combine 会忽略 StreamingAssets 前缀；编辑器下复制同步完成，可直接取结果
        private bool Install() => _manager.EnsureDatabaseReadyAsync(_packagedPath).GetAwaiter().GetResult();
    }
}
