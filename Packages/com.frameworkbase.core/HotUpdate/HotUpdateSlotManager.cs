using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Framework.Core;
using Framework.Serialization;
using Framework.Storage;
using UnityEngine;

namespace Framework.HotUpdate
{
    /// <summary>
    /// 热更新代码事务槽管理器。
    /// <para>
    /// 所有补丁先下载到独立 staging 目录，完整通过 Size + SHA-256 校验后，再通过同卷目录 Move 提交为不可变槽。
    /// 运行时只从状态文件指向的 ActiveSlot 读取程序集，禁止扫描或加载 persistentDataPath 根目录中的散装 DLL。
    /// </para>
    /// <para>
    /// 新槽激活后先处于 PendingConfirmation 状态，只有 HotfixEntry.Start 成功完成才提升为 Last-Known-Good。
    /// 如果进程在确认前崩溃、被杀或下次启动仍发现 Pending，则自动回滚到上一已确认槽，避免坏补丁造成永久启动死循环。
    /// 在此之上还有崩溃循环兜底：任何活动槽连续多次启动未到达确认点时，清空全部槽回退整包出厂基线。
    /// </para>
    /// <para>
    /// 槽状态按 AppVersion 隔离。整包升级后旧槽不会被新原生运行时继续加载，防止跨整包复用不兼容程序集。
    /// </para>
    /// </summary>
    internal static class HotUpdateSlotManager
    {
        /// <summary>
        /// 安装状态的持久化结构。Active、Pending 与 LastKnownGood 的切换必须在同一把锁内完成并原子写盘。
        /// </summary>
        [Serializable]
        private sealed class InstallState
        {
            public int SchemaVersion = 1;
            public string AppVersion = string.Empty;
            public string ActiveSlot = string.Empty;
            public string LastKnownGoodSlot = string.Empty;
            public string PendingConfirmationSlot = string.Empty;

            /// <summary>
            /// 连续"带热更槽启动但未到达确认点"的次数。启动确认成功后清零。
            /// Pending 回滚只保护首次激活的新槽；该计数保护的是已确认槽（含 LKG）在后续
            /// 启动窗口内反复崩溃的场景，超过阈值后回退整包出厂基线，避免永久启动死循环。
            /// </summary>
            public int UnconfirmedLaunchCount;
            public long UpdatedAtUnixSeconds;

            /// <summary>取副本用于修改：写盘成功后才替换内存状态，写盘失败时两边仍然一致、可以重做。字段都是值或字符串，浅拷贝即可。</summary>
            public InstallState Clone() => (InstallState)MemberwiseClone();
        }

        /// <summary>
        /// 不可变代码槽自描述清单，记录整包边界、代码版本及完整文件摘要，用于每次启动前重新验证。
        /// </summary>
        [Serializable]
        private sealed class SlotManifest
        {
            public int SchemaVersion = 1;
            public string SlotId = string.Empty;
            public string AppVersion = string.Empty;
            public int CodeVersion;
            public long InstalledAtUnixSeconds;
            public List<PatchFile> Files = new List<PatchFile>();
        }

        private const string StateFileName = "install-state.json";
        private const string SlotManifestFileName = "slot.json";

        /// <summary>
        /// 发布方签名凭据文件名。配置了热更信任根时，槽校验必须能对它重新验签并与 slot.json 交叉核对，
        /// 否则该槽视为不可信（见 <see cref="SlotSignatureProof"/>）。
        /// </summary>
        private const string SlotProofFileName = "slot-proof.json";

        /// <summary>
        /// 同一活动槽允许的最大连续未确认启动次数。超过后判定为崩溃循环，
        /// 下一次启动清空全部代码槽并回退整包出厂基线。
        /// </summary>
        private const int MaxUnconfirmedLaunchAttempts = 3;
        private static readonly object Sync = new object();
        private static readonly StringComparison PathComparison =
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static readonly StringComparer PathComparer =
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static InstallState _state;

#if UNITY_INCLUDE_TESTS
        /// <summary>
        /// 仅供本仓库测试程序集注入隔离根目录，避免 EditMode 测试读写开发者真实 persistentDataPath。
        /// 正式 Player 不编译该入口。
        /// </summary>
        internal static string TestRootDirectoryOverride;

        /// <summary>
        /// 清除进程内状态缓存，使测试能够模拟应用被杀后重新启动并重新读取 install-state.json。
        /// </summary>
        internal static void ResetStateForTests()
        {
            lock (Sync) _state = null;
        }
#endif

        private static string RootDirectory
        {
            get
            {
#if UNITY_INCLUDE_TESTS
                if (!string.IsNullOrEmpty(TestRootDirectoryOverride))
                    return TestRootDirectoryOverride;
#endif
                return Path.Combine(Application.persistentDataPath, "FrameworkBase", "HotUpdate");
            }
        }

        private static string SlotsDirectory => Path.Combine(RootDirectory, "slots");
        private static string StagingDirectory => Path.Combine(RootDirectory, "staging");
        private static string StatePath => Path.Combine(RootDirectory, StateFileName);

        /// <summary>供安装前磁盘容量门禁查询与代码槽相同的目标卷。</summary>
        internal static string StorageRootDirectory => RootDirectory;

