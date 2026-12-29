using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using Framework.Input;
using Framework.UI;
using UnityEngine;

namespace Framework.Core
{
    /// <summary>
    /// 游戏启动流程控制器。
    ///
    /// 职责：驱动 LoadingWindow 完成 9 步启动序列（版本检查 → 热更 → 游戏逻辑接管）。
    /// GameEntry 只负责框架 Manager 初始化，LaunchFlow 专注业务启动，两者职责分离。
    ///
    /// ┌─────────────────────────────────────────────────────┐
    /// │  Step 1  读本地版本                                   │
    /// │  Step 2  初始化 Addressables                          │
    /// │  Step 3  检查 version.json（需配置 UpdateServerUrl）   │
    /// │  Step 4  资源热更：Catalog 检查 → 下载新 bundle        │
    /// │  Step 5  代码热更：下载热更程序集组                    │
    /// │  Step 6  整包更新提示（AppVersion 不一致时）           │
    /// │  Step 7  加载 AOT 泛型补充元数据（须在热更 DLL 之前）     │
    /// │  Step 8  加载 HybridCLR 热更程序集                       │
    /// │  Step 9  StartHotfix → 游戏逻辑接管，淡出 Loading       │
    /// └─────────────────────────────────────────────────────┘
    /// </summary>
    public static class LaunchFlow
    {
        /// <summary>
        /// 启动链路阶段枚举（用于结构化埋点与耗时统计）。
        /// </summary>
        private enum LaunchPhase
        {
            /// <summary>读取本地版本（persistent / streaming）。</summary>
            LocalVersionLoad,
            /// <summary>初始化 Addressables 运行时。</summary>
            AddressablesInit,
            /// <summary>请求服务器 version.json 并判定更新类型。</summary>
            ServerVersionCheck,
            /// <summary>资源热更（Catalog 检查 + bundle 下载）。</summary>
            ResourceUpdate,
            /// <summary>代码热更（热更程序集组下载）。</summary>
            CodeUpdate,
            /// <summary>整包更新闸门（FullUpdate 时阻断后续流程）。</summary>
            FullUpdateGate,
            /// <summary>准备运行时配置库（确保 config.db 可用）。</summary>
            ConfigPrepare,
            /// <summary>应用热更配置库（Addressables RefData）。</summary>
            ConfigApply,
            /// <summary>加载 HybridCLR 热更程序集。</summary>
            HotUpdateAssemblyLoad,
            /// <summary>加载 AOT 元数据补充。</summary>
            MetadataLoad,
            /// <summary>启动 Hotfix 入口并交接业务逻辑。</summary>
            HotfixStart,
            /// <summary>确认本次启动用到的全部内容（代码槽 / Catalog / 配置 / version.json）。</summary>
            ContentCommit
        }

        /// <summary>
        /// 执行完整启动流程（带重试循环）。失败后能做什么取决于失败时进程处于哪个阶段（ADR-021）：
        /// 热更代码还没装入，重新执行所有步骤；代码已装入，只能提示玩家重启；只差确认提交没写完，补完提交即可。
        /// </summary>
        /// <returns>可进入登录，或停留在强更 / 重启面板；不会返回 <see cref="LaunchFlowOutcome.Failed"/>。</returns>
        public static UniTask<LaunchFlowOutcome> RunAsync(LoadingWindow loading, CancellationToken cancellationToken = default)
            => RunAsync(loading, PrepareContentAsync, cancellationToken);

