using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;

namespace Framework.Tests
{
    /// <summary>
    /// ADR-018 音频补强的单测：声道调度纯核、参数换算（2D / 3D、随机）、常驻资源与同步播放、
    /// 总声道挤占、音量设置持久化与去抖，以及点击反馈钩子。
    /// </summary>
    public class SoundSchedulingTests
    {
        // ─────────────── SoundVoiceScheduler ───────────────

        [Test]
        public void 同地址并发上限_挤掉同地址最早的一个()
        {
            var s = new SoundVoiceScheduler(maxVoices: 0);
            Assert.IsTrue(s.TryAdmit(1, "hit", 40, 2, 0, 0).Admitted);
            Assert.IsTrue(s.TryAdmit(2, "hit", 40, 2, 0, 0).Admitted);

            SoundAdmission third = s.TryAdmit(3, "hit", 40, 2, 0, 0);
            Assert.IsTrue(third.Admitted);
            Assert.AreEqual(1, third.EvictedId, "新的一声挤掉同地址最早的");
            Assert.AreEqual(2, s.CountOf("hit"));
        }

        [Test]
        public void 最短间隔内_同地址拒绝_其他地址不受影响()
        {
            var s = new SoundVoiceScheduler(maxVoices: 0);
            Assert.IsTrue(s.TryAdmit(1, "hit", 40, 0, 0.06, 1.00).Admitted);
            Assert.IsFalse(s.TryAdmit(2, "hit", 40, 0, 0.06, 1.03).Admitted, "60ms 内拒绝");
            Assert.IsTrue(s.TryAdmit(3, "die", 40, 0, 0.06, 1.03).Admitted, "间隔按地址计");
            Assert.IsTrue(s.TryAdmit(4, "hit", 40, 0, 0.06, 1.07).Admitted, "过了间隔再准入");
        }

        [Test]
        public void 总声道满_只挤严格更低优先级_同级拒绝()
        {
            var s = new SoundVoiceScheduler(maxVoices: 2);
            s.TryAdmit(1, "a", 40, 0, 0, 0);
            s.TryAdmit(2, "b", 20, 0, 0, 0);

            Assert.IsFalse(s.TryAdmit(3, "c", 20, 0, 0, 0).Admitted, "同级不互挤");
            SoundAdmission high = s.TryAdmit(4, "d", 100, 0, 0, 0);
            Assert.IsTrue(high.Admitted);
            Assert.AreEqual(2, high.EvictedId, "挤掉优先级最低的那个");
            Assert.AreEqual(2, s.ActiveCount);
        }

        [Test]
        public void 归还后_声道可再分配()
        {
            var s = new SoundVoiceScheduler(maxVoices: 1);
            s.TryAdmit(1, "a", 10, 0, 0, 0);
            Assert.IsFalse(s.TryAdmit(2, "b", 10, 0, 0, 0).Admitted);
            Assert.IsTrue(s.Release(1));
            Assert.IsFalse(s.Release(1), "重复归还无效");
            Assert.IsTrue(s.TryAdmit(3, "b", 10, 0, 0, 0).Admitted);
        }

        // ─────────────── SoundParameterResolver ───────────────

        [Test]
        public void 位置有值即3D_原点不会被当成2D()
        {
            var profile = new SoundProfile();
            ResolvedSound at = SoundParameterResolver.Resolve(profile, hasPosition: true, new FixedRandom(0.5f));
            ResolvedSound none = SoundParameterResolver.Resolve(profile, hasPosition: false, new FixedRandom(0.5f));
            Assert.IsTrue(at.Is3D);
            Assert.IsFalse(none.Is3D);
        }

        [Test]
        public void 强制2D忽略位置_强制3D缺位置报错()
        {
            var twoD = new SoundProfile { Spatial = SoundSpatial.TwoD };
            Assert.IsFalse(SoundParameterResolver.Resolve(twoD, true, new FixedRandom(0f)).Is3D);

            var threeD = new SoundProfile { Spatial = SoundSpatial.ThreeD };
            Assert.Throws<ArgumentException>(() => SoundParameterResolver.Resolve(threeD, false, new FixedRandom(0f)));
        }

