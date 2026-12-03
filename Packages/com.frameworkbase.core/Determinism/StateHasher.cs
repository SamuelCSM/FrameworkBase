namespace Framework.Determinism
{
    /// <summary>
    /// FNV-1a 64 位增量状态摘要（L1 确定性原语，ADR-014）。逻辑层每隔若干帧把关键状态按固定顺序喂进来，
    /// 各端对比摘要即可在第一时间发现不同步，而不是等到画面明显分叉。
    /// <para>
    /// 摘要只对"喂入顺序与取值"负责：调用方必须按稳定顺序（如实体 ID 升序）遍历状态，
    /// 不能按 <c>Dictionary</c> 的遍历序喂入。整数一律按小端字节展开，与平台字节序无关。
    /// </para>
    /// </summary>
    public sealed class StateHasher
    {
        private const ulong OffsetBasis = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;

        private ulong _hash = OffsetBasis;

        /// <summary>当前摘要值。</summary>
        public ulong Value => _hash;

        /// <summary>重置为初始值，以便复用同一实例计算下一帧的摘要。</summary>
        public void Reset()
        {
            _hash = OffsetBasis;
        }

        /// <summary>喂入单字节。</summary>
        public StateHasher Add(byte value)
        {
            unchecked
            {
                _hash = (_hash ^ value) * Prime;
            }

            return this;
        }

        /// <summary>喂入 64 位无符号整数（小端 8 字节）。</summary>
        public StateHasher Add(ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                Add((byte)(value >> (i * 8)));
            }

            return this;
        }

        /// <summary>喂入 64 位整数。</summary>
        public StateHasher Add(long value) => Add(unchecked((ulong)value));

        /// <summary>喂入 32 位整数（小端 4 字节）。</summary>
        public StateHasher Add(int value)
        {
            uint u = unchecked((uint)value);
            for (int i = 0; i < 4; i++)
            {
                Add((byte)(u >> (i * 8)));
            }

            return this;
        }

        /// <summary>喂入布尔值（1 字节）。</summary>
        public StateHasher Add(bool value) => Add(value ? (byte)1 : (byte)0);

        /// <summary>喂入定点数（按原始值）。</summary>
        public StateHasher Add(Fix64 value) => Add(value.Raw);

        /// <summary>喂入定点向量（先 X 后 Y）。</summary>
        public StateHasher Add(FixVector2 value) => Add(value.X).Add(value.Y);

        /// <summary>
        /// 喂入字符串：先写长度再逐个写 UTF-16 码元，避免 "ab"+"c" 与 "a"+"bc" 得到同一摘要。
        /// null 与空串区分开。
        /// </summary>
        public StateHasher Add(string value)
        {
            if (value == null)
            {
                return Add(-1);
            }

            Add(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                Add((byte)c);
                Add((byte)(c >> 8));
            }

            return this;
        }
    }
}
