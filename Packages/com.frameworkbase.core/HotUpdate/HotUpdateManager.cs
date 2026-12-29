using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;
using Cysharp.Threading.Tasks;
using Framework;
using Framework.Core;
using Framework.Serialization;
using Framework.Storage;

namespace Framework.HotUpdate
{
    /// <summary>
    /// 热更新管理器
    /// 负责版本检查、补丁下载、程序集加载和热更新启动
    /// </summary>
    public class HotUpdateManager : FrameworkComponent<HotUpdateManager>
    {
        private const long MaxManifestBytes = 1024 * 1024;
        private const long MaxSignatureBytes = 16 * 1024;

        /// <summary>
        /// 未验签阶段只允许解析的最小信封。该类型只用于选择客户端本地信任根，不承载任何更新决策。
        /// </summary>
        [Serializable]
        private sealed class ManifestKeyEnvelope
        {
            public string KeyId = string.Empty;
        }

        private readonly SemaphoreSlim _checkGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _installGate = new SemaphoreSlim(1, 1);
        private UpdateState _state = UpdateState.None;

        /// <summary>承载 HotfixEntry 的热更入口程序集（即 HotUpdate）；StartHotfix 通过它反射启动。</summary>
        private Assembly _hotUpdateAssembly;

        /// <summary>按加载顺序记录的全部已加载热更程序集（依赖在前，被依赖方在后）。</summary>
        private readonly List<Assembly> _loadedHotUpdateAssemblies = new List<Assembly>();

        /// <summary>业务入口是否已调用过。入口的注册收不回来，成功与否都不能再调一次。</summary>
        private bool _hotfixStartInvoked;

        /// <summary>
        /// 本进程是否已开始装入热更程序集。装入不可撤销：运行时没有卸载，HybridCLR 也拒绝再次装入同名程序集，
        /// 所以变为 true 之后，更换代码版本或重来一遍启动都只能重启进程。
        /// </summary>
        public bool AssemblyLoadStarted { get; private set; }

        private PatchDownloader _patchDownloader;
        private FileVerifier _fileVerifier;
        private IStorageCapacityProvider _storageCapacityProvider;
        private StorageBudgetPolicy _storageBudgetPolicy;
        private IContentCacheCleaner _cacheCleaner;
        private readonly CdnHealthTracker _cdnHealth = new CdnHealthTracker();

        private sealed class SignedDocumentDownload
        {
            public CdnDownloadResult Result;
            public TrustedCdnEndpoint Endpoint;
            public byte[] Bytes;

            /// <summary>验签通过的 Base64 签名与 KeyId，用于随代码槽落盘供每次启动重新验签。</summary>
            public string Signature;
            public string KeyId;
        }

        /// <summary>
        /// 本轮检查中已验签通过的清单凭据。代码槽提交时随槽落盘，使启动复验能重回签名信任链
        /// （否则磁盘上只剩本地生成的 slot.json，它拿自己的摘要比对自己，永远自洽）。
        /// </summary>
        private SlotSignatureProof _verifiedManifestProof;
        internal SlotSignatureProof VerifiedManifestProof => _verifiedManifestProof;
        internal TrustedCdnEndpoint VerifiedManifestEndpoint { get; private set; }

        private readonly struct ManifestSelection
        {
            public ManifestSelection(string relativePath, string expectedReleaseId)
            {
                RelativePath = relativePath;
                ExpectedReleaseId = expectedReleaseId ?? string.Empty;
            }

            public string RelativePath { get; }
            public string ExpectedReleaseId { get; }
        }
        
        /// <summary>
        /// 当前更新状态
        /// </summary>
        public UpdateState State => _state;
        
        /// <summary>
        /// 更新可用事件
        /// </summary>
        public event Action<UpdateInfo> OnUpdateAvailable;
        
        /// <summary>
        /// 更新完成事件
        /// </summary>
        public event Action OnUpdateComplete;
        
        /// <summary>
        /// 更新错误事件
        /// </summary>
        public event Action<string> OnUpdateError;
        
        public override void OnInit()
        {
            base.OnInit();
            // 普通启动必须先执行代码槽回滚准备；但确认提交日志存在时不能调用 PrepareForLaunch，
            // 因为它会把 Pending 槽解释为“上次启动失败”并回滚。前滚确认延后到 LaunchFlow Step1.5，
            // 由内容事务恢复编排先确认代码槽成功，再允许 Catalog、配置和 version 继续前滚。
            if (!ContentRelease.IsCommitInProgress)
            {
                HotUpdateSlotManager.PrepareForLaunch();
            }
            else
            {
                GameLog.Warning("[HotUpdateManager] 检测到中断的确认提交，代码槽普通启动回滚已暂停，等待 Step1.5 前滚重放。");
            }
            _patchDownloader = new PatchDownloader();
            _fileVerifier = new FileVerifier();
            _storageCapacityProvider ??= new SystemStorageCapacityProvider();
            _storageBudgetPolicy ??= new StorageBudgetPolicy();
            _cacheCleaner ??= new HotUpdateCacheCleaner(
                isContentCommitInProgress: () => ContentRelease.IsCommitInProgress);
            GameLog.Log("[HotUpdateManager] 已初始化事务代码槽与强制验签链路。");
        }
        