        [Test]
        public void 衰减参数与随机范围()
        {
            var profile = new SoundProfile
            {
                Volume = 0.5f, VolumeJitter = 0.1f, PitchMin = 0.9f, PitchMax = 1.1f,
                MinDistance = 2f, MaxDistance = 40f, Rolloff = SoundRolloff.Linear, Spread = 30f,
            };
            // 随机源返回区间上端：音量 0.5+0.1，音高取上限
            ResolvedSound r = SoundParameterResolver.Resolve(profile, true, new MaxRandom());
            Assert.AreEqual(0.6f, r.VolumeScale, 1e-5f);
            Assert.AreEqual(1.1f, r.Pitch, 1e-5f);
            Assert.AreEqual(AudioRolloffMode.Linear, r.Rolloff);
            Assert.AreEqual(2f, r.MinDistance);
            Assert.AreEqual(40f, r.MaxDistance);
            Assert.AreEqual(30f, r.Spread);

            ResolvedSound flat = SoundParameterResolver.Resolve(new SoundProfile(), false, new MaxRandom());
            Assert.AreEqual(1f, flat.Pitch, "音高上下限相等不取随机");
            Assert.AreEqual(0f, flat.Spread, "2D 不展开声像");
        }

        [Test]
        public void Profile_参数互相约束()
        {
            var p = new SoundProfile { PitchMax = 0.8f };
            Assert.AreEqual(0.8f, p.PitchMin, "上限低于下限时下限跟随");
            p.MinDistance = 100f;
            Assert.AreEqual(100f, p.MaxDistance, "Min 超过 Max 时 Max 跟随");
            p.Volume = 3f;
            Assert.AreEqual(1f, p.Volume);
        }

        // ─────────────── AudioManager：常驻、同步播放、挤占 ───────────────

        [Test]
        public void 常驻资源_同步播放不加载_结束归还引用()
        {
            using (var env = new ManagerEnv())
            {
                IDisposable token = env.Manager.RegisterResidentClip("sfx/hit", env.Clip);
                Assert.IsTrue(env.Manager.IsResident("sfx/hit"));

                Assert.IsTrue(env.Manager.TryPlaySound("sfx/hit", new SoundProfile(), Vector3.zero, out AudioPlaybackHandle h));
                Assert.IsTrue(h.IsValid);
                Assert.AreEqual(0, env.Provider.AcquireCount, "常驻资源不经资源提供者加载");
                Assert.AreEqual(2, env.Manager.ResidentRefsOf("sfx/hit"), "登记 + 在播各一份");

                token.Dispose();
                Assert.IsTrue(env.Manager.IsResident("sfx/hit"), "在播声音仍持有引用，条目保留");

                env.Probe.IsPlaying = false;
                env.Manager.OnUpdate(0.016f);
                Assert.IsFalse(env.Manager.IsResident("sfx/hit"), "最后一份引用归还后条目移除");
                token.Dispose(); // 重复释放无效
            }
        }

        [Test]
        public void 未常驻_同步播放返回false()
        {
            using (var env = new ManagerEnv())
            {
                Assert.IsFalse(env.Manager.TryPlaySound("sfx/none", new SoundProfile(), null, out _));
                Assert.AreEqual(0, env.Manager.ActiveSoundCount);
            }
        }

        [Test]
        public void 异步播放命中常驻_不加载()
        {
            using (var env = new ManagerEnv())
            {
                using (env.Manager.RegisterResidentClip("sfx/hit", env.Clip))
                {
                    AudioPlaybackHandle h = env.Manager.PlaySoundAsync("sfx/hit").GetAwaiter().GetResult();
                    Assert.IsTrue(h.IsValid);
                    Assert.AreEqual(0, env.Provider.AcquireCount);
                    h.Stop();
                    Assert.AreEqual(1, env.Manager.ResidentRefsOf("sfx/hit"), "停止后只剩登记引用");
                }
            }
        }

        [Test]
        public void 同地址不同资源_登记报错()
        {
            using (var env = new ManagerEnv())
            {
                AudioClip other = AudioClip.Create("other", 64, 1, 8000, false);
                try
                {
                    using (env.Manager.RegisterResidentClip("sfx/a", env.Clip))
                        Assert.Throws<InvalidOperationException>(() => env.Manager.RegisterResidentClip("sfx/a", other));
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(other);
                }
            }
        }

