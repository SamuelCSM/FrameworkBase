using System;

namespace Framework.Determinism
{
    /// <summary>
    /// 固定步长累加器（L1 确定性原语，ADR-014）：把渲染帧的真实耗时折算成"本帧该推进几个逻辑帧"，
    /// 并给出表现层插值系数。
    /// <para>
    /// 这里使用 double 不破坏确定性：它只决定"何时"推进逻辑帧，不参与逻辑帧内部的任何计算；
    /// 各端逻辑帧序列与每帧输入相同，结果就相同，与各端在哪个渲染帧里推进无关。
    /// </para>
    /// </summary>
    public sealed class FixedStepAccumulator
    {
        private readonly double _stepSeconds;
        private double _accumulated;

        /// <summary>一个逻辑帧的时长（毫秒）。</summary>
        public int StepMilliseconds { get; }

        /// <summary>
        /// 单次 <see cref="Advance"/> 最多推进的逻辑帧数。卡顿（切后台回来、加载尖峰）后若一次追完积压，
        /// 会让本帧耗时更长、积压更多，形成"死亡螺旋"；超出部分直接丢弃并计入 <see cref="DroppedSteps"/>。
        /// 联机追帧不走这里，由上层按服务端帧号主动快进。
        /// </summary>
        public int MaxStepsPerAdvance { get; }

        /// <summary>因超出单次上限而被丢弃的逻辑帧累计数，供诊断面板与埋点观察本地卡顿程度。</summary>
        public long DroppedSteps { get; private set; }

        /// <summary>
        /// 距下一个逻辑帧的进度，范围 [0, 1)。表现层用它在"上一逻辑帧状态"与"当前逻辑帧状态"之间插值，
        /// 让 20Hz 的逻辑在 60fps 下看起来连续。
        /// </summary>
        public float Alpha => (float)(_accumulated / _stepSeconds);

        /// <summary>按步长与追帧上限构造。</summary>
        /// <param name="stepMilliseconds">逻辑帧时长，必须为正。</param>
        /// <param name="maxStepsPerAdvance">单次最多推进帧数，必须为正。</param>
        /// <exception cref="ArgumentOutOfRangeException">参数不为正。</exception>
        public FixedStepAccumulator(int stepMilliseconds, int maxStepsPerAdvance = 5)
        {
            if (stepMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stepMilliseconds), "逻辑帧时长必须为正");
            }

            if (maxStepsPerAdvance <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxStepsPerAdvance), "单次推进上限必须为正");
            }

            StepMilliseconds = stepMilliseconds;
            MaxStepsPerAdvance = maxStepsPerAdvance;
            _stepSeconds = stepMilliseconds / 1000.0;
        }

        /// <summary>
        /// 累加一帧真实耗时，返回本帧应推进的逻辑帧数。每个渲染帧调用一次。
        /// </summary>
        /// <param name="deltaSeconds">本渲染帧真实耗时；负值（时钟回拨）按 0 处理。</param>
        /// <returns>应推进的逻辑帧数，范围 [0, <see cref="MaxStepsPerAdvance"/>]。</returns>
        public int Advance(double deltaSeconds)
        {
            if (deltaSeconds > 0)
            {
                _accumulated += deltaSeconds;
            }

            int steps = (int)(_accumulated / _stepSeconds);
            if (steps > MaxStepsPerAdvance)
            {
                DroppedSteps += steps - MaxStepsPerAdvance;
                steps = MaxStepsPerAdvance;
                // 丢弃积压时连同不足一帧的余量一起清零，避免下一帧紧接着又触发一次满额推进
                _accumulated = 0;
                return steps;
            }

            _accumulated -= steps * _stepSeconds;
            return steps;
        }

        /// <summary>清空累计时间与丢帧计数，用于开局或从暂停恢复。</summary>
        public void Reset()
        {
            _accumulated = 0;
            DroppedSteps = 0;
        }
    }
}