        /// <summary>
        /// 检查更新
        /// </summary>
        /// <param name="updateUrl">更新服务器URL</param>
        /// <returns>更新信息</returns>
        public async UniTask<UpdateInfo> CheckUpdateAsync(
            string updateUrl,
            CancellationToken cancellationToken = default)
        {
            await _checkGate.WaitAsync(cancellationToken);
            _state = UpdateState.CheckingUpdate;
            try
            {
                Core.AppConfigAsset config = Core.AppConfig.Load();
                if (!UpdateSecurity.ValidateUpdateServerUrl(updateUrl, config?.AppEnv, out string urlRejectReason))
                    throw new InvalidDataException(urlRejectReason);
                if (!TrustedCdnRouteSet.TryCreate(
                        updateUrl,
                        config?.UpdateCdnEndpoints,
                        config?.AppEnv,
                        _cdnHealth,
                        out TrustedCdnRouteSet cdnRoutes,
                        out string cdnRejectReason))
                {
                    throw new InvalidDataException($"可信 CDN 配置无效：{cdnRejectReason}");
                }
                _patchDownloader ??= new PatchDownloader();

                UpdateInfo localVersion = await VersionManager.GetLocalVersionAsync();

                // 指针优先（目标设计 §3）：渠道根 current.json 是唯一可变对象，验签+准入后
                // 跳转到不可变正本清单；指针对象不存在（旧布局/迁移期）回退渠道根别名。
                // 指针存在但无效一律在解析方法内抛异常失败关闭，禁止靠回退绕过。
                ManifestSelection selection = await ResolveManifestViaPointerAsync(
                    cdnRoutes,
                    config,
                    cancellationToken);
                SignedDocumentDownload manifestDownload = await DownloadSignedDocumentAsync(
                    cdnRoutes,
                    selection.RelativePath,
                    "version_temp.json",
                    "version_temp.json.sig",
                    MaxManifestBytes,
                    config,
                    cancellationToken);
                if (!manifestDownload.Result.Success)
                {
                    throw new IOException(
                        $"下载或验证热更新清单失败：kind={manifestDownload.Result.FailureKind}, " +
                        $"reason={manifestDownload.Result.Reason}");
                }

                byte[] manifestBytes = manifestDownload.Bytes;
                string json = Encoding.UTF8.GetString(manifestBytes);

                // 只有原始字节验签通过后，才允许反序列化完整清单并执行版本、平台、渠道及文件集准入。
                UpdateInfo serverVersion = JsonSerializers.Shared.FromJson<UpdateInfo>(json);
                if (serverVersion == null)
                    throw new InvalidDataException("热更新清单反序列化失败。");
                if (!string.IsNullOrEmpty(selection.ExpectedReleaseId) &&
                    !string.Equals(
                        selection.ExpectedReleaseId,
                        serverVersion.ManifestId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"指针 ReleaseId 与正本清单 ManifestId 不一致：" +
                        $"pointer={selection.ExpectedReleaseId}, manifest={serverVersion.ManifestId}");
                }
                if (!UpdateSecurity.ValidateManifest(
                        serverVersion,
                        localVersion,
                        config?.AppEnv,
                        config?.AppChannel,
                        out string rejectReason))
                {
                    GameLog.Error($"[HotUpdateManager] 清单未通过安全准入：{rejectReason}");
                    _state = UpdateState.Error;
                    OnUpdateError?.Invoke(rejectReason);
                    return null;
                }

                // 保留原始文本而非重新序列化：签名覆盖的是这串字节，重排字段即失效。
                _verifiedManifestProof = new SlotSignatureProof
                {
                    KeyId = manifestDownload.KeyId,
                    Signature = manifestDownload.Signature,
                    ManifestJson = json,
                };

                VerifiedManifestEndpoint = manifestDownload.Endpoint;
                UpdateType updateType = VersionManager.DetermineUpdateType(localVersion, serverVersion);
                serverVersion.Type = updateType;
                if (!string.IsNullOrEmpty(serverVersion.MinCompatibleVersion) &&
                    !VersionManager.CheckCompatibility(Application.version, serverVersion.MinCompatibleVersion))
                {
                    serverVersion.ForceUpdate = true;
                    serverVersion.Type = UpdateType.FullUpdate;
                }

                if (serverVersion.Type != UpdateType.None)
                    OnUpdateAvailable?.Invoke(serverVersion);

                _state = UpdateState.None;
                return serverVersion;
            }
            catch (OperationCanceledException)
            {
                _state = UpdateState.None;
                throw;
            }
            catch (Exception ex)
            {
                GameLog.Error($"[HotUpdateManager] 检查更新失败：{ex}");
                _state = UpdateState.Error;
                OnUpdateError?.Invoke(ex.Message);
                return null;
            }
            finally
            {
                _checkGate.Release();
            }
        }
        