        /// <summary>
        /// 按高低水位与空间缺口清理代码更新缓存。Active、Pending、Last-Known-Good、
        /// 安装状态文件以及进行中的内容事务全部属于硬保护集，任何情况下不得自动删除。
        /// </summary>
        internal static CacheCleanupReport CleanupCache(
            CacheCleanupRequest request,
            CacheRetentionPolicy policy,
            bool contentCommitInProgress = false)
        {
            lock (Sync)
            {
                if (contentCommitInProgress || !Directory.Exists(RootDirectory))
                {
                    GameLog.Warning("[HotUpdateCache] 内容提交进行中或缓存根不存在，本轮不执行清理。");
                    return new CacheCleanupReport(0, 0, 0, 0);
                }

                InstallState state = LoadState();
                var protectedSlots = new HashSet<string>(PathComparer)
                {
                    state.ActiveSlot ?? string.Empty,
                    state.LastKnownGoodSlot ?? string.Empty,
                    state.PendingConfirmationSlot ?? string.Empty,
                };

                var candidates = new List<CacheEntry>();
                long currentBytes = CalculateDirectoryBytes(RootDirectory);
                AddDirectoryCandidates(StagingDirectory, CacheEntryKind.OrphanStaging, _ => false, candidates);
                AddDirectoryCandidates(SlotsDirectory, CacheEntryKind.ObsoleteRelease,
                    path => protectedSlots.Contains(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))),
                    candidates);

