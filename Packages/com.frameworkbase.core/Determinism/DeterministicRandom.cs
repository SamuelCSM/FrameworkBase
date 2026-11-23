using System;

namespace Framework.Determinism
{
    /// <summary>
    /// 确定性伪随机数发生器（PCG32 XSH-RR，L1 确定性原语，ADR-014）。
    /// 算法写死在本仓库：<see cref="System.Random"/> 的实现不属于 .NET 契约，跨运行时可能给出不同序列，
    /// 不能用于需要多端复现的逻辑。状态可经 <see cref="State"/> / <see cref="Increment"/> 导出，
    /// 用 <see cref="FromState"/> 恢复，以支持快照与断线追帧。
    /// <para>非线程安全；每个模拟世界持有自己的实例，逻辑层所有随机都从这一个实例取，保证取用顺序一致。</para>
    /// </summary>
    public sealed class DeterministicRandom
    {
        private const ulong Multiplier = 6364136223846793005UL;

        private ulong _state;
        private ulong _increment;

        /// <summary>当前内部状态，参与快照与状态哈希。</summary>
        public ulong State => _state;

        /// <summary>序列增量（恒为奇数），决定使用哪条独立序列。</summary>
        public ulong Increment => _increment;

        /// <summary>按 PCG 参考实现的种子化流程构造。</summary>
        /// <param name="seed">种子；同种子同序列号必得同一序列。</param>
        /// <param name="sequence">序列号，用于从同一种子派生互不相关的流（如"战斗主流 / 表现流"）。</param>
        public DeterministicRandom(ulong seed, ulong sequence = 0)
        {
            _state = 0;
            _increment = (sequence << 1) | 1UL;
            NextUInt();
            _state += seed;
            NextUInt();
        }

        /// <summary>仅供 <see cref="FromState"/> 直接装配状态。</summary>
        private DeterministicRandom()
        {
        }

        /// <summary>由导出的状态恢复，恢复后的后续序列与导出时刻完全一致。</summary>
        /// <param name="state">导出的 <see cref="State"/>。</param>
        /// <param name="increment">导出的 <see cref="Increment"/>，必须为奇数。</param>
        /// <exception cref="ArgumentException">increment 为偶数（不是合法导出值）。</exception>
        public static DeterministicRandom FromState(ulong state, ulong increment)
        {
            if ((increment & 1UL) == 0)
            {
                throw new ArgumentException("PCG 增量必须为奇数", nameof(increment));
            }

            return new DeterministicRandom { _state = state, _increment = increment };
        }

        /// <summary>下一个 32 位无符号随机数。</summary>
        public uint NextUInt()
        {
            ulong old = _state;
            unchecked
            {
                _state = old * Multiplier + _increment;
            }

            uint xorShifted = (uint)(((old >> 18) ^ old) >> 27);
            int rot = (int)(old >> 59);
            return (xorShifted >> rot) | (xorShifted << ((-rot) & 31));
        }

        /// <summary>
        /// [0, maxExclusive) 内的均匀整数。用拒绝采样消除取模偏差；拒绝次数只取决于序列本身，
        /// 因此仍然确定。
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">maxExclusive 不为正。</exception>
        public int NextInt(int maxExclusive)
        {
            if (maxExclusive <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxExclusive), "上界必须为正");
            }

            uint bound = (uint)maxExclusive;
            // 2^32 mod bound：低于该阈值的结果会让取模分布偏向小数，丢弃重抽
            uint threshold = unchecked((uint)(-(int)bound)) % bound;
            while (true)
            {
                uint r = NextUInt();
                if (r >= threshold)
                {
                    return (int)(r % bound);
                }
            }
        }

        /// <summary>[minInclusive, maxExclusive) 内的均匀整数。</summary>
        /// <exception cref="ArgumentOutOfRangeException">区间为空。</exception>
        public int Range(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive)
            {
                throw new ArgumentOutOfRangeException(nameof(maxExclusive), "区间为空");
            }

            return minInclusive + NextInt(maxExclusive - minInclusive);
        }

        /// <summary>[0, 1) 内的定点随机数（取高 16 位作为小数位）。</summary>
        public Fix64 NextFix01() => Fix64.FromRaw(NextUInt() >> (32 - Fix64.FractionalBits));

        /// <summary>
        /// 以 numerator / denominator 的概率返回 true，配表里的"暴击率 2500 万分比"直接传 (2500, 10000)。
        /// 概率 ≤ 0 恒为 false，≥ 1 恒为 true；两种情况下都不消耗随机数，调用方不要依赖消耗次数。
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">denominator 不为正。</exception>
        public bool Chance(int numerator, int denominator)
        {
            if (denominator <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(denominator), "分母必须为正");
            }

            if (numerator <= 0)
            {
                return false;
            }

            if (numerator >= denominator)
            {
                return true;
            }

            return NextInt(denominator) < numerator;
        }
    }
}
