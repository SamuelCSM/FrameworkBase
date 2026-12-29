using System;
using SQLite;

namespace Framework.Core
{
    /// <summary>启动失败的原因类别，只用于决定给玩家的提示；排查用的细分原因见 <see cref="TelemetryErrorCodes.Launch"/>。</summary>
    public enum LaunchFailureKind
    {
        /// <summary>原因不明的启动失败，既不能让玩家查网络，也不能断言数据损坏。</summary>
        Startup = 0,

        /// <summary>更新检查或下载失败，玩家检查网络后重试有意义。</summary>
        Network = 1,

        /// <summary>包内或本机的数据不可用（配置库、运行时元数据、热更程序集、更新事务落盘），与网络无关。</summary>
        LocalData = 2,
    }

    /// <summary>更新清单获取、验签或准入失败，且当前环境不允许用本地版本继续启动。</summary>
    internal sealed class UpdateCheckFailedException : Exception
    {
        /// <param name="message">写入日志的诊断信息，不直接展示给玩家。</param>
        public UpdateCheckFailedException(string message) : base(message) { }
    }

    /// <summary>把启动失败归类的纯逻辑；只有明确来自更新检查或下载的失败才算网络失败。</summary>
    internal static class LaunchFailureClassifier
    {
        /// <summary>归类 Step6c 的配置安装失败：只有下载阶段与网络有关，校验、替换、重载都是本地问题。</summary>
        public static LaunchFailureKind FromConfigInstall(ConfigInstallStatus status) =>
            status == ConfigInstallStatus.DownloadFailed ? LaunchFailureKind.Network : LaunchFailureKind.LocalData;

        /// <summary>归类启动步骤抛出的异常。</summary>
        /// <param name="exception">启动流程捕获的异常，会沿 InnerException 查找真正原因。</param>
        /// <param name="configReady">配置库是否可用；不可用时，后续业务读表抛出的任何异常都源于本地数据。</param>
        public static LaunchFailureKind FromException(Exception exception, bool configReady)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is UpdateCheckFailedException) return LaunchFailureKind.Network;
                if (current is SQLiteException) return LaunchFailureKind.LocalData;
            }

            return configReady ? LaunchFailureKind.Startup : LaunchFailureKind.LocalData;
        }
    }

    /// <summary>启动失败面板的文案。</summary>
    internal static class LaunchFailureText
    {
        /// <summary>热更代码已进入本进程、无法原地重试时的提示，配合只有退出按钮的错误面板。</summary>
        public static string RestartRequired =>
            Language.GetOrDefault("#1_launch_restart_required", "游戏启动失败，请退出后重新打开游戏");

        /// <summary>取当前语言的提示。配置库不可用时查不到 language 表，返回内联的源语言文案。</summary>
        public static string Get(LaunchFailureKind kind)
        {
            switch (kind)
            {
                case LaunchFailureKind.Network:
                    return Language.GetOrDefault("#1_launch_network_error", "网络连接失败，请检查网络后重试");
                case LaunchFailureKind.LocalData:
                    return Language.GetOrDefault("#1_launch_local_data_error", "本地数据加载失败，请重试；若仍失败，请重新安装游戏");
                default:
                    return Language.GetOrDefault("#1_launch_startup_error", "游戏启动失败，请重试；若仍失败，请重启游戏");
            }
        }
    }
}
