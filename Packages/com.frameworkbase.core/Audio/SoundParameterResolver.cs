using System;
using UnityEngine;

namespace Framework
{
    /// <summary>音效参数的随机源；可注入以便单测（表现层随机，不在任何确定性契约内）。</summary>
    internal interface IAudioRandom
    {
        /// <summary>返回 [min, max] 内的随机数。</summary>
        float Range(float min, float max);
    }

    /// <summary>默认随机源：UnityEngine.Random。</summary>
    internal sealed class UnityAudioRandom : IAudioRandom
    {
        /// <inheritdoc/>
        public float Range(float min, float max) => UnityEngine.Random.Range(min, max);
    }

    /// <summary><see cref="SoundParameterResolver"/> 换算出的、可直接写进 AudioSource 的一次播放参数。</summary>
    internal readonly struct ResolvedSound
    {
        public readonly float VolumeScale;
        public readonly float Pitch;
        public readonly float SpatialBlend;
        public readonly float MinDistance;
        public readonly float MaxDistance;
        public readonly AudioRolloffMode Rolloff;
        public readonly float Spread;

        /// <summary>构造。</summary>
        public ResolvedSound(float volumeScale, float pitch, float spatialBlend, float minDistance, float maxDistance,
            AudioRolloffMode rolloff, float spread)
        {
            VolumeScale = volumeScale;
            Pitch = pitch;
            SpatialBlend = spatialBlend;
            MinDistance = minDistance;
            MaxDistance = maxDistance;
            Rolloff = rolloff;
            Spread = spread;
        }

        /// <summary>是否 3D。</summary>
        public bool Is3D => SpatialBlend > 0f;
    }

    /// <summary>
    /// <see cref="SoundProfile"/> 到 AudioSource 参数的纯函数换算（不碰场景对象，可 EditMode 单测，见 ADR-018）。
    /// </summary>
    internal static class SoundParameterResolver
    {
        /// <summary>
        /// 换算一次播放的参数：按空间模式与是否给了位置决定 2D / 3D，在音量与音高范围内各取一次随机。
        /// </summary>
        /// <param name="profile">音效参数。</param>
        /// <param name="hasPosition">调用方是否给了世界坐标。</param>
        /// <param name="random">随机源。</param>
        /// <exception cref="ArgumentException">强制 3D 却没有给位置。</exception>
        public static ResolvedSound Resolve(SoundProfile profile, bool hasPosition, IAudioRandom random)
        {
            bool is3D;
            switch (profile.Spatial)
            {
                case SoundSpatial.TwoD:
                    is3D = false;
                    break;
                case SoundSpatial.ThreeD:
                    if (!hasPosition)
                        throw new ArgumentException("强制 3D 的音效必须给出世界坐标。");
                    is3D = true;
                    break;
                default:
                    is3D = hasPosition;
                    break;
            }

            float volume = profile.Volume;
            if (profile.VolumeJitter > 0f)
                volume = Mathf.Clamp01(volume + random.Range(-profile.VolumeJitter, profile.VolumeJitter));

            float pitch = profile.PitchMin;
            if (profile.PitchMax > profile.PitchMin)
                pitch = random.Range(profile.PitchMin, profile.PitchMax);

            return new ResolvedSound(
                volume,
                pitch,
                is3D ? 1f : 0f,
                profile.MinDistance,
                profile.MaxDistance,
                profile.Rolloff == SoundRolloff.Linear ? AudioRolloffMode.Linear : AudioRolloffMode.Logarithmic,
                is3D ? profile.Spread : 0f);
        }
    }
}
