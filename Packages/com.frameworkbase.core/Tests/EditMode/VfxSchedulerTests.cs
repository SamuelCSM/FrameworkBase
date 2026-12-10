using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Framework;
using NUnit.Framework;
using UnityEngine;

namespace Framework.Tests
{
    /// <summary>
    /// 特效调度纯核单测：验证"预算超限丢弃、按时长过期、手动项不过期、Stop 移除"，以及类别上限 / 预留 / 优先级挤占（ADR-018）。
    /// 取还/跟随属 MonoBehaviour 集成路径，靠真机/集成验证。
    /// </summary>
    public class VfxSchedulerTests
    {
        [Test]
        public void 预算内_递增id_预算满_丢弃()
        {
            var s = new VfxScheduler(budget: 2);
            int a = s.TryRegister(1f);
            int b = s.TryRegister(1f);
            Assert.Greater(a, 0);
            Assert.Greater(b, 0);
            Assert.AreNotEqual(a, b, "id 递增唯一");
            Assert.AreEqual(2, s.ActiveCount);

            int c = s.TryRegister(1f);
            Assert.AreEqual(0, c, "满预算应丢弃（返回 0）");
            Assert.AreEqual(2, s.ActiveCount, "丢弃不占坑");
        }

        [Test]
        public void 预算0_不限()
        {
            var s = new VfxScheduler(budget: 0);
            for (int i = 0; i < 100; i++)
                Assert.Greater(s.TryRegister(1f), 0);
            Assert.AreEqual(100, s.ActiveCount);
        }

        [Test]
        public void Tick_按时长过期()
        {
            var s = new VfxScheduler(budget: 0);
            int a = s.TryRegister(1.0f);
            int b = s.TryRegister(0.5f);
            var expired = new List<int>();

            s.Tick(0.6f, expired);
            Assert.AreEqual(1, expired.Count, "0.5s 的到期，1.0s 的还在");
            Assert.AreEqual(b, expired[0]);
            Assert.AreEqual(1, s.ActiveCount);

            s.Tick(0.6f, expired);
            Assert.AreEqual(1, expired.Count, "累计 1.2s，1.0s 的到期");
            Assert.AreEqual(a, expired[0]);
            Assert.AreEqual(0, s.ActiveCount);
        }

        [Test]
        public void 手动项_不过期()
        {
            var s = new VfxScheduler(budget: 0);
            int m = s.TryRegister(-1f); // 手动特效（持续光环等）
            var expired = new List<int>();

            s.Tick(9999f, expired);
            Assert.IsEmpty(expired, "手动特效不因时长过期");
            Assert.AreEqual(1, s.ActiveCount);

            Assert.IsTrue(s.Remove(m), "只能被 Stop 移除");
            Assert.AreEqual(0, s.ActiveCount);
        }

        [Test]
        public void Remove_无效id_返回false()
        {
            var s = new VfxScheduler(budget: 0);
            Assert.IsFalse(s.Remove(999));
        }

        [Test]
        public void VfxManagerCreate_使用自定义Provider而不被Awake默认覆盖()
        {
            var fakeProvider = new TrackingGameObjectProvider();
            VfxManager manager = VfxManager.Create(fakeProvider);
            try
            {
                int handle = manager.PlayAsync("vfx/test", Vector3.zero, Quaternion.identity).GetAwaiter().GetResult();
                Assert.Greater(handle, 0, "自定义 provider 返回有效实例时应成功播放特效");
                Assert.AreEqual(1, fakeProvider.GetCalls, "VfxManager.Create 必须使用调用方传入的自定义 provider");

                manager.Stop(handle);
                Assert.AreEqual(1, fakeProvider.ReleaseCalls, "Stop 必须把实例归还给同一个自定义 provider");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(manager.gameObject);
                fakeProvider.Cleanup();
            }

            Assert.IsFalse(fakeProvider.Disposed, "外部传入的 provider 不归 VfxManager 拥有，销毁时不得 Dispose");
        }

        [Test]
        public void 类别上限_满了只拒本类别()
        {
            var s = new VfxScheduler(budget: 0);
            s.ConfigureCategory(1, cap: 2, reserve: 0, priority: 10);
            Assert.Greater(s.TryRegister(1f, 1, out _), 0);
            Assert.Greater(s.TryRegister(1f, 1, out _), 0);
            Assert.AreEqual(0, s.TryRegister(1f, 1, out _), "类别上限满应拒绝");
            Assert.Greater(s.TryRegister(1f, 2, out _), 0, "其他类别不受影响");
        }

        [Test]
        public void 预算满_高优先级挤掉最早的低优先级()
        {
            var s = new VfxScheduler(budget: 3);
            s.ConfigureCategory(1, cap: 0, reserve: 0, priority: 10);  // 命中
            s.ConfigureCategory(2, cap: 0, reserve: 0, priority: 100); // 必杀
            int first = s.TryRegister(1f, 1, out _);
            s.TryRegister(1f, 1, out _);
            s.TryRegister(1f, 1, out _);

            int ult = s.TryRegister(1f, 2, out int evicted);
            Assert.Greater(ult, 0, "高优先级应准入");
            Assert.AreEqual(first, evicted, "挤掉最早的低优先级项");
            Assert.AreEqual(3, s.ActiveCount, "挤一进一，总数不超预算");
            Assert.AreEqual(2, s.CountOf(1));
        }

