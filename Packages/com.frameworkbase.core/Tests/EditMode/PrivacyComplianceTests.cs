using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Framework.Analytics;
using Framework.Core;
using Framework.Core.Privacy;
using Framework.RemoteConfig;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Framework.Tests
{
    /// <summary>
    /// 隐私合规单测：同意版本管理往返、协议改版旧同意失效、埋点采集闸门（Track 不产生数据、
    /// Flush 不出网）、RTBF 抹除编排（文件被删、逐项报告、无 GameEntry 环境不抛异常）。
    /// </summary>
    public class PrivacyComplianceTests
    {
        private const string ConsentKey = "Privacy.AcceptedPolicyVersion";
        private string _root;
        private bool _hadConsent;
        private int _savedConsent;

        [SetUp]
        public void SetUp()
        {
            AnalyticsSchemaRegistry.Shared = AnalyticsSchemaRegistry.CreateWithFrameworkEvents();
            AnalyticsSchemaRegistry.Shared.Register(new AnalyticsEventSchema("e_after_consent"));
            _root = Path.Combine(Path.GetTempPath(), "FrameworkPrivacy-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _hadConsent = PlayerPrefs.HasKey(ConsentKey);
            _savedConsent = PlayerPrefs.GetInt(ConsentKey);
            PlayerPrefs.DeleteKey(ConsentKey);
            AppConfig.ClearCache();
        }

        [TearDown]
        public void TearDown()
        {
            if (_hadConsent) PlayerPrefs.SetInt(ConsentKey, _savedConsent);
            else PlayerPrefs.DeleteKey(ConsentKey);
            PlayerPrefs.Save();
            Directory.Delete(_root, true);
            AppConfig.ClearCache();
            AnalyticsSchemaRegistry.Shared = AnalyticsSchemaRegistry.CreateWithFrameworkEvents();
        }

        // ── 同意管理 ─────────────────────────────────────────────────────────

        [Test]
        public void 同意_版本化往返()
        {
            Assert.IsFalse(PrivacyConsent.IsAccepted(1), "从未同意");
            Assert.AreEqual(0, PrivacyConsent.AcceptedPolicyVersion);

            PrivacyConsent.Accept(2);
            Assert.IsTrue(PrivacyConsent.IsAccepted(2));
            Assert.IsTrue(PrivacyConsent.IsAccepted(1), "同意了 v2 覆盖 v1");
            Assert.IsFalse(PrivacyConsent.IsAccepted(3), "协议改版到 v3 后旧同意失效，须重新征得");
        }

        [Test]
        public void 撤回_回到未同意态()
        {
            PrivacyConsent.Accept(2);
            PrivacyConsent.Revoke();

            Assert.IsFalse(PrivacyConsent.IsAccepted(2));
            Assert.AreEqual(0, PrivacyConsent.AcceptedPolicyVersion);
        }

        [Test]
        public void 非法版本号_拒绝记录()
        {
            LogAssert.Expect(
                LogType.Error,
                new System.Text.RegularExpressions.Regex(@"\[PrivacyConsent\] 协议版本号必须为正数，收到 0"));
            PrivacyConsent.Accept(0);
            LogAssert.Expect(
                LogType.Error,
                new System.Text.RegularExpressions.Regex(@"\[PrivacyConsent\] 协议版本号必须为正数，收到 -1"));
            PrivacyConsent.Accept(-1);
            Assert.AreEqual(0, PrivacyConsent.AcceptedPolicyVersion);
            Assert.IsFalse(PrivacyConsent.IsAccepted(0), "版本 0 永远不算已同意");
        }

        // ── 采集闸门 ─────────────────────────────────────────────────────────

        [Test]
        public void 采集闸门关闭_Track不产生数据_Flush不出网()
        {
            var analytics = new AnalyticsManager();
            analytics.Initialize(_root);
            analytics.ClearQueue();
            var backend = new CountingBackend();
            analytics.SetBackend(backend);

            analytics.CollectionEnabled = false;
            for (int i = 0; i < 10; i++)
                analytics.Track("e");
            Assert.AreEqual(0, analytics.QueuedCount, "闸门关闭时数据根本不产生（不进队列）");

            Assert.IsTrue(analytics.FlushAsync().GetAwaiter().GetResult());
            Assert.AreEqual(0, backend.SendCount, "闸门关闭时不出网");

            analytics.CollectionEnabled = true;
            analytics.Track("e_after_consent");
            Assert.AreEqual(1, analytics.QueuedCount, "同意后恢复采集");

            analytics.ClearQueue();
            analytics.OnShutdown();
        }

        [Test]
        public void 配置要求同意_初始化即关闸并清掉待补报快照()
        {
            string pendingPath = Path.Combine(_root, "analytics_pending.jsonl");
            File.WriteAllText(pendingPath, "{}");

            AppConfigAsset config = ScriptableObject.CreateInstance<AppConfigAsset>();
            config.RequirePrivacyConsentForAnalytics = true;
            config.PrivacyPolicyVersion = 7;
            SetAppConfigForTest(config);

            var analytics = new AnalyticsManager();
            analytics.Initialize(_root);
            var backend = new CountingBackend();
            analytics.SetBackend(backend);

            analytics.Track("before_consent");
            Assert.AreEqual(0, analytics.QueuedCount, "配置要求同意时，Analytics 初始化后必须立即关闸");
            Assert.IsFalse(analytics.HasResolvedDeviceId, "未同意前不得读取设备硬件标识");
            Assert.IsFalse(File.Exists(pendingPath), "未同意前不得保留旧待补报快照，避免之后补发同意前数据");

            Assert.IsTrue(analytics.FlushAsync().GetAwaiter().GetResult());
            Assert.AreEqual(0, backend.SendCount, "未同意前 Flush 不得出网");

            analytics.OnShutdown();
            UnityEngine.Object.DestroyImmediate(config);
        }

        [Test]
        public void 配置要求同意_RemoteConfig未同意前不读设备ID且不出网()
        {
            AppConfigAsset config = ScriptableObject.CreateInstance<AppConfigAsset>();
            config.RequirePrivacyConsentForAnalytics = true;
            config.PrivacyPolicyVersion = 7;
            SetAppConfigForTest(config);

            var remoteConfig = new RemoteConfigManager();
            remoteConfig.Initialize(_root);
            var backend = new CountingRemoteConfigBackend();
            remoteConfig.SetBackend(backend);

            try
            {
                Assert.IsFalse(remoteConfig.HasResolvedDeviceId, "未同意前 OnInit 不得读取设备硬件标识");
                Assert.IsFalse(remoteConfig.FetchAndActivateAsync().GetAwaiter().GetResult(), "未同意前拉取必须被拦截");
                Assert.AreEqual(0, backend.FetchCount, "未同意前不得调用远端配置后端");
                foreach (int percent in new[] { 0, 99, 100 })
                {
                    remoteConfig.SetDefaults(new Dictionary<string, object>
                    {
                        ["feature"] = new Dictionary<string, object> { ["rollout"] = percent }
                    });
                    Assert.AreEqual(percent == 100, remoteConfig.IsFeatureEnabled("feature"));
                }
                Assert.IsFalse(remoteConfig.HasResolvedDeviceId, "灰度判定与被拦截的拉取都不能读取设备标识");
            }
            finally
            {
                remoteConfig.ClearCache();
                remoteConfig.OnShutdown();
                UnityEngine.Object.DestroyImmediate(config);
            }
        }

        // ── RTBF 抹除 ────────────────────────────────────────────────────────

        [Test]
        public void 抹除_删除遥测残留文件且逐项报告()
        {
            string profile = Directory.CreateDirectory(Path.Combine(_root, "profile")).FullName;
            string other = Directory.CreateDirectory(Path.Combine(_root, "other", "LogDumps")).FullName;
            string sentinel = Path.Combine(other, "keep.txt");
            File.WriteAllText(sentinel, "keep");
            string[] files = { "analytics_pending.jsonl", "remote_config_cache.json", "crash_reports.jsonl",
                "crash_reports.jsonl.uploading", "launch_metrics_last.json", "Logs/current.log", "LogDumps/dump.txt" };
            foreach (string name in files)
            {
                string path = Path.Combine(profile, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "{}");
            }

            var stores = new HashSet<string> { "telemetry", "saves", "consent", "secrets", "logger" };
            var report = PrivacyCompliance.EraseAllLocalUserData(profile, null, null,
                revokeTelemetry: () => stores.Remove("telemetry"),
                deleteSaves: () => stores.Remove("saves"),
                deletePrefs: () => stores.Remove("consent"),
                deleteSecrets: () => stores.Remove("secrets"),
                stopLogging: () => stores.Remove("logger"));

            Assert.IsEmpty(stores);
            Assert.IsEmpty(Directory.GetFileSystemEntries(profile));
            Assert.AreEqual("keep", File.ReadAllText(sentinel));
            Assert.AreEqual(9, report.Count);
            foreach (var entry in report)
                Assert.IsTrue(entry.Success, entry.ToString());
        }

        private sealed class CountingBackend : IAnalyticsBackend
        {
            public int SendCount;
            public string Name => "counting";

            public Cysharp.Threading.Tasks.UniTask<bool> SendAsync(IReadOnlyList<string> batch)
            {
                SendCount++;
                return Cysharp.Threading.Tasks.UniTask.FromResult(true);
            }
        }

        /// <summary>记录拉取次数的测试用远程配置后端。</summary>
        private sealed class CountingRemoteConfigBackend : IRemoteConfigBackend
        {
            /// <summary><see cref="FetchAsync"/> 被调用次数。</summary>
            public int FetchCount;

            /// <inheritdoc />
            public string Name => "counting-rc";

            /// <inheritdoc />
            public Cysharp.Threading.Tasks.UniTask<string> FetchAsync(RemoteConfigRequest request)
            {
                FetchCount++;
                return Cysharp.Threading.Tasks.UniTask.FromResult("{\"k\":1}");
            }
        }

        private static void SetAppConfigForTest(AppConfigAsset config)
        {
            typeof(AppConfig)
                .GetField("_cached", BindingFlags.Static | BindingFlags.NonPublic)
                ?.SetValue(null, config);
        }
    }
}
