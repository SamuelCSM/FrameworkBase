using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.SceneManagement;
using Cysharp.Threading.Tasks;
using Framework.Performance;

namespace Framework
{
    /// <summary>
    /// 资源管理器
    /// 封装 Addressables，提供统一的资源加载接口和引用计数管理
    /// 
    /// 职责：
    ///   1. 初始化 Addressables 运行时
    ///   2. 检查并更新远端 Catalog（资源目录）
    ///   3. 按分组/标签计算并下载远端资源包
    ///   4. 提供带引用计数的异步加载 / 实例化 / 释放接口
    /// </summary>
    public partial class ResourceManager : Core.FrameworkComponent<ResourceManager>, IResourceService
    {
        /// <summary>
        /// 一份按 (地址, 资源类型) 加载的句柄及其引用计数。
        /// 同一地址可按不同类型加载出不同对象（图片地址按 Texture2D 取主资源、按 Sprite 取子资源），
        /// 只按地址缓存会让第二种类型命中第一种的结果、经类型转换得到 null。
        /// </summary>
        private sealed class AssetEntry
        {
            /// <summary>资源地址。</summary>
            public readonly string Address;
            /// <summary>加载时请求的资源类型，同地址不同类型各占一个条目。</summary>
            public readonly Type AssetType;
            /// <summary>Addressables 加载句柄；引用计数归零时释放。</summary>
            public readonly AsyncOperationHandle Handle;
            /// <summary>当前借出次数（含仍在等待加载完成的借用方）。</summary>
            public int RefCount;
            /// <summary>是否仍挂在 <see cref="_assetEntries"/> 索引中；加载失败后摘除，避免新调用方复用失败句柄。</summary>
            public bool Indexed;

            /// <summary>构造条目；引用计数由调用方随后经 AcquireEntry 递增。</summary>
            public AssetEntry(string address, Type assetType, AsyncOperationHandle handle)
            {
                Address = address;
                AssetType = assetType;
                Handle = handle;
            }
        }

        // 地址 → 该地址下按类型区分的句柄条目（仅统计 LoadAsset/LoadAssetAsync 加载的资源句柄）
        private readonly Dictionary<string, List<AssetEntry>> _assetEntries = new Dictionary<string, List<AssetEntry>>();

        // 地址 → 借出记录（每借出一次追加一次所属条目）。无类型的 ReleaseAsset(address) 按后进先出归还，
        // 使只知道地址的旧调用点在同地址多类型并存时仍能逐笔对账，不会少还或多还。
        private readonly Dictionary<string, List<AssetEntry>> _acquireOrder = new Dictionary<string, List<AssetEntry>>();

        // 实例引用计数字典（仅统计 InstantiateAsync 创建的实例，与资源句柄计数严格分离）
        // 分离原因：实例由 Addressables 自身的实例句柄独立管理生命周期，
        // 若与资源计数共用一个 key，会出现「ReleaseInstance 把计数减到 0、却不释放资源句柄条目」的泄漏。
        private Dictionary<string, int> _instanceCountByAddress = new Dictionary<string, int>();

        // 标签预加载句柄缓存（按 label 保留，供后续释放，避免句柄泄漏）
        private Dictionary<string, AsyncOperationHandle> _labelHandleCache = new Dictionary<string, AsyncOperationHandle>();

        // 实例化对象到地址的映射
        private Dictionary<GameObject, string> _instanceToAddress = new Dictionary<GameObject, string>();

        #region 生命周期

        public override void OnInit()
        {
            GameLog.Log("ResourceManager 初始化");
        }

        public override void OnUpdate(float deltaTime)
        {
            // 资源管理器不需要每帧更新
        }