        /// <summary>
        /// 渠道根指针解析（目标设计 §3）：下载 current.json，验签并通过字段准入后返回不可变正本
        /// 清单相对路径；所有可信端点都不存在该指针时回退 version.json 别名（旧布局/迁移期兼容）。
        /// 指针存在但大小、验签或准入任一失败即抛异常失败关闭——被投毒的指针不能靠回退别名绕过。
        /// </summary>
        /// <param name="routes">只包含包内允许 Host 的可信 CDN 路由。</param>
        /// <param name="config">当前应用配置，用于渠道匹配与公钥环。</param>
        /// <param name="cancellationToken">检查生命周期取消令牌。</param>
        /// <returns>应当下载的清单相对路径，以及指针绑定的预期 ReleaseId。</returns>
        private async UniTask<ManifestSelection> ResolveManifestViaPointerAsync(
            TrustedCdnRouteSet routes,
            Core.AppConfigAsset config,
            CancellationToken cancellationToken)
        {
            SignedDocumentDownload pointerDownload = await DownloadSignedDocumentAsync(
                routes,
                "current.json",
                "current_temp.json",
                "current_temp.json.sig",
                MaxManifestBytes,
                config,
                cancellationToken,
                quarantineTransportFailures: false);
            if (!pointerDownload.Result.Success)
            {
                if (pointerDownload.Result.FailureKind != CdnFailureKind.Transport &&
                    pointerDownload.Result.FailureKind != CdnFailureKind.CircuitOpen)
                {
                    throw new CryptographicException(
                        $"current.json 指针下载或验签失败：kind={pointerDownload.Result.FailureKind}, " +
                        $"reason={pointerDownload.Result.Reason}");
                }

                GameLog.Log("[HotUpdateManager] 所有可信 CDN 均无可用 current.json 指针，回退 version.json 别名。");
                return new ManifestSelection("version.json", string.Empty);
            }

            byte[] pointerBytes = pointerDownload.Bytes;
            string json = Encoding.UTF8.GetString(pointerBytes);
            CurrentPointer pointer = JsonSerializers.Shared.FromJson<CurrentPointer>(json);
            if (!UpdateSecurity.ValidateCurrentPointer(pointer, config?.AppChannel, out string reason))
                throw new InvalidDataException($"指针未通过安全准入：{reason}");

            GameLog.Log($"[HotUpdateManager] 指针指向 releaseId={pointer.ReleaseId}，跳转不可变正本清单。");
            return new ManifestSelection(pointer.ManifestPath, pointer.ReleaseId);
        }

