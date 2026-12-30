using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using Framework.Save;
using Framework.Serialization;
using Framework.Storage;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Framework.Tests
{
    /// <summary>
    /// 存档管理器端到端测试（SaveManager）：加密往返、落盘密文不含明文、防篡改回退、
    /// 备份兜底、账号隔离。异步 IO 用 [UnityTest] + UniTask.ToCoroutine 驱动。
    /// 用固定主密钥摆脱设备依赖；每个用例独立账号，跑完清理磁盘。
    /// </summary>
    public class SaveManagerTests
    {
        [Serializable]
        private class ProfileSave : SaveData
        {
            public string nickname = "";
            public int coins;
        }

        /// <summary>当前代码版本=2 的存档：旧档（v1）读入时应触发 OnMigrate(1)。</summary>
        [Serializable]
        private class MigratableSave : SaveData
        {
            public int payload;
            public int migratedFrom = -1;
            public MigratableSave() { dataVersion = 2; }
            protected override void OnMigrate(int fromVersion) { migratedFrom = fromVersion; }
        }

        /// <summary>L1 存档测试用的迁移异常样本，用文件异常验证错误分类取决于发生阶段。</summary>
        [Serializable]
        private sealed class FailingMigrationSave : SaveData
        {
            /// <summary>构造当前版本的默认数据，读取版本 1 时触发迁移。</summary>
            public FailingMigrationSave() { dataVersion = 2; }

            /// <summary>模拟迁移代码抛错，阻止旧版本数据被当成迁移成功。</summary>
            protected override void OnMigrate(int fromVersion) => throw new IOException("迁移回调异常");
        }

        private sealed class FixedKeyProvider : ISaveKeyProvider
        {
            public string GetMasterSecret() => "save-manager-test-secret";
        }

        /// <summary>只允许在创建它的线程取密钥，与 SystemInfo.deviceUniqueIdentifier 的限制一致。</summary>
        private sealed class ThreadBoundKeyProvider : ISaveKeyProvider
        {
            private readonly int _threadId = Thread.CurrentThread.ManagedThreadId;

            /// <summary>被取过几次密钥；为 0 说明用例走了旧缓存，没有测到首次派生。</summary>
            public int Calls;

            public string GetMasterSecret()
            {
                Interlocked.Increment(ref Calls);
                return Thread.CurrentThread.ManagedThreadId == _threadId
                    ? "save-manager-test-secret"
                    : throw new InvalidOperationException("主密钥只能在主线程读取");
            }
        }

        /// <summary>与 SaveManager 磁盘信封同字段的测试 DTO，用于按字段篡改后回写。</summary>
        [Serializable]
        private class RawEnvelope
        {
            public int    v;
            public string h;
            public string d;
            public string m;
        }

        private string _user;

        [SetUp]
        public void SetUp()
        {
            SaveManager.Instance.SetSaveKeyProvider(new FixedKeyProvider());
            _user = "test_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            SaveManager.Instance.SetCurrentUser(_user);
        }

        [TearDown]
        public void TearDown()
        {
            try { SaveManager.Instance.DeleteCurrentUserSaves(); } catch { }
            SaveManager.Instance.ClearCurrentUser();
            SaveManager.Instance.SetSaveKeyProvider(new DeviceSaveKeyProvider());
        }

        /// <summary>
        /// 当前账号下某存档的主档路径。刻意走 SaveManager 自己的入口而不在测试里重拼命名规则——
        /// 重拼会与实现漂移，改命名时用例要么假通过、要么在无关处报错。
        /// </summary>
        private static string SavePath<T>(int slot = 0) where T : SaveData
            => SaveManager.Instance.TestSlotPath<T>(slot);

        [UnityTest]
        public IEnumerator 存读往返_还原字段() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "勇者", coins = 999 });
            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();

            Assert.AreEqual("勇者", loaded.nickname);
            Assert.AreEqual(999, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 冷启动首次读档_主密钥只能在主线程取_仍能读出() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "勇者", coins = 999 });

            // 换密钥来源会清空已派生的密钥，等同于重新启动后还没有读写过存档
            var provider = new ThreadBoundKeyProvider();
            SaveManager.Instance.SetSaveKeyProvider(provider);
            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();

            Assert.AreEqual(1, provider.Calls);
            Assert.AreEqual("勇者", loaded.nickname);
            Assert.AreEqual(999, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 无存档_返回默认实例不抛异常() => UniTask.ToCoroutine(async () =>
        {
            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
            Assert.IsNotNull(loaded);
            Assert.AreEqual("", loaded.nickname);
            Assert.AreEqual(0, loaded.coins);
        });

        /// <summary>验证 L1 服务接口能区分首次读取与主档读取成功。</summary>
        [UnityTest]
        public IEnumerator 读档状态_无档与主档成功() => UniTask.ToCoroutine(async () =>
        {
            ISaveService service = SaveManager.Instance;
            var missing = await service.LoadWithStatusAsync<MigratableSave>();
            Assert.AreEqual(SaveLoadStatus.NotFound, missing.Status);
            Assert.IsNotNull(missing.Data);

            await service.SaveAsync(new MigratableSave { payload = 17 });
            var loaded = await service.LoadWithStatusAsync<MigratableSave>();
            Assert.AreEqual(SaveLoadStatus.LoadedPrimary, loaded.Status);
            Assert.AreEqual(17, loaded.Data.payload);
        });

        /// <summary>读取时文件或目录刚被移除，两种情况均不得遗留待改名的路径。</summary>
        [UnityTest]
        public IEnumerator 打开时文件消失_视作无档() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                foreach (Exception error in new Exception[] { new FileNotFoundException(), new DirectoryNotFoundException() })
                {
                    storage.FailNextRead(path, error);
                    var result = await SaveManager.Instance.LoadWithStatusAsync<MigratableSave>();
                    Assert.AreEqual(SaveLoadStatus.NotFound, result.Status);
                }
                await SaveManager.Instance.SaveAsync(new MigratableSave());
                Assert.IsFalse(storage.FileExists(path + ".unreadable-1"));
            }
        });

        /// <summary>无论 IO 错误发生在哪一份，另一份无效时均允许重试，兼容入口仍给出新实例。</summary>
        [UnityTest]
        public IEnumerator 读档状态_任一份IO异常优先于内容无效() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                storage.WriteText(path, "{}");
                storage.WriteText(path + ".bak", "{}");
                storage.FailNextRead(path, new IOException());
                var first = await SaveManager.Instance.LoadWithStatusAsync<MigratableSave>();
                Assert.AreEqual(SaveLoadStatus.IoError, first.Status);
                Assert.IsNotNull(first.Data);

                storage.FailNextRead(path + ".bak", new UnauthorizedAccessException());
                var second = await SaveManager.Instance.LoadWithStatusAsync<MigratableSave>();
                Assert.AreEqual(SaveLoadStatus.IoError, second.Status);
                storage.FailNextRead(path, new IOException());
                Assert.AreEqual(0, (await SaveManager.Instance.LoadAsync<MigratableSave>()).payload);
            }
        });

        /// <summary>无效字节可能无法按文本往返，连续写入后仍须逐字节取回两份原件。</summary>
        [UnityTest]
        public IEnumerator 两份内容无效_连写两次仍留存原件() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                byte[] primary = { 0xff, 0x00, 0x61 };
                byte[] backup = { 0x80, 0x62, 0x00 };
                storage.WriteBytes(path, primary);
                storage.WriteBytes(path + ".bak", backup);

                var result = await SaveManager.Instance.LoadWithStatusAsync<MigratableSave>();
                Assert.AreEqual(SaveLoadStatus.InvalidData, result.Status);
                Assert.AreEqual(0, result.Data.payload);
                CollectionAssert.AreEqual(primary, storage.ReadBytes(path));
                CollectionAssert.AreEqual(backup, storage.ReadBytes(path + ".bak"));

                await SaveManager.Instance.SaveAsync(new MigratableSave { payload = 1 });
                await SaveManager.Instance.SaveAsync(new MigratableSave { payload = 2 });
                CollectionAssert.AreEqual(primary, storage.ReadBytes(path + ".unreadable-1"));
                CollectionAssert.AreEqual(backup, storage.ReadBytes(path + ".bak.unreadable-1"));
                Assert.AreEqual(2, (await SaveManager.Instance.LoadAsync<MigratableSave>()).payload);
            }
        });

        /// <summary>两份有效文件都暂时打不开时，兼容入口返回的默认数据连续写入也不能覆盖原件。</summary>
        [UnityTest]
        public IEnumerator 两份均遇到IO错误_旧接口连写仍保留原件() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                var manager = SaveManager.Instance;
                string path = SavePath<MigratableSave>();
                await manager.SaveAsync(new MigratableSave { payload = 1 });
                await manager.SaveAsync(new MigratableSave { payload = 2 });
                byte[] primary = storage.ReadBytes(path);
                byte[] backup = storage.ReadBytes(path + ".bak");

                storage.FailNextRead(path, new IOException());
                storage.FailNextRead(path + ".bak", new IOException());
                var data = await manager.LoadAsync<MigratableSave>();
                Assert.AreEqual(0, data.payload);
                await manager.SaveAsync(data);
                await manager.SaveAsync(data);
                CollectionAssert.AreEqual(primary, storage.ReadBytes(path + ".unreadable-1"));
                CollectionAssert.AreEqual(backup, storage.ReadBytes(path + ".bak.unreadable-1"));
            }
        });

        /// <summary>主档无效时读备份，留存满额后仍能写入且不破坏最早的原件和可用备份。</summary>
        [UnityTest]
        public IEnumerator 仅主档无效_留存最早三份且不覆盖好备份() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                await SaveManager.Instance.SaveAsync(new MigratableSave { payload = 9 });
                await SaveManager.Instance.SaveAsync(new MigratableSave());
                byte[] backup = storage.ReadBytes(path + ".bak");
                for (int i = 1; i <= 5; i++)
                {
                    storage.WriteText(path, "无效" + i);
                    var result = await SaveManager.Instance.LoadWithStatusAsync<MigratableSave>();
                    Assert.AreEqual(SaveLoadStatus.LoadedBackup, result.Status);
                    Assert.AreEqual(9, result.Data.payload);
                    if (i == 4)
                    {
                        // 满额时坏主档还在原位，写盘失败后的再次写入也不得用它轮换备份。
                        var failure = new IOException("无法写盘");
                        storage.FailNextWrite(failure);
                        Assert.AreSame(failure, await CaptureAsync(SaveManager.Instance.SaveAsync(result.Data)));
                    }
                    await SaveManager.Instance.SaveAsync(result.Data);
                    CollectionAssert.AreEqual(backup, storage.ReadBytes(path + ".bak"));
                }
                for (int i = 1; i <= 3; i++)
                    Assert.AreEqual("无效" + i, storage.ReadText(path + ".unreadable-" + i));
                Assert.IsFalse(storage.FileExists(path + ".unreadable-4"));
                Assert.IsFalse(storage.FileExists(path + ".bak.unreadable-1"));
            }
        });

        /// <summary>主档短暂不可读时保留重试机会，重读成功后恢复正常轮换。</summary>
        [UnityTest]
        public IEnumerator IO失败后主档重读成功_不产生留存文件() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                await SaveManager.Instance.SaveAsync(new MigratableSave { payload = 7 });
                byte[] original = storage.ReadBytes(path);
                storage.WriteText(path + ".bak", "{}");
                storage.FailNextRead(path, new IOException());
                var failed = await SaveManager.Instance.LoadWithStatusAsync<MigratableSave>();
                Assert.AreEqual(SaveLoadStatus.IoError, failed.Status);
                Assert.AreEqual(7, (await SaveManager.Instance.LoadAsync<MigratableSave>()).payload);

                await SaveManager.Instance.SaveAsync(new MigratableSave());
                CollectionAssert.AreEqual(original, storage.ReadBytes(path + ".bak"));
                Assert.IsFalse(storage.FileExists(path + ".unreadable-1"));
                Assert.IsFalse(storage.FileExists(path + ".bak.unreadable-1"));
            }
        });

        /// <summary>验证任一改名失败都中止写盘，下一次写入仍会先留存原件。</summary>
        [UnityTest]
        public IEnumerator 留存改名失败_抛出且两份原件未动() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                storage.WriteText(path, "原主档");
                storage.WriteText(path + ".bak", "原备份");
                var data = await SaveManager.Instance.LoadAsync<MigratableSave>();
                Assert.AreEqual(0, data.payload);
                foreach (string source in new[] { path, path + ".bak" })
                {
                    var failure = new IOException("无法改名");
                    storage.FailNextMove(source, failure);
                    Assert.AreSame(failure, await CaptureAsync(SaveManager.Instance.SaveAsync(data)));
                    Assert.AreEqual("原主档", storage.ReadText(path));
                    Assert.AreEqual("原备份", storage.ReadText(path + ".bak"));
                }
                await SaveManager.Instance.SaveAsync(data);
                Assert.AreEqual("原主档", storage.ReadText(path + ".unreadable-1"));
                Assert.AreEqual("原备份", storage.ReadText(path + ".bak.unreadable-1"));
            }
        });

        /// <summary>登记后原件被外部移除时没有可留存的内容，写档须照常成功，不能一直报找不到文件。</summary>
        [UnityTest]
        public IEnumerator 待留存原件被外部移除_仍能写档() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                string path = SavePath<MigratableSave>();
                storage.WriteText(path, "{}");
                storage.WriteText(path + ".bak", "{}");
                await SaveManager.Instance.LoadAsync<MigratableSave>();
                Assert.IsTrue(storage.TryDeleteFile(path));
                Assert.IsTrue(storage.TryDeleteFile(path + ".bak"));

                await SaveManager.Instance.SaveAsync(new MigratableSave { payload = 3 });
                Assert.AreEqual(3, (await SaveManager.Instance.LoadAsync<MigratableSave>()).payload);
                Assert.IsFalse(storage.FileExists(path + ".unreadable-1"));
            }
        });

        /// <summary>所有删除入口都在沙盒内验证，清除留存文件和等待下一次写入的标记。</summary>
        [UnityTest]
        public IEnumerator 删除存档_清除留存文件和标记() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                var manager = SaveManager.Instance;
                string path = SavePath<MigratableSave>();
                foreach (Action delete in new Action[]
                         { () => manager.DeleteSave<MigratableSave>(), manager.DeleteCurrentUserSaves, manager.DeleteAllSaves })
                {
                    storage.WriteText(path, "{}");
                    storage.WriteText(path + ".bak", "{}");
                    await manager.LoadAsync<MigratableSave>();
                    await manager.SaveAsync(new MigratableSave());
                    Assert.IsTrue(storage.FileExists(path + ".unreadable-1"));
                    Assert.IsTrue(storage.FileExists(path + ".bak.unreadable-1"));

                    storage.WriteText(path, "{}");
                    storage.WriteText(path + ".bak", "{}");
                    await manager.LoadAsync<MigratableSave>();
                    delete();
                    Assert.IsFalse(storage.FileExists(path + ".unreadable-1"));
                    Assert.IsFalse(storage.FileExists(path + ".bak.unreadable-1"));
                    await manager.SaveAsync(new MigratableSave());
                    Assert.IsFalse(storage.FileExists(path + ".unreadable-1"));
                    Assert.IsFalse(storage.FileExists(path + ".bak.unreadable-1"));
                }
            }
        });

        /// <summary>迁移回调异常需保留诊断与原始文件，不能按存储错误重试。</summary>
        [UnityTest]
        public IEnumerator 迁移抛出IO异常_记录错误并按无效内容留存() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new FailingMigrationSave { dataVersion = 1 });
            string path = SavePath<FailingMigrationSave>();
            byte[] original = File.ReadAllBytes(path);
            LogAssert.Expect(LogType.Error, new Regex("存档迁移失败.*迁移回调异常"));
            var result = await SaveManager.Instance.LoadWithStatusAsync<FailingMigrationSave>();
            Assert.AreEqual(SaveLoadStatus.InvalidData, result.Status);
            Assert.AreEqual(2, result.Data.dataVersion);
            await SaveManager.Instance.SaveAsync(result.Data);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path + ".unreadable-1"));
        });

        /// <summary>两个解密入口在拆分 IV 和分组前拒绝长度无效的输入。</summary>
        [TestCase(0)]
        [TestCase(15)]
        [TestCase(16)]
        [TestCase(17)]
        [TestCase(31)]
        [TestCase(33)]
        public void 密文长度无效_抛出加密异常(int length)
        {
            var bytes = new byte[length];
            var keys = AesHelper.GetKeys(AesHelper.Purpose.Save);
            Assert.Throws<CryptographicException>(() => AesHelper.Decrypt(keys, bytes));
            Assert.Throws<CryptographicException>(() => AesHelper.Decrypt(AesHelper.Purpose.Save, bytes));
        }

        [UnityTest]
        public IEnumerator 落盘为密文_不含明文字段() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "PlainSecretName", coins = 12345 });

            string raw = File.ReadAllText(SavePath<ProfileSave>());
            StringAssert.DoesNotContain("PlainSecretName", raw, "昵称明文不得出现在存档文件中");
            StringAssert.DoesNotContain("12345", raw, "金币明文不得出现在存档文件中");
            StringAssert.Contains("\"m\":\"hmac256c\"", raw, "封包应标记上下文绑定的 HMAC 完整性方案");
        });

        [UnityTest]
        public IEnumerator 降级到裸SHA256被拒_旧洞已堵() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "orig", coins = 50 });

            // 模拟降级攻击：篡改密文，把方案抹成空（据此走无密钥的裸 SHA-256），再自行重算一个
            // "合法"完整性码。只认 hmac256c 这一种方案，任何其它标识都必须被拒绝。
            string path = SavePath<ProfileSave>();
            var envelope = JsonSerializers.Shared.FromJson<RawEnvelope>(File.ReadAllText(path));
            byte[] encrypted = Convert.FromBase64String(envelope.d);
            encrypted[encrypted.Length - 1] ^= 0xFF;   // 翻转一字节，模拟数据被改
            envelope.d = Convert.ToBase64String(encrypted);
            envelope.m = "";                           // 降级到"空方案"
            envelope.h = AesHelper.Sha256Hex(encrypted); // 无密钥摘要，模拟攻击者自行重算
            File.WriteAllText(path, JsonSerializers.Shared.ToJson(envelope, false));
            File.Delete(path + ".bak");

            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
            Assert.AreEqual("", loaded.nickname, "降级到裸 SHA-256 的伪造档必须被拒绝，回退默认");
            Assert.AreEqual(0, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 篡改版本号被拒_元数据已纳入认证() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "orig", coins = 50 });

            // 只改信封里的版本号 v（不动密文与 h）。旧方案 MAC 只覆盖密文，改 v 不影响校验，
            // 会以被篡改的版本触发错误迁移；现在 v 已纳入 MAC，改 v 必然使校验失败。
            string path = SavePath<ProfileSave>();
            string raw = File.ReadAllText(path);
            string tampered = Regex.Replace(raw, "\"v\":\\s*-?\\d+", "\"v\":999");
            Assert.AreNotEqual(raw, tampered, "测试前提：信封应含可篡改的 v 字段");
            File.WriteAllText(path, tampered);
            File.Delete(path + ".bak");

            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
            Assert.AreEqual("", loaded.nickname, "篡改版本号的档必须被拒绝，回退默认");
            Assert.AreEqual(0, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 篡改完整性码_拒绝加载回退默认() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "orig", coins = 50 });

            // 篡改：把完整性码 h 改成全 0（封包仍是合法 JSON，但 HMAC 校验必失败），并删除备份断掉兜底
            string path = SavePath<ProfileSave>();
            string raw = File.ReadAllText(path);
            string tampered = Regex.Replace(raw, "\"h\":\"[0-9a-f]+\"", "\"h\":\"" + new string('0', 64) + "\"");
            File.WriteAllText(path, tampered);
            File.Delete(path + ".bak");

            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
            Assert.AreEqual("", loaded.nickname, "篡改档必须被拒绝，回退默认值");
            Assert.AreEqual(0, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 主档损坏_回退备份() => UniTask.ToCoroutine(async () =>
        {
            // 第一次写 → 主档=v1；第二次写 → 备份=v1、主档=v2
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "v1", coins = 1 });
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "v2", coins = 2 });

            // 损坏主档（写入乱码），保留备份
            string path = SavePath<ProfileSave>();
            File.WriteAllText(path, "corrupted-not-json");

            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
            Assert.AreEqual("v1", loaded.nickname, "主档损坏应回退到备份档");
            Assert.AreEqual(1, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 旧档读入_触发版本迁移() => UniTask.ToCoroutine(async () =>
        {
            // 造一个 v1 旧档：把 dataVersion 显式降到 1 再写盘（模拟老版本存的档）
            var old = new MigratableSave { payload = 7 };
            old.dataVersion = 1;
            await SaveManager.Instance.SaveAsync(old);

            // 以当前代码（dataVersion=2）读入：应回调 OnMigrate(1) 并把版本归位到 2
            var loaded = await SaveManager.Instance.LoadAsync<MigratableSave>();

            Assert.AreEqual(7, loaded.payload, "业务字段应原样还原");
            Assert.AreEqual(1, loaded.migratedFrom, "OnMigrate 应以磁盘旧版本号触发");
            Assert.AreEqual(2, loaded.dataVersion, "迁移后版本号应归位到代码当前版本");
        });

        [UnityTest]
        public IEnumerator 同版本读入_不触发迁移() => UniTask.ToCoroutine(async () =>
        {
            // dataVersion 保持当前=2 写盘，读入时不应触发 OnMigrate
            await SaveManager.Instance.SaveAsync(new MigratableSave { payload = 3 });

            var loaded = await SaveManager.Instance.LoadAsync<MigratableSave>();

            Assert.AreEqual(3, loaded.payload);
            Assert.AreEqual(-1, loaded.migratedFrom, "版本一致不应触发迁移");
            Assert.AreEqual(2, loaded.dataVersion);
        });

        [UnityTest]
        public IEnumerator 账号隔离_各账号互不可见() => UniTask.ToCoroutine(async () =>
        {
            // 当前账号（_user）写入
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "alpha", coins = 111 });

            string other = "test_other_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            SaveManager.Instance.SetCurrentUser(other);
            try
            {
                var otherLoaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
                Assert.AreEqual("", otherLoaded.nickname, "切换账号后不应看到别的账号存档");

                await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "beta", coins = 222 });
            }
            finally
            {
                SaveManager.Instance.DeleteCurrentUserSaves();
                SaveManager.Instance.SetCurrentUser(_user);
            }

            var back = await SaveManager.Instance.LoadAsync<ProfileSave>();
            Assert.AreEqual("alpha", back.nickname, "切回原账号应读到原账号数据");
            Assert.AreEqual(111, back.coins);
        });

        // ── 文件身份（账号目录与存档类型的唯一性）────────────────────────────

        [UnityTest]
        public IEnumerator 净化后同名但原值不同的账号_存档互不覆盖() => UniTask.ToCoroutine(async () =>
        {
            // "dash-user" 与 "dash_user" 净化后都是 dash_user：只做字符净化会让两个账号共用一个目录。
            try
            {
                SaveManager.Instance.SetCurrentUser("dash-user");
                await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "dash", coins = 1 });

                SaveManager.Instance.SetCurrentUser("dash_user");
                var other = await SaveManager.Instance.LoadAsync<ProfileSave>();
                Assert.AreEqual("", other.nickname, "另一个账号不得读到前者的存档");

                await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "underscore", coins = 2 });

                SaveManager.Instance.SetCurrentUser("dash-user");
                var back = await SaveManager.Instance.LoadAsync<ProfileSave>();
                Assert.AreEqual("dash", back.nickname, "切回后应仍是自己的数据，未被同名账号覆盖");
            }
            finally
            {
                foreach (string id in new[] { "dash-user", "dash_user" })
                {
                    SaveManager.Instance.SetCurrentUser(id);
                    try { SaveManager.Instance.DeleteCurrentUserSaves(); } catch { }
                }
                SaveManager.Instance.SetCurrentUser(_user);
            }
        });

        [UnityTest]
        public IEnumerator 同名不同命名空间的存档类型_落到不同文件() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "inner", coins = 1 });
            await SaveManager.Instance.SaveAsync(new Duplicate.ProfileSave { marker = 42 });

            // 只用短类型名时两者共用一个文件，后写的会覆盖先写的。
            Assert.AreNotEqual(SavePath<ProfileSave>(), SavePath<Duplicate.ProfileSave>());

            var inner = await SaveManager.Instance.LoadAsync<ProfileSave>();
            var outer = await SaveManager.Instance.LoadAsync<Duplicate.ProfileSave>();
            Assert.AreEqual("inner", inner.nickname);
            Assert.AreEqual(42, outer.marker);
        });

        [Test]
        public void 超长账号ID_目录段长度有界()
        {
            try
            {
                SaveManager.Instance.SetCurrentUser(new string('x', 500));
                string segment = Path.GetFileName(Path.GetDirectoryName(SavePath<ProfileSave>()));

                // u_ + 32 位可读前缀 + _ + 8 位哈希。不设上限时超长账号 ID 会把整条路径顶爆。
                Assert.LessOrEqual(segment.Length, 2 + MaxUserIdPrefix + 1 + 8);
            }
            finally
            {
                SaveManager.Instance.SetCurrentUser(_user);
            }
        }

        /// <summary>与 SaveManager.MaxUserIdPrefixLength 对应的期望值，用于断言路径长度上界。</summary>
        private const int MaxUserIdPrefix = 32;

        // ── 归属绑定（认证头覆盖账号 / 类型 / 槽位）──────────────────────────

        [UnityTest]
        public IEnumerator 跨账号复制存档_拒绝加载() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "alpha", coins = 111 });
            string source = SavePath<ProfileSave>();

            string other = "test_other_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            SaveManager.Instance.SetCurrentUser(other);
            try
            {
                string target = SavePath<ProfileSave>();
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(source, target, true);

                // 同设备密钥相同，密文本身解得开；拦住它的是认证头里的账号。
                var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
                Assert.AreEqual("", loaded.nickname, "跨账号搬运的存档必须失效，回退默认");
                Assert.AreEqual(0, loaded.coins);
            }
            finally
            {
                SaveManager.Instance.DeleteCurrentUserSaves();
                SaveManager.Instance.SetCurrentUser(_user);
            }
        });

        [UnityTest]
        public IEnumerator 跨槽位复制存档_拒绝加载() => UniTask.ToCoroutine(async () =>
        {
            await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "slot0", coins = 7 }, 0);
            File.Copy(
                SavePath<ProfileSave>(0),
                SavePath<ProfileSave>(1),
                overwrite: true);

            // 槽位已纳入认证头，否则可用低价值档覆盖高价值档，或回滚到旧槽内容。
            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>(1);
            Assert.AreEqual("", loaded.nickname, "跨槽位复制的存档必须失效，回退默认");
        });

        // ── 删除与在途写入 ───────────────────────────────────────────────────

        [UnityTest]
        public IEnumerator 写档途中删除_最终不留残档() => UniTask.ToCoroutine(async () =>
        {
            // 不 await：SaveAsync 会同步执行到线程池落盘那一步才让出，此刻删除正好落在写入途中。
            UniTask writing = SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "ghost", coins = 9 });
            SaveManager.Instance.DeleteSave<ProfileSave>();
            await writing;

            // 在途写入若不理会删除，账号注销 / RTBF 之后存档会被它重新写出来。
            Assert.IsFalse(SaveManager.Instance.HasSave<ProfileSave>(), "删除之后不得留下被在途写入复活的存档");
            Assert.IsFalse(File.Exists(SavePath<ProfileSave>()), "备份与主档都不应残留");
        });

        [UnityTest]
        public IEnumerator 账号整体删除后_在途写入不复活存档() => UniTask.ToCoroutine(async () =>
        {
            UniTask writing = SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "ghost", coins = 9 });
            SaveManager.Instance.DeleteCurrentUserSaves();
            await writing;

            Assert.IsFalse(SaveManager.Instance.HasSave<ProfileSave>());
        });

        [UnityTest]
        public IEnumerator 写盘中途删除当前账号_删除等写盘结束且不留残档() => UniTask.ToCoroutine(
            () => 写盘中途整体删除_不留残档(() => SaveManager.Instance.DeleteCurrentUserSaves()));

        [UnityTest]
        public IEnumerator 写盘中途删除全设备存档_删除等写盘结束且不留残档() => UniTask.ToCoroutine(
            () => 写盘中途整体删除_不留残档(() => SaveManager.Instance.DeleteAllSaves()));

        /// <summary>
        /// 把第一次写档卡在"临时文件已打开、尚未改名"处，再排入同槽位的第二次写档，随后在主线程整体删除。
        /// 覆盖写盘已开始与仍在排队两种在途状态。
        /// </summary>
        /// <param name="delete">被测的整体删除入口。</param>
        private static async UniTask 写盘中途整体删除_不留残档(Action delete)
        {
            using (var storage = new GatedSaveStorage())
            {
                // 让第一笔写入先留存失败的主档，删除须同时清掉留存文件和正在写入的新档。
                storage.WriteText(SavePath<ProfileSave>(), "{}");
                await SaveManager.Instance.LoadAsync<ProfileSave>();
                storage.GateNextWrite();
                UniTask writing = SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "ghost", coins = 9 });
                storage.WaitUntilGated();
                UniTask queued = SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "queued", coins = 10 });

                Exception deleteError = null;
                try { delete(); }
                catch (Exception e) { deleteError = e; }

                // 先收完两次写档再断言：断言提前退出会把未观察的异常漏给后续用例。
                Exception writeError = await CaptureAsync(writing);
                Exception queuedError = await CaptureAsync(queued);

                Assert.IsNull(deleteError, "删除不得因在途写入占用文件而失败");
                Assert.IsNull(writeError, "被作废的写入应视为已取消");
                Assert.IsNull(queuedError, "排队中被作废的写入应视为已取消");
                Assert.IsFalse(storage.DeletedDuringGatedIo, "删目录不得与存档文件 IO 重叠");
                Assert.IsFalse(storage.DirectoryExists(Path.GetDirectoryName(SavePath<ProfileSave>())),
                    "删除之后账号目录不得残留或被在途写入重新创建");
            }
        }

        [UnityTest]
        public IEnumerator 其他账号写盘中途删除当前账号_不影响其他账号() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                storage.GateNextWrite();
                UniTask writing = SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "keep", coins = 77 });
                storage.WaitUntilGated();

                SaveManager.Instance.SetCurrentUser(_user + "_other");
                SaveManager.Instance.DeleteCurrentUserSaves();
                SaveManager.Instance.SetCurrentUser(_user);
                await writing;

                var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>();
                Assert.AreEqual("keep", loaded.nickname, "删除一个账号不得作废另一个账号的在途写入");
            }
        });

        [UnityTest]
        public IEnumerator 读盘中途删除当前账号_删除不因文件被读取而失败() => UniTask.ToCoroutine(async () =>
        {
            using (var storage = new GatedSaveStorage())
            {
                await SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "reading", coins = 1 });
                storage.GateNextRead();
                UniTask<ProfileSave> loading = SaveManager.Instance.LoadAsync<ProfileSave>();
                storage.WaitUntilGated();

                Exception deleteError = null;
                try { SaveManager.Instance.DeleteCurrentUserSaves(); }
                catch (Exception e) { deleteError = e; }
                await loading;

                Assert.IsNull(deleteError, "删除不得因在途读取占用文件而失败");
                Assert.IsFalse(storage.DeletedDuringGatedIo, "删目录不得与存档文件 IO 重叠");
                Assert.IsFalse(SaveManager.Instance.HasSave<ProfileSave>());
            }
        });

        [UnityTest]
        public IEnumerator 已作废写入的IO失败_视为取消() => UniTask.ToCoroutine(async () =>
        {
            foreach (Exception failure in new Exception[]
                     { new DirectoryNotFoundException("gone"), new UnauthorizedAccessException("busy") })
            {
                using (var storage = new GatedSaveStorage())
                {
                    storage.GateNextWrite(failure);
                    UniTask writing = SaveManager.Instance.SaveAsync(new ProfileSave { coins = 1 });
                    storage.WaitUntilGated();
                    SaveManager.Instance.DeleteCurrentUserSaves();

                    Assert.IsNull(await CaptureAsync(writing), "目标存档已删除，写入失败没有需要上报的后果");
                    Assert.IsFalse(SaveManager.Instance.HasSave<ProfileSave>());
                }
            }
        });

        [UnityTest]
        public IEnumerator 未作废写入的IO失败_照常抛出() => UniTask.ToCoroutine(async () =>
        {
            foreach (Exception failure in new Exception[]
                     { new IOException("disk full"), new UnauthorizedAccessException("denied") })
            {
                using (var storage = new GatedSaveStorage())
                {
                    storage.FailNextWrite(failure);
                    Exception actual = await CaptureAsync(SaveManager.Instance.SaveAsync(new ProfileSave { coins = 1 }));
                    Assert.AreSame(failure, actual, "没有删除发生时，真实 IO 错误必须交给调用方");
                }
            }
        });

        /// <summary>等待任务结束并取回异常，正常结束返回 null。</summary>
        private static async UniTask<Exception> CaptureAsync(UniTask task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        /// <summary>
        /// 可控存储替身（仅测试）：构造即替换 <see cref="FileStorages.Shared"/>，释放时还原并清理。
        /// 能把一次存档读/写卡在"文件句柄已打开"的中途，直到删目录执行完毕或超时。
        /// 所有路径重定向到临时沙盒——DeleteAllSaves 会清空整个 saves 目录，不能碰开发机上的真实存档。
        /// </summary>
        private sealed class GatedSaveStorage : IFileStorage, IDisposable
        {
            /// <summary>
            /// 卡住的 IO 等待删目录的上限。删除与 IO 互斥时，删除必然等到这个上限之后才执行；
            /// 不互斥时，主线程会在上限内闯进来，被 <see cref="DeletedDuringGatedIo"/> 记录。
            /// </summary>
            private const int GateTimeoutMs = 1000;

            private readonly IFileStorage _previous = FileStorages.Shared;
            private readonly LocalFileStorage _inner = new LocalFileStorage();
            private readonly string _sandbox =
                Path.Combine(Application.temporaryCachePath, "SaveRace_" + Guid.NewGuid().ToString("N"));
            private readonly string _realRoot = Application.persistentDataPath;
            private readonly ManualResetEventSlim _gated = new ManualResetEventSlim();
            private readonly ManualResetEventSlim _deleteAttempted = new ManualResetEventSlim();

            private bool _gateWrite;
            private bool _gateRead;
            private Exception _writeFailure;
            private readonly Dictionary<string, Exception> _readFailures = new Dictionary<string, Exception>();
            private string _moveFailurePath;
            private Exception _moveFailure;
            private volatile bool _insideGate;

            /// <summary>删目录是否发生在读/写被卡住期间。</summary>
            public bool DeletedDuringGatedIo { get; private set; }

            public GatedSaveStorage() => FileStorages.Shared = this;

            /// <summary>让下一次写档卡在临时文件打开处；<paramref name="failure"/> 非空时放行后抛出它。</summary>
            public void GateNextWrite(Exception failure = null)
            {
                _gateWrite = true;
                _writeFailure = failure;
            }

            /// <summary>让下一次读档卡在文件打开处。</summary>
            public void GateNextRead() => _gateRead = true;

            /// <summary>让下一次写档直接抛出指定异常，不卡住。</summary>
            public void FailNextWrite(Exception failure) => _writeFailure = failure;

            /// <summary>仅拦截指定文件的下一次打开，便于独立验证主档和备份的读取错误。</summary>
            public void FailNextRead(string path, Exception failure) => _readFailures[path] = failure;

            /// <summary>在指定源文件下一次改名前抛错，其他移动仍由沙盒执行。</summary>
            public void FailNextMove(string sourcePath, Exception failure)
            {
                _moveFailurePath = sourcePath;
                _moveFailure = failure;
            }

            /// <summary>阻塞到读/写已进入卡点，保证随后的删除落在 IO 中途。</summary>
            public void WaitUntilGated()
                => Assert.IsTrue(_gated.Wait(10000), "测试前提：存档 IO 应已进入卡点");

            public void AtomicWriteText(string path, string content, string backupPath = null)
            {
                path = Map(path);
                Exception failure = _writeFailure;
                _writeFailure = null;
                if (_gateWrite)
                {
                    _gateWrite = false;
                    string temp = path + ".tmp";
                    using (new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                        HoldGate();
                    if (failure == null)
                    {
                        File.WriteAllText(temp, content);
                        File.Move(temp, path);
                        return;
                    }
                }
                if (failure != null) throw failure;
                _inner.AtomicWriteText(path, content, Map(backupPath));
            }

            /// <summary>在实际读取前触发指定路径的异常，或在打开文件后等待删除。</summary>
            public string ReadText(string path)
            {
                if (_readFailures.TryGetValue(path, out Exception failure))
                {
                    _readFailures.Remove(path);
                    throw failure;
                }
                path = Map(path);
                if (_gateRead)
                {
                    _gateRead = false;
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        HoldGate();
                }
                return _inner.ReadText(path);
            }

            public void DeleteDirectory(string path, bool recursive)
            {
                if (_insideGate) DeletedDuringGatedIo = true;
                try { _inner.DeleteDirectory(Map(path), recursive); }
                finally { _deleteAttempted.Set(); }
            }

            /// <summary>进入卡点并等待删目录执行完毕或超时。调用方须已持有文件句柄。</summary>
            private void HoldGate()
            {
                _insideGate = true;
                _gated.Set();
                _deleteAttempted.Wait(GateTimeoutMs);
                _insideGate = false;
            }

            private string Map(string path)
                => path != null && path.StartsWith(_realRoot, StringComparison.Ordinal)
                    ? _sandbox + path.Substring(_realRoot.Length)
                    : path;

            public bool FileExists(string path) => _inner.FileExists(Map(path));
            public bool DirectoryExists(string path) => _inner.DirectoryExists(Map(path));
            public void EnsureDirectory(string path) => _inner.EnsureDirectory(Map(path));
            public void EnsureParentDirectory(string filePath) => _inner.EnsureParentDirectory(Map(filePath));
            public string[] ReadLines(string path) => _inner.ReadLines(Map(path));
            public byte[] ReadBytes(string path) => _inner.ReadBytes(Map(path));
            public void WriteText(string path, string content) => _inner.WriteText(Map(path), content);
            public void WriteLines(string path, string[] lines) => _inner.WriteLines(Map(path), lines);
            public void WriteBytes(string path, byte[] bytes) => _inner.WriteBytes(Map(path), bytes);
            public void AppendText(string path, string content) => _inner.AppendText(Map(path), content);
            public void AppendBytes(string path, byte[] bytes) => _inner.AppendBytes(Map(path), bytes);
            /// <summary>改名失败时不改动源和目标，正常移动始终限定在沙盒内。</summary>
            public void MoveFile(string sourcePath, string destinationPath)
            {
                if (sourcePath == _moveFailurePath)
                {
                    _moveFailurePath = null;
                    throw _moveFailure;
                }
                _inner.MoveFile(Map(sourcePath), Map(destinationPath));
            }
            public void DeleteFile(string path) => _inner.DeleteFile(Map(path));
            public bool TryDeleteFile(string path) => _inner.TryDeleteFile(Map(path));
            public long GetFileSize(string path) => _inner.GetFileSize(Map(path));
            public UniTask<byte[]> ReadBytesAsync(string path) => _inner.ReadBytesAsync(Map(path));
            public UniTask WriteTextAsync(string path, string content) => _inner.WriteTextAsync(Map(path), content);

            /// <summary>还原全局存储并清理沙盒。须在相关读写全部结束后调用。</summary>
            public void Dispose()
            {
                FileStorages.Shared = _previous;
                _inner.DeleteDirectory(_sandbox, recursive: true);
                _gated.Dispose();
                _deleteAttempted.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator 写档途中删除无关类型或无关槽位_不误删在途存档() => UniTask.ToCoroutine(async () =>
        {
            UniTask writing = SaveManager.Instance.SaveAsync(new ProfileSave { nickname = "keep", coins = 77 }, slot: 0);
            SaveManager.Instance.DeleteSave<Duplicate.ProfileSave>(slot: 0);
            SaveManager.Instance.DeleteSave<ProfileSave>(slot: 1);
            await writing;

            Assert.IsTrue(SaveManager.Instance.HasSave<ProfileSave>(slot: 0), "删除无关类型/槽位不得误删正在写入的存档");
            var loaded = await SaveManager.Instance.LoadAsync<ProfileSave>(slot: 0);
            Assert.AreEqual("keep", loaded.nickname);
            Assert.AreEqual(77, loaded.coins);
        });

        [UnityTest]
        public IEnumerator 读写完成后_档案锁字典不残留条目() => UniTask.ToCoroutine(async () =>
        {
            for (int slot = 0; slot < 5; slot++)
            {
                await SaveManager.Instance.SaveAsync(new ProfileSave { coins = slot }, slot);
                await SaveManager.Instance.LoadAsync<ProfileSave>(slot);
            }

            // slot 由业务任意传值，锁条目只增不删会随游玩时长单向增长。
            Assert.AreEqual(0, SaveManager.Instance.TrackedFileLockCount, "读写结束后档案锁条目应被回收");
        });
    }
}

namespace Framework.Tests.Duplicate
{
    /// <summary>
    /// 与 <c>SaveManagerTests.ProfileSave</c> 短类型名相同、命名空间不同的存档类型，
    /// 用于验证文件命名按类型全名区分而不是按短名。
    /// </summary>
    [System.Serializable]
    public class ProfileSave : Framework.Save.SaveData
    {
        public int marker;
    }
}