                foreach (string file in Directory.GetFiles(RootDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    string extension = Path.GetExtension(file);
                    if (!string.Equals(extension, ".download", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(extension, ".tmp", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var info = new FileInfo(file);
                    candidates.Add(new CacheEntry
                    {
                        Path = info.FullName,
                        SizeBytes = info.Exists ? info.Length : 0,
                        LastWriteUtc = info.LastWriteTimeUtc,
                        Kind = CacheEntryKind.Temporary,
                        IsProtected = false,
                    });
                }

                var normalizedRequest = new CacheCleanupRequest(
                    currentBytes,
                    request.RequiredFreeBytes,
                    request.AvailableFreeBytes);
                CacheCleanupPlan plan = CacheCleanupPlanner.CreatePlan(normalizedRequest, candidates, policy);
                long freed = 0;
                int deleted = 0;
                int failed = 0;
                foreach (CacheEntry entry in plan.Entries)
                {
                    if (!IsDirectlyUnderManagedRoot(entry.Path))
                    {
                        failed++;
                        GameLog.Error($"[HotUpdateCache] 拒绝清理越界路径：{entry.Path}");
                        continue;
                    }

                    try
                    {
                        if (Directory.Exists(entry.Path)) Directory.Delete(entry.Path, true);
                        else if (File.Exists(entry.Path)) File.Delete(entry.Path);
                        else continue;
                        freed = freed > long.MaxValue - entry.SizeBytes ? long.MaxValue : freed + entry.SizeBytes;
                        deleted++;
                        GameLog.Log($"[HotUpdateCache] 已清理 kind={entry.Kind}, bytes={entry.SizeBytes}, path={entry.Path}");
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        GameLog.Warning($"[HotUpdateCache] 清理失败 {entry.Path}：{ex.Message}");
                    }
                }

                return new CacheCleanupReport(plan.TargetBytes, freed, deleted, failed);
            }
        }

        /// <summary>
        /// 在任何热更新程序集加载之前准备启动状态：清理遗留 staging、隔离其他 AppVersion 的状态，
        /// 将上次未确认槽视为启动失败并回滚到 LKG，同时重新校验 ActiveSlot 中每个程序集的长度和摘要。
        /// </summary>
        public static void PrepareForLaunch()
        {
            lock (Sync)
            {
                EnsureDirectories();
                CleanupStagingDirectories();
                InstallState state = LoadState();

                if (!string.Equals(state.AppVersion, Application.version, StringComparison.Ordinal))
                {
                    GameLog.Log($"[HotUpdateSlots] 整包版本已变化：{state.AppVersion} -> {Application.version}，旧代码槽不再参与本次启动。");
                    state = NewState();
                    SaveState(state);
                    _state = state;
                    CleanupObsoleteSlots(state);
                    return;
                }

                if (!string.IsNullOrEmpty(state.PendingConfirmationSlot))
                {
                    string failedSlot = state.PendingConfirmationSlot;
                    state.ActiveSlot = ValidateSlot(state.LastKnownGoodSlot, out _)
                        ? state.LastKnownGoodSlot
                        : string.Empty;
                    state.PendingConfirmationSlot = string.Empty;
                    state.UpdatedAtUnixSeconds = Now();
                    SaveState(state);
                    GameLog.Error($"[HotUpdateSlots] 检测到上次未确认槽 {failedSlot}，已回滚到 LKG={state.ActiveSlot}。");
                }

                if (!string.IsNullOrEmpty(state.ActiveSlot) && !ValidateSlot(state.ActiveSlot, out string reason))
                {
                    GameLog.Error($"[HotUpdateSlots] 活动槽校验失败（{state.ActiveSlot}）：{reason}");
                    state.ActiveSlot = ValidateSlot(state.LastKnownGoodSlot, out _)
                        ? state.LastKnownGoodSlot
                        : string.Empty;
                    state.PendingConfirmationSlot = string.Empty;
                    state.UpdatedAtUnixSeconds = Now();
                    SaveState(state);
                }

                // Crash-loop 检测：只要本次启动会加载热更槽，就先把"未确认启动"计数落盘；
                // 计数只能由启动确认点清零。连续超过阈值说明已确认槽（含回滚后的 LKG）
                // 也无法完成启动，此时清空全部槽回退整包出厂基线，恢复玩家自愈能力。
                if (!string.IsNullOrEmpty(state.ActiveSlot))
                {
                    state.UnconfirmedLaunchCount++;
                    if (state.UnconfirmedLaunchCount > MaxUnconfirmedLaunchAttempts)
                    {
                        GameLog.Error(
                            $"[HotUpdateSlots] 活动槽 {state.ActiveSlot} 连续 {state.UnconfirmedLaunchCount - 1} 次启动未确认成功，" +
                            "判定为崩溃循环，清空热更代码槽并回退整包出厂基线。");
                        state.ActiveSlot = string.Empty;
                        state.LastKnownGoodSlot = string.Empty;
                        state.PendingConfirmationSlot = string.Empty;
                        state.UnconfirmedLaunchCount = 0;
                    }
                    state.UpdatedAtUnixSeconds = Now();
                    SaveState(state);
                }

                _state = state;
                CleanupObsoleteSlots(state);
            }
        }

        /// <summary>
        /// 为已通过安全准入的清单创建全新 staging 目录。目录名由 AppVersion、CodeVersion 和文件集摘要确定，
        /// 同一 SlotId 的旧 staging 会先被清理，正式槽不会在此阶段受到修改。
        /// </summary>
        /// <param name="updateInfo">已验签并通过字段准入的更新清单。</param>
        /// <returns>供下载器写入的 staging 绝对目录。</returns>
        public static string PrepareStagingSlot(UpdateInfo updateInfo)
        {
            if (updateInfo == null) throw new ArgumentNullException(nameof(updateInfo));
            if (!string.Equals(updateInfo.AppVersion, Application.version, StringComparison.Ordinal))
                throw new InvalidDataException($"代码补丁 AppVersion={updateInfo.AppVersion} 与当前整包 {Application.version} 不一致。");
            if (!UpdateSecurity.ValidateCompleteCodePatchSet(
                    updateInfo.PatchFiles,
                    AppConfig.Load()?.AppEnv,
                    out string patchSetError))
            {
                throw new InvalidDataException(patchSetError);
            }

            lock (Sync)
            {
                EnsureDirectories();
                string slotId = BuildSlotId(updateInfo);
                string staging = Path.Combine(StagingDirectory, slotId);
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                return staging;
            }
        }

        /// <summary>
        /// 在指定 staging 根目录内解析安全文件路径。除校验叶子文件名外，还会比较规范化绝对路径，
        /// 双重阻止目录穿越、盘符注入以及利用分隔符逃逸受控目录。
        /// </summary>
        /// <param name="stagingDirectory">受控 staging 根目录。</param>
        /// <param name="fileName">清单声明的程序集叶子文件名。</param>
        /// <returns>确认仍位于 staging 根目录下的规范化绝对路径。</returns>
        public static string GetSafeStagingFilePath(string stagingDirectory, string fileName)
        {
            if (!UpdateSecurity.IsSafeLeafFileName(fileName))
                throw new InvalidDataException($"补丁文件名不安全：{fileName}");

            string root = Path.GetFullPath(stagingDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(stagingDirectory, fileName));
            if (!candidate.StartsWith(root, PathComparison))
                throw new InvalidDataException($"补丁路径逃逸 staging 根目录：{fileName}");
            return candidate;
        }

        /// <summary>
        /// 将 staging 目录作为一个事务提交：先复验完整文件集并写入槽清单，再移动为不可变正式槽，
        /// 最后原子更新 ActiveSlot 与 PendingConfirmationSlot。提交只代表“可尝试启动”，不会提前提升为 LKG。
        /// </summary>
        /// <param name="updateInfo">本次代码更新清单。</param>
        /// <param name="stagingDirectory">已完成下载的 staging 目录。</param>
        /// <param name="error">失败时返回安装或校验原因。</param>
        /// <returns>槽目录和状态均提交成功时返回 true。</returns>
        public static bool CommitStagingSlot(
            UpdateInfo updateInfo,
            string stagingDirectory,
            SlotSignatureProof proof,
            out string error)
        {
            error = null;
            if (updateInfo == null || string.IsNullOrEmpty(stagingDirectory))
            {
                error = "更新清单或 staging 目录为空。";
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (!string.Equals(updateInfo.AppVersion, Application.version, StringComparison.Ordinal))
                        throw new InvalidDataException($"代码补丁 AppVersion={updateInfo.AppVersion} 与当前整包 {Application.version} 不一致。");
                    if (!UpdateSecurity.ValidateCompleteCodePatchSet(
                            updateInfo.PatchFiles,
                            AppConfig.Load()?.AppEnv,
                            out string patchSetError))
                    {
                        throw new InvalidDataException(patchSetError);
                    }

                    string slotId = BuildSlotId(updateInfo);
                    ValidateStagingDirectory(stagingDirectory, slotId);
                    ValidateStagingFileSet(stagingDirectory, updateInfo.PatchFiles);
                    foreach (PatchFile patch in updateInfo.PatchFiles)
                    {
                        string path = GetSafeStagingFilePath(stagingDirectory, patch.FileName);
                        if (!FileVerifier.VerifyPatchFile(path, patch, out string verifyError))
                            throw new InvalidDataException(verifyError);
                    }

                    var manifest = new SlotManifest
                    {
                        SlotId = slotId,
                        AppVersion = Application.version,
                        CodeVersion = updateInfo.CodeVersion,
                        InstalledAtUnixSeconds = Now(),
                        Files = updateInfo.PatchFiles.Select(ClonePatch).ToList(),
                    };
                    FileStorages.Shared.AtomicWriteText(
                        Path.Combine(stagingDirectory, SlotManifestFileName),
                        JsonSerializers.Shared.ToJson(manifest, true));

                    // 凭据与槽同生共死：一起 Move 进正式槽目录，不允许事后补写。
                    if (proof != null && proof.IsComplete)
                    {
                        FileStorages.Shared.AtomicWriteText(
                            Path.Combine(stagingDirectory, SlotProofFileName),
                            JsonSerializers.Shared.ToJson(proof, true));
                    }
                    else if (RequiresSignatureProof())
                    {
                        throw new InvalidDataException(
                            "已配置热更信任根，但本次提交缺少发布方签名凭据，拒绝写入不可验证的代码槽。");
                    }

                    string finalDirectory = Path.Combine(SlotsDirectory, slotId);
                    if (Directory.Exists(finalDirectory))
                    {
                        if (ValidateSlotDirectory(finalDirectory, out _, out _))
                        {
                            Directory.Delete(stagingDirectory, true);
                        }
                        else
                        {
                            if (IsProtectedSlot(slotId))
                                throw new IOException($"目标槽同时受 Active/LKG 状态保护，禁止覆盖：{slotId}");
                            Directory.Delete(finalDirectory, true);
                            Directory.Move(stagingDirectory, finalDirectory);
                        }
                    }
                    else
                    {
                        Directory.Move(stagingDirectory, finalDirectory);
                    }

                    InstallState state = CurrentState().Clone();
                    if (!string.Equals(state.AppVersion, Application.version, StringComparison.Ordinal))
                        state = NewState();

                    if (!string.IsNullOrEmpty(state.ActiveSlot) &&
                        string.IsNullOrEmpty(state.PendingConfirmationSlot) &&
                        ValidateSlot(state.ActiveSlot, out _))
                    {
                        state.LastKnownGoodSlot = state.ActiveSlot;
                    }

                    state.AppVersion = Application.version;
                    state.ActiveSlot = slotId;
                    state.PendingConfirmationSlot = slotId;
                    state.UpdatedAtUnixSeconds = Now();
                    SaveState(state);
                    _state = state;

                    GameLog.Log($"[HotUpdateSlots] 已激活待确认槽={slotId}，当前 LKG={state.LastKnownGoodSlot}。");
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    GameLog.Error($"[HotUpdateSlots] 提交 staging 槽失败：{ex}");
                    return false;
                }
            }
        }

        /// <summary>
        /// 在 HotfixEntry.Start 成功返回后确认本次启动：清零崩溃循环计数；存在 Pending 槽时将其提升为
        /// Last-Known-Good。若 Pending 与 Active 不一致或槽完整性复验失败，则抛出异常，绝不写入虚假的成功状态。
        /// </summary>
        public static void ConfirmPendingSlot()
        {
            lock (Sync)
            {
                InstallState state = CurrentState().Clone();
                if (string.IsNullOrEmpty(state.PendingConfirmationSlot))
                {
                    // 无 Pending 也要确认启动成功：已确认槽（含 LKG）完成启动即重置崩溃循环计数。
                    if (state.UnconfirmedLaunchCount != 0)
                    {
                        state.UnconfirmedLaunchCount = 0;
                        state.UpdatedAtUnixSeconds = Now();
                        SaveState(state);
                        _state = state;
                    }
                    return;
                }

                string reason = null;
                if (!string.Equals(state.PendingConfirmationSlot, state.ActiveSlot, StringComparison.Ordinal) ||
                    !ValidateSlot(state.ActiveSlot, out reason))
                {
                    throw new InvalidDataException($"待确认热更新槽无效：{reason ?? "Pending 与 Active 状态不一致"}");
                }

                state.LastKnownGoodSlot = state.ActiveSlot;
                state.PendingConfirmationSlot = string.Empty;
                state.UnconfirmedLaunchCount = 0;
                state.UpdatedAtUnixSeconds = Now();
                SaveState(state);
                _state = state;
                CleanupObsoleteSlots(state);
                GameLog.Log($"[HotUpdateSlots] 热更新槽已确认并提升为 LKG：{state.ActiveSlot}");
            }
        }

        /// <summary>
        /// 确认阶段崩溃恢复专用：从磁盘直接读取代码槽状态，并把待确认槽幂等前滚为 LKG。
        /// <para>
        /// 与 <see cref="ConfirmPendingSlot"/> 的普通运行时入口不同，本方法禁止经
        /// <see cref="PrepareForLaunch"/> 初始化，因为普通启动准备会把 Pending 解释为“上次启动失败”并先行回滚，
        /// 从而破坏内容事务 <c>CommitInProgress</c> 已经作出的前滚决策。
        /// </para>
        /// <para>
        /// 安全边界：整包版本不一致、Pending/Active 不一致、槽文件完整性失败均抛异常并保留提交日志，
        /// 上层不得继续提交 Catalog、配置或版本事实状态。无 Pending 表示此前已完成代码槽确认，按幂等成功处理。
        /// </para>
        /// </summary>
        internal static void ReplayPendingConfirmationForCommit(ContentReleaseRecord record)
        {
            if (record == null || record.IsEmpty)
                throw new InvalidDataException("中断提交缺少有效内容发行记录，拒绝猜测代码槽版本。");
            lock (Sync)
            {
                EnsureDirectories();
                CleanupStagingDirectories();

                // 直接读盘，刻意绕过 CurrentState() → PrepareForLaunch() 的普通回滚语义。
                InstallState state = LoadState();
                if (!string.Equals(state.AppVersion, Application.version, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"中断提交的代码槽 AppVersion={state.AppVersion} 与当前整包 {Application.version} 不一致，拒绝跨整包前滚。");
                }

                if (string.IsNullOrEmpty(state.PendingConfirmationSlot))
                {
                    // 幂等重放：可能在上次进程中代码槽已经确认，只是后续内容确认尚未完成。
                    if (!string.IsNullOrEmpty(state.ActiveSlot) && !ValidateSlot(state.ActiveSlot, out string activeReason))
                        throw new InvalidDataException($"中断提交的活动代码槽无效：{activeReason}");

                    if (record.CodeChanged)
                    {
                        if (string.IsNullOrEmpty(state.ActiveSlot) ||
                            !TryReadSlotManifest(state.ActiveSlot, out SlotManifest activeManifest) ||
                            activeManifest.CodeVersion != record.CodeVersion)
                        {
                            throw new InvalidDataException(
                                $"中断提交要求代码版本 {record.CodeVersion}，但已确认活动槽版本不一致或不存在。");
                        }
                    }

                    state.UnconfirmedLaunchCount = 0;
                    state.UpdatedAtUnixSeconds = Now();
                    SaveState(state);
                    _state = state;
                    return;
                }

                if (!record.CodeChanged)
                    throw new InvalidDataException("内容提交记录声明未更新代码，但代码槽仍存在 Pending，拒绝不一致状态前滚。");

                string reason = null;
                if (!string.Equals(state.PendingConfirmationSlot, state.ActiveSlot, StringComparison.Ordinal) ||
                    !ValidateSlot(state.ActiveSlot, out reason))
                {
                    throw new InvalidDataException(
                        $"中断提交的待确认代码槽无效：{reason ?? "Pending 与 Active 状态不一致"}");
                }

                if (!TryReadSlotManifest(state.ActiveSlot, out SlotManifest pendingManifest) ||
                    pendingManifest.CodeVersion != record.CodeVersion)
                {
                    throw new InvalidDataException(
                        $"中断提交代码槽版本={pendingManifest?.CodeVersion.ToString() ?? "未知"}，与发行记录版本={record.CodeVersion} 不一致。");
                }

                state.LastKnownGoodSlot = state.ActiveSlot;
                state.PendingConfirmationSlot = string.Empty;
                state.UnconfirmedLaunchCount = 0;
                state.UpdatedAtUnixSeconds = Now();
                SaveState(state);
                _state = state;
                CleanupObsoleteSlots(state);
                GameLog.Log($"[HotUpdateSlots] 中断提交的代码槽已前滚确认并提升为 LKG：{state.ActiveSlot}");
            }
        }

        /// <summary>
        /// 将当前 Pending 槽标记为启动失败，并立即把持久化 Active 指针回滚到上一 LKG。
        /// 当前进程已加载的程序集无法从 AppDomain 卸载，因此调用方仍应结束本次启动或重启进程，不能在同一进程内假装完成代码回滚。
        /// </summary>
        /// <param name="reason">用于诊断和崩溃关联的失败原因。</param>
        public static void MarkPendingSlotFailed(string reason)
        {
            lock (Sync)
            {
                InstallState state = CurrentState().Clone();
                if (string.IsNullOrEmpty(state.PendingConfirmationSlot))
                    return;

                string failed = state.PendingConfirmationSlot;
                state.ActiveSlot = ValidateSlot(state.LastKnownGoodSlot, out _)
                    ? state.LastKnownGoodSlot
                    : string.Empty;
                state.PendingConfirmationSlot = string.Empty;
                state.UpdatedAtUnixSeconds = Now();
                SaveState(state);
                _state = state;
                CleanupObsoleteSlots(state);
                GameLog.Error($"[HotUpdateSlots] 待确认槽 {failed} 已标记失败（{reason}），回滚目标={state.ActiveSlot}。");
            }
        }

        /// <summary>
        /// 仅从当前已验证的 ActiveSlot 解析程序集路径。未命中时由调用方显式回退到 StreamingAssets 基线，
        /// 本方法不会扫描 persistentDataPath 其他位置，从根源上阻止散装或残留 DLL 被意外加载。
        /// </summary>
        /// <param name="fileName">配置白名单中的程序集叶子文件名。</param>
        /// <param name="path">成功时返回活动槽内的绝对文件路径。</param>
        public static bool TryResolveActiveFile(string fileName, out string path)
        {
            path = null;
            lock (Sync)
            {
                if (!UpdateSecurity.IsSafeLeafFileName(fileName))
                    return false;

                InstallState state = CurrentState();
                if (string.IsNullOrEmpty(state.ActiveSlot) || !ValidateSlot(state.ActiveSlot, out _))
                    return false;

                string candidate = Path.Combine(SlotsDirectory, state.ActiveSlot, fileName);

                // 最后一道：程序集真正被加载的就是这个路径，无论槽 ID 从哪来，规范化后必须仍在槽根之内。
                string slotsRoot = Path.GetFullPath(SlotsDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!Path.GetFullPath(candidate).StartsWith(slotsRoot, PathComparison))
                {
                    GameLog.Error($"[HotUpdateSlots] 拒绝加载逃逸槽根的程序集路径：{candidate}");
                    return false;
                }

                if (!File.Exists(candidate))
                    return false;

                path = candidate;
                return true;
            }
        }

        /// <summary>
        /// 从当前已验证 ActiveSlot 的槽清单读取真实代码版本。代码版本事实不再来自可独立漂移的 persistent/version.json。
        /// </summary>
        /// <param name="codeVersion">成功时返回活动槽代码版本。</param>
        /// <returns>存在可验证活动槽及有效清单时返回 true。</returns>
        public static bool TryGetActiveCodeVersion(out int codeVersion)
        {
            codeVersion = 0;
            lock (Sync)
            {
                InstallState state = CurrentState();
                if (string.IsNullOrEmpty(state.ActiveSlot) ||
                    !ValidateSlot(state.ActiveSlot, out _) ||
                    !TryReadSlotManifest(state.ActiveSlot, out SlotManifest manifest))
                {
                    return false;
                }

                codeVersion = manifest.CodeVersion;
                return true;
            }
        }

        private static InstallState CurrentState()
        {
            if (_state == null)
                PrepareForLaunch();
            return _state ?? NewState();
        }

        private static InstallState LoadState()
        {
            if (!File.Exists(StatePath))
                return NewState();

            try
            {
                InstallState state = JsonSerializers.Shared.FromJson<InstallState>(File.ReadAllText(StatePath));
                if (state == null) return NewState();
                SanitizeSlotReferences(state);
                return state;
            }
            catch (Exception ex)
            {
                GameLog.Error($"[HotUpdateSlots] 安装状态文件无效，已重置：{ex.Message}");
                return NewState();
            }
        }

        private static InstallState NewState() => new InstallState
        {
            AppVersion = Application.version,
            UpdatedAtUnixSeconds = Now(),
        };

        private static void SaveState(InstallState state)
        {
            state.AppVersion = Application.version;
            FileStorages.Shared.AtomicWriteText(StatePath, JsonSerializers.Shared.ToJson(state, true), StatePath + ".bak");
        }

        /// <summary>
        /// 清洗状态文件里的槽引用：任何不是安全目录段的槽 ID 一律清空。
        /// <para>
        /// install-state.json 是持久化目录里的普通 JSON，能写该目录的人就能把槽 ID 改成 <c>..\..\x</c>
        /// 之类的穿越值。在读盘这一个入口统一挡掉，下游所有 <c>Path.Combine(SlotsDirectory, slotId)</c>
        /// 就都是安全的，不必逐处设防。
        /// </para>
        /// </summary>
        /// <param name="state">刚从磁盘反序列化出来的安装状态。</param>
        private static void SanitizeSlotReferences(InstallState state)
        {
            state.ActiveSlot = KeepSafeSlot(state.ActiveSlot, nameof(state.ActiveSlot));
            state.LastKnownGoodSlot = KeepSafeSlot(state.LastKnownGoodSlot, nameof(state.LastKnownGoodSlot));
            state.PendingConfirmationSlot = KeepSafeSlot(state.PendingConfirmationSlot, nameof(state.PendingConfirmationSlot));
        }

        /// <summary>保留安全槽 ID，否则清空并留下错误日志（槽引用异常属于必须被看见的完整性事件）。</summary>
        /// <param name="slotId">状态文件中的槽 ID。</param>
        /// <param name="fieldName">字段名，用于定位是哪一个引用被清掉。</param>
        /// <returns>安全时原样返回，否则返回空串。</returns>
        private static string KeepSafeSlot(string slotId, string fieldName)
        {
            if (string.IsNullOrEmpty(slotId) || UpdateSecurity.IsSafePathSegment(slotId))
                return slotId ?? string.Empty;

            GameLog.Error($"[HotUpdateSlots] 安装状态中的 {fieldName} 不是安全目录段，已清空：{slotId}");
            return string.Empty;
        }

        private static bool ValidateSlot(string slotId, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(slotId))
            {
                reason = "槽 ID 为空。";
                return false;
            }
            // 与 LoadState 的清洗重复一次：槽 ID 也可能来自内存态或未来新增的入口，
            // 而这里是所有"按 ID 定位槽目录"的必经之路。
            if (!UpdateSecurity.IsSafePathSegment(slotId))
            {
                reason = $"槽 ID 不是安全目录段：{slotId}";
                return false;
            }
            return ValidateSlotDirectory(Path.Combine(SlotsDirectory, slotId), out _, out reason);
        }