        /// <summary>
        /// 从可信 CDN 集合下载载荷（清单或指针）及同 Host 伴生签名，并校验 RSA-SHA256。
        /// 所有环境都必须按 KeyId 从客户端公钥环选择信任根，并对载荷原始字节验签；
        /// 公钥、签名文件缺失或签名不匹配一律失败，开发环境也不得绕过远程代码信任边界。
        /// </summary>
        /// 任一 Host 签名不匹配会隔离该 Host 并尝试下一可信端点；本地完全缺失信任根则立即失败关闭。
        private async UniTask<SignedDocumentDownload> DownloadSignedDocumentAsync(
            TrustedCdnRouteSet routes,
            string relativePath,
            string payloadTempName,
            string signatureTempName,
            long maxPayloadBytes,
            Core.AppConfigAsset config,
            CancellationToken cancellationToken,
            bool quarantineTransportFailures = true)
        {
            string payloadPath = Path.Combine(Application.temporaryCachePath, payloadTempName);
            string signaturePath = Path.Combine(Application.temporaryCachePath, signatureTempName);
            TrustedCdnEndpoint acceptedEndpoint = null;
            byte[] acceptedBytes = null;
            string acceptedSignature = null;
            string acceptedKeyId = null;
            var client = new TrustedCdnDownloadClient(routes, _patchDownloader);
            CdnDownloadResult result = await client.DownloadAsync(
                relativePath,
                payloadPath,
                async (route, downloadedPath, token) =>
                {
                    long length = FileStorages.Shared.GetFileSize(downloadedPath);
                    if (length <= 0 || length > maxPayloadBytes)
                    {
                        return CdnValidationResult.Failed(
                            CdnFailureKind.Integrity,
                            $"签名载荷大小非法：{length} 字节。");
                    }

                    byte[] payloadBytes = FileStorages.Shared.ReadBytes(downloadedPath);
                    ManifestKeyEnvelope envelope;
                    try
                    {
                        envelope = JsonSerializers.Shared.FromJson<ManifestKeyEnvelope>(
                            Encoding.UTF8.GetString(payloadBytes));
                    }
                    catch (Exception ex)
                    {
                        return CdnValidationResult.Failed(
                            CdnFailureKind.Integrity,
                            $"签名载荷信封无法解析：{ex.Message}");
                    }
                    if (envelope == null || string.IsNullOrWhiteSpace(envelope.KeyId))
                    {
                        return CdnValidationResult.Failed(
                            CdnFailureKind.Integrity,
                            "签名载荷缺少用于选择信任根的 KeyId。");
                    }

                    string publicKey = UpdateSecurity.ResolvePublicKey(
                        envelope.KeyId,
                        config?.UpdateManifestPublicKey,
                        config?.UpdateManifestPublicKeys);
                    if (string.IsNullOrWhiteSpace(publicKey))
                    {
                        bool hasAnyTrustRoot = !string.IsNullOrWhiteSpace(config?.UpdateManifestPublicKey) ||
                                               (config?.UpdateManifestPublicKeys != null &&
                                                config.UpdateManifestPublicKeys.Length > 0);
                        return CdnValidationResult.Failed(
                            hasAnyTrustRoot ? CdnFailureKind.Integrity : CdnFailureKind.Security,
                            $"未找到 KeyId={envelope.KeyId} 对应的包内验签公钥。");
                    }

                    TrustedCdnRoute signatureRoute = routes.ResolveForEndpoint(
                        route.Endpoint,
                        relativePath + UpdateSecurity.ManifestSignatureSuffix);
                    bool signatureDownloaded = await _patchDownloader.DownloadFileAsync(
                        signatureRoute.Url,
                        signaturePath,
                        forceRefresh: true,
                        cancellationToken: token);
                    if (!signatureDownloaded)
                    {
                        token.ThrowIfCancellationRequested();
                        return CdnValidationResult.Failed(
                            CdnFailureKind.Transport,
                            $"端点 {route.Endpoint.Name} 的伴生签名下载失败。");
                    }

                    long signatureLength = FileStorages.Shared.GetFileSize(signaturePath);
                    if (signatureLength <= 0 || signatureLength > MaxSignatureBytes)
                    {
                        return CdnValidationResult.Failed(
                            CdnFailureKind.Integrity,
                            $"签名文件大小非法：{signatureLength} 字节。");
                    }
                    if (!UpdateSecurity.VerifyManifestSignature(
                            payloadBytes,
                            FileStorages.Shared.ReadText(signaturePath),
                            publicKey))
                    {
                        return CdnValidationResult.Failed(
                            CdnFailureKind.Integrity,
                            "RSA-SHA256 伴生签名不匹配。");
                    }

                    acceptedEndpoint = route.Endpoint;
                    acceptedBytes = payloadBytes;
                    acceptedSignature = FileStorages.Shared.ReadText(signaturePath);
                    acceptedKeyId = envelope.KeyId;
                    return CdnValidationResult.Valid();
                },
                quarantineTransportFailures: quarantineTransportFailures,
                cancellationToken: cancellationToken);

            return new SignedDocumentDownload
            {
                Result = result,
                Bytes = acceptedBytes,
                Endpoint = acceptedEndpoint,
                Signature = acceptedSignature,
                KeyId = acceptedKeyId,
            };
        }

