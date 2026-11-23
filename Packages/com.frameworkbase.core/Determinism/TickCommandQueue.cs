using System;
using System.Collections.Generic;

namespace Framework.Determinism
{
    /// <summary>
    /// 已排入逻辑帧的一条指令。
    /// </summary>
    /// <typeparam name="T">指令负载类型，由业务定义。</typeparam>
    public readonly struct TickCommand<T>
    {
        /// <summary>生效的逻辑帧。</summary>
        public readonly int Tick;

        /// <summary>发出方（玩家槽位 / AI 槽位），同帧内的第一排序键。</summary>
        public readonly int IssuerId;

        /// <summary>发出方内的到达序号，同帧同发出方内的第二排序键。</summary>
        public readonly int Sequence;

        /// <summary>指令负载。</summary>
        public readonly T Command;

        /// <summary>由队列在入队时构造。</summary>
        public TickCommand(int tick, int issuerId, int sequence, T command)
        {
            Tick = tick;
            IssuerId = issuerId;
            Sequence = sequence;
            Command = command;
        }
    }

    /// <summary>
    /// 按逻辑帧排队的指令表（L1 确定性原语，ADR-014）。帧同步的核心约束是"同一帧的同一批指令，
    /// 在每一端以同一顺序生效"：本队列以 (发出方, 发出方内到达序号) 排序，与各发出方之间的到达先后无关——
    /// 网络下不同端收到两名玩家指令的先后可能不同，但每名玩家自己的指令经有序信道到达，先后一致。
    /// <para>
    /// 已取走（<see cref="DrainTick"/>）过的帧不再接收指令：迟到指令返回 false，由上层决定丢弃或改排到后续帧，
    /// 绝不能悄悄插入已经模拟过的帧。非线程安全，只在逻辑驱动线程使用。
    /// </para>
    /// </summary>
    /// <typeparam name="T">指令负载类型。</typeparam>
    public sealed class TickCommandQueue<T>
    {
        private static readonly Comparison<TickCommand<T>> _order = (a, b) =>
        {
            int c = a.IssuerId.CompareTo(b.IssuerId);
            return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
        };

        private readonly Dictionary<int, List<TickCommand<T>>> _byTick = new Dictionary<int, List<TickCommand<T>>>();
        private readonly Dictionary<int, int> _nextSequenceByIssuer = new Dictionary<int, int>();
        private readonly List<int> _staleTicks = new List<int>();

        /// <summary>最近一次被取走的帧；初始为 -1，表示尚未模拟任何帧。</summary>
        public int LastDrainedTick { get; private set; } = -1;

        /// <summary>尚未被取走的指令数。</summary>
        public int PendingCount { get; private set; }

        /// <summary>
        /// 把指令排到指定帧。
        /// </summary>
        /// <param name="tick">生效帧，必须晚于 <see cref="LastDrainedTick"/>。</param>
        /// <param name="issuerId">发出方 ID。</param>
        /// <param name="command">指令负载。</param>
        /// <returns>false 表示该帧已被模拟（迟到指令），指令未入队。</returns>
        public bool Enqueue(int tick, int issuerId, T command)
        {
            if (tick <= LastDrainedTick)
            {
                return false;
            }

            _nextSequenceByIssuer.TryGetValue(issuerId, out int seq);
            _nextSequenceByIssuer[issuerId] = seq + 1;

            if (!_byTick.TryGetValue(tick, out List<TickCommand<T>> list))
            {
                list = new List<TickCommand<T>>();
                _byTick[tick] = list;
            }

            list.Add(new TickCommand<T>(tick, issuerId, seq, command));
            PendingCount++;
            return true;
        }

        /// <summary>
        /// 取出某帧的全部指令（已排好序）追加到 output，并把该帧及之前标记为已模拟。
        /// 帧号必须严格递增调用；跳帧调用时被跳过的中间帧永远不会再模拟，其上的指令一并丢弃。
        /// </summary>
        /// <param name="tick">要模拟的帧，必须大于 <see cref="LastDrainedTick"/>。</param>
        /// <param name="output">接收指令的列表，不会被清空。</param>
        /// <returns>本帧取出的指令数。</returns>
        /// <exception cref="ArgumentOutOfRangeException">帧号未递增。</exception>
        public int DrainTick(int tick, List<TickCommand<T>> output)
        {
            if (tick <= LastDrainedTick)
            {
                throw new ArgumentOutOfRangeException(nameof(tick), "DrainTick 帧号必须严格递增");
            }

            // 被跳过的中间帧不会再被模拟，其指令永远不会生效，及时移除以免 PendingCount 失真。
            // 按已有键扫描而非按帧号区间循环，跳很远时也不退化；这里只做删除，遍历序不影响结果。
            if (tick > LastDrainedTick + 1 && _byTick.Count > 0)
            {
                _staleTicks.Clear();
                foreach (KeyValuePair<int, List<TickCommand<T>>> pair in _byTick)
                {
                    if (pair.Key < tick)
                    {
                        _staleTicks.Add(pair.Key);
                        PendingCount -= pair.Value.Count;
                    }
                }

                for (int i = 0; i < _staleTicks.Count; i++)
                {
                    _byTick.Remove(_staleTicks[i]);
                }
            }

            LastDrainedTick = tick;
            if (!_byTick.TryGetValue(tick, out List<TickCommand<T>> list))
            {
                return 0;
            }

            _byTick.Remove(tick);
            // List.Sort 不稳定，但 (IssuerId, Sequence) 在队列内唯一，排序结果仍是全序、确定
            list.Sort(_order);
            output.AddRange(list);
            PendingCount -= list.Count;
            return list.Count;
        }
    }
}
