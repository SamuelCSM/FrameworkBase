using System;
using System.Collections.Generic;
using UnityEngine;

namespace Framework
{
    /// <summary>
    /// 常驻音频资源账本（L1，见 ADR-018）：地址 → 已在内存中的 AudioClip，按引用计数管理。
    /// 登记本身计一次引用，每个正在播放的声音再各计一次；计数归零时移除条目并调用登记时给的释放回调
    /// （预加载的条目借此归还 AssetLease）。只在主线程使用。
    /// </summary>
    internal sealed class ResidentAudioClips
    {
        private sealed class Entry
        {
            public AudioClip Clip;
            public int Refs;
            public Action Released;
        }

        /// <summary>登记令牌：释放一次即归还登记那一份引用，重复释放无效。</summary>
        private sealed class Registration : IDisposable
        {
            private ResidentAudioClips _owner;
            private readonly string _address;
            private readonly int _generation;

            /// <summary>构造令牌，记下登记时的账本代次。</summary>
            public Registration(ResidentAudioClips owner, string address)
            {
                _owner = owner;
                _address = address;
                _generation = owner._generation;
            }

            /// <summary>归还登记引用；账本已被 Clear 过（代次变了）则不再动新一代的同名条目。</summary>
            public void Dispose()
            {
                ResidentAudioClips owner = _owner;
                _owner = null;
                if (owner != null && owner._generation == _generation)
                    owner.Release(_address);
            }
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private int _generation;

        /// <summary>常驻条目数。</summary>
        public int Count => _entries.Count;

        /// <summary>
        /// 登记一个常驻资源并返回令牌。同一地址再次登记同一个 clip 时只加一份引用；
        /// 不同 clip 抢同一地址视为配置错误。
        /// </summary>
        /// <param name="address">播放时使用的地址。</param>
        /// <param name="clip">资源，生命周期由调用方负责，至少保持到令牌释放且在播声音结束。</param>
        /// <param name="released">引用归零、条目移除时调用（可空）；只在本条目首次登记时记录。</param>
        /// <exception cref="InvalidOperationException">该地址已登记了另一个 clip。</exception>
        public IDisposable Register(string address, AudioClip clip, Action released)
        {
            if (_entries.TryGetValue(address, out Entry entry))
            {
                if (entry.Clip != clip)
                    throw new InvalidOperationException($"音频地址已登记了另一个资源：{address}");
                entry.Refs++;
            }
            else
            {
                _entries.Add(address, new Entry { Clip = clip, Refs = 1, Released = released });
            }

            return new Registration(this, address);
        }

        /// <summary>地址是否常驻。</summary>
        public bool Contains(string address) => _entries.ContainsKey(address);

        /// <summary>常驻时取出资源并加一份引用（调用方之后必须 <see cref="Release"/> 一次）；否则返回 false。</summary>
        public bool TryAcquire(string address, out AudioClip clip)
        {
            if (_entries.TryGetValue(address, out Entry entry))
            {
                entry.Refs++;
                clip = entry.Clip;
                return true;
            }

            clip = null;
            return false;
        }

        /// <summary>归还一份引用；归零时移除条目并调用释放回调。地址不存在（已清空）时安全忽略。</summary>
        public void Release(string address)
        {
            if (!_entries.TryGetValue(address, out Entry entry))
                return;

            entry.Refs--;
            if (entry.Refs > 0)
                return;

            _entries.Remove(address);
            entry.Released?.Invoke();
        }

        /// <summary>当前引用数（测试用）；不存在返回 0。</summary>
        internal int RefsOf(string address) => _entries.TryGetValue(address, out Entry entry) ? entry.Refs : 0;

        /// <summary>管理器关闭时强制清空：调用全部释放回调，之后迟到的令牌释放与引用归还都无效。</summary>
        public void Clear()
        {
            _generation++;
            if (_entries.Count == 0)
                return;

            var released = new List<Action>(_entries.Count);
            foreach (KeyValuePair<string, Entry> pair in _entries)
                if (pair.Value.Released != null) released.Add(pair.Value.Released);
            _entries.Clear();
            for (int i = 0; i < released.Count; i++)
                released[i]();
        }
    }

    /// <summary>
    /// 一组经 <see cref="AudioManager.PreloadAsync"/> 预加载的常驻音频（L1，见 ADR-018）。
    /// 持有期间这些地址可经 <see cref="AudioManager.TryPlaySound"/> 同步播放；释放后退回按需加载。
    /// </summary>
    public sealed class AudioPreloadGroup : IDisposable
    {
        private readonly List<IDisposable> _registrations;
        private readonly List<string> _failed;

        /// <summary>由 AudioManager 构造。</summary>
        internal AudioPreloadGroup(List<IDisposable> registrations, List<string> failed)
        {
            _registrations = registrations;
            _failed = failed;
        }

        /// <summary>成功常驻的地址数。</summary>
        public int LoadedCount => _registrations.Count;

        /// <summary>加载失败（资源不存在或加载出错）的地址。</summary>
        public IReadOnlyList<string> FailedAddresses => _failed;

        /// <summary>归还全部常驻引用；可重复调用。</summary>
        public void Dispose()
        {
            for (int i = 0; i < _registrations.Count; i++)
                _registrations[i].Dispose();
            _registrations.Clear();
        }
    }
}