        /// <summary>
        /// 按 CodeVersion 下载完整代码槽快照；PatchFiles 必须与客户端程序集白名单完全一致并逐项携带 Size + SHA-256。
        /// </summary>
        public async UniTask<bool> DownloadCodePatchAsync(
            UpdateInfo serverVersion,
            UpdateInfo localVersion,
            string updateServerUrl,
            Action<float> onProgress = null,
            CancellationToken cancellationToken = default)
        {
            if (!VersionManager.ShouldUpdateCode(serverVersion, localVersion))
            {
                GameLog.Log("[HotUpdateManager] 代码版本一致，跳过补丁下载");
                return true;
            }

            if (!VersionManager.TryResolveCodePatchFiles(serverVersion, updateServerUrl, out var patchFiles))
                return false;

            Core.AppConfigAsset config = Core.AppConfig.Load();
            if (!TrustedCdnRouteSet.TryCreate(
                    updateServerUrl,
                    config?.UpdateCdnEndpoints,
                    config?.AppEnv,
                    _cdnHealth,
                    out TrustedCdnRouteSet cdnRoutes,
                    out string reason))
            {
                GameLog.Error($"[HotUpdateManager] 可信 CDN 配置无效，拒绝代码下载：{reason}");
                return false;
            }

            return await DownloadPatchInternalAsync(
                serverVersion,
                patchFiles,
                cdnRoutes,
                onProgress,
                cancellationToken);
        }

        /// <summary>
        /// 低层补丁下载入口（<b>internal，仅供框架内部与测试使用</b>）：直接按调用方给定的
        /// <see cref="PatchFile.Url"/> 单源下载，<b>不走可信 CDN 内容身份路由</b>（无 <see cref="TrustedContentIdentity"/>
        /// 绑定、无"URL 属于主更新根"校验、无多 CDN 故障熔断回退，见 ADR-005）。仅逐文件按已给 Size/SHA-256
        /// 校验完整性，但无法证明这些字段来自已验签清单。
        /// <para>
        /// 业务/热更代码<b>禁止</b>调用本入口——正式代码补丁必须走 <see cref="DownloadCodePatchAsync"/>：
        /// 它从 <c>AppConfig</c> 构建 <see cref="TrustedCdnRouteSet"/> 并以内容身份下载，Host 不参与信任判定。
        /// 本重载收 internal 是把"绕过可信路由"从公共 API 面移除（ADR-003 补遗方向），仅保留给存储/容量类
        /// 单测复用其安装事务路径。
        /// </para>
        /// </summary>
        /// <returns>是否全部下载并校验成功。</returns>
        internal async UniTask<bool> DownloadPatchAsync(
            UpdateInfo updateInfo,
            IReadOnlyList<PatchFile> patchFiles,
            Action<float> onProgress = null,
            CancellationToken cancellationToken = default)
        {
            return await DownloadPatchInternalAsync(
                updateInfo,
                patchFiles,
                cdnRoutes: null,
                onProgress,
                cancellationToken);
        }

