namespace Framework.Core
{
    /// <summary>一遍启动序列的运行上下文：准备阶段（Step 1~7）写入结论，装入与确认阶段读取。L1，仅 <see cref="LaunchFlow"/> 使用。</summary>
    internal sealed class LaunchRun
    {
        /// <summary>本次埋点。</summary>
        public LaunchTelemetryHelper.LaunchRunMetric Metric = LaunchTelemetryHelper.BeginRunMetric();

        /// <summary>配置库是否可用。未就绪不会当场中止（纯框架壳可以没有配置库），但其后的异常要据此归因到本地数据。</summary>
        public bool ConfigReady = true;

        /// <summary>已验签并命中本机的服务端版本；没有更新来源、检查降级或灰度未命中时为 null。</summary>
        public HotUpdate.UpdateInfo ServerVersion;

        /// <summary>本次是否安装了新资源。</summary>
        public bool ResourceUpdated;

        /// <summary>本次是否安装了新代码槽。</summary>
        public bool CodeUpdated;

        /// <summary>热更入口是否已在本次启动中成功返回；纯框架模式恒为 false。</summary>
        public bool HotfixStarted;
    }

    /// <summary>一遍启动序列的结论。</summary>
    internal readonly struct LaunchAttempt
    {
        /// <summary>结束结果。</summary>
        public readonly LaunchFlowOutcome Outcome;

        /// <summary>失败类别，仅在 <see cref="Outcome"/> 为 Failed 时有意义，决定错误面板给玩家的提示。</summary>
        public readonly LaunchFailureKind Failure;

        /// <summary>
        /// 确认提交没有写完时，等待补完的那次启动；其余情况为 null。非 null 表示业务已完整启动、内容没有回滚，只需重做提交。
        /// </summary>
        public readonly LaunchRun UnfinishedCommit;

        private LaunchAttempt(LaunchFlowOutcome outcome, LaunchFailureKind failure, LaunchRun unfinishedCommit = null)
        {
            Outcome = outcome;
            Failure = failure;
            UnfinishedCommit = unfinishedCommit;
        }

        /// <summary>未失败的结束：可进入登录，或被强更闸门拦下。</summary>
        public static LaunchAttempt Ended(LaunchFlowOutcome outcome) => new LaunchAttempt(outcome, default);

        /// <summary>启动失败。调用前待确认内容必须已经回滚。</summary>
        public static LaunchAttempt Failed(LaunchFailureKind failure) => new LaunchAttempt(LaunchFlowOutcome.Failed, failure);

        /// <summary>业务已启动，但确认提交没有写完。</summary>
        public static LaunchAttempt CommitFailed(LaunchFailureKind failure, LaunchRun run) =>
            new LaunchAttempt(LaunchFlowOutcome.Failed, failure, run);
    }
}