        private static bool ValidateSlotDirectory(string directory, out SlotManifest manifest, out string reason)
        {
            manifest = null;
            reason = null;
            try
            {
                string manifestPath = Path.Combine(directory, SlotManifestFileName);
                if (!File.Exists(manifestPath))
                    throw new FileNotFoundException("缺少槽清单。", manifestPath);

                manifest = JsonSerializers.Shared.FromJson<SlotManifest>(File.ReadAllText(manifestPath));
                if (manifest == null)
                    throw new InvalidDataException("槽清单无法反序列化。 ");
                if (!string.Equals(manifest.AppVersion, Application.version, StringComparison.Ordinal))
                    throw new InvalidDataException($"槽整包版本 {manifest.AppVersion} 与当前 {Application.version} 不一致。");
                if (manifest.CodeVersion < 1)
                    throw new InvalidDataException("槽清单代码版本号小于 1。");
                string directoryName = Path.GetFileName(
                    directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.Equals(manifest.SlotId, directoryName, StringComparison.Ordinal))
                    throw new InvalidDataException($"槽清单 SlotId={manifest.SlotId} 与目录名 {directoryName} 不一致。");
                if (!UpdateSecurity.ValidateCompleteCodePatchSet(manifest.Files, appEnv: null, out string patchSetError))
                    throw new InvalidDataException(patchSetError);

                ValidateCommittedFileSet(directory, manifest.Files);
                ValidateSignatureProof(directory, manifest);
                foreach (PatchFile patch in manifest.Files)
                {
                    string file = GetSafeStagingFilePath(directory, patch.FileName);
                    if (!FileVerifier.VerifyPatchFile(file, patch, out string verifyError))
                        throw new InvalidDataException(verifyError);
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 本机是否配置了热更信任根。配了就要求每个代码槽都能出示发布方签名凭据；
        /// 没配（模板、开发期、单测）则跳过，与其它安全项"配了才强制"的口径一致。
        /// </summary>
        /// <returns>需要签名凭据时返回 true。</returns>
        private static bool RequiresSignatureProof()
        {
            AppConfigAsset config = AppConfig.Load();
            if (config == null) return false;
            return !string.IsNullOrWhiteSpace(config.UpdateManifestPublicKey) ||
                   (config.UpdateManifestPublicKeys != null && config.UpdateManifestPublicKeys.Length > 0);
        }

        /// <summary>
        /// 对槽内的发布方签名凭据重新验签，并与本地 <c>slot.json</c> 交叉核对。
        /// <para>
        /// 只验签名不核对内容是不够的：签名证明"这份 version.json 出自发布方"，
        /// 而真正决定加载哪些 DLL、比对哪些摘要的是本地生成的 slot.json。两者必须对上，
        /// 签名的信任才能传导到实际被加载的文件。
        /// </para>
        /// </summary>
        /// <param name="directory">槽目录。</param>
        /// <param name="manifest">已读出的槽清单。</param>
        /// <exception cref="InvalidDataException">缺凭据、验签失败或与槽清单不一致时抛出。</exception>
        private static void ValidateSignatureProof(string directory, SlotManifest manifest)
        {
            string proofPath = Path.Combine(directory, SlotProofFileName);
            bool exists = File.Exists(proofPath);

            if (!RequiresSignatureProof())
            {
                // 未配信任根：凭据可有可无，有也不做校验（没有可信公钥，校验本身没有意义）。
                return;
            }

            if (!exists)
                throw new InvalidDataException("已配置热更信任根，但代码槽缺少发布方签名凭据。");

            SlotSignatureProof proof = JsonSerializers.Shared.FromJson<SlotSignatureProof>(
                File.ReadAllText(proofPath));
            if (proof == null || !proof.IsComplete)
                throw new InvalidDataException("代码槽签名凭据不完整。");

            AppConfigAsset config = AppConfig.Load();
            string publicKey = UpdateSecurity.ResolvePublicKey(
                proof.KeyId,
                config?.UpdateManifestPublicKey,
                config?.UpdateManifestPublicKeys);
            if (string.IsNullOrWhiteSpace(publicKey))
                throw new InvalidDataException($"未找到 KeyId={proof.KeyId} 对应的热更验签公钥。");

            if (!UpdateSecurity.VerifyManifestSignature(
                    Encoding.UTF8.GetBytes(proof.ManifestJson),
                    proof.Signature,
                    publicKey))
            {
                throw new InvalidDataException("代码槽签名凭据验签失败。");
            }

            UpdateInfo signed = JsonSerializers.Shared.FromJson<UpdateInfo>(proof.ManifestJson);
            if (signed == null)
                throw new InvalidDataException("代码槽签名凭据中的清单无法反序列化。");
            if (!string.Equals(signed.AppVersion, manifest.AppVersion, StringComparison.Ordinal) ||
                signed.CodeVersion != manifest.CodeVersion)
            {
                throw new InvalidDataException(
                    $"签名清单版本（{signed.AppVersion}/{signed.CodeVersion}）与槽清单" +
                    $"（{manifest.AppVersion}/{manifest.CodeVersion}）不一致。");
            }

            ValidateSignedFileSetMatches(signed, manifest);
        }

        /// <summary>
        /// 核对签名清单与槽清单描述的是同一组文件与同一组摘要。
        /// 任一文件名、长度或 SHA-256 对不上，都说明本地槽清单被改过。
        /// </summary>
        /// <param name="signed">签名覆盖的发布清单。</param>
        /// <param name="manifest">本地槽清单。</param>
        /// <exception cref="InvalidDataException">文件集不一致时抛出。</exception>
        private static void ValidateSignedFileSetMatches(UpdateInfo signed, SlotManifest manifest)
        {
            var signedFiles = new Dictionary<string, PatchFile>(StringComparer.Ordinal);
            foreach (PatchFile patch in signed.PatchFiles ?? new List<PatchFile>())
                signedFiles[patch.FileName ?? string.Empty] = patch;

            if (signedFiles.Count != manifest.Files.Count)
                throw new InvalidDataException("签名清单与槽清单的文件数量不一致。");

            foreach (PatchFile local in manifest.Files)
            {
                if (!signedFiles.TryGetValue(local.FileName ?? string.Empty, out PatchFile authorized))
                    throw new InvalidDataException($"槽清单包含签名清单之外的文件：{local.FileName}");
                if (authorized.Size != local.Size ||
                    !string.Equals(authorized.SHA256, local.SHA256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"文件 {local.FileName} 的长度或摘要与签名清单不一致。");
                }
            }
        }

        private static bool TryReadSlotManifest(string slotId, out SlotManifest manifest)
        {
            return ValidateSlotDirectory(Path.Combine(SlotsDirectory, slotId), out manifest, out _);
        }

        private static string BuildSlotId(UpdateInfo updateInfo)
        {
            var canonical = new StringBuilder();
            canonical.Append(updateInfo.AppVersion).Append('|').Append(updateInfo.CodeVersion);
            foreach (PatchFile patch in updateInfo.PatchFiles.OrderBy(file => file.FileName, StringComparer.Ordinal))
            {
                canonical.Append('|').Append(patch.FileName)
                    .Append(':').Append(patch.Size)
                    .Append(':').Append(patch.SHA256);
            }

            string digest;
            using (SHA256 sha = SHA256.Create())
                digest = ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical.ToString()))).Substring(0, 16);

            string app = SanitizeSegment(updateInfo.AppVersion);
            return $"app_{app}_code_{updateInfo.CodeVersion}_{digest}";
        }