        private async UniTask<bool> DownloadPatchInternalAsync(
            UpdateInfo updateInfo,
            IReadOnlyList<PatchFile> patchFiles,
            TrustedCdnRouteSet cdnRoutes,
            Action<float> onProgress,
            CancellationToken cancellationToken)
        {
            if (updateInfo == null || patchFiles == null || patchFiles.Count == 0)
            {
                _state = UpdateState.Error;
                return false;
            }

            await _installGate.WaitAsync(cancellationToken);
            _state = UpdateState.Downloading;
            string stagingDirectory = null;
            try
            {
                _patchDownloader ??= new PatchDownloader();
                _fileVerifier ??= new FileVerifier();
                long totalSize = VersionManager.CalculateTotalSize(patchFiles);
                _storageCapacityProvider ??= new SystemStorageCapacityProvider();
                _storageBudgetPolicy ??= new StorageBudgetPolicy();
                _cacheCleaner ??= new HotUpdateCacheCleaner(
                    isContentCommitInProgress: () => ContentRelease.IsCommitInProgress);
                StoragePreflightResult storage = StorageAdmission.Ensure(
                    _storageCapacityProvider,
                    _cacheCleaner,
                    HotUpdateSlotManager.StorageRootDirectory,
                    totalSize,
                    _storageBudgetPolicy);
                if (!storage.CanProceed)
                    throw new IOException(storage.Message);

                GameLog.Log($"[HotUpdateManager] {storage.Message}");
                stagingDirectory = HotUpdateSlotManager.PrepareStagingSlot(updateInfo);
                long completedSize = 0;

                for (int i = 0; i < patchFiles.Count; i++)
                {
                    PatchFile patch = patchFiles[i];
                    if (!UpdateSecurity.ValidateCodePatchFile(patch, out string rejectReason))
                        throw new InvalidDataException(rejectReason);

                    string savePath = HotUpdateSlotManager.GetSafeStagingFilePath(stagingDirectory, patch.FileName);
                    Action<float> patchProgress = progress =>
                    {
                        float totalProgress = totalSize > 0
                            ? (completedSize + progress * patch.Size) / totalSize
                            : (i + progress) / patchFiles.Count;
                        onProgress?.Invoke(totalProgress);
                    };

                    bool downloaded;
                    if (cdnRoutes == null)
                    {
                        downloaded = await _patchDownloader.DownloadFileAsync(
                            patch.Url,
                            savePath,
                            patchProgress,
                            forceRefresh: true,
                            cancellationToken: cancellationToken);
                        downloaded = downloaded && await _fileVerifier.VerifyPatchFileAsync(savePath, patch);
                    }
                    else
                    {
                        string identityRejectReason = null;
                        if (!cdnRoutes.TryGetPrimaryRelativePath(patch.Url, out string relativePath) ||
                            !TrustedContentIdentity.TryCreate(
                                updateInfo.ManifestId,
                                relativePath,
                                patch.Size,
                                patch.SHA256,
                                out TrustedContentIdentity identity,
                                out identityRejectReason))
                        {
                            throw new InvalidDataException(
                                $"补丁内容身份无法从已验签清单建立：{patch.FileName}, reason={identityRejectReason ?? "URL 不属于主更新根"}");
                        }

                        var client = new TrustedCdnDownloadClient(cdnRoutes, _patchDownloader);
                        CdnDownloadResult result = await client.DownloadAsync(
                            identity.RelativePath,
                            savePath,
                            (route, path, token) =>
                            {
                                bool valid = FileVerifier.VerifyPatchFile(path, patch, out string verifyReason);
                                return UniTask.FromResult(valid
                                    ? CdnValidationResult.Valid()
                                    : CdnValidationResult.Failed(CdnFailureKind.Integrity, verifyReason));
                            },
                            patchProgress,
                            cancellationToken: cancellationToken);
                        downloaded = result.Success;
                    }

                    if (!downloaded)
                        throw new InvalidDataException($"补丁下载或完整性校验失败：{patch.FileName}");

                    completedSize += patch.Size;
                }

                _state = UpdateState.Installing;
                if (!HotUpdateSlotManager.CommitStagingSlot(
                        updateInfo, stagingDirectory, _verifiedManifestProof, out string commitError))
                    throw new IOException(commitError);

                onProgress?.Invoke(1f);
                _state = UpdateState.Complete;
                return true;
            }
            catch (OperationCanceledException)
            {
                CleanupStagingDirectory(stagingDirectory);
                _state = UpdateState.None;
                throw;
            }
            catch (Exception ex)
            {
                GameLog.Error($"[HotUpdateManager] 事务补丁安装失败：{ex}");
                CleanupStagingDirectory(stagingDirectory);
                _state = UpdateState.Error;
                OnUpdateError?.Invoke(ex.Message);
                return false;
            }
            finally
            {
                _installGate.Release();
            }
        }

#if UNITY_INCLUDE_TESTS
        /// <summary>测试注入：模拟磁盘充足、不足与查询失败，不触碰开发机真实卷。</summary>
        internal void SetStoragePreflightForTests(
            IStorageCapacityProvider provider,
            StorageBudgetPolicy policy = null,
            IContentCacheCleaner cacheCleaner = null)
        {
            _storageCapacityProvider = provider ?? throw new ArgumentNullException(nameof(provider));
            _storageBudgetPolicy = policy ?? new StorageBudgetPolicy();
            _cacheCleaner = cacheCleaner;
        }
#endif
        
        /// <summary>
        /// 尽力清理由本次安装创建、但尚未提交为正式槽的 staging 目录。清理失败只记录告警，不能覆盖原始失败原因。
        /// </summary>
        private static void CleanupStagingDirectory(string stagingDirectory)
        {
            if (string.IsNullOrEmpty(stagingDirectory) || !Directory.Exists(stagingDirectory))
                return;
            try { Directory.Delete(stagingDirectory, true); }
            catch (Exception cleanupEx)
            {
                GameLog.Warning($"[HotUpdateManager] 清理 staging 目录失败：{cleanupEx.Message}");
            }
        }

