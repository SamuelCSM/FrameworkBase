using UnityEngine;

namespace Framework
{
    /// <summary>音效的空间模式。</summary>
    public enum SoundSpatial
    {
        /// <summary>给了位置就是 3D，没给就是 2D。</summary>
        Auto = 0,

        /// <summary>强制 2D：忽略位置，不衰减、不定位（界面音、全局提示音）。</summary>
        TwoD = 1,

        /// <summary>强制 3D：必须给位置，按听者距离衰减。</summary>
        ThreeD = 2,
    }

    /// <summary>3D 音效的距离衰减曲线。</summary>
    public enum SoundRolloff
    {
        /// <summary>Min 距离内满音量，到 Max 距离线性降到 0；俯视镜头下听感最可控。</summary>
        Linear = 0,

        /// <summary>按距离倒数衰减（Unity 默认），近处变化剧烈，Max 距离外仍有余音。</summary>
        Logarithmic = 1,
    }

    /// <summary>
    /// 单个音效的播放参数（L1 框架能力，见 ADR-018）：音量与随机幅度、音高范围、调度优先级与限流、空间模式与衰减。
    /// <para>
    /// 引用类型，业务按音效缓存一份并在每次播放时传入，播放路径不为参数分配。实例可以在播放之间修改，
    /// 修改只影响之后开始的播放；不要在多个线程间共享修改（AudioManager 只在主线程使用）。
    /// </para>
    /// </summary>
    public sealed class SoundProfile
    {
        private float _volume = 1f;
        private float _volumeJitter;
        private float _pitchMin = 1f;
        private float _pitchMax = 1f;
        private int _priority = DefaultPriority;
        private int _maxInstances;
        private float _minInterval;
        private float _minDistance = 1f;
        private float _maxDistance = 50f;
        private float _spread;

        /// <summary>未指定时的调度优先级；越大越重要，总声道满时只挤掉严格更低的。</summary>
        public const int DefaultPriority = 128;

        /// <summary>音量系数（0..1），与音效总音量相乘。</summary>
        public float Volume
        {
            get => _volume;
            set => _volume = Mathf.Clamp01(value);
        }

        /// <summary>音量随机幅度（0..1）：每次播放在 Volume ± 幅度内取值，再夹到 0..1。</summary>
        public float VolumeJitter
        {
            get => _volumeJitter;
            set => _volumeJitter = Mathf.Clamp01(value);
        }

        /// <summary>音高下限（0.1..3）；与上限相等则不随机。设置时若大于上限，上限随之抬高。</summary>
        public float PitchMin
        {
            get => _pitchMin;
            set
            {
                _pitchMin = Mathf.Clamp(value, 0.1f, 3f);
                if (_pitchMax < _pitchMin) _pitchMax = _pitchMin;
            }
        }

        /// <summary>音高上限（0.1..3）。设置时若小于下限，下限随之降低。</summary>
        public float PitchMax
        {
            get => _pitchMax;
            set
            {
                _pitchMax = Mathf.Clamp(value, 0.1f, 3f);
                if (_pitchMin > _pitchMax) _pitchMin = _pitchMax;
            }
        }

        /// <summary>调度优先级（0..255），见 <see cref="DefaultPriority"/>。</summary>
        public int Priority
        {
            get => _priority;
            set => _priority = Mathf.Clamp(value, 0, 255);
        }

        /// <summary>同一地址同时发声的上限；&lt;=0 不限。超出时挤掉同地址最早开始的一个。</summary>
        public int MaxInstances
        {
            get => _maxInstances;
            set => _maxInstances = Mathf.Max(0, value);
        }

        /// <summary>同一地址两次开始播放的最短间隔（秒，真实时间）；间隔内的新播放被拒绝。0 不限。</summary>
        public float MinInterval
        {
            get => _minInterval;
            set => _minInterval = Mathf.Max(0f, value);
        }

        /// <summary>空间模式，见 <see cref="SoundSpatial"/>。</summary>
        public SoundSpatial Spatial { get; set; } = SoundSpatial.Auto;

        /// <summary>3D 满音量半径（米，≥0.01）。设置时若超过 Max 距离，Max 距离随之抬高。</summary>
        public float MinDistance
        {
            get => _minDistance;
            set
            {
                _minDistance = Mathf.Max(0.01f, value);
                if (_maxDistance < _minDistance) _maxDistance = _minDistance;
            }
        }

        /// <summary>3D 衰减到底的距离（米）。设置时若小于 Min 距离，Min 距离随之降低。</summary>
        public float MaxDistance
        {
            get => _maxDistance;
            set
            {
                _maxDistance = Mathf.Max(0.01f, value);
                if (_minDistance > _maxDistance) _minDistance = _maxDistance;
            }
        }

        /// <summary>3D 衰减曲线。</summary>
        public SoundRolloff Rolloff { get; set; } = SoundRolloff.Linear;

        /// <summary>3D 声像展开角（0..360 度）；0 为点声源，越大越不偏向单侧声道。</summary>
        public float Spread
        {
            get => _spread;
            set => _spread = Mathf.Clamp(value, 0f, 360f);
        }
    }
}