        [Test]
        public void 预加载组_常驻并在释放时退租()
        {
            using (var env = new ManagerEnv())
            {
                AudioPreloadGroup group = env.Manager.PreloadAsync(new[] { "sfx/a", "sfx/b" }).GetAwaiter().GetResult();
                Assert.AreEqual(2, group.LoadedCount);
                Assert.AreEqual(2, env.Provider.ActiveReferences);
                Assert.IsTrue(env.Manager.TryPlaySound("sfx/a", new SoundProfile(), null, out AudioPlaybackHandle h));

                group.Dispose();
                Assert.AreEqual(1, env.Provider.ActiveReferences, "b 立即退租；a 仍在播放");
                h.Stop();
                Assert.AreEqual(0, env.Provider.ActiveReferences, "a 播完退租");
                group.Dispose();
            }
        }

        [Test]
        public void 预加载失败_记入失败列表不抛异常()
        {
            using (var env = new ManagerEnv())
            {
                env.Provider.FailLoads = true;
                UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
                AudioPreloadGroup group = env.Manager.PreloadAsync(new[] { "sfx/missing" }).GetAwaiter().GetResult();
                UnityEngine.TestTools.LogAssert.ignoreFailingMessages = false;
                Assert.AreEqual(0, group.LoadedCount);
                CollectionAssert.AreEqual(new[] { "sfx/missing" }, group.FailedAddresses);
            }
        }

        [Test]
        public void 总声道满_高优先级挤掉低优先级_低优先级被拒()
        {
            using (var env = new ManagerEnv())
            {
                env.Manager.MaxVoices = 2;
                using (env.Manager.RegisterResidentClip("sfx/hit", env.Clip))
                using (env.Manager.RegisterResidentClip("sfx/ult", env.Clip2))
                {
                    var hit = new SoundProfile { Priority = 40 };
                    var ult = new SoundProfile { Priority = 120 };
                    Assert.IsTrue(env.Manager.TryPlaySound("sfx/hit", hit, null, out AudioPlaybackHandle h1));
                    Assert.IsTrue(env.Manager.TryPlaySound("sfx/hit", hit, null, out AudioPlaybackHandle h2));
                    Assert.IsFalse(env.Manager.TryPlaySound("sfx/hit", hit, null, out _), "同级被拒");

                    Assert.IsTrue(env.Manager.TryPlaySound("sfx/ult", ult, null, out AudioPlaybackHandle u));
                    Assert.IsFalse(h1.IsValid, "最早的低优先级声音被挤掉");
                    Assert.IsTrue(h2.IsValid);
                    Assert.IsTrue(u.IsValid);
                    Assert.AreEqual(2, env.Manager.ActiveVoiceCount);
                    Assert.AreEqual(2, env.Manager.ResidentRefsOf("sfx/hit"), "被挤掉的声音归还了常驻引用");
                }
            }
        }

        [Test]
        public void 同地址间隔限流_在管理器层生效()
        {
            using (var env = new ManagerEnv())
            {
                using (env.Manager.RegisterResidentClip("sfx/err", env.Clip))
                {
                    var profile = new SoundProfile { MinInterval = 0.3f };
                    env.Now = 10d;
                    Assert.IsTrue(env.Manager.TryPlaySound("sfx/err", profile, null, out _));
                    env.Now = 10.1d;
                    Assert.IsFalse(env.Manager.TryPlaySound("sfx/err", profile, null, out _));
                    env.Now = 10.35d;
                    Assert.IsTrue(env.Manager.TryPlaySound("sfx/err", profile, null, out _));
                }
            }
        }

        // ─────────────── 设置持久化 ───────────────

        [Test]
        public void 音量设置_初始化读取_修改去抖落盘_关闭强制落盘()
        {
            var store = new MemoryStore { Saved = new AudioSettingsData { Master = 0.5f, Music = 0.4f, Sound = 0.3f, Muted = true }, HasSaved = true };
            using (var env = new ManagerEnv(store))
            {
                Assert.AreEqual(0.5f, env.Manager.MasterVolume);
                Assert.AreEqual(0.4f, env.Manager.MusicVolume);
                Assert.AreEqual(0.3f, env.Manager.SoundVolume);
                Assert.IsTrue(env.Manager.IsMuted);

                env.Now = 1d;
                env.Manager.SoundVolume = 0.9f;
                env.Now = 1.2d;
                env.Manager.SoundVolume = 0.8f; // 拖动中：刷新去抖起点
                env.Now = 1.5d;
                env.Manager.OnUpdate(0f);
                Assert.AreEqual(0, store.SaveCount, "停手不足 0.5 秒不落盘");

                env.Now = 1.75d;
                env.Manager.OnUpdate(0f);
                Assert.AreEqual(1, store.SaveCount);
                Assert.AreEqual(0.8f, store.Saved.Sound);

                env.Manager.MusicVolume = 0.1f;
                env.Manager.OnShutdown();
                Assert.AreEqual(2, store.SaveCount, "关闭时强制落盘未保存的修改");
                Assert.AreEqual(0.1f, store.Saved.Music);
            }
        }

