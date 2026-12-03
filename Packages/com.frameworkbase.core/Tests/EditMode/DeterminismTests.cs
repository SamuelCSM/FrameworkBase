using System;
using System.Collections.Generic;
using Framework.Determinism;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 确定性原语单测（ADR-014）。黄金值由独立实现交叉复算：PCG32 对照官方 pcg32-demo 的 (42, 54) 序列，
    /// FNV-1a 对照公开测试向量；任何平台上这些常量变化都意味着逐位一致性被破坏。
    /// </summary>
    public class DeterminismTests
    {
        // ── Fix64 ──────────────────────────────────────────────

        [Test]
        public void Fix64_四则与取整()
        {
            Fix64 a = Fix64.FromRatio(3, 2); // 1.5
            Fix64 b = Fix64.FromInt(2);

            Assert.AreEqual(Fix64.FromRatio(7, 2), a + b);
            Assert.AreEqual(Fix64.FromRatio(-1, 2), a - b);
            Assert.AreEqual(Fix64.FromInt(3), a * b);
            Assert.AreEqual(Fix64.FromRatio(3, 4), a / b);
            Assert.AreEqual(Fix64.FromRatio(9, 2), a * 3);
            Assert.AreEqual(Fix64.FromRatio(3, 4), a / 2);

            Assert.AreEqual(1, a.FloorToInt());
            Assert.AreEqual(2, a.CeilToInt());
            Assert.AreEqual(2, a.RoundToInt());
            Assert.AreEqual(-2, (-a).FloorToInt());
            Assert.AreEqual(-1, (-a).CeilToInt());
            Assert.AreEqual(-1, (-a).RoundToInt(), ".5 向正无穷");
        }

        [Test]
        public void Fix64_万分比构造不经浮点()
        {
            // 配表 damage_factor 15000 = 1.5 倍
            Fix64 factor = Fix64.FromRatio(15000, 10000);
            Assert.AreEqual(Fix64.FromInt(150), Fix64.FromInt(100) * factor);
            Assert.AreEqual(Fix64.OneRaw * 3 / 2, factor.Raw);
        }

        [Test]
        public void Fix64_开方黄金值()
        {
            Assert.AreEqual(92681L, Fix64.Sqrt(Fix64.FromInt(2)).Raw, "floor(sqrt(2) * 2^16)");
            Assert.AreEqual(Fix64.FromInt(100), Fix64.Sqrt(Fix64.FromInt(10000)));
            Assert.AreEqual(Fix64.Half, Fix64.Sqrt(Fix64.FromRatio(1, 4)));
            Assert.AreEqual(Fix64.Zero, Fix64.Sqrt(Fix64.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => Fix64.Sqrt(Fix64.FromInt(-1)));
        }

        [Test]
        public void Fix64_大数开方走降精度路径且不溢出()
        {
            // 2^40 的真实值超出全精度分支（raw ≥ 2^47），结果应为 2^20
            Fix64 big = Fix64.FromRaw(1L << 56);
            Assert.AreEqual(Fix64.FromInt(1 << 20), Fix64.Sqrt(big));
        }

        [Test]
        public void Fix64_除零抛异常()
        {
            Assert.Throws<DivideByZeroException>(() => { Fix64 _ = Fix64.One / Fix64.Zero; });
            Assert.Throws<DivideByZeroException>(() => { Fix64 _ = Fix64.One / 0; });
            Assert.Throws<DivideByZeroException>(() => Fix64.FromRatio(1, 0));
        }

        [Test]
        public void Fix64_比较与夹取()
        {
            Assert.IsTrue(Fix64.One > Fix64.Half);
            Assert.IsTrue(Fix64.Half <= Fix64.Half);
            Assert.AreEqual(Fix64.One, Fix64.Clamp(Fix64.FromInt(5), Fix64.Zero, Fix64.One));
            Assert.AreEqual(Fix64.Zero, Fix64.Clamp(Fix64.FromInt(-5), Fix64.Zero, Fix64.One));
            Assert.AreEqual(Fix64.One, Fix64.Abs(-Fix64.One));
            Assert.AreEqual(-1, (-Fix64.One).Sign);
            Assert.AreEqual(0, Fix64.Zero.Sign);
        }

        // ── FixVector2 ─────────────────────────────────────────

        [Test]
        public void FixVector2_长度与归一化()
        {
            FixVector2 v = FixVector2.FromInt(3, 4);
            Assert.AreEqual(Fix64.FromInt(25), v.SqrMagnitude);
            Assert.AreEqual(Fix64.FromInt(5), v.Magnitude);
            Assert.AreEqual(new FixVector2(Fix64.FromRatio(3, 5), Fix64.FromRatio(4, 5)), v.Normalized);
            Assert.AreEqual(FixVector2.Zero, FixVector2.Zero.Normalized, "零向量没有方向，不抛异常");
        }

        [Test]
        public void FixVector2_MoveTowards_不足一步直接到达()
        {
            FixVector2 from = FixVector2.Zero;
            FixVector2 to = FixVector2.FromInt(3, 4);

            FixVector2 step = FixVector2.MoveTowards(from, to, Fix64.FromInt(1));
            Assert.AreEqual(new FixVector2(Fix64.FromRatio(3, 5), Fix64.FromRatio(4, 5)), step);

            Assert.AreEqual(to, FixVector2.MoveTowards(from, to, Fix64.FromInt(5)));
            Assert.AreEqual(to, FixVector2.MoveTowards(from, to, Fix64.FromInt(99)));
            Assert.AreEqual(from, FixVector2.MoveTowards(from, to, Fix64.Zero));
        }

        // ── DeterministicRandom ────────────────────────────────

        [Test]
        public void Random_与官方PCG32序列逐位一致()
        {
            var rng = new DeterministicRandom(42, 54);
            uint[] expected = { 0xa15c02b7, 0x7b47f409, 0xba1d3330, 0x83d2f293, 0xbfa4784b, 0xcbed606e };
            foreach (uint e in expected)
            {
                Assert.AreEqual(e, rng.NextUInt());
            }
        }

        [Test]
        public void Random_有界整数黄金序列()
        {
            var rng = new DeterministicRandom(42, 54);
            int[] expected = { 3, 7, 4, 5, 5, 6, 5, 5 };
            foreach (int e in expected)
            {
                Assert.AreEqual(e, rng.NextInt(10));
            }
        }

        [Test]
        public void Random_状态导出恢复后序列一致()
        {
            var a = new DeterministicRandom(12345);
            Assert.AreEqual(304133009u, a.NextUInt());

            var b = DeterministicRandom.FromState(a.State, a.Increment);
            for (int i = 0; i < 100; i++)
            {
                Assert.AreEqual(a.NextUInt(), b.NextUInt());
            }

            Assert.Throws<ArgumentException>(() => DeterministicRandom.FromState(1, 2));
        }

        [Test]
        public void Random_区间与概率边界()
        {
            var rng = new DeterministicRandom(7);
            for (int i = 0; i < 1000; i++)
            {
                int v = rng.Range(-3, 4);
                Assert.That(v, Is.InRange(-3, 3));
                Fix64 f = rng.NextFix01();
                Assert.That(f >= Fix64.Zero && f < Fix64.One);
            }

            ulong before = rng.State;
            Assert.IsFalse(rng.Chance(0, 10000));
            Assert.IsTrue(rng.Chance(10000, 10000));
            Assert.AreEqual(before, rng.State, "必然事件不消耗随机数");

            Assert.Throws<ArgumentOutOfRangeException>(() => rng.NextInt(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => rng.Range(5, 5));
        }

        // ── StateHasher ────────────────────────────────────────

        [Test]
        public void Hasher_公开测试向量()
        {
            Assert.AreEqual(0xcbf29ce484222325UL, new StateHasher().Value, "空输入为 offset basis");
            Assert.AreEqual(0xaf63dc4c8601ec8cUL, new StateHasher().Add((byte)'a').Value);
        }

        [Test]
        public void Hasher_组合喂入黄金值_且字符串边界可区分()
        {
            ulong h = new StateHasher().Add(1).Add(-1L).Add(true).Add("ab").Value;
            Assert.AreEqual(14263493282420279078UL, h);

            ulong ab_c = new StateHasher().Add("ab").Add("c").Value;
            ulong a_bc = new StateHasher().Add("a").Add("bc").Value;
            Assert.AreNotEqual(ab_c, a_bc);
            Assert.AreNotEqual(new StateHasher().Add((string)null).Value, new StateHasher().Add("").Value);
        }

        [Test]
        public void Hasher_Reset后可复用()
        {
            var h = new StateHasher();
            ulong first = h.Add(Fix64.One).Value;
            h.Reset();
            Assert.AreEqual(first, h.Add(Fix64.One).Value);
        }

        // ── TickCommandQueue ───────────────────────────────────

        [Test]
        public void 指令队列_同帧按发出方再按到达序排序_与跨发出方到达先后无关()
        {
            var q1 = new TickCommandQueue<string>();
            q1.Enqueue(5, 2, "p2-a");
            q1.Enqueue(5, 1, "p1-a");
            q1.Enqueue(5, 2, "p2-b");
            q1.Enqueue(5, 1, "p1-b");

            var q2 = new TickCommandQueue<string>();
            q2.Enqueue(5, 1, "p1-a");
            q2.Enqueue(5, 1, "p1-b");
            q2.Enqueue(5, 2, "p2-a");
            q2.Enqueue(5, 2, "p2-b");

            CollectionAssert.AreEqual(Drain(q1, 5), Drain(q2, 5));
            CollectionAssert.AreEqual(new[] { "p1-a", "p1-b", "p2-a", "p2-b" }, Drain(Fill(), 5));
        }

        [Test]
        public void 指令队列_迟到指令拒收_帧号必须递增()
        {
            var q = new TickCommandQueue<string>();
            Assert.IsTrue(q.Enqueue(3, 1, "x"));
            var output = new List<TickCommand<string>>();
            Assert.AreEqual(1, q.DrainTick(3, output));
            Assert.AreEqual(3, q.LastDrainedTick);

            Assert.IsFalse(q.Enqueue(3, 1, "late"), "已模拟的帧不再接收");
            Assert.IsFalse(q.Enqueue(2, 1, "later"));
            Assert.Throws<ArgumentOutOfRangeException>(() => q.DrainTick(3, output));
            Assert.AreEqual(0, q.PendingCount);
        }

        [Test]
        public void 指令队列_跳帧时丢弃被跳过帧的指令()
        {
            var q = new TickCommandQueue<string>();
            q.Enqueue(1, 1, "a");
            q.Enqueue(2, 1, "b");
            q.Enqueue(4, 1, "c");
            Assert.AreEqual(3, q.PendingCount);

            var output = new List<TickCommand<string>>();
            Assert.AreEqual(1, q.DrainTick(4, output));
            Assert.AreEqual("c", output[0].Command);
            Assert.AreEqual(0, q.PendingCount);
        }

        /// <summary>构造一个按"玩家 2 先到"顺序入队的队列，用于验证排序与到达先后无关。</summary>
        private static TickCommandQueue<string> Fill()
        {
            var q = new TickCommandQueue<string>();
            q.Enqueue(5, 2, "p2-a");
            q.Enqueue(5, 1, "p1-a");
            q.Enqueue(5, 2, "p2-b");
            q.Enqueue(5, 1, "p1-b");
            return q;
        }

        /// <summary>取出某帧全部指令的负载序列。</summary>
        private static List<string> Drain(TickCommandQueue<string> q, int tick)
        {
            var output = new List<TickCommand<string>>();
            q.DrainTick(tick, output);
            return output.ConvertAll(c => c.Command);
        }

        // ── FixedStepAccumulator ───────────────────────────────

        [Test]
        public void 累加器_按步长折算帧数并保留余量()
        {
            var acc = new FixedStepAccumulator(50, maxStepsPerAdvance: 5);
            Assert.AreEqual(0, acc.Advance(0.03));
            Assert.AreEqual(1, acc.Advance(0.03), "0.06 秒 = 1 帧余 0.01");
            Assert.That(acc.Alpha, Is.EqualTo(0.2f).Within(1e-4f));
            Assert.AreEqual(2, acc.Advance(0.1), "余 0.01 + 0.1 = 2 帧余 0.01");
            Assert.AreEqual(0, acc.Advance(-1), "时钟回拨按 0 处理");
        }

        [Test]
        public void 累加器_卡顿时截断并记录丢帧_不连环追帧()
        {
            var acc = new FixedStepAccumulator(50, maxStepsPerAdvance: 3);
            Assert.AreEqual(3, acc.Advance(1.0)); // 20 帧积压
            Assert.AreEqual(17, acc.DroppedSteps);
            Assert.AreEqual(0, acc.Advance(0.0), "积压已清空，下一帧不会继续满额推进");
            acc.Reset();
            Assert.AreEqual(0, acc.DroppedSteps);
            Assert.Throws<ArgumentOutOfRangeException>(() => new FixedStepAccumulator(0));
        }
    }
}
