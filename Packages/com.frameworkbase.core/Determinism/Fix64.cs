using System;
using System.Globalization;

namespace Framework.Determinism
{
    /// <summary>
    /// Q47.16 定点数（<c>long</c> 原始值，低 16 位为小数）。属 L1 确定性原语（ADR-014），
    /// 所有运算均为整数运算，在任何 CPU / 运行时 / IL2CPP 优化级别下逐位一致，供帧同步与服务端校验的逻辑层使用。
    /// <para>
    /// 量级约束：乘法以 <c>long × long</c> 后算术右移实现，要求两乘数真实值之积的绝对值小于 2^31
    /// （约 21 亿），否则静默溢出；除法要求被除数真实值绝对值小于 2^31。数值设计须在此范围内。
    /// </para>
    /// <para>
    /// 取整语义：乘法向负无穷取整（算术右移），除法向零取整（C# 整数除法），两者都是确定的，
    /// 但不对称——需要"四舍五入"语义的地方显式调用 <see cref="RoundToInt"/>。
    /// </para>
    /// </summary>
    [Serializable]
    public readonly struct Fix64 : IEquatable<Fix64>, IComparable<Fix64>
    {
        /// <summary>小数位数。</summary>
        public const int FractionalBits = 16;

        /// <summary>1.0 对应的原始值。</summary>
        public const long OneRaw = 1L << FractionalBits;

        /// <summary>原始值；序列化、哈希与网络传输一律使用它，而不是转成浮点。</summary>
        public readonly long Raw;

        /// <summary>0。</summary>
        public static readonly Fix64 Zero = new Fix64(0);

        /// <summary>1。</summary>
        public static readonly Fix64 One = new Fix64(OneRaw);

        /// <summary>0.5。</summary>
        public static readonly Fix64 Half = new Fix64(OneRaw >> 1);

        /// <summary>可表示的最大值，用作"无穷远"等哨兵。</summary>
        public static readonly Fix64 MaxValue = new Fix64(long.MaxValue);

        /// <summary>可表示的最小值。</summary>
        public static readonly Fix64 MinValue = new Fix64(long.MinValue);

        /// <summary>仅供内部按原始值构造；外部经 <see cref="FromRaw"/> 显式表达"这是原始值"。</summary>
        private Fix64(long raw)
        {
            Raw = raw;
        }

        /// <summary>按原始值构造，用于反序列化与快照恢复。</summary>
        public static Fix64 FromRaw(long raw) => new Fix64(raw);

        /// <summary>由整数构造。</summary>
        public static Fix64 FromInt(int value) => new Fix64((long)value << FractionalBits);

        /// <summary>
        /// 由分数构造，配表里的"万分比 / 千分比 / 厘米"一律经此进入逻辑层，避免任何浮点中转。
        /// 结果向零取整。
        /// </summary>
        /// <param name="numerator">分子，绝对值须小于 2^47。</param>
        /// <param name="denominator">分母，不得为 0。</param>
        /// <exception cref="DivideByZeroException">分母为 0。</exception>
        public static Fix64 FromRatio(long numerator, long denominator)
        {
            if (denominator == 0)
            {
                throw new DivideByZeroException("Fix64.FromRatio 分母为 0");
            }

            return new Fix64((numerator << FractionalBits) / denominator);
        }

        /// <summary>
        /// 转为 double，仅供表现层与调试显示。结果不得写回逻辑状态，否则会重新引入浮点不确定性（ADR-014）。
        /// </summary>
        public double ToDouble() => (double)Raw / OneRaw;

        /// <summary>转为 float，仅供表现层（如设置 Transform）使用，约束同 <see cref="ToDouble"/>。</summary>
        public float ToFloat() => (float)Raw / OneRaw;

        /// <summary>向负无穷取整。</summary>
        public int FloorToInt() => (int)(Raw >> FractionalBits);

        /// <summary>向正无穷取整。</summary>
        public int CeilToInt() => (int)((Raw + OneRaw - 1) >> FractionalBits);

        /// <summary>四舍五入（.5 向正无穷），用于伤害等需要"看起来公平"的结算取整。</summary>
        public int RoundToInt() => (int)((Raw + (OneRaw >> 1)) >> FractionalBits);

        /// <summary>符号：负数 -1、零 0、正数 1。</summary>
        public int Sign => Raw > 0 ? 1 : (Raw < 0 ? -1 : 0);

        /// <summary>绝对值；<see cref="MinValue"/> 的绝对值不可表示，按溢出语义返回自身。</summary>
        public static Fix64 Abs(Fix64 value) => value.Raw < 0 ? new Fix64(-value.Raw) : value;

        /// <summary>较小值。</summary>
        public static Fix64 Min(Fix64 a, Fix64 b) => a.Raw <= b.Raw ? a : b;

        /// <summary>较大值。</summary>
        public static Fix64 Max(Fix64 a, Fix64 b) => a.Raw >= b.Raw ? a : b;

        /// <summary>夹到 [min, max]；调用方须保证 min ≤ max。</summary>
        public static Fix64 Clamp(Fix64 value, Fix64 min, Fix64 max)
        {
            if (value.Raw < min.Raw)
            {
                return min;
            }

            return value.Raw > max.Raw ? max : value;
        }

        /// <summary>
        /// 平方根，纯整数逐位开方，结果向下取整到最近的可表示值。
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">输入为负。</exception>
        public static Fix64 Sqrt(Fix64 value)
        {
            if (value.Raw < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Fix64.Sqrt 输入为负");
            }

            if (value.Raw == 0)
            {
                return Zero;
            }

            // sqrt(raw / 2^16) * 2^16 = sqrt(raw * 2^16)；raw < 2^47 时 raw << 16 仍在 ulong 内，
            // 保持全精度。更大的输入退化为 sqrt(raw) << 8，损失低 8 位精度但不溢出。
            if (value.Raw < (1L << 47))
            {
                return new Fix64((long)ISqrt((ulong)value.Raw << FractionalBits));
            }

            return new Fix64((long)ISqrt((ulong)value.Raw) << (FractionalBits / 2));
        }

        /// <summary>64 位无符号整数开方（逐位法），返回 floor(sqrt(n))。</summary>
        private static ulong ISqrt(ulong n)
        {
            ulong result = 0;
            // 从不超过 n 的最高的 4 的幂开始逐位试探
            ulong bit = 1UL << 62;
            while (bit > n)
            {
                bit >>= 2;
            }

            while (bit != 0)
            {
                if (n >= result + bit)
                {
                    n -= result + bit;
                    result = (result >> 1) + bit;
                }
                else
                {
                    result >>= 1;
                }

                bit >>= 2;
            }

            return result;
        }

        /// <summary>加法（溢出按 long 回绕）。</summary>
        public static Fix64 operator +(Fix64 a, Fix64 b) => new Fix64(a.Raw + b.Raw);

        /// <summary>减法（溢出按 long 回绕）。</summary>
        public static Fix64 operator -(Fix64 a, Fix64 b) => new Fix64(a.Raw - b.Raw);

        /// <summary>取负。</summary>
        public static Fix64 operator -(Fix64 a) => new Fix64(-a.Raw);

        /// <summary>乘法，向负无穷取整；量级约束见类型注释。</summary>
        public static Fix64 operator *(Fix64 a, Fix64 b) => new Fix64((a.Raw * b.Raw) >> FractionalBits);

        /// <summary>与整数相乘，不损失精度，常用于"单价 × 数量"。</summary>
        public static Fix64 operator *(Fix64 a, int b) => new Fix64(a.Raw * b);

        /// <summary>除法，向零取整；量级约束见类型注释。</summary>
        /// <exception cref="DivideByZeroException">除数为 0。</exception>
        public static Fix64 operator /(Fix64 a, Fix64 b)
        {
            if (b.Raw == 0)
            {
                throw new DivideByZeroException("Fix64 除数为 0");
            }

            return new Fix64((a.Raw << FractionalBits) / b.Raw);
        }

        /// <summary>除以整数，向零取整。</summary>
        /// <exception cref="DivideByZeroException">除数为 0。</exception>
        public static Fix64 operator /(Fix64 a, int b)
        {
            if (b == 0)
            {
                throw new DivideByZeroException("Fix64 除数为 0");
            }

            return new Fix64(a.Raw / b);
        }

        /// <summary>相等比较（按原始值）。</summary>
        public static bool operator ==(Fix64 a, Fix64 b) => a.Raw == b.Raw;

        /// <summary>不等比较（按原始值）。</summary>
        public static bool operator !=(Fix64 a, Fix64 b) => a.Raw != b.Raw;

        /// <summary>小于。</summary>
        public static bool operator <(Fix64 a, Fix64 b) => a.Raw < b.Raw;

        /// <summary>大于。</summary>
        public static bool operator >(Fix64 a, Fix64 b) => a.Raw > b.Raw;

        /// <summary>小于等于。</summary>
        public static bool operator <=(Fix64 a, Fix64 b) => a.Raw <= b.Raw;

        /// <summary>大于等于。</summary>
        public static bool operator >=(Fix64 a, Fix64 b) => a.Raw >= b.Raw;

        /// <summary>整数隐式提升为定点数，让 <c>hp - 10</c> 这类写法无需显式构造。</summary>
        public static implicit operator Fix64(int value) => FromInt(value);

        /// <inheritdoc/>
        public bool Equals(Fix64 other) => Raw == other.Raw;

        /// <inheritdoc/>
        public override bool Equals(object obj) => obj is Fix64 other && Raw == other.Raw;

        /// <inheritdoc/>
        public override int GetHashCode() => Raw.GetHashCode();

        /// <inheritdoc/>
        public int CompareTo(Fix64 other) => Raw.CompareTo(other.Raw);

        /// <summary>调试显示，固定使用不变区域性，避免不同语言环境下小数点不同。</summary>
        public override string ToString() => ToDouble().ToString("0.#####", CultureInfo.InvariantCulture);
    }
}
