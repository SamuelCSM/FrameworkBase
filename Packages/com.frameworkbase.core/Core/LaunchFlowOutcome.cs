namespace Framework.Core
{
    /// <summary>LaunchFlow 结束结果，用于决定是否进入登录界面。</summary>
    public enum LaunchFlowOutcome
    {
        /// <summary>启动失败，停留在 Loading 重试循环。只在流程内部出现，不会作为最终结果返回。</summary>
        Failed,
        /// <summary>启动完成且已销毁 Loading，可进入登录。</summary>
        ReadyForLogin,
        /// <summary>整包强更闸门阻断，停留在 Loading 强更面板。</summary>
        BlockedOnForceUpdate,
        /// <summary>热更代码已进入本进程但启动失败，停留在 Loading 错误面板，只能退出后重新打开游戏。</summary>
        BlockedOnRestart
    }
}
