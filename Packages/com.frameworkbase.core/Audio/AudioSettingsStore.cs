using Framework.Save;

namespace Framework
{
    /// <summary>需要持久化的音频设置（设备级，不分账号）。</summary>
    public struct AudioSettingsData
    {
        /// <summary>主音量（0..1）。</summary>
        public float Master;

        /// <summary>音乐音量（0..1）。</summary>
        public float Music;

        /// <summary>音效音量（0..1）。</summary>
        public float Sound;

        /// <summary>是否静音。</summary>
        public bool Muted;
    }

    /// <summary>
    /// 音频设置的读写口（L1，见 ADR-018）。<see cref="AudioManager"/> 在初始化时读取一次，修改后去抖落盘。
    /// 业务可替换为云存档等实现；实现须在主线程同步完成。
    /// </summary>
    public interface IAudioSettingsStore
    {
        /// <summary>读取已保存的设置；从未保存过返回 false（使用默认值）。</summary>
        bool TryLoad(out AudioSettingsData data);

        /// <summary>保存设置。</summary>
        void Save(in AudioSettingsData data);
    }

    /// <summary>
    /// 默认实现：经 <see cref="SaveManager"/> 的设备级偏好读写（键前缀 <c>Framework.Audio.</c>）。
    /// 音量是设备听感而非账号进度，所以不进分账号的加密存档。
    /// </summary>
    public sealed class PrefsAudioSettingsStore : IAudioSettingsStore
    {
        private const string MasterKey = "Framework.Audio.Master";
        private const string MusicKey = "Framework.Audio.Music";
        private const string SoundKey = "Framework.Audio.Sound";
        private const string MutedKey = "Framework.Audio.Muted";

        /// <inheritdoc/>
        public bool TryLoad(out AudioSettingsData data)
        {
            SaveManager save = SaveManager.Instance;
            data = new AudioSettingsData { Master = 1f, Music = 1f, Sound = 1f };
            // 以主音量键是否存在判定“保存过”：四个键总是一起写入。
            if (!save.HasPref(MasterKey))
                return false;

            data.Master = save.GetPref(MasterKey, 1f);
            data.Music = save.GetPref(MusicKey, 1f);
            data.Sound = save.GetPref(SoundKey, 1f);
            data.Muted = save.GetPref(MutedKey, false);
            return true;
        }

        /// <inheritdoc/>
        public void Save(in AudioSettingsData data)
        {
            SaveManager save = SaveManager.Instance;
            // 主音量最后写：它是“已保存”的判据，中途异常时不会留下半套被当成完整的设置。
            save.SetPref(MusicKey, data.Music);
            save.SetPref(SoundKey, data.Sound);
            save.SetPref(MutedKey, data.Muted);
            save.SetPref(MasterKey, data.Master);
        }
    }

    /// <summary>不持久化的实现：测试与不需要保存音量的宿主使用。</summary>
    internal sealed class NullAudioSettingsStore : IAudioSettingsStore
    {
        /// <inheritdoc/>
        public bool TryLoad(out AudioSettingsData data)
        {
            data = new AudioSettingsData { Master = 1f, Music = 1f, Sound = 1f };
            return false;
        }

        /// <inheritdoc/>
        public void Save(in AudioSettingsData data) { }
    }
}