        [Test]
        public void 没有修改_不写存储()
        {
            var store = new MemoryStore();
            using (var env = new ManagerEnv(store))
            {
                env.Now = 100d;
                env.Manager.OnUpdate(0f);
                env.Manager.FlushSettings();
            }
            Assert.AreEqual(0, store.SaveCount);
        }

        // ─────────────── 点击反馈钩子 ───────────────

        [Test]
        public void AddClick_生效时触发点击钩子()
        {
            var go = new GameObject("btn", typeof(RectTransform), typeof(Button));
            GameObject clicked = null;
            int actions = 0;
            Action<GameObject> onClick = g => clicked = g;
            UIExtensions.ClickPerformed += onClick;
            try
            {
                Button btn = go.GetComponent<Button>();
                btn.AddClick(() => actions++);
                btn.onClick.Invoke();
                Assert.AreSame(go, clicked);
                Assert.AreEqual(1, actions);
            }
            finally
            {
                UIExtensions.ClickPerformed -= onClick;
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // ─────────────── 测试替身 ───────────────

        /// <summary>一次测试的 AudioManager 环境：可控时钟、假资源提供者与播放探测。</summary>
        private sealed class ManagerEnv : IDisposable
        {
            public readonly FakeLeaseProvider Provider = new FakeLeaseProvider();
            public readonly FakeProbe Probe = new FakeProbe();
            public readonly AudioClip Clip = AudioClip.Create("resident", 64, 1, 8000, false);
            public readonly AudioClip Clip2 = AudioClip.Create("resident2", 64, 1, 8000, false);
            public readonly AudioManager Manager;
            public double Now;

            public ManagerEnv(IAudioSettingsStore store = null)
            {
                Manager = new AudioManager(Provider, Probe, store ?? new MemoryStore(), new FixedRandom(0f), () => Now);
                Manager.OnInit();
            }

            public void Dispose()
            {
                Manager.OnShutdown();
                Provider.Dispose();
                UnityEngine.Object.DestroyImmediate(Clip);
                UnityEngine.Object.DestroyImmediate(Clip2);
            }
        }

        private sealed class FixedRandom : IAudioRandom
        {
            private readonly float _t;
            public FixedRandom(float t) { _t = t; }
            public float Range(float min, float max) => Mathf.Lerp(min, max, _t);
        }

        private sealed class MaxRandom : IAudioRandom
        {
            public float Range(float min, float max) => max;
        }

        private sealed class MemoryStore : IAudioSettingsStore
        {
            public AudioSettingsData Saved;
            public bool HasSaved;
            public int SaveCount;

            public bool TryLoad(out AudioSettingsData data)
            {
                data = Saved;
                return HasSaved;
            }

            public void Save(in AudioSettingsData data)
            {
                Saved = data;
                HasSaved = true;
                SaveCount++;
            }
        }

        private sealed class FakeProbe : IAudioPlaybackProbe
        {
            public bool IsPlaying = true;
            bool IAudioPlaybackProbe.IsPlaying(AudioSource source) => IsPlaying;
        }

        private sealed class FakeLeaseProvider : IAudioAssetLeaseProvider, IDisposable
        {
            private readonly AudioClip _clip = AudioClip.Create("loaded", 64, 1, 8000, false);
            public int AcquireCount;
            public int ActiveReferences;
            public bool FailLoads;

            public UniTask<AssetLease<AudioClip>> LoadAsync(string address, CancellationToken cancellationToken)
            {
                AcquireCount++;
                if (FailLoads)
                    return AssetLeaseCoordinator.AcquireStartedAsync(address, UniTask.FromResult<AudioClip>(null), _ => { }, cancellationToken);

                ActiveReferences++;
                return AssetLeaseCoordinator.AcquireStartedAsync(address, UniTask.FromResult(_clip),
                    _ => ActiveReferences--, cancellationToken);
            }

            public void Dispose() => UnityEngine.Object.DestroyImmediate(_clip);
        }
    }
}