        /// <summary>
        /// 重试循环本体。准备阶段依赖 Addressables 与网络，单独传入，使装入、启动与确认阶段的失败恢复能在 EditMode 里用真实事务验证。
        /// </summary>
        /// <param name="loading">启动加载页。</param>
        /// <param name="prepareContent">准备阶段（Step 1~7）；返回 null 表示继续装入代码，否则以该结论结束本遍。</param>
        /// <param name="cancellationToken">启动作用域取消令牌。</param>
        internal static async UniTask<LaunchFlowOutcome> RunAsync(
            LoadingWindow loading,
            Func<LoadingWindow, LaunchRun, CancellationToken, UniTask<LaunchAttempt?>> prepareContent,
            CancellationToken cancellationToken)
        {
            LaunchAttempt attempt = await RunOnceAsync(loading, prepareContent, cancellationToken);
            while (attempt.Outcome == LaunchFlowOutcome.Failed)
            {
                LaunchRun unfinishedCommit = attempt.UnfinishedCommit;
                // 待确认内容已经回滚，而装入的代码换不掉，业务入口也可能只注册了一半：
                // 继续在本进程里重试，要么被运行时拒绝，要么得到新代码配旧内容。
                if (unfinishedCommit == null && GameEntry.HotUpdate?.AssemblyLoadStarted == true)
                {
                    GameLog.Error("[LaunchFlow] 热更代码已进入本进程，启动失败后只能重启游戏");
                    loading.ShowError(LaunchFailureText.RestartRequired);
                    return LaunchFlowOutcome.BlockedOnRestart;
                }

                await loading.WaitForRetryAsync(LaunchFailureText.Get(attempt.Failure), cancellationToken);
                loading.SetProgress(0f);

                if (unfinishedCommit != null)
                {
                    unfinishedCommit.Metric = LaunchTelemetryHelper.BeginRunMetric();
                    attempt = CommitContent(loading, unfinishedCommit);
                }
                else
                {
                    attempt = await RunOnceAsync(loading, prepareContent, cancellationToken);
                }
            }

            return attempt.Outcome;
        }

        /// <summary>执行一遍全部步骤。确认提交之前的任何异常都转成失败结论并回滚未确认内容。</summary>
        private static async UniTask<LaunchAttempt> RunOnceAsync(
            LoadingWindow loading,
            Func<LoadingWindow, LaunchRun, CancellationToken, UniTask<LaunchAttempt?>> prepareContent,
            CancellationToken cancellationToken)
        {
            GameLog.Log("[LaunchFlow] ========== 游戏启动流程开始 ==========");
            var run = new LaunchRun();
            using (InputBlockScope.Begin("LaunchLoading"))
            {
                try
                {
                    LaunchAttempt? stopped = await prepareContent(loading, run, cancellationToken);
                    if (stopped.HasValue)
                        return stopped.Value;

                    // 热更总开关：无业务热更程序集的项目（纯框架壳/单机）不装入代码，直接进入登录。
                    if (IsHotUpdateEnabled())
                    {
                        stopped = await StartHotUpdateCodeAsync(loading, run);
                        if (stopped.HasValue)
                            return stopped.Value;
                    }
                    else
                    {
                        loading.SetStatus(Language.GetOrDefault("#1_launch_entering_game", "正在进入游戏..."));
                        loading.SetProgress(0.95f);
                        GameLog.Log("[LaunchFlow] 热更已关闭（AppConfig.EnableHotUpdate=false），跳过 AOT 元数据 / 热更程序集 / StartHotfix");
                    }

                    // 统一启动确认点：只有走到这里，本次发行的全部内容才被承认。
                    GameEntry.OnBeforeContentCommit?.Invoke();
                    return CommitContent(loading, run);
                }
                catch (Exception ex)
                {
                    LaunchContentTransaction.Abort($"unhandled_exception:{ex.Message}");
                    GameLog.Error($"[LaunchFlow] 启动流程异常: {ex.Message}\n{ex.StackTrace}");
                    LaunchTelemetryHelper.FinalizeRunMetric(run.Metric, false, TelemetryErrorCodes.Launch.UnhandledException);
                    return LaunchAttempt.Failed(LaunchFailureClassifier.FromException(ex, run.ConfigReady));
                }
            }
        }

        /// <summary>
        /// 确认全部内容并结束启动。失败时不回滚：业务已经在用这份内容运行，提交可以原样重做；
        /// 若玩家选择退出，下次启动按磁盘上有没有提交日志决定前滚或回滚，四类内容仍然一致。
        /// </summary>
        private static LaunchAttempt CommitContent(LoadingWindow loading, LaunchRun run)
        {
            var phase = LaunchTelemetryHelper.BeginPhaseMetric(run.Metric, LaunchPhase.ContentCommit, "step10_content_commit");
            try
            {
                LaunchContentTransaction.Commit(run);
            }
            catch (Exception ex)
            {
                GameLog.Error($"[LaunchFlow] 确认提交没有写完，等待重试: {ex.Message}\n{ex.StackTrace}");
                LaunchTelemetryHelper.EndPhaseMetric(phase, false, ex.Message);
                LaunchTelemetryHelper.FinalizeRunMetric(run.Metric, false, TelemetryErrorCodes.Launch.ContentCommitFailed);
                return LaunchAttempt.CommitFailed(LaunchFailureClassifier.FromException(ex, run.ConfigReady), run);
            }

            LaunchTelemetryHelper.EndPhaseMetric(phase, true);
            loading.CompleteLaunch();
            GameLog.Log("[LaunchFlow] ========== 启动流程完成 ==========");
            LaunchTelemetryHelper.FinalizeRunMetric(run.Metric, true, TelemetryErrorCodes.Launch.Ok);
            return LaunchAttempt.Ended(LaunchFlowOutcome.ReadyForLogin);
        }

