using System;

namespace Framework.Determinism
{
    /// <summary>
    /// 二维定点向量（L1 确定性原语，ADR-014）。逻辑层的位置、速度、方向一律用它表达；
    /// 量级约束沿用 <see cref="Fix64"/>：单个分量平方须小于 2^31，地图坐标保持在几万以内即安全。
    /// </summary>
    [Serializable]
    public readonly struct FixVector2 : IEquatable<FixVector2>
    {
        /// <summary>X 分量。</summary>
        public readonly Fix64 X;

        /// <summary>Y 分量（逻辑平面的纵轴，表现层通常映射到世界 Z）。</summary>
        public readonly Fix64 Y;

        /// <summary>零向量。</summary>
        public static readonly FixVector2 Zero = new FixVector2(Fix64.Zero, Fix64.Zero);

        /// <summary>由两个定点分量构造。</summary>
        public FixVector2(Fix64 x, Fix64 y)
        {
            X = x;
            Y = y;
        }

        /// <summary>由整数坐标构造，常用于格子坐标与测试数据。</summary>
        public static FixVector2 FromInt(int x, int y) => new FixVector2(Fix64.FromInt(x), Fix64.FromInt(y));

        /// <summary>长度平方；比较距离时优先用它，省掉一次开方。</summary>
        public Fix64 SqrMagnitude => X * X + Y * Y;

        /// <summary>长度（整数开方）。</summary>
        public Fix64 Magnitude => Fix64.Sqrt(SqrMagnitude);

        /// <summary>单位向量；零向量返回零向量而不是抛异常，调用方据此判断"没有方向"。</summary>
        public FixVector2 Normalized
        {
            get
            {
                Fix64 mag = Magnitude;
                return mag.Raw == 0 ? Zero : new FixVector2(X / mag, Y / mag);
            }
        }

        /// <summary>点积。</summary>
        public static Fix64 Dot(FixVector2 a, FixVector2 b) => a.X * b.X + a.Y * b.Y;

        /// <summary>两点距离平方。</summary>
        public static Fix64 DistanceSquared(FixVector2 a, FixVector2 b) => (a - b).SqrMagnitude;

        /// <summary>两点距离。</summary>
        public static Fix64 Distance(FixVector2 a, FixVector2 b) => (a - b).Magnitude;

        /// <summary>
        /// 从 current 朝 target 移动至多 maxDistanceDelta；剩余距离不足一步时直接落在 target 上，
        /// 保证"到达"判定可以用相等比较而不受取整误差影响。
        /// </summary>
        /// <param name="current">当前位置。</param>
        /// <param name="target">目标位置。</param>
        /// <param name="maxDistanceDelta">本步最大移动距离，非正时原地不动。</param>
        public static FixVector2 MoveTowards(FixVector2 current, FixVector2 target, Fix64 maxDistanceDelta)
        {
            if (maxDistanceDelta.Raw <= 0)
            {
                return current;
            }

            FixVector2 delta = target - current;
            Fix64 dist = delta.Magnitude;
            if (dist <= maxDistanceDelta || dist.Raw == 0)
            {
                return target;
            }

            // 先除后乘：delta / dist 是单位量级，再乘步长，避免 delta × step 在远距离时溢出
            return current + new FixVector2(delta.X / dist * maxDistanceDelta, delta.Y / dist * maxDistanceDelta);
        }

        /// <summary>向量加法。</summary>
        public static FixVector2 operator +(FixVector2 a, FixVector2 b) => new FixVector2(a.X + b.X, a.Y + b.Y);

        /// <summary>向量减法。</summary>
        public static FixVector2 operator -(FixVector2 a, FixVector2 b) => new FixVector2(a.X - b.X, a.Y - b.Y);

        /// <summary>取负。</summary>
        public static FixVector2 operator -(FixVector2 a) => new FixVector2(-a.X, -a.Y);

        /// <summary>数乘。</summary>
        public static FixVector2 operator *(FixVector2 a, Fix64 s) => new FixVector2(a.X * s, a.Y * s);

        /// <summary>数除。</summary>
        /// <exception cref="DivideByZeroException">除数为 0。</exception>
        public static FixVector2 operator /(FixVector2 a, Fix64 s) => new FixVector2(a.X / s, a.Y / s);

        /// <summary>相等比较（逐分量原始值）。</summary>
        public static bool operator ==(FixVector2 a, FixVector2 b) => a.X == b.X && a.Y == b.Y;

        /// <summary>不等比较。</summary>
        public static bool operator !=(FixVector2 a, FixVector2 b) => !(a == b);

        /// <inheritdoc/>
        public bool Equals(FixVector2 other) => this == other;

        /// <inheritdoc/>
        public override bool Equals(object obj) => obj is FixVector2 other && this == other;

        /// <inheritdoc/>
        public override int GetHashCode() => unchecked((X.GetHashCode() * 397) ^ Y.GetHashCode());

        /// <summary>调试显示。</summary>
        public override string ToString() => "(" + X + ", " + Y + ")";
    }
}
