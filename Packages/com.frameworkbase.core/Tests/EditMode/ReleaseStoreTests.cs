using System;
using System.IO;
using System.Text;
using System.Security.Cryptography;
using Framework.HotUpdate;
using UnityEditor;
using UnityEngine;
using Framework.Editor.Release;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 发布存储抽象与部署目标失败关闭闸门测试：
    /// LocalFileSystemReleaseStore 的不可变写入/冲突/幂等/可变原子替换/枚举/路径穿越防护，
    /// 以及 ReleaseArtifactStoreFactory 对 Publish/Promote/Rollback/VerifyOnly 空目标的失败关闭、
    /// BuildOnly 允许空目标。全程临时目录，不依赖 Unity 运行时。
    /// </summary>
    public class ReleaseStoreTests
    {
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "fw_release_store_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }

        private string NewSourceFile(string name, string content)
        {
            string dir = Path.Combine(_root, "src");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }

        private LocalFileSystemReleaseStore NewStore()
        {
            string storeRoot = Path.Combine(_root, "store");
            return new LocalFileSystemReleaseStore(storeRoot);
        }

        [Test]
        public void 资源晋级_签名失败及提交后中断均可用相同发行号重试()
        {
            using var rsa = new RSACryptoServiceProvider(2048);
            rsa.PersistKeyInCsp = false;
            const string variable = "FRAMEWORKBASE_MANIFEST_PRIVATE_KEY_XML_BASE64";
            string previousKey = Environment.GetEnvironmentVariable(variable);
            try
            {
                string key = Convert.ToBase64String(Encoding.UTF8.GetBytes(rsa.ToXmlString(true)));
                Environment.SetEnvironmentVariable(variable, key);
                string id = Guid.NewGuid().ToString("N");
                string relative = "releases/1.0/" + id;
                string resources = relative + "/addressables/Android/";
                string sourceRoot = Path.Combine(_root, "dev/android/default");
                var source = ReleaseProfileStore.TryLoad("dev", out _);
                string sourceUrl = source.BaseUrl.TrimEnd('/') + "/dev/android/default/" + resources;
                string catalog = Path.Combine(sourceRoot, resources, "catalog_demo.json");
                Directory.CreateDirectory(Path.GetDirectoryName(catalog));
                File.WriteAllText(catalog, "{\"m_InternalIds\":[\"" + sourceUrl + "test.bundle\"]}");
                File.WriteAllText(Path.Combine(sourceRoot, resources, "test.bundle"), "bundle-contents");
                var store = new LocalFileSystemReleaseStore(sourceRoot);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var manifest = new UpdateInfo
                {
                    ManifestId = id, KeyId = source.SigningKeyRef, Platform = "android", Channel = "default",
                    ManifestVersion = FrameworkRuntimeInfo.UpdateManifestVersion, AppVersion = "1.0",
                    IssuedAtUnixSeconds = now, ExpiresAtUnixSeconds = now + 1000, ResourceVersion = 2, CodeVersion = 1,
                    ResourceCatalog = new ResourceCatalogFile { RelativePath = resources + "catalog_demo.json",
                        FileName = "catalog_demo.json", SHA256 = store.ComputeSha256(resources + "catalog_demo.json"),
                        Size = new FileInfo(catalog).Length },
                };
                var context = new ReleaseContext { ServerDataDir = sourceRoot, ReleaseId = id,
                    AppVersion = "1.0", ReleaseDirRelative = relative, Profile = source,
                    BuildTarget = BuildTarget.Android, PublishResource = true, ManifestJson = ReleaseManifestWriter.ToJson(manifest) };
                new HotUpdateReleaseSteps.WriteAndSignManifest().Execute(context);
                new ReleasePublishingSteps.WriteReleaseLedger().Execute(context);
                var target = new ReleaseContext { EnvironmentName = "qa", BuildTarget = BuildTarget.Android,
                    Profile = new ReleaseProfile { BaseUrl = "https://qa.test", SigningKeyRef = "qa-key", UploadRoot = _root },
                    PublishScopeRelative = "qa/android/default", Channel = "default" };
                string targetRoot = Path.Combine(_root, target.PublishScopeRelative);
                string final = Path.Combine(targetRoot, relative);
                Environment.SetEnvironmentVariable(variable, "invalid-key");
                Assert.Throws<InvalidOperationException>(() => ReleasePublishingSteps.ExecutePromote(target, "dev", id));
                Assert.IsFalse(Directory.Exists(final));
                Environment.SetEnvironmentVariable(variable, key);
                Directory.CreateDirectory(final);
                File.WriteAllText(Path.Combine(final, "partial"), "旧版本失败后遗留");
                // 让别名提交失败，覆盖最终目录已原子就位、指针还未切换的第二种重试窗口。
                string obstacle = Path.Combine(targetRoot, "version.json.sig");
                Directory.CreateDirectory(obstacle);
                Assert.Throws<IOException>(() => ReleasePublishingSteps.ExecutePromote(target, "dev", id));
                Assert.IsTrue(Directory.Exists(final));
                Assert.IsFalse(File.Exists(Path.Combine(final, "partial")));
                Assert.AreEqual(1, Directory.GetDirectories(targetRoot, ".incomplete-*").Length);
                Assert.IsFalse(File.Exists(Path.Combine(targetRoot, "current.json")));
                Directory.Delete(obstacle);
                ReleasePublishingSteps.ExecutePromote(target, "dev", id);
                string pointer = File.ReadAllText(Path.Combine(targetRoot, "current.json"));
                Assert.AreEqual(id, JsonUtility.FromJson<CurrentPointer>(pointer).ReleaseId);
                var promoted = JsonUtility.FromJson<UpdateInfo>(File.ReadAllText(Path.Combine(final, "version.json")));
                string targetCatalog = Path.Combine(targetRoot, promoted.ResourceCatalog.RelativePath);
                StringAssert.Contains("https://qa.test/qa/android/default/" + resources, File.ReadAllText(targetCatalog));
                Assert.AreEqual("bundle-contents", File.ReadAllText(Path.Combine(final, "addressables/Android/test.bundle")));
                Assert.AreEqual(new LocalFileSystemReleaseStore(targetRoot).ComputeSha256(promoted.ResourceCatalog.RelativePath),
                    promoted.ResourceCatalog.SHA256);
                ReleasePublishingSteps.ExecutePromote(target, "dev", id);
                Assert.AreEqual(pointer, File.ReadAllText(Path.Combine(targetRoot, "current.json")));
            }
            finally { Environment.SetEnvironmentVariable(variable, previousKey); }
        }

        // ── 不可变写入 ────────────────────────────────────────────────────────

        [Test]
        public void 不可变写入_新对象成功且可回读校验()
        {
            var store = NewStore();
            string src = NewSourceFile("payload.bin", "hello");

            store.PutImmutable("releases/1.0.0/rid/payload.bin", src);

            Assert.IsTrue(store.Exists("releases/1.0.0/rid/payload.bin"));
            Assert.AreEqual("hello", Encoding.UTF8.GetString(store.Read("releases/1.0.0/rid/payload.bin")));
            Assert.AreEqual(
                store.ComputeSha256("releases/1.0.0/rid/payload.bin"),
                new LocalFileSystemReleaseStore(Path.GetDirectoryName(src)).ComputeSha256("payload.bin"));
        }

        [Test]
        public void 不可变写入_同内容重复_幂等跳过()
        {
            var store = NewStore();
            string src = NewSourceFile("payload.bin", "same");
            store.PutImmutable("releases/a/payload.bin", src);

            Assert.DoesNotThrow(() => store.PutImmutable("releases/a/payload.bin", src),
                "同内容重复写入是幂等重试，必须允许");
        }

        [Test]
        public void 不可变写入_内容冲突_抛冲突异常且不覆盖()
        {
            var store = NewStore();
            store.PutImmutable("releases/a/payload.bin", NewSourceFile("v1.bin", "original"));
            string tampered = NewSourceFile("v2.bin", "tampered");

            var ex = Assert.Throws<ImmutableArtifactConflictException>(
                () => store.PutImmutable("releases/a/payload.bin", tampered));
            StringAssert.Contains(ReleaseStoreErrorCodes.ImmutableConflict, ex.Message);
            Assert.AreEqual("original", Encoding.UTF8.GetString(store.Read("releases/a/payload.bin")),
                "冲突时不可变产物必须保持原内容");
        }

        // ── 可变对象原子替换 ──────────────────────────────────────────────────

        [Test]
        public void 可变写入_覆盖旧对象_原子替换成功()
        {
            var store = NewStore();
            store.PutMutable("current.json", NewSourceFile("p1.json", "{\"v\":1}"));
            store.PutMutable("current.json", NewSourceFile("p2.json", "{\"v\":2}"));

            Assert.AreEqual("{\"v\":2}", Encoding.UTF8.GetString(store.Read("current.json")));
        }

        // ── 枚举 ─────────────────────────────────────────────────────────────

        [Test]
        public void 枚举ReleaseId_只返回含台账的版本目录()
        {
            var store = NewStore();
            store.PutImmutable("releases/1.0.0/rel-a/ledger.json", NewSourceFile("la.json", "{}"));
            store.PutImmutable("releases/1.0.0/rel-b/ledger.json", NewSourceFile("lb.json", "{}"));
            // 无 ledger 的目录不算 release
            store.PutImmutable("releases/1.0.0/orphan/payload.bin", NewSourceFile("o.bin", "x"));

            var ids = store.EnumerateReleaseIds();

            CollectionAssert.AreEquivalent(new[] { "rel-a", "rel-b" }, ids);
        }

        // ── 路径穿越防护 ──────────────────────────────────────────────────────

        [Test]
        public void 路径穿越_逃逸根目录_拒绝()
        {
            var store = NewStore();
            string src = NewSourceFile("x.bin", "x");

            Assert.Throws<InvalidDataException>(() => store.PutImmutable("../escape.bin", src));
            Assert.Throws<InvalidDataException>(() => store.Exists("../../etc/passwd"));
        }

        // ── 部署目标失败关闭闸门 ──────────────────────────────────────────────

        [Test]
        public void BuildOnly_允许空部署目标_返回null()
        {
            Assert.IsNull(ReleaseArtifactStoreFactory.Resolve(ReleaseMode.BuildOnly, string.Empty));
            Assert.IsNull(ReleaseArtifactStoreFactory.Resolve(ReleaseMode.BuildOnly, null));
        }

        [Test]
        public void Publish空目标_失败关闭并携带稳定错误码()
        {
            var ex = Assert.Throws<ReleaseStoreNotConfiguredException>(
                () => ReleaseArtifactStoreFactory.Resolve(ReleaseMode.Publish, string.Empty));
            StringAssert.Contains(ReleaseStoreErrorCodes.StoreNotConfigured, ex.Message);
        }

        [Test]
        public void Promote空目标_失败关闭()
        {
            Assert.Throws<ReleaseStoreNotConfiguredException>(
                () => ReleaseArtifactStoreFactory.Resolve(ReleaseMode.Promote, "   "));
        }

        [Test]
        public void Rollback空目标_失败关闭()
        {
            Assert.Throws<ReleaseStoreNotConfiguredException>(
                () => ReleaseArtifactStoreFactory.Resolve(ReleaseMode.Rollback, null));
        }

        [Test]
        public void VerifyOnly空目标_失败关闭()
        {
            Assert.Throws<ReleaseStoreNotConfiguredException>(
                () => ReleaseArtifactStoreFactory.Resolve(ReleaseMode.VerifyOnly, ""));
        }

        [Test]
        public void 非空目标_四类部署模式均返回目录型Store()
        {
            string root = Path.Combine(_root, "deploy");
            foreach (ReleaseMode mode in new[]
                     { ReleaseMode.Publish, ReleaseMode.Promote, ReleaseMode.Rollback, ReleaseMode.VerifyOnly })
            {
                IReleaseArtifactStore store = ReleaseArtifactStoreFactory.Resolve(mode, root);
                Assert.IsInstanceOf<LocalFileSystemReleaseStore>(store, $"{mode} 应解析目录型 Store");
                StringAssert.Contains("LocalFileSystemReleaseStore", store.Describe());
            }
        }
    }
}