        // ── 9 步启动序列 ──────────────────────────────────────────────────────

        /// <summary>Step 1~7：准备资源、代码槽、配置库与 AOT 元数据。返回 null 表示就绪，可以装入代码。</summary>
        private static async UniTask<LaunchAttempt?> PrepareContentAsync(
            LoadingWindow loading, LaunchRun run, CancellationToken cancellationToken)
        {
            LaunchTelemetryHelper.LaunchRunMetric runMetric = run.Metric;

            // language 片提前就绪（ADR-006）：在第一条 Loading 文案之前完成小片提取，
            // 使首装启动早期文案即可走配表本地化（后续启动为存在性检查，幂等且廉价）。
            // 失败不阻断——Language.GetOrDefault 的源语言兜底仍在（三级取值的异常保险）。
            try
            {
                await GameEntry.RefData.EnsureShardReadyAsync(ConfigShardCatalog.LanguageShardFileName);
            }
            catch (Exception ex)
            {
                GameLog.Log($"[LaunchFlow] language 片提前就绪失败（文案走源语言兜底）：{ex.Message}");
            }

            // 远程配置与启动序列并行拉取：不阻塞启动、失败静默沿用磁盘缓存/代码默认值
            // （FetchAndActivateAsync 自带重入保护，重试循环再次进入本方法不会重复拉取）。
            // 需要硬门控的业务（开关决定登录后流程）自行 await GameEntry.RemoteConfig.FetchAndActivateAsync()。
            // 同意闸门要求同意而尚未同意时跳过：拉取会把 device_id / user_id 发给配置服务，
            // 属同意后才能进行的出网行为；此时沿用磁盘缓存与代码默认值，同意后由业务再次触发。
            if (Privacy.PrivacyConsent.IsOutboundDataAllowed())
            {
                GameEntry.RemoteConfig?.FetchAndActivateAsync().Forget();
            }
            else
            {
                GameLog.Log("[LaunchFlow] 隐私同意未完成，本次启动不拉取远程配置（沿用缓存与代码默认值）");
            }

            // ── Step 1: 读取本地版本 ──────────────────────────
            var step1 = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.LocalVersionLoad, "step01_local_version_load");
            loading.SetStatus(Language.GetOrDefault("#1_launch_reading_version", "正在读取版本信息..."));
            loading.SetProgress(0.05f);
            var localVersion = await HotUpdate.VersionManager.GetLocalVersionAsync();
            loading.SetVersion(
                localVersion.AppVersion,
                localVersion.ResourceVersion,
                localVersion.CodeVersion);
            GameLog.Log($"[LaunchFlow] Step 1  App={localVersion.AppVersion} " +
                      $"Resource={localVersion.ResourceVersion} Code={localVersion.CodeVersion}");
            LaunchTelemetryHelper.EndPhaseMetric(step1, true, $"app={localVersion.AppVersion},res={localVersion.ResourceVersion},code={localVersion.CodeVersion}");

            // ── Step 1.5: 内容发行事务恢复（必须在 Addressables 初始化之前，恢复 Catalog 缓存时它才无感知）───
            LaunchContentTransaction.Recover();

            // ── Step 2: 初始化 Addressables ───────────────────
            var step2 = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.AddressablesInit, "step02_addressables_init");
            loading.SetStatus(Language.GetOrDefault("#1_launch_init_resource", "正在初始化资源系统..."));
            loading.SetProgress(0.1f);
            await GameEntry.Resource.InitializeAsync();
            GameLog.Log("[LaunchFlow] Step 2  Addressables 初始化完成");
            LaunchTelemetryHelper.EndPhaseMetric(step2, true);

