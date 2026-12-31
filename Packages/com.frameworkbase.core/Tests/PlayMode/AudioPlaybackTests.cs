using System.Collections;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Framework.Tests.PlayMode
{
    public class AudioPlaybackTests
    {
        [UnityTest]
        public IEnumerator AudioSource自然结束_Lease在真实帧循环归还() => UniTask.ToCoroutine(async () =>
        {
            var provider = new FakeProvider();
            var manager = new AudioManager(provider, new UnityAudioPlaybackProbe());
            manager.OnInit();

            try
            {
                AudioPlaybackHandle handle = await manager.PlaySoundAsync("short");
                // 播放进度由音频设备推动，远程桌面等环境下设备可能几秒后才开始走。
                // 按设备时钟给 2 秒，墙钟只兜底，避免设备彻底不走时无限等待。
                double audioStart = AudioSettings.dspTime;
                float wallStart = Time.realtimeSinceStartup;
                while (handle.IsValid && AudioSettings.dspTime - audioStart < 2d && Time.realtimeSinceStartup - wallStart < 30f)
                {
                    manager.OnUpdate(Time.unscaledDeltaTime);
                    await UniTask.Yield();
                }

                string elapsed = $"设备时钟走了 {AudioSettings.dspTime - audioStart:F2} 秒，实际过了 {Time.realtimeSinceStartup - wallStart:F2} 秒";
                TestContext.WriteLine(elapsed);
                Assert.IsFalse(handle.IsValid, "短音效应在真实 AudioSource 播放结束后进入完成态。" + elapsed);
                Assert.AreEqual(0, provider.ActiveReferences, "自然结束必须归还 AudioClip Lease");
            }
            finally
            {
                manager.OnShutdown();
                provider.Dispose();
            }
        });

        private sealed class FakeProvider : IAudioAssetLeaseProvider, System.IDisposable
        {
            private readonly AudioClip _clip = AudioClip.Create("short", 400, 1, 8000, false);
            public int ActiveReferences { get; private set; }

            public UniTask<AssetLease<AudioClip>> LoadAsync(string address, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ActiveReferences++;
                return UniTask.FromResult(new AssetLease<AudioClip>(address, _clip, _ => ActiveReferences--));
            }

            public void Dispose()
            {
                Object.Destroy(_clip);
            }
        }
    }
}