        [Test]
        public void 预算满_同级或更低不挤占()
        {
            var s = new VfxScheduler(budget: 2);
            s.ConfigureCategory(1, cap: 0, reserve: 0, priority: 10);
            s.ConfigureCategory(2, cap: 0, reserve: 0, priority: 5);
            s.TryRegister(1f, 1, out _);
            s.TryRegister(1f, 1, out _);

            Assert.AreEqual(0, s.TryRegister(1f, 1, out int e1), "同级不互挤");
            Assert.AreEqual(0, e1);
            Assert.AreEqual(0, s.TryRegister(1f, 2, out _), "更低优先级不挤");
            Assert.IsFalse(s.CanAdmit(1));
        }

        [Test]
        public void 预留名额_不被其他类别占用_且本类别保证准入()
        {
            var s = new VfxScheduler(budget: 4);
            s.ConfigureCategory(1, cap: 0, reserve: 0, priority: 10);  // 命中
            s.ConfigureCategory(9, cap: 0, reserve: 2, priority: 100); // 关键
            Assert.Greater(s.TryRegister(1f, 1, out _), 0);
            Assert.Greater(s.TryRegister(1f, 1, out _), 0);
            Assert.AreEqual(0, s.TryRegister(1f, 1, out _), "剩余 2 个名额为关键类别预留，命中不能占");

            Assert.Greater(s.TryRegister(1f, 9, out int e1), 0);
            Assert.Greater(s.TryRegister(1f, 9, out int e2), 0);
            Assert.AreEqual(0, e1 + e2, "预留内有空位，不需挤占");
            Assert.AreEqual(4, s.ActiveCount);
        }

        [Test]
        public void 预留不被挤_低优先级预留类别在预留内不当受害者()
        {
            var s = new VfxScheduler(budget: 2);
            s.ConfigureCategory(1, cap: 0, reserve: 1, priority: 10);
            s.ConfigureCategory(2, cap: 0, reserve: 0, priority: 50);
            s.ConfigureCategory(3, cap: 0, reserve: 0, priority: 90);
            s.TryRegister(1f, 1, out _); // 占着自己的预留
            s.TryRegister(1f, 2, out _);

            Assert.Greater(s.TryRegister(1f, 3, out int evicted), 0);
            Assert.AreEqual(1, s.CountOf(1), "类别 1 在预留内，不能被挤");
            Assert.AreEqual(0, s.CountOf(2), "挤掉的是超出预留的类别 2");
            Assert.Greater(evicted, 0);
        }

        [Test]
        public void 未配置类别_行为与旧版一致()
        {
            var s = new VfxScheduler(budget: 1);
            Assert.Greater(s.TryRegister(1f), 0);
            Assert.AreEqual(0, s.TryRegister(1f), "默认类别同级，满预算即丢弃");
            Assert.IsFalse(s.CanAdmit(0));
        }

        [Test]
        public void 预留超过上限_配置报错()
        {
            var s = new VfxScheduler(budget: 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => s.ConfigureCategory(1, cap: 2, reserve: 3, priority: 0));
        }

        [Test]
        public void VfxManager_挤占时回收被挤实例_且可取实例()
        {
            var fakeProvider = new TrackingGameObjectProvider();
            VfxManager manager = VfxManager.Create(fakeProvider);
            try
            {
                manager.Budget = 1;
                manager.ConfigureCategory(1, 0, 0, 10);
                manager.ConfigureCategory(2, 0, 0, 100);
                int low = manager.PlayAsync("vfx/hit", Vector3.zero, Quaternion.identity,
                    new VfxPlayOptions { Duration = 1f, Category = 1 }).GetAwaiter().GetResult();
                Assert.IsNotNull(manager.GetInstance(low));

                int high = manager.PlayAsync("vfx/ult", Vector3.zero, Quaternion.identity,
                    new VfxPlayOptions { Duration = 1f, Category = 2 }).GetAwaiter().GetResult();
                Assert.Greater(high, 0);
                Assert.IsNull(manager.GetInstance(low), "被挤掉的句柄失效");
                Assert.AreEqual(1, fakeProvider.ReleaseCalls, "被挤掉的实例归还 provider");
                Assert.AreEqual(1, manager.ActiveCountOf(2));
                Assert.AreEqual(0, manager.ActiveCountOf(1));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(manager.gameObject);
                fakeProvider.Cleanup();
            }
        }

        /// <summary>记录 Get/Release/Dispose 调用次数的测试用实例提供者。</summary>
        private sealed class TrackingGameObjectProvider : IGameObjectProvider, IDisposable
        {
            private readonly List<GameObject> _created = new List<GameObject>();

            /// <summary><see cref="GetAsync"/> 被调用次数。</summary>
            public int GetCalls { get; private set; }

            /// <summary><see cref="Release"/> 被调用次数。</summary>
            public int ReleaseCalls { get; private set; }

            /// <summary>是否曾被调用 <see cref="Dispose"/>。</summary>
            public bool Disposed { get; private set; }

            /// <inheritdoc />
            public UniTask<GameObject> GetAsync(string key, Transform parent = null)
            {
                GetCalls++;
                var go = new GameObject("vfx_" + key);
                if (parent != null) go.transform.SetParent(parent, false);
                _created.Add(go);
                return UniTask.FromResult(go);
            }

            /// <inheritdoc />
            public void Release(GameObject instance)
            {
                ReleaseCalls++;
                if (instance != null) instance.SetActive(false);
            }

            /// <inheritdoc />
            public void Dispose()
            {
                Disposed = true;
            }

            /// <summary>清理测试中创建的临时 GameObject。</summary>
            public void Cleanup()
            {
                for (int i = 0; i < _created.Count; i++)
                {
                    if (_created[i] != null)
                        UnityEngine.Object.DestroyImmediate(_created[i]);
                }
                _created.Clear();
            }
        }
    }
}
