using System;

namespace Framework.Core
{
    /// <summary>
    /// 启动内容的整体确认与整体回滚（L1，<see cref="LaunchFlow"/> 专用）。
    /// 代码槽、Addressables Catalog、配置数据库与 version.json 分属四个独立持久化文件，只能在这里一起处理，
    /// 不得在别处单独确认或回滚其中一类。
    /// </summary>
    internal static class LaunchContentTransaction
    {
        /// <summary>
        /// 处理上次启动留下的未完成事务，使四类内容重新一致。必须在 Addressables 初始化之前调用；没有遗留时只登记本次启动。
        /// <para>
        /// 安装了新内容但未走到确认点：Catalog 用 LKG 快照覆写缓存目录，配置恢复上一份已确认库，
        /// 代码槽由 HotUpdateSlotManager.PrepareForLaunch 在程序集加载前自行回滚。
        /// 已确认发行连续启动失败：清 Catalog 缓存并恢复出厂配置。
        /// </para>
        /// </summary>
        /// <exception cref="System.IO.InvalidDataException">提交日志与代码槽对不上，无法前滚；提交日志原样保留。</exception>
        public static void Recover()
        {
            // 提交阶段中断时必须先前滚代码槽。只有代码槽校验并确认成功后，内容事务才可
            // 丢弃 Catalog 快照并继续前滚配置和 version；否则应保留提交日志，等待修复或下次重试。
            if (GameEntry.HotUpdate.ContentRelease.IsCommitInProgress)
                GameEntry.HotUpdate.ReplayPendingCommitCodeSlot(GameEntry.HotUpdate.ContentRelease.Committing);

            var recovery = GameEntry.HotUpdate.ContentRelease.PrepareForLaunch();
            if (recovery.CommitReplayed)
            {
                // 确认阶段被中断：内容侧已前滚（PrepareForLaunch 内），代码槽已在上面前滚。
                // 此处幂等前滚补完配置与 version.json，最后清除提交日志，使四类内容一致地停在“新内容”。
                GameEntry.RefData.ConfirmHotUpdateDatabase();
                HotUpdate.VersionManager.CommitHotUpdateFromRecord(recovery.CommittingRecord);
                GameEntry.HotUpdate.ContentRelease.EndCommit();
                GameLog.Warning($"[LaunchFlow] Step 1.5  检测到确认阶段被中断的提交 {recovery.CommittingRecord.ReleaseId}，已前滚补完全部内容");
            }
            else
            {
                if (recovery.PendingRolledBack || recovery.StateCorruptionHandled ||
                    GameEntry.RefData.HasUnconfirmedDatabaseBackup)
                {
                    GameEntry.RefData.RestoreLastConfirmedDatabaseIfAny();
                }
                if (recovery.FactoryResetPerformed)
                {
                    GameEntry.RefData.ResetDatabaseToFactoryBaseline();
                    string cause = recovery.StateCorruptionHandled ? "状态损坏且无快照" : "内容级崩溃循环";
                    GameLog.Warning($"[LaunchFlow] Step 1.5  {cause}，已回退出厂内容基线（安全恢复模式）");
                }
                if (recovery.StateCorruptionHandled && !recovery.FactoryResetPerformed)
                    GameLog.Warning("[LaunchFlow] Step 1.5  状态文件损坏，已恢复上一份 LKG 内容（安全兜底）");
                if (recovery.PendingRolledBack)
                    GameLog.Warning($"[LaunchFlow] Step 1.5  未确认发行 {recovery.RolledBackReleaseId} 已回滚");
            }
        }

        /// <summary>
        /// 确认本次启动用到的全部内容。只在业务已启动成功（或纯框架模式无业务入口）之后调用。
        /// <para>
        /// 崩溃原子性：四类内容无法一次原子提交，因此 BeginCommit 先落盘提交日志（回滚 ↔ 前滚的原子开关），
        /// 全部确认之后 EndCommit 清除。进程若在任意两步之间被杀，下次启动检测到日志即前滚补完而非回滚，
        /// 杜绝"新代码 + 旧 Catalog / 配置"错配。确认顺序：
        ///   1. 代码槽 Pending → LKG；
        ///   2. 内容事务 Pending → Active + LKG，丢弃 Catalog 快照；
        ///   3. 配置数据库备份清理；
        ///   4. version.json 提交（事实源：槽清单代码版本 + 本次确认的资源版本）。
        /// </para>
        /// </summary>
        /// <remarks>各步骤写盘成功后才更新内存状态，且都可重复执行，因此中途抛异常后可以从头再调用一次。</remarks>
        /// <param name="run">本次启动的内容变更。</param>
        public static void Commit(LaunchRun run)
        {
            HotUpdate.ContentReleaseTransaction release = GameEntry.HotUpdate.ContentRelease;
            release.BeginCommit();
            // 纯框架模式没有执行过热更代码，不能替代码槽作"可启动"的担保。
            if (run.HotfixStarted)
                GameEntry.HotUpdate.ConfirmPendingUpdate();
            release.ConfirmPending();
            GameEntry.RefData.ConfirmHotUpdateDatabase();
            HotUpdate.VersionManager.CommitHotUpdate(
                run.ServerVersion,
                run.ResourceUpdated,
                codeUpdated: run.HotfixStarted && run.CodeUpdated);
            release.EndCommit();
        }

        /// <summary>
        /// 把本次待确认发行的全部内容标记失败并尽力恢复。
        /// <para>
        /// 回滚顺序与语义：
        ///   1. 代码槽 Pending 标记失败并回滚指针（本进程已加载的程序集无法卸载）；
        ///   2. 内容事务 Pending 清除并恢复 Catalog 缓存快照（本进程已激活的 Catalog 同样无法卸载，
        ///      文件恢复对下一次进程启动生效）；
        ///   3. 配置数据库恢复上一份已确认版本（.bak 消费）。
        /// 每一步各自失败安全：恢复失败时保留恢复凭据（快照/备份），下次启动 Step1.5 兜底重试。
        /// </para>
        /// </summary>
        /// <param name="reason">失败原因，写入日志。</param>
        public static void Abort(string reason)
        {
            // BeginCommit 已经把事务决策持久化为"必须前滚"。此后任何确认步骤异常都不得再执行
            // 代码槽、Catalog 和配置回滚，否则会留下"提交日志要求前滚、实际内容已回滚"的矛盾状态。
            if (GameEntry.HotUpdate?.ContentRelease?.IsCommitInProgress == true)
            {
                GameLog.Error($"[LaunchFlow] 确认提交阶段异常（{reason}），已保留提交日志等待前滚重放，禁止回滚待确认内容。");
                return;
            }

            try { GameEntry.HotUpdate?.MarkPendingUpdateFailed(reason); }
            catch (Exception ex) { GameLog.Error($"[LaunchFlow] 代码槽回滚异常：{ex.Message}"); }

            try { GameEntry.HotUpdate?.ContentRelease.MarkPendingFailed(reason); }
            catch (Exception ex) { GameLog.Error($"[LaunchFlow] 内容事务回滚异常：{ex.Message}"); }

            try { GameEntry.RefData?.RestoreLastConfirmedDatabaseIfAny(); }
            catch (Exception ex) { GameLog.Error($"[LaunchFlow] 配置恢复异常：{ex.Message}"); }
        }
    }
}
