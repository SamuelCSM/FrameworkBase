using System.Collections.Generic;

namespace Framework
{
    /// <summary>一次声道准入的结果。</summary>
    public readonly struct SoundAdmission
    {
        /// <summary>是否准入。</summary>
        public readonly bool Admitted;

        /// <summary>为腾出声道而被挤掉的声音 ID；0 表示没有挤掉任何声音。调用方须立刻停止并回收它。</summary>
        public readonly long EvictedId;

        /// <summary>构造结果。</summary>
        public SoundAdmission(bool admitted, long evictedId)
        {
            Admitted = admitted;
            EvictedId = evictedId;
        }
    }

    /// <summary>
    /// 音效声道调度纯核（L1，不依赖 UnityEngine，可 EditMode 单测，见 ADR-018）：只管“谁能发声、该挤掉谁”的账本，
    /// 不碰 AudioSource。准入顺序：同地址最短间隔（拒绝）→ 同地址并发上限（挤掉同地址最早的）→
    /// 总声道上限（只挤掉优先级严格更低的最早声音，否则拒绝）。
    /// <para>只在主线程使用；时间由调用方传入（真实时间秒），便于测试与暂停时仍按真实间隔限流。</para>
    /// </summary>
    public sealed class SoundVoiceScheduler
    {
        private struct Voice
        {
            public long Id;
            public string Key;
            public int Priority;
        }

        // 按开始顺序排列：下标越小越早，挤占“最早”即取第一个满足条件的。
        private readonly List<Voice> _voices = new List<Voice>();
        private readonly Dictionary<string, double> _lastStart = new Dictionary<string, double>();

        /// <summary>构造调度器。</summary>
        /// <param name="maxVoices">总声道上限；&lt;=0 不限。</param>
        public SoundVoiceScheduler(int maxVoices)
        {
            MaxVoices = maxVoices;
        }

        /// <summary>总声道上限；&lt;=0 不限。调低后已在播的声音不受影响，之后的准入按新上限挤占或拒绝。</summary>
        public int MaxVoices { get; set; }

        /// <summary>当前登记的声音数（含暂停中的）。</summary>
        public int ActiveCount => _voices.Count;

        /// <summary>
        /// 尝试为一个新声音分配声道。准入时登记该声音并记下本地址的开始时间；挤掉的声音已从账本移除。
        /// </summary>
        /// <param name="id">新声音的唯一 ID（&gt;0），之后经 <see cref="Release"/> 归还。</param>
        /// <param name="key">限流分组键（通常是资源地址）。</param>
        /// <param name="priority">优先级，越大越重要。</param>
        /// <param name="maxInstances">同键并发上限；&lt;=0 不限。</param>
        /// <param name="minInterval">同键两次开始的最短间隔（秒）；&lt;=0 不限。</param>
        /// <param name="now">当前真实时间（秒）。</param>
        public SoundAdmission TryAdmit(long id, string key, int priority, int maxInstances, double minInterval, double now)
        {
            if (minInterval > 0d && _lastStart.TryGetValue(key, out double last) && now - last < minInterval)
                return new SoundAdmission(false, 0);

            long evicted = 0;
            if (maxInstances > 0 && CountOf(key) >= maxInstances)
            {
                // 同一音效：新的一声比最早那声更贴合当前画面，挤旧保新，总数不变。
                evicted = RemoveFirst(key, int.MaxValue);
            }
            else if (MaxVoices > 0 && _voices.Count >= MaxVoices)
            {
                // 同级不互挤：否则高频同级音效会让彼此刚起声就被截断，听感是一片断音。
                evicted = RemoveFirst(null, priority);
                if (evicted == 0)
                    return new SoundAdmission(false, 0);
            }

            _voices.Add(new Voice { Id = id, Key = key, Priority = priority });
            _lastStart[key] = now;
            return new SoundAdmission(true, evicted);
        }

        /// <summary>声音结束（自然结束、停止、被挤掉后的回收）时归还声道；返回该 ID 是否仍在账本中。</summary>
        public bool Release(long id)
        {
            for (int i = 0; i < _voices.Count; i++)
            {
                if (_voices[i].Id == id)
                {
                    _voices.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        /// <summary>同键当前发声数。</summary>
        public int CountOf(string key)
        {
            int count = 0;
            for (int i = 0; i < _voices.Count; i++)
                if (_voices[i].Key == key) count++;
            return count;
        }

        /// <summary>清空账本与间隔记录（管理器关闭时）。</summary>
        public void Clear()
        {
            _voices.Clear();
            _lastStart.Clear();
        }

        /// <summary>
        /// 移除并返回最早的一个满足条件的声音：key 非空时限同键；否则限优先级严格低于 <paramref name="belowPriority"/>。
        /// 没有满足条件的返回 0。
        /// </summary>
        private long RemoveFirst(string key, int belowPriority)
        {
            int victim = -1;
            for (int i = 0; i < _voices.Count; i++)
            {
                Voice v = _voices[i];
                if (key != null)
                {
                    if (v.Key == key) { victim = i; break; }
                }
                else if (v.Priority < belowPriority && (victim < 0 || v.Priority < _voices[victim].Priority))
                {
                    // 先比优先级（挤最不重要的），同优先级保留下标最小即最早的那个。
                    victim = i;
                }
            }

            if (victim < 0)
                return 0;

            long id = _voices[victim].Id;
            _voices.RemoveAt(victim);
            return id;
        }
    }
}