        private static string SanitizeSegment(string value)
        {
            if (string.IsNullOrEmpty(value)) return "unknown";
            var builder = new StringBuilder(value.Length);
            foreach (char c in value)
                builder.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
            return builder.ToString();
        }

        private static PatchFile ClonePatch(PatchFile patch) => new PatchFile
        {
            FileName = patch.FileName,
            Url = patch.Url,
            Size = patch.Size,
            SHA256 = patch.SHA256,
            MD5 = patch.MD5,
        };

        private static bool IsProtectedSlot(string slotId)
        {
            InstallState state = CurrentState();
            return string.Equals(slotId, state.ActiveSlot, StringComparison.Ordinal) ||
                   string.Equals(slotId, state.LastKnownGoodSlot, StringComparison.Ordinal);
        }

        /// <summary>
        /// 确认提交入口只能接收由 <see cref="PrepareStagingSlot"/> 创建的预期直接子目录，禁止移动任意外部目录。
        /// </summary>
        private static void ValidateStagingDirectory(string stagingDirectory, string slotId)
        {
            string expected = Path.GetFullPath(Path.Combine(StagingDirectory, slotId))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string actual = Path.GetFullPath(stagingDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(expected, actual, PathComparison))
                throw new InvalidDataException($"staging 目录不属于预期事务槽：expected={expected}, actual={actual}");
            if (!Directory.Exists(actual))
                throw new DirectoryNotFoundException($"staging 目录不存在：{actual}");
        }