            // ── Step 3: 检查服务器版本 ────────────────────────
            var step3 = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.ServerVersionCheck, "step03_server_version_check");
            string updateUrl = GetUpdateServerUrl();
            HotUpdate.UpdateInfo serverVersion = null;

            if (string.IsNullOrEmpty(updateUrl))
            {
                loading.SetStatus(Language.GetOrDefault("#1_launch_no_update_server", "未配置更新服务器，跳过版本检查"));
                loading.SetProgress(0.2f);
                GameLog.Log("[LaunchFlow] Step 3  未配置 UpdateServerUrl，跳过");
            }
            else
            {
                loading.SetStatus(Language.GetOrDefault("#1_launch_checking_update", "正在检查更新..."));
                loading.SetProgress(0.2f);
                serverVersion = await GameEntry.HotUpdate.CheckUpdateAsync(updateUrl);

                if (serverVersion == null)
                {
                    if (!AllowLaunchWhenUpdateCheckFails())
                        throw new UpdateCheckFailedException("更新清单获取、验签或安全准入失败，当前环境禁止使用本地版本继续启动。");
                    GameLog.Warning("[LaunchFlow] Step 3  获取服务器版本失败，配置允许降级为本地版本启动。");
                }
                else
                    GameLog.Log($"[LaunchFlow] Step 3  Server: App={serverVersion.AppVersion} " +
                              $"Resource={serverVersion.ResourceVersion} Type={serverVersion.Type}");
            }
            // 灰度放量闸门：version.json 携带 GrayPercent 且本机未命中分桶时，按"无更新"继续
            // （version.json 已经过验签，灰度字段可信；放量上调后本机自动纳入）。
            // 仅当灰度处于 (0, 100) 且隐私同意允许读取设备标识时才访问 deviceUniqueIdentifier，避免合规前采集硬件标识。
            bool grayMiss = false;
            if (serverVersion != null &&
                serverVersion.GrayPercent > 0 &&
                serverVersion.GrayPercent < 100)
            {
                string grayDeviceId = Privacy.PrivacyConsent.IsOutboundDataAllowed()
                    ? SystemInfo.deviceUniqueIdentifier
                    : string.Empty;
                if (!HotUpdate.VersionManager.IsDeviceInGrayRollout(serverVersion, grayDeviceId))
                {
                    GameLog.Log($"[LaunchFlow] Step 3  灰度放量 {serverVersion.GrayPercent}% 未命中本机，按无更新继续");
                    grayMiss = true;
                    serverVersion = null;
                }
            }

            run.ServerVersion = serverVersion;
            LaunchTelemetryHelper.EndPhaseMetric(step3, true, serverVersion == null
                ? (grayMiss ? "gray_miss=true" : "server_version=null")
                : $"server_app={serverVersion.AppVersion},server_res={serverVersion.ResourceVersion},type={serverVersion.Type},gray={serverVersion.GrayPercent}");

            // ── Step 4: 资源热更 ──────────────────────────────
            // 整包更新是不可绕过的启动硬闸门。在目标 AppVersion 尚未安装前，禁止修改 Catalog、配置、代码槽或持久化内容状态。
            var fullUpdateGate = LaunchTelemetryHelper.BeginPhaseMetric(
                runMetric, LaunchPhase.FullUpdateGate, "step04_full_update_gate");
            if (LaunchFlowUpdateExecutor.ExecuteFullUpdateGate(loading, serverVersion))
            {
                LaunchTelemetryHelper.EndPhaseMetric(fullUpdateGate, true, "full_update_required=true");
                LaunchTelemetryHelper.FinalizeRunMetric(runMetric, true, TelemetryErrorCodes.Launch.FullUpdateGateBlocked);
                return LaunchAttempt.Ended(LaunchFlowOutcome.BlockedOnForceUpdate);
            }
            LaunchTelemetryHelper.EndPhaseMetric(fullUpdateGate, true, "full_update_required=false");

            // 事务边界声明（内容发行事务）：代码槽、Addressables Catalog、配置数据库共享同一个
            // 确认边界。任何内容安装动作之前先 BeginPending（内含 Catalog 缓存快照 + Pending 落盘），
            // 统一确认点在 Step9 HotfixEntry.Start 成功之后；确认前任何失败（含进程被杀）都会在
            // 本进程（LaunchContentTransaction.Abort）或下次启动（Step1.5 恢复）回滚全部三类内容。
            bool resourceUpdated = LaunchFlowUpdateExecutor.ShouldUpdateResources(serverVersion, localVersion);
            bool codeWillUpdate = LaunchFlowUpdateExecutor.ShouldUpdateCode(serverVersion, localVersion);
            if ((resourceUpdated || codeWillUpdate) && serverVersion != null)
            {
                // ReleaseId 统一身份：复用已签名清单的 ManifestId（发布侧即 ReleaseContext.ReleaseId），
                // 代码、资源、配置与服务端发布台账共享同一发行身份。
                if (!GameEntry.HotUpdate.ContentRelease.BeginPending(new HotUpdate.ContentReleaseRecord
                    {
                        ReleaseId = string.IsNullOrEmpty(serverVersion.ManifestId)
                            ? $"local-{serverVersion.AppVersion}-r{serverVersion.ResourceVersion}-c{serverVersion.CodeVersion}"
                            : serverVersion.ManifestId,
                        AppVersion = Application.version,
                        ResourceVersion = serverVersion.ResourceVersion,
                        CodeVersion = serverVersion.CodeVersion,
                        MinCompatibleVersion = serverVersion.MinCompatibleVersion ?? string.Empty,
                        ResourceChanged = resourceUpdated,
                        CodeChanged = codeWillUpdate,
                    }))
                {
                    // 快照或落盘失败即失败关闭：没有回滚能力就不允许开始安装。
                    GameLog.Error("[LaunchFlow] Step 4  内容发行事务开启失败，中止本次更新");
                    LaunchTelemetryHelper.FinalizeRunMetric(runMetric, false, TelemetryErrorCodes.Launch.CatalogUpdateFailed);
                    return LaunchAttempt.Failed(LaunchFailureKind.LocalData);
                }
            }

            var step4 = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.ResourceUpdate, "step04_resource_update");
            // serverVersion 已过验签 + 字段级准入（CheckUpdateAsync），其 ResourceCatalog 身份可信；
            // 传给资源更新执行器，供应用远端 Catalog 前验签（ADR-009）。
            var resourceUpdateResult = await LaunchFlowUpdateExecutor.ExecuteResourceUpdateAsync(
                loading, resourceUpdated, cancellationToken, serverVersion?.ResourceCatalog);
            if (!resourceUpdateResult.Success)
            {
                // 失败关闭：Catalog 失败 / 尺寸查询失败 / 下载失败都中止启动，绝不提交 ResourceVersion。
                // 按失败阶段区分遥测终态码，避免"检查失败"与"下载失败"在告警侧混成一类。
                string failureCode = resourceUpdateResult.ErrorCode switch
                {
                    LaunchFlowUpdateExecutor.ResourceUpdateStageErrors.CatalogFailed =>
                        TelemetryErrorCodes.Launch.CatalogUpdateFailed,
                    LaunchFlowUpdateExecutor.ResourceUpdateStageErrors.SizeQueryFailed =>
                        TelemetryErrorCodes.Launch.DownloadSizeQueryFailed,
                    _ => TelemetryErrorCodes.Launch.ResourceDownloadFailed,
                };
                LaunchContentTransaction.Abort($"resource_update_failed:{resourceUpdateResult.ErrorCode}");
                LaunchTelemetryHelper.EndPhaseMetric(step4, false,
                    $"{resourceUpdateResult.ErrorCode}:{resourceUpdateResult.Message}");
                LaunchTelemetryHelper.FinalizeRunMetric(runMetric, false, failureCode);
                return LaunchAttempt.Failed(LaunchFailureKind.Network);
            }

            run.ResourceUpdated = resourceUpdateResult.ResourceUpdated;
            LaunchTelemetryHelper.EndPhaseMetric(step4, true,
                resourceUpdateResult.ResourceUpdated ? "resource_updated=true" : "resource_updated=false");

            // ── Step 5: 代码热更 ──────────────────────────────
            var step5 = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.CodeUpdate, "step05_code_update");
            bool codeUpdated = await LaunchFlowUpdateExecutor.ExecuteCodeUpdateAsync(
                loading, serverVersion, localVersion, updateUrl, cancellationToken);
            if (LaunchFlowUpdateExecutor.ShouldUpdateCode(serverVersion, localVersion) && !codeUpdated)
            {
                LaunchContentTransaction.Abort("code_download_failed");
                LaunchTelemetryHelper.EndPhaseMetric(step5, false, "download_failed");
                LaunchTelemetryHelper.FinalizeRunMetric(runMetric, false, TelemetryErrorCodes.Launch.CodeDownloadFailed);
                return LaunchAttempt.Failed(LaunchFailureKind.Network);
            }
            run.CodeUpdated = codeUpdated;
            LaunchTelemetryHelper.EndPhaseMetric(step5, true, codeUpdated ? "code_updated=true" : "code_updated=false");

            // ── Step 6: 整包更新检测 ──────────────────────────
            var step6b = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.ConfigPrepare, "step06b_config_prepare");
            run.ConfigReady = await LaunchFlowUpdateExecutor.ExecuteConfigPrepareAsync(loading);
            LaunchTelemetryHelper.EndPhaseMetric(step6b, true, $"config_ready={run.ConfigReady}");

            // ── Step 6c: 应用热更配置数据库 ───────────────────
            var step6c = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.ConfigApply, "step06c_config_apply");
            var configApplyResult = await LaunchFlowUpdateExecutor.ExecuteConfigApplyAsync(
                loading,
                resourceUpdateResult.ResourceUpdated);
            if (!configApplyResult.Success)
            {
                // 失败关闭：配置安装失败不能被当成"没有配置更新"继续提交版本。
                // 同时回滚整个待确认发行（代码槽 + Catalog 快照 + 配置备份），
                // 避免"新代码 + 旧配置"或"新 Catalog + 旧配置"错配组合在下次启动生效。
                LaunchContentTransaction.Abort("config_apply_failed");
                LaunchTelemetryHelper.EndPhaseMetric(step6c, false, configApplyResult.Message);
                LaunchTelemetryHelper.FinalizeRunMetric(runMetric, false, TelemetryErrorCodes.Launch.ConfigApplyFailed);
                return LaunchAttempt.Failed(LaunchFailureClassifier.FromConfigInstall(configApplyResult.Status));
            }
            if (configApplyResult.Applied)
                LaunchTelemetryHelper.EndPhaseMetric(step6c, true, $"resource_updated=true,config_updated={configApplyResult.Updated}");
            else
                LaunchTelemetryHelper.EndPhaseMetric(step6c, true, "resource_updated=false,skip_apply");

            // 不装入热更程序集就不需要补充元数据。
            if (!IsHotUpdateEnabled())
                return null;

            // ── Step 7: 加载 AOT 元数据（须在热更 DLL 之前）────
            var step7 = LaunchTelemetryHelper.BeginPhaseMetric(runMetric, LaunchPhase.MetadataLoad, "step07_metadata_load");
            loading.SetStatus(Language.GetOrDefault("#1_launch_loading_metadata", "正在加载运行时元数据..."));
            loading.SetProgress(0.85f);
            bool metadataOk = await GameEntry.HotUpdate.LoadMetadataAsync();
            if (!metadataOk)
            {
                LaunchTelemetryHelper.EndPhaseMetric(step7, false, "metadata_load_failed");
                LaunchContentTransaction.Abort("metadata_load_failed");
                LaunchTelemetryHelper.FinalizeRunMetric(runMetric, false, TelemetryErrorCodes.Launch.MetadataLoadFailed);
                return LaunchAttempt.Failed(LaunchFailureKind.LocalData);
            }
            GameLog.Log("[LaunchFlow] Step 7  AOT 元数据加载完成");
            LaunchTelemetryHelper.EndPhaseMetric(step7, true);

            return null;
        }

        /// <summary>
        /// Step 8~9：装入热更程序集并启动业务入口。返回 null 表示业务已启动，可以确认内容。
        /// </summary>
        private static async UniTask<LaunchAttempt?> StartHotUpdateCodeAsync(LoadingWindow loading, LaunchRun run)
        {
            // ── Step 8: 加载热更程序集 ─────────────────────────
            var step8 = LaunchTelemetryHelper.BeginPhaseMetric(run.Metric, LaunchPhase.HotUpdateAssemblyLoad, "step08_hotupdate_assembly_load");
            loading.SetStatus(Language.GetOrDefault("#1_launch_loading_assembly", "正在加载游戏数据..."));
            loading.SetProgress(0.9f);
            if (!await GameEntry.HotUpdate.LoadHotUpdateAssemblyAsync())
            {
                LaunchContentTransaction.Abort("assembly_load_failed");
                LaunchTelemetryHelper.EndPhaseMetric(step8, false, "assembly_load_failed");
                LaunchTelemetryHelper.FinalizeRunMetric(run.Metric, false, TelemetryErrorCodes.Launch.HotUpdateAssemblyLoadFailed);
                return LaunchAttempt.Failed(LaunchFailureKind.LocalData);
            }
            GameLog.Log("[LaunchFlow] Step 8  HybridCLR 热更程序集加载完成");
            LaunchTelemetryHelper.EndPhaseMetric(step8, true);

            // ── Step 9: 启动热更逻辑 ───────────
            var step9 = LaunchTelemetryHelper.BeginPhaseMetric(run.Metric, LaunchPhase.HotfixStart, "step09_hotfix_start");
            loading.SetStatus(Language.GetOrDefault("#1_launch_entering_game", "正在进入游戏..."));
            loading.SetProgress(0.95f);
            if (!GameEntry.HotUpdate.StartHotfix())
            {
                LaunchContentTransaction.Abort("hotfix_start_returned_false");
                LaunchTelemetryHelper.EndPhaseMetric(step9, false, "hotfix_start_failed");
                LaunchTelemetryHelper.FinalizeRunMetric(run.Metric, false, TelemetryErrorCodes.Launch.HotfixStartFailed);
                return LaunchAttempt.Failed(LaunchFailureKind.Startup);
            }
            run.HotfixStarted = true;
            GameLog.Log("[LaunchFlow] Step 9  游戏逻辑启动完成");
            LaunchTelemetryHelper.EndPhaseMetric(step9, true);
            return null;
        }

        // ── 工具方法 ──────────────────────────────────────────────────────────

        /// <summary>
        /// 获取热更服务器根 URL（经 <see cref="HotUpdate.UpdateSecurity"/> 准入校验）。
        /// 读取顺序：
        ///   1. Resources/AppConfig.asset → UpdateServerUrl 字段
        ///   2. PlayerPrefs "UpdateServerUrl" —— 仅 Editor / Development Build 生效。
        ///      正式包封死该覆盖口：热更 DLL 是远程代码执行通道，release 包若允许 PlayerPrefs
        ///      重定向更新服务器，等于把补丁来源交给任何能改本地存储的攻击者。
        ///   3. 返回空字符串（跳过热更检查）
        /// 准入规则：prod 环境强制 HTTPS，违规 URL 拒绝使用（记 Error 并跳过热更，
        /// 避免"配置错误 → 明文拉 DLL"静默发生；配置错误应在发布前被构建校验拦截）。
        /// </summary>
        private static string GetUpdateServerUrl()
        {
            var config = AppConfig.Load();
            string url = config != null ? config.UpdateServerUrl : string.Empty;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (string.IsNullOrEmpty(url))
                url = PlayerPrefs.GetString("UpdateServerUrl", string.Empty);
#endif

            if (string.IsNullOrEmpty(url))
                return string.Empty;

            string appEnv = config != null ? config.AppEnv : string.Empty;
            if (!HotUpdate.UpdateSecurity.ValidateUpdateServerUrl(url, appEnv, out string reason))
            {
                throw new InvalidOperationException($"更新服务器 URL 未通过安全准入：{reason}");
            }

            return url;
        }

        /// <summary>
        /// 更新检查失败时是否允许降级启动。默认失败关闭；只有明确配置的离线/开发场景才允许继续。
        /// </summary>
        private static bool AllowLaunchWhenUpdateCheckFails()
        {
            AppConfigAsset config = AppConfig.Load();
            return config != null && config.AllowLaunchWhenUpdateCheckFails;
        }

        /// <summary>
        /// 是否启用热更（AOT 元数据 / HybridCLR 程序集加载 / StartHotfix）。
        /// 读 AppConfig.EnableHotUpdate；无配置时默认启用（保持既有项目行为不变）。
        /// 无热更业务程序集的项目须置 false，否则 Step 8 加载热更 DLL 失败会卡在重试循环。
        /// </summary>
        private static bool IsHotUpdateEnabled()
        {
            var config = AppConfig.Load();
            return config == null || config.EnableHotUpdate;
        }
    }
}
