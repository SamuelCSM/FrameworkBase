using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 分帧预算调度器单测：用可控时钟确定性验证预算截断、进度保证、优先级与 FIFO、分步任务续跑、
    /// 单元上限、取消与 Clear、异常隔离。
    /// </summary>
    public class FrameBudgetSchedulerTests
    {
        /// <summary>手动推进的毫秒时钟；每个工作单元内部自行推进以模拟耗时。</summary>
        private double _now;

        private List<Exception> _errors;

        /// <summary>构造使用可控时钟、异常记录到列表的调度器。</summary>
        private FrameBudgetScheduler NewScheduler(double budgetMs)
        {
            _now = 0;
            _errors = new List<Exception>();
            return new FrameBudgetScheduler(() => _now)
            {
                BudgetMilliseconds = budgetMs,
                ErrorSink = _errors.Add,
            };
        }

        /// <summary>生成一个"耗时 cost 毫秒并记录名字"的工作单元。</summary>
        private Action Work(List<string> log, string name, double cost)
            => () => { log.Add(name); _now += cost; };

        [Test]
        public void 预算用完即停_剩余留到下一帧()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 4);
            var log = new List<string>();
            for (int i = 0; i < 5; i++) s.Schedule(Work(log, "w" + i, cost: 2));

            s.Tick();
            CollectionAssert.AreEqual(new[] { "w0", "w1" }, log, "两个 2ms 单元用满 4ms 预算");
            Assert.AreEqual(3, s.PendingCount);

            s.Tick();
            s.Tick();
            Assert.AreEqual(0, s.PendingCount);
            Assert.AreEqual(5, log.Count);
        }

        [Test]
        public void 进度保证_单元超预算或预算为零也至少执行一个()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 0);
            var log = new List<string>();
            s.Schedule(Work(log, "big", cost: 50));
            s.Schedule(Work(log, "next", cost: 1));

            s.Tick();
            CollectionAssert.AreEqual(new[] { "big" }, log);
            s.Tick();
            CollectionAssert.AreEqual(new[] { "big", "next" }, log);
        }

        [Test]
        public void 高优先级先执行_同优先级先进先出()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 100);
            var log = new List<string>();
            s.Schedule(Work(log, "low-a", 0), priority: 0);
            s.Schedule(Work(log, "high", 0), priority: 10);
            s.Schedule(Work(log, "low-b", 0), priority: 0);

            s.Tick();

            CollectionAssert.AreEqual(new[] { "high", "low-a", "low-b" }, log);
        }

        [Test]
        public void 分步任务_预算耗尽停在队首_下一帧从原处继续()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 3);
            var log = new List<string>();
            int step = 0;
            s.Schedule(() =>
            {
                log.Add("step" + step);
                _now += 1;
                return ++step < 5;
            });
            s.Schedule(Work(log, "after", 0));

            s.Tick();
            CollectionAssert.AreEqual(new[] { "step0", "step1", "step2" }, log);
            Assert.AreEqual(2, s.PendingCount, "未完成的分步任务计为一个单元");

            s.Tick();
            CollectionAssert.AreEqual(new[] { "step0", "step1", "step2", "step3", "step4", "after" }, log,
                "后排单元不得插到分步任务中间");
        }

        [Test]
        public void 单元上限_限制每帧执行数()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 1000);
            s.MaxUnitsPerTick = 2;
            var log = new List<string>();
            for (int i = 0; i < 5; i++) s.Schedule(Work(log, "w" + i, 0));

            s.Tick();

            Assert.AreEqual(2, log.Count);
            Assert.AreEqual(3, s.PendingCount);
        }

        [Test]
        public void RunAsync_执行后完成_异常转给等待方()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 100);
            bool ran = false;
            UniTask ok = s.RunAsync(() => ran = true);
            UniTask bad = s.RunAsync(() => throw new InvalidOperationException("boom"));

            s.Tick();

            Assert.IsTrue(ran);
            Assert.AreEqual(UniTaskStatus.Succeeded, ok.Status);
            Assert.AreEqual(UniTaskStatus.Faulted, bad.Status);
            // 显式观察异常：未观察的失败任务会在回收时被 UniTask 当作未处理异常上报，污染后续用例
            Assert.Throws<InvalidOperationException>(() => bad.GetAwaiter().GetResult());
            Assert.IsEmpty(_errors, "有等待方的异常交给等待方，不再重复上报");
        }

        [Test]
        public void RunAsync_取消后不执行_Clear使等待方取消()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 100);
            var cts = new CancellationTokenSource();
            bool canceledRan = false;
            UniTask canceled = s.RunAsync(() => canceledRan = true, cancellationToken: cts.Token);
            cts.Cancel();
            Assert.AreEqual(UniTaskStatus.Canceled, canceled.Status, "取消立即结束等待方");

            s.Tick();
            Assert.IsFalse(canceledRan);
            Assert.AreEqual(0, s.PendingCount);

            UniTask cleared = s.RunAsync(() => { });
            s.Clear();
            Assert.AreEqual(UniTaskStatus.Canceled, cleared.Status);
            Assert.AreEqual(0, s.PendingCount);
        }

        [Test]
        public void 单元异常被隔离_分步任务抛出即结束()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 100);
            var log = new List<string>();
            int calls = 0;
            s.Schedule(() => throw new InvalidOperationException("action"));
            s.Schedule(() => { calls++; throw new InvalidOperationException("step"); });
            s.Schedule(Work(log, "after", 0));

            s.Tick();
            s.Tick();

            Assert.AreEqual(1, calls, "抛出的分步任务不应每帧重试");
            CollectionAssert.AreEqual(new[] { "after" }, log);
            Assert.AreEqual(2, _errors.Count);
        }

        [Test]
        public void 回调内排入的新单元_按预算在同帧或后续帧执行()
        {
            FrameBudgetScheduler s = NewScheduler(budgetMs: 100);
            var log = new List<string>();
            s.Schedule(() => { log.Add("outer"); s.Schedule(Work(log, "inner", 0)); });

            s.Tick();

            CollectionAssert.AreEqual(new[] { "outer", "inner" }, log);
            Assert.AreEqual(0, s.PendingCount);
        }
    }
}
