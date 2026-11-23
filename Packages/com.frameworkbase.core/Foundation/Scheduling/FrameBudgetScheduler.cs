using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Framework
{
    /// <summary>
    /// 分帧预算调度器（Foundation 层编排原语）：把大量主线程工作摊到多帧执行，每帧只占用固定毫秒预算，
    /// 用来消除"一次性实例化上百个列表项 / 批量解析配置 / 批量创建图标"造成的单帧卡顿。
    /// <para>
    /// 工作单元分两种：一次性动作（<see cref="Schedule(Action,int)"/>）与可分步任务
    /// （<see cref="Schedule(Func{bool},int)"/>，返回 true 表示还有剩余步骤）。优先级高者先执行，
    /// 同优先级先进先出；分步任务在预算用完时停在队首，下一帧从原处继续，不会被插队打乱顺序。
    /// </para>
    /// <para>
    /// 进度保证：即使预算为 0 或单个工作单元就超出预算，每次 <see cref="Tick"/> 也至少执行一个单元，
    /// 队列不会饿死。核心类不依赖 UnityEngine，时钟可注入，EditMode 可确定性测试；
    /// 运行时用 <see cref="Shared"/>，它挂在 UniTask 的 PlayerLoop 上每帧自动推进。
    /// </para>
    /// 只在主线程使用，不做线程同步。
    /// </summary>
    public sealed class FrameBudgetScheduler
    {
        /// <summary>一个排队的工作单元。</summary>
        private sealed class Job
        {
            public Action Action;
            public Func<bool> Step;
            public UniTaskCompletionSource Completion;
            public CancellationToken CancellationToken;
            public CancellationTokenRegistration Registration;
            public bool Canceled;
        }

        /// <summary>PlayerLoop 驱动器：每帧推进一次所属调度器，永不自行退出。</summary>
        private sealed class LoopDriver : IPlayerLoopItem
        {
            private readonly FrameBudgetScheduler _owner;

            /// <summary>绑定要驱动的调度器。</summary>
            public LoopDriver(FrameBudgetScheduler owner) => _owner = owner;

            /// <summary>PlayerLoop 每帧回调：推进一次并保持注册。</summary>
            public bool MoveNext()
            {
                _owner.Tick();
                return true;
            }
        }

        private static FrameBudgetScheduler _shared;

        /// <summary>
        /// 运行时共享实例：首次访问时注册到 UniTask PlayerLoop 的 Update 时机，此后每帧自动 <see cref="Tick"/>。
        /// 测试请自建实例并手动 Tick，不要触碰本属性。
        /// </summary>
        public static FrameBudgetScheduler Shared
        {
            get
            {
                if (_shared == null)
                {
                    _shared = new FrameBudgetScheduler();
                    PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, new LoopDriver(_shared));
                }
                return _shared;
            }
        }

        // 优先级 → 同优先级 FIFO 队列；按优先级降序排列，取队首时从第一个非空桶取
        private readonly SortedList<int, Queue<Job>> _buckets =
            new SortedList<int, Queue<Job>>(Comparer<int>.Create((a, b) => b.CompareTo(a)));

        private readonly Func<double> _nowMilliseconds;
        private int _pendingCount;
        private bool _ticking;

        /// <summary>以可选的毫秒时钟构造；为空时使用高精度 <see cref="Stopwatch"/>。</summary>
        /// <param name="nowMilliseconds">返回单调递增毫秒数的时钟，测试注入用。</param>
        public FrameBudgetScheduler(Func<double> nowMilliseconds = null)
        {
            _nowMilliseconds = nowMilliseconds ?? StopwatchMilliseconds;
        }

        /// <summary>每次 <see cref="Tick"/> 允许消耗的毫秒预算；默认 4ms（60 帧下约占四分之一帧）。负值按 0 处理。</summary>
        public double BudgetMilliseconds { get; set; } = 4d;

        /// <summary>
        /// 单次 <see cref="Tick"/> 最多执行的工作单元数；0 表示不限，只受时间预算约束。
        /// 用于需要严格控制每帧产出（如每帧最多建 N 个对象）的场景。
        /// </summary>
        public int MaxUnitsPerTick { get; set; }

        /// <summary>尚未完成的工作单元数（分步任务在全部步骤完成前计为 1）。</summary>
        public int PendingCount => _pendingCount;

        /// <summary>工作单元异常出口；单个单元异常不影响其余单元。默认写入 <see cref="GameLog"/>。</summary>
        public Action<Exception> ErrorSink { get; set; } = GameLog.Exception;

        /// <summary>排入一次性动作。</summary>
        /// <param name="work">要在主线程执行的动作。</param>
        /// <param name="priority">优先级，越大越先执行。</param>
        public void Schedule(Action work, int priority = 0)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            Enqueue(new Job { Action = work }, priority);
        }

        /// <summary>
        /// 排入可分步任务：每步返回 true 表示还有剩余步骤。预算用完时任务停在队首，下一帧继续。
        /// </summary>
        /// <param name="step">单步执行体。</param>
        /// <param name="priority">优先级，越大越先执行。</param>
        public void Schedule(Func<bool> step, int priority = 0)
        {
            if (step == null) throw new ArgumentNullException(nameof(step));
            Enqueue(new Job { Step = step }, priority);
        }

        /// <summary>
        /// 排入一次性动作并返回其完成任务：执行后完成；动作抛出则任务以该异常失败；
        /// 执行前令牌取消或调度器被 <see cref="Clear"/> 则任务以取消结束且动作不再执行。
        /// </summary>
        /// <param name="work">要在主线程执行的动作。</param>
        /// <param name="priority">优先级，越大越先执行。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        public UniTask RunAsync(Action work, int priority = 0, CancellationToken cancellationToken = default)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            if (cancellationToken.IsCancellationRequested)
                return UniTask.FromCanceled(cancellationToken);

            var job = new Job
            {
                Action = work,
                Completion = new UniTaskCompletionSource(),
                CancellationToken = cancellationToken,
            };
            if (cancellationToken.CanBeCanceled)
            {
                // 取消立即让等待方结束，条目留在队里由出队时跳过，避免为取消做 O(n) 查找删除
                job.Registration = cancellationToken.Register(() =>
                {
                    job.Canceled = true;
                    job.Completion.TrySetCanceled(job.CancellationToken);
                });
            }
            Enqueue(job, priority);
            return job.Completion.Task;
        }

        /// <summary>
        /// 推进一帧：在预算内按优先级依次执行工作单元，至少执行一个。
        /// 由 <see cref="Shared"/> 的 PlayerLoop 驱动器或测试手动调用；回调内重入调用被忽略。
        /// </summary>
        public void Tick()
        {
            if (_ticking || _pendingCount == 0) return;
            _ticking = true;
            try
            {
                double budget = Math.Max(0d, BudgetMilliseconds);
                double start = _nowMilliseconds();
                int units = 0;

                while (TryPeek(out Queue<Job> bucket, out Job job))
                {
                    if (job.Canceled)
                    {
                        Complete(bucket, job);
                        continue;
                    }

                    // 进度保证：第一个单元无条件执行，之后才检查预算与单元上限
                    if (units > 0)
                    {
                        if (MaxUnitsPerTick > 0 && units >= MaxUnitsPerTick) break;
                        if (_nowMilliseconds() - start >= budget) break;
                    }

                    units++;
                    if (job.Step == null)
                    {
                        RunAction(job);
                        Complete(bucket, job);
                        continue;
                    }

                    bool hasMore = RunStep(job);
                    if (!hasMore) Complete(bucket, job);
                    // 还有剩余步骤时留在队首：下一轮循环会再次取到它，预算用完则下一帧从这里继续
                }
            }
            finally
            {
                _ticking = false;
            }
        }

        /// <summary>丢弃全部待执行单元；经 <see cref="RunAsync"/> 排入的等待方以取消结束。</summary>
        public void Clear()
        {
            foreach (Queue<Job> bucket in _buckets.Values)
            {
                while (bucket.Count > 0)
                {
                    Job job = bucket.Dequeue();
                    job.Registration.Dispose();
                    job.Completion?.TrySetCanceled();
                }
            }
            _buckets.Clear();
            _pendingCount = 0;
        }

        /// <summary>按优先级入桶并计数。</summary>
        private void Enqueue(Job job, int priority)
        {
            if (!_buckets.TryGetValue(priority, out Queue<Job> bucket))
            {
                bucket = new Queue<Job>();
                _buckets.Add(priority, bucket);
            }
            bucket.Enqueue(job);
            _pendingCount++;
        }

        /// <summary>取最高优先级非空桶的队首；顺带清掉空桶，保持桶表只含有活的优先级。</summary>
        private bool TryPeek(out Queue<Job> bucket, out Job job)
        {
            while (_buckets.Count > 0)
            {
                Queue<Job> first = _buckets.Values[0];
                if (first.Count > 0)
                {
                    bucket = first;
                    job = first.Peek();
                    return true;
                }
                _buckets.RemoveAt(0);
            }
            bucket = null;
            job = null;
            return false;
        }

        /// <summary>出队并结算：释放取消注册、扣减计数。</summary>
        private void Complete(Queue<Job> bucket, Job job)
        {
            bucket.Dequeue();
            job.Registration.Dispose();
            _pendingCount--;
        }

        /// <summary>执行一次性动作；异常转给等待方或错误出口。</summary>
        private void RunAction(Job job)
        {
            try
            {
                job.Action();
                job.Completion?.TrySetResult();
            }
            catch (Exception ex)
            {
                if (job.Completion != null) job.Completion.TrySetException(ex);
                else Report(ex);
            }
        }

        /// <summary>执行分步任务的一步；抛出视为该任务结束，避免坏任务每帧反复抛。</summary>
        /// <returns>是否还有剩余步骤。</returns>
        private bool RunStep(Job job)
        {
            try
            {
                return job.Step();
            }
            catch (Exception ex)
            {
                Report(ex);
                return false;
            }
        }

        /// <summary>上报异常；出口自身抛出时吞掉。</summary>
        private void Report(Exception ex)
        {
            try { ErrorSink?.Invoke(ex); }
            catch { /* 出口自身异常不得再抛 */ }
        }

        /// <summary>默认时钟：Stopwatch 时间戳换算为毫秒。</summary>
        private static double StopwatchMilliseconds()
            => Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
    }
}