        /// <summary>
        /// 加载 AOT 泛型补充元数据（须在 <see cref="LoadHotUpdateAssemblyAsync"/> 之前调用）。
        /// </summary>
        public async UniTask<bool> LoadMetadataAsync()
        {
            GameLog.Log("[HotUpdateManager] 开始加载 AOT 泛型补充元数据");
            try
            {
                return await HybridCLRMetadataLoader.LoadAllAsync();
            }
            catch (Exception ex)
            {
                GameLog.Error($"[HotUpdateManager] 加载元数据失败: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// 加载热更新程序集（IL2CPP 真机由 HybridCLR 接管 Assembly.Load）。
        /// <para>
        /// 多程序集按依赖顺序下发：本方法依次加载 <see cref="VersionManager.HotUpdateAssemblyFileNames"/>
        /// 列出的每个程序集——被依赖方在前（如协议目录 <c>GameProtocol.dll.bytes</c>、项目自有的
        /// 双端同源规则内核等），业务逻辑层 <c>HotUpdate.dll.bytes</c>（含 HotfixEntry）最后。
        /// 依赖程序集必须先于被依赖方完成 <see cref="Assembly.Load(byte[])"/>，
        /// 否则解释域加载 HotUpdate 时会因找不到依赖而失败。
        /// </para>
        /// <para>
        /// 双端同源程序集的修复约束：客户端侧 BUG 可经热更补丁下发修复；服务端侧同一程序集通常为
        /// <b>原生编译</b>（服务器工程直接引用），无法热更，须「重新编译 + 重新部署 + 停服维护重启」。
        /// 修复后两端必须按版本卡死配对（匹配时校验协议/数据版本一致），
        /// 避免一端已修、另一端未修导致双端裁定分叉。
        /// </para>
        /// </summary>
        /// <returns>有程序集取不到或缺入口程序集时返回 false。是否还能重来以 <see cref="AssemblyLoadStarted"/> 为准。</returns>
        /// <exception cref="InvalidOperationException">本进程已经装入过。</exception>
        public async UniTask<bool> LoadHotUpdateAssemblyAsync()
        {
            if (AssemblyLoadStarted)
                throw new InvalidOperationException("热更程序集已装入本进程，不能再次装入，只能重启进程。");

            GameLog.Log("[HotUpdateManager] 开始加载热更新程序集");

            try
            {
                // 先取齐再装入：读取失败时运行时还没有被触碰，回滚后可以重来。
                string[] fileNames = VersionManager.HotUpdateAssemblyFileNames;
                var loads = new List<Func<Assembly>>(fileNames.Length);
                foreach (string bytesFileName in fileNames)
                {
                    Func<Assembly> load = await PrepareAssemblyAsync(bytesFileName);
                    if (load == null)
                    {
                        GameLog.Error($"[HotUpdateManager] 取不到热更程序集: {bytesFileName}");
                        return false;
                    }
                    loads.Add(load);
                }

                // 装入中途抛异常时无从得知运行时登记到了哪一步，因此在第一次装入之前就置位。
                AssemblyLoadStarted = true;

                // 按依赖顺序逐个装入，确保被依赖程序集（协议目录等）先于引用它们的 HotUpdate 就绪。
                for (int i = 0; i < loads.Count; i++)
                {
                    Assembly assembly = loads[i]();
                    _loadedHotUpdateAssemblies.Add(assembly);
                    if (VersionManager.ToAssemblyName(fileNames[i]) == VersionManager.EntryHotUpdateAssemblyName)
                        _hotUpdateAssembly = assembly;

                    GameLog.Log($"[HotUpdateManager] 热更程序集加载成功: {assembly.FullName}");
                }

                if (_hotUpdateAssembly == null)
                {
                    GameLog.Error($"[HotUpdateManager] 未能定位热更入口程序集: {VersionManager.EntryHotUpdateAssemblyName}");
                    return false;
                }

                GameLog.Log($"[HotUpdateManager] 热更程序集全部加载完成，共 {_loadedHotUpdateAssemblies.Count} 个");
                return true;
            }
            catch (Exception ex)
            {
                GameLog.Error($"[HotUpdateManager] 加载热更新程序集失败: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// 取得一个热更程序集并返回装入动作；取不到时返回 null。只做读取，不触碰运行时，因此失败后可以重来。
        /// 编辑器里程序集已由 Unity 编译并加载，装入动作只是返回它；真机由 HybridCLR 接管 Assembly.Load，须先完成 <see cref="LoadMetadataAsync"/>。
        /// </summary>
        /// <param name="bytesFileName">程序集的 bytes 文件名。</param>
        internal virtual async UniTask<Func<Assembly>> PrepareAssemblyAsync(string bytesFileName)
        {
#if UNITY_EDITOR
            await UniTask.CompletedTask;
            string assemblyName = VersionManager.ToAssemblyName(bytesFileName);
            Assembly compiled = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == assemblyName);
            return compiled == null ? (Func<Assembly>)null : () => compiled;
#else
            byte[] dllBytes = await ReadHotUpdateDllBytesAsync(bytesFileName);
            return dllBytes == null || dllBytes.Length == 0 ? (Func<Assembly>)null : () => Assembly.Load(dllBytes);
#endif
        }

        /// <summary>读取指定热更 DLL：优先 persistent（已下载补丁），回退 StreamingAssets 首包。</summary>
        private static async UniTask<byte[]> ReadHotUpdateDllBytesAsync(string fileName)
        {
            if (HotUpdateSlotManager.TryGetActiveCodeVersion(out _))
            {
                if (!HotUpdateSlotManager.TryResolveActiveFile(fileName, out string activePath))
                    throw new FileNotFoundException($"活动代码槽缺少必需程序集，禁止回退并混用整包基线：{fileName}");
                return await FileStorages.Shared.ReadBytesAsync(activePath);
            }

            GameLog.Log($"[HotUpdateManager] 当前没有已验证活动槽，使用整包程序集基线：{fileName}");
            return await StreamingAssetsBytesReader.ReadAsync(fileName);
        }
        
        /// <summary>
        /// 调用业务热更入口。每个进程只能调用一次：入口会注册事件与钩子，失败时可能只注册了一半，再调一次就会重复。
        /// </summary>
        /// <exception cref="InvalidOperationException">本进程已经调用过业务入口，或入口程序集尚未装入。</exception>
        public virtual bool StartHotfix()
        {
            if (_hotfixStartInvoked)
                throw new InvalidOperationException("业务热更入口已调用过，不能再次启动，只能重启进程。");

            try
            {
                if (_hotUpdateAssembly == null)
                    throw new InvalidOperationException("热更新入口程序集尚未加载。");

                string entryTypeName = VersionManager.HotUpdateEntryTypeFullName;
                Type entryType = _hotUpdateAssembly.GetType(entryTypeName);
                if (entryType == null)
                    throw new MissingMemberException($"未找到热更新入口类型 {entryTypeName}。");

                object entryInstance = Activator.CreateInstance(entryType);
                MethodInfo startMethod = entryType.GetMethod("Start");
                if (startMethod == null)
                    throw new MissingMethodException(entryType.FullName, "Start");

                _hotfixStartInvoked = true;
                startMethod.Invoke(entryInstance, null);
                GameLog.Log("[HotUpdateManager] 热更新入口启动成功。");
                OnUpdateComplete?.Invoke();
                return true;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                HotUpdateSlotManager.MarkPendingSlotFailed(ex.InnerException.Message);
                OnUpdateError?.Invoke(ex.InnerException.Message);
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            catch (Exception ex)
            {
                HotUpdateSlotManager.MarkPendingSlotFailed(ex.Message);
                OnUpdateError?.Invoke(ex.Message);
                throw;
            }
        }

        public void ConfirmPendingUpdate() => HotUpdateSlotManager.ConfirmPendingSlot();

        /// <summary>
        /// 确认阶段崩溃恢复专用：幂等前滚代码槽，不得触发普通启动的 Pending 回滚逻辑。
        /// 仅由 LaunchFlow Step1.5 在内容事务确认 <c>CommitInProgress</c> 后调用。
        /// </summary>
        public void ReplayPendingCommitCodeSlot(ContentReleaseRecord record) =>
            HotUpdateSlotManager.ReplayPendingConfirmationForCommit(record);

        public void MarkPendingUpdateFailed(string reason) => HotUpdateSlotManager.MarkPendingSlotFailed(reason);

        // 内容发行事务：把代码槽、Addressables Catalog、配置数据库纳入统一确认边界。
        // 所有权边界：实例由本 Manager 独占持有，路径绑定当前 persistentDataPath 与整包版本。
        private ContentReleaseTransaction _contentRelease;

        /// <summary>
        /// 内容发行事务（Pending/Active/LKG 状态机）。
        /// LaunchFlow 在 Addressables 初始化前调用 PrepareForLaunch 执行恢复，
        /// 在任何内容安装前 BeginPending，在统一启动确认点 ConfirmPending。
        /// </summary>
        public ContentReleaseTransaction ContentRelease =>
            _contentRelease ??= new ContentReleaseTransaction(
                // 状态根目录与代码槽（FrameworkBase/HotUpdate）平级，按子系统隔离。
                Path.Combine(Application.persistentDataPath, "FrameworkBase", "ContentRelease"),
                Application.version,
                // Addressables 远端 Catalog 缓存的固定落点（com.unity.addressables，1.x 全系稳定）。
                Path.Combine(Application.persistentDataPath, "com.unity.addressables"),
                GameLog.Log,
                GameLog.Error);
        
        public override void OnShutdown()
        {
            base.OnShutdown();
            _hotUpdateAssembly = null;
            _loadedHotUpdateAssemblies.Clear();
            GameLog.Log("[HotUpdateManager] 热更新管理器关闭");
        }
    }
    
    /// <summary>
    /// 更新状态
    /// </summary>
    public enum UpdateState
    {
        None,              // 无状态
        CheckingUpdate,    // 检查更新中
        Downloading,       // 下载中
        Installing,        // 安装中
        Complete,          // 完成
        Error              // 错误
    }
}
