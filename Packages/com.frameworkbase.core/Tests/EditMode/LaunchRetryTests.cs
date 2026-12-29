using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using Framework.Core;
using Framework.HotUpdate;
using Framework.Serialization;
using Framework.Storage;
using Framework.UI;
using NUnit.Framework;
using TMPro;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Framework.Tests
{
    /// <summary>
    /// 启动失败后"重试"的恢复语义：代码槽、内容事务、配置库与加载页都是真实实现，只替换准备阶段（Step 1~7）与运行时装入。
    /// 假运行时与 HybridCLR 一致：同名程序集装入后拒绝再次装入。每个用例都从"已确认 v2，本次更新到 v3"开始。
    /// </summary>
    public sealed class LaunchRetryTests
    {
        private const int OldCode = 2;
        private const int NewCode = 3;
        private const int NewResource = 7;
        private const string OldContent = "old";
        private const string NewContent = "new";
        private const string DependencyFile = "RetryDependency.dll.bytes";
        private const string EntryFile = "RetryEntry.dll.bytes";
        private const string SlotStateFile = "install-state.json";
        private const string ReleaseStateFile = "release-state.json";

        /// <summary>热更入口替身，由 <see cref="HotUpdateManager.StartHotfix"/> 反射启动。</summary>
        public sealed class Entry
        {
            public static int StartCount;
            public static Exception Failure;

            public void Start()
            {
                StartCount++;
                if (Failure != null) throw Failure;
            }
        }

        /// <summary>换掉程序集来源的热更管理器；一个实例代表一个进程。</summary>
        private sealed class FakeRuntime : HotUpdateManager
        {
            private readonly HashSet<string> _loaded = new HashSet<string>();

            public readonly HashSet<string> Unreadable = new HashSet<string>();
            public string BadImage;
            public bool StartReturnsFalse;
            public int LoadedCount => _loaded.Count;

            internal override UniTask<Func<Assembly>> PrepareAssemblyAsync(string bytesFileName)
            {
                if (Unreadable.Contains(bytesFileName)) return UniTask.FromResult<Func<Assembly>>(null);
                return UniTask.FromResult<Func<Assembly>>(() =>
                {
                    if (bytesFileName == BadImage) throw new BadImageFormatException("LoadImageErrorCode:1");
                    if (!_loaded.Add(bytesFileName))
                        throw new InvalidOperationException("reloading placeholder assembly is not supported!");
                    return typeof(Entry).Assembly;
                });
            }

            public override bool StartHotfix() => !StartReturnsFalse && base.StartHotfix();
        }

        /// <summary>让指定状态文件的第 N 次原子写失败一次，其余照常落盘。</summary>
        private sealed class FailingStorage : IFileStorage
        {
            private readonly IFileStorage _inner = new LocalFileStorage();
            private readonly string _fileName;
            private int _remaining;

            public FailingStorage(string fileName, int nth)
            {
                _fileName = fileName;
                _remaining = nth;
            }

            public void AtomicWriteText(string path, string content, string backupPath = null)
            {
                if (Path.GetFileName(path) == _fileName && --_remaining == 0) throw new IOException("disk write failed");
                _inner.AtomicWriteText(path, content, backupPath);
            }

            public bool FileExists(string path) => _inner.FileExists(path);
            public bool DirectoryExists(string path) => _inner.DirectoryExists(path);
            public void EnsureDirectory(string path) => _inner.EnsureDirectory(path);
            public void EnsureParentDirectory(string filePath) => _inner.EnsureParentDirectory(filePath);
            public string ReadText(string path) => _inner.ReadText(path);
            public string[] ReadLines(string path) => _inner.ReadLines(path);
            public byte[] ReadBytes(string path) => _inner.ReadBytes(path);
            public void WriteText(string path, string content) => _inner.WriteText(path, content);
            public void WriteLines(string path, string[] lines) => _inner.WriteLines(path, lines);
            public void WriteBytes(string path, byte[] bytes) => _inner.WriteBytes(path, bytes);
            public void AppendText(string path, string content) => _inner.AppendText(path, content);
            public void AppendBytes(string path, byte[] bytes) => _inner.AppendBytes(path, bytes);
            public void MoveFile(string sourcePath, string destinationPath) => _inner.MoveFile(sourcePath, destinationPath);
            public void DeleteFile(string path) => _inner.DeleteFile(path);
            public bool TryDeleteFile(string path) => _inner.TryDeleteFile(path);
            public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);
            public long GetFileSize(string path) => _inner.GetFileSize(path);
            public UniTask<byte[]> ReadBytesAsync(string path) => _inner.ReadBytesAsync(path);
            public UniTask WriteTextAsync(string path, string content) => _inner.WriteTextAsync(path, content);
        }

        private string _root;
        private string _versionPath;
        private string _configPath;
        private string _catalogPath;
        private AppConfigAsset _config;
        private GameObject _viewObject;
        private LoadingView _view;
        private FakeRuntime _runtime;
        private IFileStorage _savedStorage;
        private Action _savedBeforeCommit;
        private HotUpdateManager _savedHotUpdate;
        private ConfigManager _savedRefData;
        private int _prepareCount;
        private UniTask<LaunchFlowOutcome> _launch;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "FrameworkBase-LaunchRetry", Guid.NewGuid().ToString("N"));
            _versionPath = Path.Combine(_root, "version.json");
            _configPath = Path.Combine(_root, "config.db");
            _catalogPath = Path.Combine(_root, "addressables", "catalog.json");
            Directory.CreateDirectory(Path.GetDirectoryName(_catalogPath));
            File.WriteAllText(_configPath, OldContent);
            File.WriteAllText(_catalogPath, OldContent);

            _config = ScriptableObject.CreateInstance<AppConfigAsset>();
            _config.HotUpdateAssemblyFiles = new[] { DependencyFile, EntryFile };
            _config.HotUpdateEntryAssembly = VersionManager.ToAssemblyName(EntryFile);
            _config.HotUpdateEntryTypeFullName = typeof(Entry).FullName;
            HotUpdateSlotManagerTests.SetAppConfigForTest(_config);

            _savedStorage = FileStorages.Shared;
            _savedBeforeCommit = GameEntry.OnBeforeContentCommit;
            _savedHotUpdate = GameEntry.HotUpdate;
            _savedRefData = GameEntry.RefData;
            GameEntry.OnBeforeContentCommit = null;
            Entry.StartCount = 0;
            Entry.Failure = null;
            _prepareCount = 0;

            VersionManager.TestPersistentVersionPathOverride = _versionPath;
            HotUpdateSlotManager.TestRootDirectoryOverride = Path.Combine(_root, "slots");
            HotUpdateSlotManager.ResetStateForTests();
            HotUpdateSlotManager.PrepareForLaunch();
            HotUpdateSlotManagerTests.Commit(HotUpdateSlotManagerTests.CreateUpdate(OldCode, 0x22));
            HotUpdateSlotManager.ConfirmPendingSlot();

            StartProcess();
            CreateView();
        }

        [TearDown]
        public void TearDown()
        {
            FileStorages.Shared = _savedStorage;
            GameEntry.OnBeforeContentCommit = _savedBeforeCommit;
            SetManager(nameof(GameEntry.HotUpdate), _savedHotUpdate);
            SetManager(nameof(GameEntry.RefData), _savedRefData);
            VersionManager.TestPersistentVersionPathOverride = null;
            HotUpdateSlotManager.ResetStateForTests();
            HotUpdateSlotManager.TestRootDirectoryOverride = null;
            HotUpdateSlotManagerTests.SetAppConfigForTest(null);
            UnityEngine.Object.DestroyImmediate(_config);
            UnityEngine.Object.DestroyImmediate(_viewObject);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        [Test]
        public void 程序集读不到时什么都没装入_重试能真正恢复()
        {
            _runtime.Unreadable.Add(EntryFile);
            Launch();

            Assert.AreEqual(0, _runtime.LoadedCount, "先读齐再装入，读不到就不能留下半套程序集");
            AssertDisk(OldCode, OldContent);
            AssertWaitingForRetry();

            _runtime.Unreadable.Clear();
            ClickRetry();
            AssertLaunched();
            Assert.AreEqual(2, _prepareCount, "回滚之后要重新准备内容");
            AssertDisk(NewCode, NewContent);
        }

        [Test]
        public void 程序集装到一半失败_引导重启()
        {
            _runtime.BadImage = EntryFile;
            Launch();
            AssertRestartRequired(startCount: 0);
        }

        [Test]
        public void 业务入口返回失败_引导重启()
        {
            _runtime.StartReturnsFalse = true;
            Launch();
            AssertRestartRequired(startCount: 0);
        }

        [Test]
        public void 业务入口抛异常_引导重启且不再次启动()
        {
            Entry.Failure = new InvalidOperationException("half registered");
            Launch();
            AssertRestartRequired(startCount: 1);
        }

        [Test]
        public void 确认前业务准入拒绝_引导重启()
        {
            GameEntry.OnBeforeContentCommit = () => throw new InvalidOperationException("contract mismatch");
            Launch();
            AssertRestartRequired(startCount: 1);
        }

        [Test]
        public void 没有更新时业务入口抛异常_同样引导重启()
        {
            Entry.Failure = new InvalidOperationException("business");
            Launch((loading, run, token) =>
            {
                _prepareCount++;
                return UniTask.FromResult<LaunchAttempt?>(null);
            });
            AssertRestartRequired(startCount: 1);
        }

        /// <summary>写入次序：1 登记提交日志，2 确认内容事务，3 清除提交日志；代码槽确认在 1 与 2 之间。</summary>
        [TestCase(ReleaseStateFile, 1)]
        [TestCase(SlotStateFile, 1)]
        [TestCase(ReleaseStateFile, 2)]
        [TestCase(ReleaseStateFile, 3)]
        public void 确认提交阶段写盘失败_重试只补完提交(string fileName, int nth)
        {
            FailCommitWrite(fileName, nth);
            Launch();
            AssertWaitingForRetry();

            ClickRetry();
            AssertLaunched();
            Assert.AreEqual(1, _prepareCount, "业务已在运行，不能重新准备内容");
            AssertDisk(NewCode, NewContent);

            // 落盘的状态也必须已经确认，否则下次启动会把代码单独退回旧版本
            Restart();
            AssertDisk(NewCode, NewContent);
        }

        [TestCase(ReleaseStateFile, 1, false)]
        [TestCase(SlotStateFile, 1, true)]
        [TestCase(ReleaseStateFile, 2, true)]
        [TestCase(ReleaseStateFile, 3, true)]
        public void 确认提交阶段写盘失败_不重试直接重启时内容保持一致(string fileName, int nth, bool rollsForward)
        {
            FailCommitWrite(fileName, nth);
            Launch();

            Restart();
            AssertDisk(rollsForward ? NewCode : OldCode, rollsForward ? NewContent : OldContent);
        }

        [Test]
        public void 已装入的程序集不允许再次装入()
        {
            Assert.IsTrue(Wait(_runtime.LoadHotUpdateAssemblyAsync()));
            Assert.Throws<InvalidOperationException>(() => Wait(_runtime.LoadHotUpdateAssemblyAsync()));
            Assert.AreEqual(2, _runtime.LoadedCount);
        }

        private void Launch() => Launch(InstallRelease);

        private void Launch(Func<LoadingWindow, LaunchRun, CancellationToken, UniTask<LaunchAttempt?>> prepareContent)
        {
            // 失败路径会逐步记 Error，用例只关心恢复结果；该开关只对当前用例体有效
            LogAssert.ignoreFailingMessages = true;
            _launch = LaunchFlow.RunAsync(new LoadingWindow(_view), prepareContent, default).Preserve();
        }

        /// <summary>准备阶段替身：恢复遗留事务后，把 v3 的代码、Catalog 与配置装成待确认。</summary>
        private UniTask<LaunchAttempt?> InstallRelease(LoadingWindow loading, LaunchRun run, CancellationToken token)
        {
            _prepareCount++;
            LaunchContentTransaction.Recover();

            UpdateInfo update = HotUpdateSlotManagerTests.CreateUpdate(NewCode, 0x33);
            update.ResourceVersion = NewResource;
            Assert.IsTrue(GameEntry.HotUpdate.ContentRelease.BeginPending(new ContentReleaseRecord
            {
                ReleaseId = update.ManifestId,
                AppVersion = update.AppVersion,
                ResourceVersion = update.ResourceVersion,
                CodeVersion = update.CodeVersion,
                ResourceChanged = true,
                CodeChanged = true,
            }));
            HotUpdateSlotManagerTests.Commit(update);
            File.WriteAllText(_catalogPath, NewContent);
            File.Copy(_configPath, _configPath + ConfigDatabaseInstaller.BackupSuffix, true);
            File.WriteAllText(_configPath, NewContent);

            run.ServerVersion = update;
            run.ResourceUpdated = true;
            run.CodeUpdated = true;
            return UniTask.FromResult<LaunchAttempt?>(null);
        }

        /// <summary>从确认前一刻开始计数，避开安装阶段对同一批状态文件的写入。</summary>
        private static void FailCommitWrite(string fileName, int nth) =>
            GameEntry.OnBeforeContentCommit = () => FileStorages.Shared = new FailingStorage(fileName, nth);

        /// <summary>模拟进程重启：丢弃全部内存状态，只凭磁盘恢复。</summary>
        private void Restart()
        {
            FileStorages.Shared = _savedStorage;
            HotUpdateSlotManager.ResetStateForTests();
            StartProcess();
            _runtime.OnInit();
            LaunchContentTransaction.Recover();
        }

        private void StartProcess()
        {
            _runtime = new FakeRuntime();
            typeof(HotUpdateManager).GetField("_contentRelease", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(_runtime, new ContentReleaseTransaction(
                    Path.Combine(_root, "release"), Application.version, Path.GetDirectoryName(_catalogPath)));
            SetManager(nameof(GameEntry.HotUpdate), _runtime);

            var refData = new ConfigManager();
            refData.Initialize(_configPath);
            SetManager(nameof(GameEntry.RefData), refData);
        }

        private static void SetManager(string property, object value) =>
            typeof(GameEntry).GetProperty(property).GetSetMethod(true).Invoke(null, new[] { value });

        private void CreateView()
        {
            _viewObject = new GameObject("LoadingView", typeof(RectTransform));
            _view = _viewObject.AddComponent<LoadingView>();
            _view.errorPanel = Child("ErrorPanel");
            _view.errorPanel.SetActive(false);
            _view.errorMessageText = Child("Message").AddComponent<TextMeshProUGUI>();
            _view.statusText = Child("Status").AddComponent<TextMeshProUGUI>();
            _view.progressText = Child("Progress").AddComponent<TextMeshProUGUI>();
            _view.retryButton = Child("Retry").AddComponent<Button>();
            _view.exitButton = Child("Exit").AddComponent<Button>();
        }

        private GameObject Child(string name)
        {
            var child = new GameObject(name, typeof(RectTransform));
            child.transform.SetParent(_viewObject.transform, false);
            return child;
        }

        private void ClickRetry() => _view.retryButton.onClick.Invoke();

        private void AssertWaitingForRetry()
        {
            Assert.AreEqual(UniTaskStatus.Pending, _launch.Status);
            Assert.IsTrue(_view.errorPanel.activeSelf);
            Assert.IsTrue(_view.retryButton.gameObject.activeSelf);
        }

        private void AssertLaunched()
        {
            Assert.AreEqual(UniTaskStatus.Succeeded, _launch.Status, "重试后仍停在错误面板：" + _view.errorMessageText.text);
            Assert.AreEqual(LaunchFlowOutcome.ReadyForLogin, Wait(_launch));
            Assert.IsFalse(_view.errorPanel.activeSelf);
            Assert.AreEqual(1, Entry.StartCount, "业务入口只能启动一次，否则会重复注册");
            Assert.AreEqual(2, _runtime.LoadedCount);
        }

        /// <summary>代码已进入本进程、内容已回滚：不给重试，只留退出；重启后回到更新前的一致状态。</summary>
        private void AssertRestartRequired(int startCount)
        {
            Assert.IsTrue(_view.errorPanel.activeSelf);
            Assert.IsFalse(_view.retryButton.gameObject.activeSelf, "已装入的代码换不掉，不能给出必然失败的重试");
            Assert.IsTrue(_view.exitButton.gameObject.activeSelf);
            StringAssert.Contains("重新打开", _view.errorMessageText.text);
            Assert.AreEqual(LaunchFlowOutcome.BlockedOnRestart, Wait(_launch));
            Assert.AreEqual(startCount, Entry.StartCount);
            Assert.AreEqual(1, _prepareCount);
            AssertDisk(OldCode, OldContent);

            Restart();
            AssertDisk(OldCode, OldContent);
        }

        /// <summary>四类内容必须同为一个版本。</summary>
        private void AssertDisk(int codeVersion, string content)
        {
            Assert.IsTrue(HotUpdateSlotManager.TryGetActiveCodeVersion(out int activeCode));
            Assert.AreEqual(codeVersion, activeCode, "代码槽");
            Assert.AreEqual(content, File.ReadAllText(_catalogPath), "Catalog");
            Assert.AreEqual(content, File.ReadAllText(_configPath), "配置库");
            Assert.IsFalse(File.Exists(_configPath + ConfigDatabaseInstaller.BackupSuffix), "配置库备份应已处理");
            int resource = File.Exists(_versionPath)
                ? JsonSerializers.Shared.FromJson<UpdateInfo>(File.ReadAllText(_versionPath)).ResourceVersion
                : 0;
            Assert.AreEqual(codeVersion == NewCode ? NewResource : 0, resource, "version.json");
        }

        private static T Wait<T>(UniTask<T> task) => task.GetAwaiter().GetResult();
    }
}