        public override void OnShutdown()
        {
            // 先释放仍在跟踪的实例句柄，避免异常退出 / 未逐个 ReleaseInstance 时 Addressables 实例句柄泄漏。
            // 实例句柄由 Addressables 独立管理，必须走 ReleaseInstance；拷贝键集合后遍历，避免释放过程中修改字典。
            if (_instanceToAddress.Count > 0)
            {
                var instances = new List<GameObject>(_instanceToAddress.Keys);
                foreach (var instance in instances)
                {
                    if (instance != null)
                    {
                        Addressables.ReleaseInstance(instance);
                    }
                }
                GameLog.Log($"ResourceManager 关闭：释放残留实例 {instances.Count} 个");
            }

            // 清理所有资源：每个 (地址, 类型) 条目持有一个句柄，各释放一次
            foreach (List<AssetEntry> entries in _assetEntries.Values)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].Handle.IsValid())
                        Addressables.Release(entries[i].Handle);
                }
            }

            // 释放标签预加载句柄，避免泄漏
            foreach (var handle in _labelHandleCache.Values)
            {
                if (handle.IsValid())
                {
                    Addressables.Release(handle);
                }
            }

            _assetEntries.Clear();
            _acquireOrder.Clear();
            _labelHandleCache.Clear();
            _instanceCountByAddress.Clear();
            _instanceToAddress.Clear();

            GameLog.Log("ResourceManager 关闭");
        }

        #endregion


        #region 异步资源加载

        /// <summary>
        /// 异步借用资源并返回显式所有权 Lease。调用方必须 Dispose 返回值；取消某一等待者
        /// 不会中止同地址的共享底层加载，迟到结果会自动归还该等待者预占的引用。
        /// </summary>
        public UniTask<AssetLease<T>> LoadLeaseAsync<T>(
            string address,
            CancellationToken cancellationToken = default) where T : UnityEngine.Object
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AssetLeaseCoordinator.AcquireStartedAsync(
                address,
                LoadAssetAsync<T>(address),
                ReleaseAsset<T>,
                cancellationToken);
        }

        /// <summary>
        /// 查询地址是否存在可加载的资源位置。只查 Catalog 不加载资源本体、不进引用计数，
        /// 供「按候选链探测」类场景（如本地化资源回退）使用。
        /// 注意结果反映当前 Catalog：Catalog 热更后同一地址的存在性可能变化，调用方缓存需自行失效。
        /// </summary>
        public async UniTask<bool> ExistsAsync(string address)
        {
            if (string.IsNullOrEmpty(address))
                return false;

            var handle = Addressables.LoadResourceLocationsAsync(address);
            try
            {
                var locations = await handle.Task;
                return locations != null && locations.Count > 0;
            }
            catch (Exception e)
            {
                GameLog.Error($"ExistsAsync: 查询资源位置异常 - {address}, 错误: {e.Message}");
                return false;
            }
            finally
            {
                if (handle.IsValid())
                    Addressables.Release(handle);
            }
        }

        /// <summary>
        /// 异步加载资源并借出一次引用，用完须按同地址（推荐同类型）调用 <see cref="ReleaseAsset{T}(string)"/> 归还。
        /// 同一 (地址, 类型) 的并发请求共享一个底层句柄；不同类型各自加载，互不串用。
        /// </summary>
        /// <typeparam name="T">资源类型</typeparam>
        /// <param name="address">资源地址</param>
        /// <returns>加载的资源；地址为空、加载失败或异常时返回 null（此时不占引用）。</returns>
        public UniTask<T> LoadAssetAsync<T>(string address) where T : UnityEngine.Object
            => LoadAssetCoreAsync<T>(address, null);

        /// <summary>
        /// 异步加载资源（带进度回调）。语义同 <see cref="LoadAssetAsync{T}(string)"/>，
        /// 等待期间每帧回调一次进度，完成时补一次 1。
        /// </summary>
        public UniTask<T> LoadAssetAsync<T>(string address, Action<float> onProgress) where T : UnityEngine.Object
            => LoadAssetCoreAsync<T>(address, onProgress);

        /// <summary>
        /// 两个异步加载重载的共同实现：命中同类型条目则借出并等待其完成，否则新建句柄登记后等待。
        /// 失败时由把引用减到 0 的一方释放句柄，并发失败不会漏放。
        /// </summary>
        /// <param name="address">资源地址。</param>
        /// <param name="onProgress">进度回调；null 时直接 await 句柄任务，不逐帧轮询。</param>
        private async UniTask<T> LoadAssetCoreAsync<T>(string address, Action<float> onProgress) where T : UnityEngine.Object
        {
            if (string.IsNullOrEmpty(address))
            {
                GameLog.Error("LoadAssetAsync: address 不能为空");
                return null;
            }

            AssetEntry entry = FindEntry(address, typeof(T));
            bool created = entry == null;
            bool acquired = false;
            try
            {
                if (created)
                {
                    // 先建条目并立即入索引，供等待期间的并发调用复用，避免同类型重复加载
                    entry = new AssetEntry(address, typeof(T), Addressables.LoadAssetAsync<T>(address));
                    IndexEntry(entry);
                }
                AcquireEntry(entry);
                acquired = true;

                await WaitHandleAsync(entry.Handle, onProgress);

                T asset = entry.Handle.IsValid() ? entry.Handle.Result as T : null;
                if (asset == null)
                {
                    if (created) GameLog.Error($"LoadAssetAsync: 加载资源失败 - {address} <{typeof(T).Name}>");
                    // 失败条目先摘出索引，新调用方会重新发起加载；句柄由最后一个借用方归还时释放
                    UnindexEntry(entry);
                    ReleaseEntry(entry);
                    return null;
                }

                onProgress?.Invoke(1f);
                if (created) GameLog.Log($"LoadAssetAsync: 加载资源成功 - {address} <{typeof(T).Name}>");
                return asset;
            }
            catch (Exception e)
            {
                GameLog.Error($"LoadAssetAsync: 加载资源异常 - {address}, 错误: {e.Message}");
                // 句柄已借出时回滚本次引用，避免异常路径泄漏；尚未借出的新建条目只需摘出索引并释放句柄
                if (acquired)
                {
                    UnindexEntry(entry);
                    ReleaseEntry(entry);
                }
                else if (created && entry != null)
                {
                    UnindexEntry(entry);
                    if (entry.Handle.IsValid()) Addressables.Release(entry.Handle);
                }
                return null;
            }
        }

        /// <summary>等待句柄完成；有进度回调时逐帧轮询上报，否则直接 await 任务。</summary>
        private static async UniTask WaitHandleAsync(AsyncOperationHandle handle, Action<float> onProgress)
        {
            if (!handle.IsValid() || handle.IsDone) return;
            if (onProgress == null)
            {
                await handle.Task;
                return;
            }
            while (!handle.IsDone)
            {
                onProgress(handle.PercentComplete);
                await UniTask.Yield();
            }
        }

        #endregion

        #region 同步资源加载

        /// <summary>
        /// 同步加载资源（仅用于已预加载的资源）。命中同类型条目时直接借出；
        /// 未命中会阻塞主线程同步加载并告警。
        /// </summary>
        public T LoadAsset<T>(string address) where T : UnityEngine.Object
        {
            if (string.IsNullOrEmpty(address))
            {
                GameLog.Error("LoadAsset: address 不能为空");
                return null;
            }

            AssetEntry cachedEntry = FindEntry(address, typeof(T));
            if (cachedEntry != null)
            {
                // 命中的共享句柄可能仍在途（由某次 LoadAssetAsync 创建但未完成）：同步 API 无法 await，
                // 只能阻塞其完成再取值；仅在拿到可用资源时才借出，失败的共享句柄由其创建者路径回收。
                T cached = cachedEntry.Handle.IsDone
                    ? cachedEntry.Handle.Result as T
                    : cachedEntry.Handle.WaitForCompletion() as T;
                if (cached == null)
                    return null;
                AcquireEntry(cachedEntry);
                return cached;
            }

            GameLog.Warning($"LoadAsset: 资源未预加载，建议使用 LoadAssetAsync - {address}");

            // 同步加载（会阻塞主线程，不推荐）
            var handle = Addressables.LoadAssetAsync<T>(address);
            T asset = handle.WaitForCompletion();

            if (asset != null)
            {
                var entry = new AssetEntry(address, typeof(T), handle);
                IndexEntry(entry);
                AcquireEntry(entry);
            }
            else
            {
                // 加载失败：句柄不入索引，必须就地释放，否则同步失败路径会永久泄漏该句柄。
                if (handle.IsValid())
                    Addressables.Release(handle);
            }

            return asset;
        }

        #endregion

        #region GameObject 实例化

        /// <summary>
        /// 异步实例化 GameObject
        /// </summary>
        public async UniTask<GameObject> InstantiateAsync(string address, Transform parent = null)
        {
            if (string.IsNullOrEmpty(address))
            {
                GameLog.Error("InstantiateAsync: address 不能为空");
                return null;
            }

            try
            {
                var handle = Addressables.InstantiateAsync(address, parent);
                await handle.Task;
                GameObject instance = handle.Result;

                if (instance == null)
                {
                    GameLog.Error($"InstantiateAsync: 实例化失败 - {address}");
                    // 失败的实例句柄同样占着依赖包引用，不释放会让该地址所在 Bundle 永不卸载
                    if (handle.IsValid()) Addressables.Release(handle);
                    return null;
                }

                // 记录实例到地址的映射
                _instanceToAddress[instance] = address;

                // 增加实例计数（与资源句柄计数分离）
                AddInstanceRef(address);

                GameLog.Log($"InstantiateAsync: 实例化成功 - {address}");
                return instance;
            }
            catch (Exception e)
            {
                GameLog.Error($"InstantiateAsync: 实例化异常 - {address}, 错误: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// 异步实例化 GameObject（指定位置和旋转）
        /// </summary>
        public async UniTask<GameObject> InstantiateAsync(
            string address, 
            Vector3 position, 
            Quaternion rotation, 
            Transform parent = null)
        {
            if (string.IsNullOrEmpty(address))
            {
                GameLog.Error("InstantiateAsync: address 不能为空");
                return null;
            }

            try
            {
                var handle = Addressables.InstantiateAsync(address, position, rotation, parent);
                await handle.Task;
                GameObject instance = handle.Result;

                if (instance == null)
                {
                    GameLog.Error($"InstantiateAsync: 实例化失败 - {address}");
                    if (handle.IsValid()) Addressables.Release(handle);
                    return null;
                }

                _instanceToAddress[instance] = address;
                AddInstanceRef(address);

                GameLog.Log($"InstantiateAsync: 实例化成功 - {address}");
                return instance;
            }
            catch (Exception e)
            {
                GameLog.Error($"InstantiateAsync: 实例化异常 - {address}, 错误: {e.Message}");
                return null;
            }
        }

        #endregion

        #region 资源预加载

        /// <summary>
        /// 预加载批量并发度覆盖：&gt;0 时优先于设备分级映射直接生效；≤0 回退按
        /// <see cref="DeviceTierService.Tier"/> 经 <see cref="DeviceTierResourceTuning.PreloadConcurrency"/> 取值。
        /// 用于压测或项目已有自己的档位判断时手动钉死并发度。
        /// </summary>
        public int PreloadConcurrencyOverride { get; set; } = 0;

        /// <summary>
        /// 解析本次预加载的实际并发度：覆盖优先，否则按当前设备档位映射；
        /// 收敛到 [1, itemCount]——超过任务数只会空转 worker，低于 1 退化为串行。
        /// </summary>
        /// <param name="itemCount">本次待加载资源数（&gt;0）。</param>
        /// <returns>并发度，范围 [1, itemCount]。</returns>
        private int ResolvePreloadConcurrency(int itemCount)
        {
            int degree = PreloadConcurrencyOverride > 0
                ? PreloadConcurrencyOverride
                : DeviceTierResourceTuning.PreloadConcurrency(DeviceTierService.Tier);

            if (degree < 1) degree = 1;
            if (degree > itemCount) degree = itemCount;
            return degree;
        }

        /// <summary>
        /// 预加载资源列表，按设备档位限流并行：低端窄路保内存、高端多路提吞吐。
        /// 并发度由 <see cref="ResolvePreloadConcurrency"/> 决定（可经 <see cref="PreloadConcurrencyOverride"/> 覆盖）；
        /// 同一地址的并发请求由 <see cref="LoadAssetAsync{T}(string)"/> 的缓存去重兜底，不会重复加载。
        /// </summary>
        /// <param name="addresses">待预加载地址列表。</param>
        /// <param name="onProgress">进度回调（0~1），按已完成数递增，主线程回调。</param>
        public async UniTask PreloadAssetsAsync(List<string> addresses, Action<float> onProgress = null)
        {
            if (addresses == null || addresses.Count == 0)
            {
                GameLog.Warning("PreloadAssetsAsync: 预加载列表为空");
                return;
            }

            int totalCount = addresses.Count;
            int concurrency = ResolvePreloadConcurrency(totalCount);

            if (concurrency <= 1)
            {
                // 低端档或单资源：串行加载，内存峰值最小、无并发歧义（保持原语义）。
                int loadedCount = 0;
                foreach (var address in addresses)
                {
                    await LoadAssetAsync<UnityEngine.Object>(address);
                    loadedCount++;
                    onProgress?.Invoke((float)loadedCount / totalCount);
                }
            }
            else
            {
                // 按设备档位限流的并行预加载：concurrency 个 worker 共享游标领取地址，
                // 同时在途的 Addressables 加载不超过 concurrency，兼顾吞吐与内存/IO 峰值。
                // UniTask 为主线程协作式调度：worker 仅在 await 处交错，游标领取（读 nextIndex→自增）
                // 之间无 await、不会被抢占，故无需锁；真正并行的是底层 Addressables 异步操作。
                int nextIndex = 0;
                int completedCount = 0;

                async UniTask RunWorkerAsync()
                {
                    while (true)
                    {
                        int i = nextIndex;
                        if (i >= totalCount) return;
                        nextIndex = i + 1;

                        await LoadAssetAsync<UnityEngine.Object>(addresses[i]);

                        completedCount++;
                        onProgress?.Invoke((float)completedCount / totalCount);
                    }
                }

                var workers = new List<UniTask>(concurrency);
                for (int w = 0; w < concurrency; w++)
                    workers.Add(RunWorkerAsync());
                await UniTask.WhenAll(workers);
            }

            GameLog.Log($"PreloadAssetsAsync: 预加载完成，共 {totalCount} 个资源（并发 {concurrency}）");
        }

        /// <summary>
        /// 通过标签预加载资源
        /// </summary>
        public async UniTask PreloadAssetsByLabelAsync(string label, Action<float> onProgress = null)
        {
            if (string.IsNullOrEmpty(label))
            {
                GameLog.Error("PreloadAssetsByLabelAsync: label 不能为空");
                return;
            }

            // 已预加载过该标签：跳过，避免重复加载产生第二个无法释放的句柄
            if (_labelHandleCache.ContainsKey(label))
            {
                GameLog.Warning($"PreloadAssetsByLabelAsync: 标签 '{label}' 已预加载，跳过");
                onProgress?.Invoke(1f);
                return;
            }

            try
            {
                var handle = Addressables.LoadAssetsAsync<UnityEngine.Object>(label, null);

                while (!handle.IsDone)
                {
                    onProgress?.Invoke(handle.PercentComplete);
                    await UniTask.Yield();
                }

                if (handle.Status != AsyncOperationStatus.Succeeded)
                {
                    GameLog.Error($"PreloadAssetsByLabelAsync: 预加载标签失败 - {label}: {handle.OperationException?.Message}");
                    if (handle.IsValid()) Addressables.Release(handle);
                    return;
                }

                // 保留句柄供后续 ReleaseAssetsByLabel / OnShutdown 释放，避免永久泄漏
                _labelHandleCache[label] = handle;

                var assets = handle.Result;
                GameLog.Log($"PreloadAssetsByLabelAsync: 预加载标签 '{label}' 完成，共 {assets.Count} 个资源");

                onProgress?.Invoke(1f);
            }
            catch (Exception e)
            {
                GameLog.Error($"PreloadAssetsByLabelAsync: 预加载标签异常 - {label}, 错误: {e.Message}");
            }
        }

        #endregion

        #region 资源释放

        /// <summary>
        /// 按地址归还一次资源引用。同地址只有一种类型在借时与按类型归还等价；
        /// 多种类型并存时按借出顺序后进先出归还，总次数始终对得上。能拿到类型时优先用 <see cref="ReleaseAsset{T}(string)"/>。
        /// </summary>
        public void ReleaseAsset(string address)
        {
            if (string.IsNullOrEmpty(address)) return;
            if (!_acquireOrder.TryGetValue(address, out List<AssetEntry> order) || order.Count == 0)
            {
                GameLog.Warning($"ReleaseAsset: 地址没有可归还的引用 - {address}");
                return;
            }
            ReleaseEntry(order[order.Count - 1]);
        }

        /// <summary>按 (地址, 类型) 精确归还一次资源引用，与 <see cref="LoadAssetAsync{T}(string)"/> 一一对应。</summary>
        /// <typeparam name="T">借出时的资源类型。</typeparam>
        /// <param name="address">资源地址。</param>
        public void ReleaseAsset<T>(string address) where T : UnityEngine.Object
            => ReleaseAsset(address, typeof(T));

        /// <summary>按 (地址, 类型) 精确归还一次资源引用；供只在运行期持有 <see cref="Type"/> 的调用方（如资源作用域）使用。</summary>
        /// <param name="address">资源地址。</param>
        /// <param name="assetType">借出时的资源类型；为 null 时退化为按地址归还。</param>
        public void ReleaseAsset(string address, Type assetType)
        {
            if (assetType == null)
            {
                ReleaseAsset(address);
                return;
            }
            if (string.IsNullOrEmpty(address)) return;

            // 先找索引内的条目；加载失败已摘出索引但仍有借用方的条目只能从借出记录里找
            AssetEntry entry = FindEntry(address, assetType) ?? FindAcquired(address, assetType);
            if (entry == null)
            {
                GameLog.Warning($"ReleaseAsset: 没有可归还的引用 - {address} <{assetType.Name}>");
                return;
            }
            ReleaseEntry(entry);
        }

        /// <summary>
        /// 释放通过 <see cref="PreloadAssetsByLabelAsync"/> 预加载的某个标签的全部资源。
        /// </summary>
        /// <param name="label">资源标签。</param>
        public void ReleaseAssetsByLabel(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return;
            }

            if (_labelHandleCache.TryGetValue(label, out var handle))
            {
                if (handle.IsValid())
                {
                    Addressables.Release(handle);
                }
                _labelHandleCache.Remove(label);
                GameLog.Log($"ReleaseAssetsByLabel: 释放标签资源 - {label}");
            }
        }

        /// <summary>
        /// 释放实例化的 GameObject
        /// </summary>
        public void ReleaseInstance(GameObject instance)
        {
            if (instance == null)
            {
                return;
            }

            // 查找对应的地址
            if (_instanceToAddress.TryGetValue(instance, out var address))
            {
                _instanceToAddress.Remove(instance);
                RemoveInstanceRef(address);

                // 释放实例（实例句柄由 Addressables 独立管理，与资源句柄无关）
                Addressables.ReleaseInstance(instance);

                GameLog.Log($"ReleaseInstance: 释放实例 - {address}");
            }
            else
            {
                GameLog.Warning($"ReleaseInstance: 实例不是通过 ResourceManager 创建的");
                UnityEngine.Object.Destroy(instance);
            }
        }

        #endregion

        #region 引用计数管理

        /// <summary>在索引中查找指定 (地址, 类型) 的条目；未找到返回 null。</summary>
        private AssetEntry FindEntry(string address, Type assetType)
        {
            if (!_assetEntries.TryGetValue(address, out List<AssetEntry> entries)) return null;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].AssetType == assetType) return entries[i];
            }
            return null;
        }

        /// <summary>在借出记录中从后往前查找指定类型的条目，覆盖已摘出索引但仍被借用的失败条目。</summary>
        private AssetEntry FindAcquired(string address, Type assetType)
        {
            if (!_acquireOrder.TryGetValue(address, out List<AssetEntry> order)) return null;
            for (int i = order.Count - 1; i >= 0; i--)
            {
                if (order[i].AssetType == assetType) return order[i];
            }
            return null;
        }

        /// <summary>把条目挂入索引，使后续同类型请求可复用其句柄。</summary>
        private void IndexEntry(AssetEntry entry)
        {
            if (!_assetEntries.TryGetValue(entry.Address, out List<AssetEntry> entries))
            {
                entries = new List<AssetEntry>(1);
                _assetEntries[entry.Address] = entries;
            }
            entries.Add(entry);
            entry.Indexed = true;
        }

        /// <summary>把条目摘出索引（不动引用计数与句柄）；幂等。</summary>
        private void UnindexEntry(AssetEntry entry)
        {
            if (!entry.Indexed) return;
            entry.Indexed = false;
            if (!_assetEntries.TryGetValue(entry.Address, out List<AssetEntry> entries)) return;
            entries.Remove(entry);
            if (entries.Count == 0) _assetEntries.Remove(entry.Address);
        }

        /// <summary>借出一次：引用计数加一，并在该地址的借出记录末尾登记。</summary>
        private void AcquireEntry(AssetEntry entry)
        {
            entry.RefCount++;
            if (!_acquireOrder.TryGetValue(entry.Address, out List<AssetEntry> order))
            {
                order = new List<AssetEntry>(1);
                _acquireOrder[entry.Address] = order;
            }
            order.Add(entry);
        }

        /// <summary>
        /// 归还一次：引用计数减一并划掉一笔借出记录；归零时摘出索引并释放底层句柄。
        /// 谁把引用减到 0 谁释放，失败与成功路径共用这一处，并发场景下句柄恰好释放一次。
        /// </summary>
        private void ReleaseEntry(AssetEntry entry)
        {
            if (entry.RefCount <= 0) return;
            entry.RefCount--;

            if (_acquireOrder.TryGetValue(entry.Address, out List<AssetEntry> order))
            {
                int index = order.LastIndexOf(entry);
                if (index >= 0) order.RemoveAt(index);
                if (order.Count == 0) _acquireOrder.Remove(entry.Address);
            }

            if (entry.RefCount > 0) return;

            UnindexEntry(entry);
            if (entry.Handle.IsValid())
                Addressables.Release(entry.Handle);
            GameLog.Log($"ReleaseAsset: 释放资源 - {entry.Address} <{entry.AssetType.Name}>");
        }

        /// <summary>
        /// 增加实例计数（仅用于 InstantiateAsync 创建的实例）
        /// </summary>
        private void AddInstanceRef(string address)
        {
            _instanceCountByAddress.TryGetValue(address, out int count);
            _instanceCountByAddress[address] = count + 1;
        }

        /// <summary>
        /// 减少实例计数（仅用于 ReleaseInstance）
        /// </summary>
        private void RemoveInstanceRef(string address)
        {
            if (!_instanceCountByAddress.TryGetValue(address, out int count))
            {
                return;
            }

            count--;
            if (count <= 0)
            {
                _instanceCountByAddress.Remove(address);
            }
            else
            {
                _instanceCountByAddress[address] = count;
            }
        }

        /// <summary>
        /// 获取地址的资源引用计数（该地址下全部类型的借出次数之和，仅 LoadAsset/LoadAssetAsync 加载的资源句柄）
        /// </summary>
        public int GetReferenceCount(string address)
        {
            return _acquireOrder.TryGetValue(address, out List<AssetEntry> order) ? order.Count : 0;
        }

        /// <summary>
        /// 获取实例计数（仅 InstantiateAsync 创建、尚未 ReleaseInstance 的实例数）
        /// </summary>
        public int GetInstanceCount(string address)
        {
            return _instanceCountByAddress.TryGetValue(address, out var count) ? count : 0;
        }

        #endregion

        #region 资源作用域

        /// <summary>
        /// 创建资源作用域：按 场景/阶段/功能 划定生命周期，Dispose 时归还全部借出，
        /// 业务不再逐个对账 Release。用法见 Resource/RESOURCE_SCOPE_GUIDE.md。
        /// </summary>
        /// <param name="name">作用域名（诊断用，建议用阶段/场景名）。</param>
        public ResourceScope CreateScope(string name)
        {
            return new ResourceScope(this, name);
        }

        #endregion

        #region 诊断信息（性能 HUD / 泄漏排查用）

        /// <summary>存活的资源句柄数（LoadAsset 系加载、尚未释放到 0 的地址数）。</summary>
        public int LiveAssetHandleCount
        {
            get
            {
                int total = 0;
                foreach (List<AssetEntry> entries in _assetEntries.Values) total += entries.Count;
                return total;
            }
        }

        /// <summary>存活的实例数（InstantiateAsync 创建、尚未 ReleaseInstance）。</summary>
        public int LiveInstanceCount => _instanceToAddress.Count;

        /// <summary>存活的标签预加载句柄数。</summary>
        public int LiveLabelHandleCount => _labelHandleCache.Count;

        #endregion

        #region 调试信息

        /// <summary>
        /// 打印所有已加载资源的信息
        /// </summary>
        public void PrintLoadedAssets()
        {
            GameLog.Log("=== 已加载资源列表 ===");
            foreach (List<AssetEntry> entries in _assetEntries.Values)
            {
                foreach (AssetEntry entry in entries)
                    GameLog.Log($"  [资源] {entry.Address} <{entry.AssetType.Name}> - 引用计数: {entry.RefCount}");
            }
            foreach (var kvp in _instanceCountByAddress)
            {
                GameLog.Log($"  [实例] {kvp.Key} - 实例计数: {kvp.Value}");
            }
            GameLog.Log($"总计: 资源句柄 {LiveAssetHandleCount} 个 / 实例地址 {_instanceCountByAddress.Count} 个");
        }

        #endregion
    }
}
