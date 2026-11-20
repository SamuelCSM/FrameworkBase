using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Framework.Core.Privacy
{
    /// <summary>
    /// RTBF（被遗忘权）本地数据抹除编排：把散落各模块的用户数据删除收敛成一次调用，
    /// 应对 GDPR/CCPA/个保法的"删除我的数据"诉求。
    ///
    /// 覆盖面（全部**本地**数据）：埋点队列与落盘快照、远程配置缓存、全部账号加密存档、
    /// PlayerPrefs（含语言/同意状态——抹除后按未同意处理，语义正确）、安全存储（登录令牌等机密）、
    /// 崩溃记录、启动指标快照、文件日志目录。逐项异常隔离并返回执行报告。
    ///
    /// 边界：只清**设备本地**。服务端侧数据删除（账号注销、埋点采集端按 device_id/user_id
    /// 清除）走业务后台流程，本编排管不到也不应假装管到——文档必须向审核方如实陈述两段流程。
    /// </summary>
    public static class PrivacyCompliance
    {
        /// <summary>单项抹除结果。</summary>
        public struct EraseEntry
        {
            public string Item;
            public bool Success;
            public string Error;

            public override string ToString() => Success ? $"✓ {Item}" : $"✗ {Item}: {Error}";
        }

        /// <summary>
        /// 抹除全部本地用户数据。调用方仍须自行断开网络会话，并在返回后引导重启
        /// （各管理器内存态不保证全部回滚）。
        /// <para>
        /// 关闭埋点采集由本编排负责，不再依赖调用方记得先关：抹除的同时若采集仍开着，
        /// 定时冲刷会立刻把抹除动作之后产生的新事件继续送出去，等于没抹。
        /// </para>
        /// <para>
        /// 边界：抹除时刻<b>已经交给后端在途上传</b>的那一批事件无法召回，可能仍送达采集端；
        /// 服务端侧的删除走业务后台流程（见类注释），本编排管不到也不假装管到。
        /// </para>
        /// </summary>
        /// <returns>逐项执行报告（供 UI 展示或日志留痕）。</returns>
        public static List<EraseEntry> EraseAllLocalUserData()
        {
            return EraseAllLocalUserData(Application.persistentDataPath, GameEntry.Analytics, GameEntry.RemoteConfig,
                revokeTelemetry: Telemetry.CrashReporter.NotifyOutboundTelemetryRevoked,
                deleteSaves: () => Save.SaveManager.Instance.DeleteAllSaves(),
                deletePrefs: () => Save.SaveManager.Instance.DeleteAllPrefs(),
                deleteSecrets: () => Security.SecureStorage.DeleteAll(),
                stopLogging: GameLog.Shutdown);
        }

        internal static List<EraseEntry> EraseAllLocalUserData(string root,
            Analytics.AnalyticsManager analytics, RemoteConfig.RemoteConfigManager remoteConfig,
            Action revokeTelemetry, Action deleteSaves, Action deletePrefs, Action deleteSecrets, Action stopLogging)
        {
            var report = new List<EraseEntry>();
            Run(report, "停止崩溃遥测", revokeTelemetry);
            Run(report, "埋点队列与落盘快照", () =>
            {
                if (analytics != null)
                {
                    analytics.CollectionEnabled = false;
                    analytics.ClearQueue();
                }
                DeleteFile(root, "analytics_pending.jsonl");
            });
            Run(report, "远程配置缓存", () =>
            {
                remoteConfig?.ClearCache();
                DeleteFile(root, "remote_config_cache.json");
            });
            Run(report, "加密存档（全部账号）", deleteSaves);
            Run(report, "PlayerPrefs", deletePrefs);
            Run(report, "安全存储（凭证/令牌）", deleteSecrets);

            // 5. 遥测残留：崩溃记录、启动指标快照
            // 崩溃记录有两份：活动文件与上报快照（上报失败或进程中途被杀会留下快照），两份都要删。
            Run(report, "崩溃记录", () =>
            {
                DeleteFile(root, "crash_reports.jsonl");
                DeleteFile(root, "crash_reports.jsonl.uploading");
            });
            Run(report, "启动指标快照", () => DeleteFile(root, "launch_metrics_last.json"));

            // 6. 文件日志与诊断导出包（可能含 userId、堆栈等敏感标识）：先停写再删目录
            Run(report, "文件日志", () =>
            {
                stopLogging();
                string logDir = Path.Combine(root, "Logs");
                if (Directory.Exists(logDir))
                    Directory.Delete(logDir, recursive: true);

                string dumpDir = Path.Combine(root, "LogDumps");
                if (Directory.Exists(dumpDir))
                    Directory.Delete(dumpDir, recursive: true);
            });

            foreach (EraseEntry entry in report)
            {
                if (entry.Success)
                    GameLog.Log($"[PrivacyCompliance] {entry}");
                else
                    GameLog.Error($"[PrivacyCompliance] {entry}");
            }
            return report;
        }

        private static void Run(List<EraseEntry> report, string item, Action action)
        {
            try
            {
                action();
                report.Add(new EraseEntry { Item = item, Success = true });
            }
            catch (Exception ex)
            {
                // 单项失败不阻断其余项：能删多少删多少，失败项如实进报告
                report.Add(new EraseEntry { Item = item, Success = false, Error = ex.Message });
            }
        }

        private static void DeleteFile(string root, string persistentRelativePath)
        {
            string path = Path.Combine(root, persistentRelativePath);
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