        /// <summary>
        /// 提交前确认 staging 中只有清单声明的程序集文件，不允许夹带未签名文件、旧下载残留或额外载荷。
        /// </summary>
        private static void ValidateStagingFileSet(string directory, IReadOnlyList<PatchFile> patches)
        {
            var expected = new HashSet<string>(patches.Select(patch => patch.FileName), StringComparer.Ordinal);
            string[] actualFiles = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly);
            foreach (string file in actualFiles)
            {
                string fileName = Path.GetFileName(file);
                if (!expected.Remove(fileName))
                    throw new InvalidDataException($"staging 目录包含清单外文件：{fileName}");
            }
            if (expected.Count > 0)
                throw new InvalidDataException($"staging 目录缺少清单文件：{string.Join(",", expected)}");
            if (Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly).Length > 0)
                throw new InvalidDataException("staging 目录不允许包含子目录。");
        }

        /// <summary>
        /// 启动复验时确认正式槽只包含完整程序集集合和 slot.json，防止槽目录在提交后被追加非清单文件。
        /// </summary>
        private static void ValidateCommittedFileSet(string directory, IReadOnlyList<PatchFile> patches)
        {
            var expected = new HashSet<string>(patches.Select(patch => patch.FileName), StringComparer.Ordinal)
            {
                SlotManifestFileName,
            };
            // 签名凭据是可选文件（未配置信任根时不产生），故单列而不进"缺少必需文件"的判定。
            var optional = new HashSet<string>(StringComparer.Ordinal) { SlotProofFileName };
            foreach (string file in Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(file);
                if (optional.Contains(fileName))
                    continue;
                if (!expected.Remove(fileName))
                    throw new InvalidDataException($"正式代码槽包含清单外文件：{fileName}");
            }
            if (expected.Count > 0)
                throw new InvalidDataException($"正式代码槽缺少必需文件：{string.Join(",", expected)}");
            if (Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly).Length > 0)
                throw new InvalidDataException("正式代码槽不允许包含子目录。");
        }

        private static void EnsureDirectories()
        {
            Directory.CreateDirectory(RootDirectory);
            Directory.CreateDirectory(SlotsDirectory);
            Directory.CreateDirectory(StagingDirectory);
        }

        /// <summary>
        /// 删除不再被 Active、Pending 或 Last-Known-Good 引用的旧代码槽，避免长期运营过程中持久化目录无限增长。
        /// 删除目标只来自 SlotsDirectory 的直接子目录，并再次校验规范化父路径，禁止越界递归删除。
        /// </summary>
        private static void CleanupObsoleteSlots(InstallState state)
        {
            if (!Directory.Exists(SlotsDirectory)) return;
            var protectedSlots = new HashSet<string>(StringComparer.Ordinal)
            {
                state?.ActiveSlot ?? string.Empty,
                state?.LastKnownGoodSlot ?? string.Empty,
                state?.PendingConfirmationSlot ?? string.Empty,
            };
            string root = Path.GetFullPath(SlotsDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (string directory in Directory.GetDirectories(SlotsDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                string fullPath = Path.GetFullPath(directory);
                string slotId = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (protectedSlots.Contains(slotId)) continue;
                if (!fullPath.StartsWith(root, PathComparison))
                {
                    GameLog.Error($"[HotUpdateSlots] 拒绝清理越界代码槽路径：{fullPath}");
                    continue;
                }
                try { Directory.Delete(fullPath, true); }
                catch (Exception ex)
                {
                    GameLog.Warning($"[HotUpdateSlots] 清理旧代码槽失败 {fullPath}：{ex.Message}");
                }
            }
        }

        private static void CleanupStagingDirectories()
        {
            if (!Directory.Exists(StagingDirectory)) return;
            foreach (string directory in Directory.GetDirectories(StagingDirectory))
            {
                try { Directory.Delete(directory, true); }
                catch (Exception ex) { GameLog.Warning($"[HotUpdateSlots] 清理 staging 目录失败 {directory}：{ex.Message}"); }
            }
        }

        private static void AddDirectoryCandidates(
            string parent,
            CacheEntryKind kind,
            Func<string, bool> isProtected,
            ICollection<CacheEntry> output)
        {
            if (!Directory.Exists(parent)) return;
            foreach (string directory in Directory.GetDirectories(parent, "*", SearchOption.TopDirectoryOnly))
            {
                var info = new DirectoryInfo(directory);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    GameLog.Warning($"[HotUpdateCache] 跳过重解析点，禁止缓存清理跨越文件系统边界：{info.FullName}");
                    continue;
                }
                output.Add(new CacheEntry
                {
                    Path = info.FullName,
                    SizeBytes = CalculateDirectoryBytes(info.FullName),
                    LastWriteUtc = info.LastWriteTimeUtc,
                    Kind = kind,
                    IsProtected = isProtected(info.FullName),
                });
            }
        }

        private static long CalculateDirectoryBytes(string directory)
        {
            if (!Directory.Exists(directory)) return 0;
            long total = 0;
            try
            {
                foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    long size;
                    try { size = new FileInfo(file).Length; }
                    catch { continue; }
                    total = total > long.MaxValue - size ? long.MaxValue : total + size;
                }
            }
            catch { }
            return total;
        }

        private static bool IsDirectlyUnderManagedRoot(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return false;
            try
            {
                string full = Path.GetFullPath(candidate)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string parent = Path.GetDirectoryName(full)?.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                string stagingRoot = Path.GetFullPath(StagingDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string slotsRoot = Path.GetFullPath(SlotsDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string root = Path.GetFullPath(RootDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                // 目录候选只允许是 staging/slots 的直接子目录，禁止接受更深层路径。
                if (Directory.Exists(full))
                    return string.Equals(parent, stagingRoot, PathComparison) ||
                           string.Equals(parent, slotsRoot, PathComparison);

                // 根目录只允许删除单个临时文件，禁止把 RootDirectory 自身或任意子树作为候选。
                return File.Exists(full) && string.Equals(parent, root, PathComparison);
            }
            catch
            {
                return false;
            }
        }

        private static string ToHex(byte[] hash)
        {
            var builder = new StringBuilder(hash.Length * 2);
            foreach (byte value in hash) builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }
}
