using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Framework.Core;
using Framework.Serialization;
using Framework.Storage;

namespace Framework.Save
{
    /// <summary>
    /// L1 本地存档管理器，按账号、类型和槽位隔离读写，管理备份和失败文件的留存。
    /// <para>
    /// 默认使用访客目录。登录后用 <see cref="SetCurrentUser"/> 切换账号，退出时调用 <see cref="ClearCurrentUser"/>。
    /// 轻量偏好由全局 <see cref="PlayerPrefs"/> 保存，不随账号切换。
    /// </para>
    /// <para>
    /// 需要判断数据来源或是否重试时使用 <see cref="LoadWithStatusAsync{T}"/>。
    /// <see cref="LoadAsync{T}"/> 只返回数据，无档或读取失败时返回新实例。
    /// </para>
    /// </summary>
    public class SaveManager : Singleton<SaveManager>, ISaveService
    {
        // ── 当前账号 ─────────────────────────────────────────────────────────

        /// <summary>未登录时的账号目录名。框架保留值，不经规约，故不会与任何真实账号规约结果相同。</summary>
        private const string GuestUserId = "guest";

        /// <summary>规约后账号 ID 的可读前缀长度上限，用于封顶目录名与整条存档路径长度。</summary>
        private const int MaxUserIdPrefixLength = 32;

        private string _currentUserId = GuestUserId;

        // ── 按档案文件路径的串行化锁 ─────────────────────────────────────────
        // Key = 完整存档路径（已含账号/类型/slot），保证同一档案的读/写互斥，
        // 避免并发 SaveAsync 的 .tmp→备份→Move 交错损坏，以及读撞上「删主档到 Move」的空窗。
        // 不同档案各自独立锁，互不阻塞。
        // 带引用计数：条目在最后一个使用者释放后移出字典。slot 由业务任意传值，
        // 只增不删的字典会随游玩时长单向增长。
        private readonly Dictionary<string, FileLockEntry> _fileLocks = new Dictionary<string, FileLockEntry>();

        /// <summary>_fileLocks 自身的短临界区锁，只保护字典结构与引用计数，不覆盖任何文件 IO。</summary>
        private readonly object _fileLocksGate = new object();

        /// <summary>
        /// 在途写档令牌表：记录当前正在等待锁或写入磁盘的存档操作，
        /// 供删除操作按作用域（单档 / 单账号 / 全设备）精准作废对应的在途写入，避免误伤无关存档。
        /// </summary>
        private readonly HashSet<InFlightSaveToken> _inFlightSaves = new HashSet<InFlightSaveToken>();

        /// <summary>_inFlightSaves 自身的短临界区锁，不覆盖任何文件 IO。</summary>
        private readonly object _inFlightSavesGate = new object();

        /// <summary>
        /// 存档物理 IO 与删除的互斥：读写文件持共享锁（不同档案仍可并行），删除持独占锁。
        /// 目录递归删除与正在打开、改名的文件重叠时，删除方会因占用失败，写入方会因目录消失失败。
        /// <para>
        /// 只允许包住一段同步文件 IO，<b>绝不跨 await</b>：持有者因此不依赖主线程即可释放，
        /// 主线程删除只会等完已经开始的那几次磁盘操作，不会死锁。
        /// </para>
        /// </summary>
        private readonly ReaderWriterLockSlim _saveIoLock = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);

        // 见 ADR-022。主档和备份按各自完整路径登记，不依赖读写结束后就回收的档案锁条目。
        // 不同档案可并行操作，仅在访问集合时锁住集合，绝不在集合锁内做 IO。
        private readonly HashSet<string> _pendingPreservation = new HashSet<string>(StringComparer.Ordinal);
        private const int MaxPreservedCopies = 3;

        /// <summary>单次在途写档的作废跟踪令牌，绑定该次写入所属账号与目标主档路径。</summary>
        private sealed class InFlightSaveToken
        {
            /// <summary>发起写档时的账号标识。</summary>
            public readonly string UserId;

            /// <summary>本次写档的目标主档绝对路径。</summary>
            public readonly string SavePath;

            /// <summary>是否已被匹配作用域的删除操作作废。</summary>
            public bool Invalidated;

            /// <summary>构造在途写档令牌。</summary>
            /// <param name="userId">发起写档时的账号标识。</param>
            /// <param name="savePath">本次写档的目标主档绝对路径。</param>
            public InFlightSaveToken(string userId, string savePath)
            {
                UserId = userId;
                SavePath = savePath;
            }
        }

        /// <summary>登记一次在途写档操作，供后续删除按作用域精准判定是否需要作废。</summary>
        /// <param name="userId">发起写档时的账号标识。</param>
        /// <param name="savePath">本次写档的目标主档绝对路径。</param>
        /// <returns>本次写档对应的跟踪令牌。</returns>
        private InFlightSaveToken RegisterInFlightSave(string userId, string savePath)
        {
            var token = new InFlightSaveToken(userId, savePath);
            lock (_inFlightSavesGate)
            {
                _inFlightSaves.Add(token);
            }
            return token;
        }

        /// <summary>注销已结束的在途写档令牌，避免跟踪集合残留。</summary>
        /// <param name="token">本次写档对应的跟踪令牌。</param>
        private void UnregisterInFlightSave(InFlightSaveToken token)
        {
            lock (_inFlightSavesGate)
            {
                _inFlightSaves.Remove(token);
            }
        }

        /// <summary>查询指定在途写档是否已被匹配作用域的删除操作作废。</summary>
        /// <param name="token">待检查的在途写档令牌。</param>
        /// <returns>已被作废返回 true。</returns>
        private bool IsSaveInvalidated(InFlightSaveToken token)
        {
            lock (_inFlightSavesGate)
            {
                return token.Invalidated;
            }
        }

        /// <summary>作废指向指定主档路径的全部在途写档，不影响其他槽位或其他类型的存档写入。</summary>
        /// <param name="savePath">被删除的主档绝对路径。</param>
        private void InvalidateInFlightSavesByPath(string savePath)
        {
            lock (_inFlightSavesGate)
            {
                foreach (InFlightSaveToken token in _inFlightSaves)
                {
                    if (string.Equals(token.SavePath, savePath, StringComparison.Ordinal))
                        token.Invalidated = true;
                }
            }
        }

        /// <summary>作废指定账号下的全部在途写档，不影响其他账号的存档写入。</summary>
        /// <param name="userId">被整体删除的账号标识。</param>
        private void InvalidateInFlightSavesByUser(string userId)
        {
            lock (_inFlightSavesGate)
            {
                foreach (InFlightSaveToken token in _inFlightSaves)
                {
                    if (string.Equals(token.UserId, userId, StringComparison.Ordinal))
                        token.Invalidated = true;
                }
            }
        }

        /// <summary>作废当前所有账号、所有槽位的全部在途写档。</summary>
        private void InvalidateAllInFlightSaves()
        {
            lock (_inFlightSavesGate)
            {
                foreach (InFlightSaveToken token in _inFlightSaves)
                    token.Invalidated = true;
            }
        }

        /// <summary>带引用计数的档案锁条目。计数为 0 表示无人持有也无人等待，可以安全移出字典。</summary>
        private sealed class FileLockEntry
        {
            /// <summary>该档案的串行化信号量。</summary>
            public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);

            /// <summary>当前持有或等待该锁的操作数，只在 <see cref="_fileLocksGate"/> 内读写。</summary>
            public int RefCount;
        }

        /// <summary>
        /// 取得档案锁条目并登记引用。必须在 <c>WaitAsync</c> <b>之前</b>调用：
        /// 先登记引用，等待中的操作才不会被并发的释放路径把条目回收掉。
        /// </summary>
        /// <param name="path">完整存档路径。</param>
        /// <returns>已登记引用的锁条目，用完须交给 <see cref="ReleaseFileLock"/>。</returns>
        private FileLockEntry AcquireFileLock(string path)
        {
            lock (_fileLocksGate)
            {
                if (!_fileLocks.TryGetValue(path, out FileLockEntry entry))
                {
                    entry = new FileLockEntry();
                    _fileLocks[path] = entry;
                }
                entry.RefCount++;
                return entry;
            }
        }

        /// <summary>
        /// 释放档案锁并回收无人使用的条目。
        /// </summary>
        /// <param name="path">完整存档路径。</param>
        /// <param name="entry">与 <paramref name="path"/> 对应的锁条目。</param>
        private void ReleaseFileLock(string path, FileLockEntry entry)
        {
            entry.Semaphore.Release();
            lock (_fileLocksGate)
            {
                entry.RefCount--;
                // 只回收字典里仍然是同一实例的条目：并发路径可能已经换过新实例。
                if (entry.RefCount == 0 &&
                    _fileLocks.TryGetValue(path, out FileLockEntry current) &&
                    ReferenceEquals(current, entry))
                {
                    _fileLocks.Remove(path);
                    entry.Semaphore.Dispose();
                }
            }
        }

        /// <summary>
        /// 当前账号 ID（只读）。未登录时为 "guest"。
        /// </summary>
        public string CurrentUserId => _currentUserId;

#if UNITY_INCLUDE_TESTS
        /// <summary>
        /// 仅供本仓库测试断言档案锁条目已被回收（读写结束后应为 0）。正式 Player 不编译该入口。
        /// </summary>
        internal int TrackedFileLockCount
        {
            get { lock (_fileLocksGate) return _fileLocks.Count; }
        }
#endif

        /// <summary>
        /// 登录成功后调用，切换存档目录到该账号。
        /// userId 会被规约为「可读前缀 + 原值短哈希」（见 <see cref="CanonicalUserId"/>），
        /// 既防路径注入，也保证不同账号不会落到同一目录。
        /// 账号切换时再次调用即可，无需手动清理旧状态。
        /// </summary>
        /// <param name="userId">外部账号 ID（服务端下发的原始值）。为 null 或空白时保持 guest。</param>
        public void SetCurrentUser(string userId)
        {
            string canonical = CanonicalUserId(userId);
            if (canonical == null)
            {
                GameLog.Warning("[SaveManager] SetCurrentUser: userId 无效，保持 guest");
                return;
            }
            _currentUserId = canonical;
            GameLog.Log($"[SaveManager] 当前账号已切换 → {_currentUserId}");
        }

        /// <summary>
        /// 退出登录，切回 guest 目录。
        /// </summary>
        public void ClearCurrentUser()
        {
            _currentUserId = GuestUserId;
            GameLog.Log("[SaveManager] 已退出账号，切回 guest 目录");
        }

        // ── 磁盘封包格式 ─────────────────────────────────────────────────────
        // 完整性方案：只接受 hmac256c —— HMAC-SHA256 覆盖
        // 「认证头(方案 m + 版本 v + 账号 + 存档类型全名 + 槽位) + 密文」。
        // 认证头里的这几项合起来就是"这份密文属于谁的哪个档"，缺一即可被搬运：
        //   · 不绑账号 → 同设备上把 A 的存档文件拷进 B 的目录即可整份冒用；
        //   · 不绑类型与槽位 → 同一账号内跨槽、跨存档类型互拷，可用低价值档覆盖高价值档；
        //   · 不绑方案与版本 → 元数据可被篡改，或降级到更弱的完整性方案。
        // 只认单一方案、不做兼容读取：多接受一种旧方案就多一条降级攻击路径。
        private const string MacSchemeContextBound = "hmac256c";

        [Serializable]
        private class SaveEnvelope
        {
            public int    v;   // 存档时的 dataVersion；已纳入 MAC 认证，篡改会导致校验失败
            public string h;   // 完整性码：HMAC-SHA256(认证头 + 密文) 的十六进制
            public string d;   // Base64(IV + AES ciphertext)
            public string m;   // 完整性方案标识；已纳入 MAC 认证，只接受 hmac256c
        }

        /// <summary>
        /// 注入存档主密钥来源（默认绑定本设备，存档不可跨设备）。
        /// 需在任何读写存档之前调用——例如登录拿到账号/服务端下发密钥后。
        /// 注意：更换密钥来源会使此前用旧来源加密的存档无法解密，需配合迁移策略。
        /// </summary>
        public void SetSaveKeyProvider(ISaveKeyProvider provider)
            => AesHelper.SetKeyProvider(provider);

        /// <summary>
        /// 设置本项目的域分隔 Salt（建议用包名，如 com.yourcompany.yourgame）。
        /// 需在任何读写存档之前调用——通常放在启动流程里，早于第一次读档。
        ///
        /// 为什么必须设：默认主密钥种子是 <c>deviceUniqueIdentifier</c>，同一台设备上
        /// 两个 FrameworkBase 产品拿到的种子完全相同，全靠此 Salt 把派生密钥分开。
        /// 不设则沿用框架兜底值，兄弟产品会派生出同一把存档密钥。
        /// 注意：上线后再改 Salt 会使既有存档全部无法解密，须配合迁移策略。
        /// </summary>
        /// <param name="salt">项目级唯一串，不得为空白。</param>
        /// <exception cref="ArgumentException">salt 为 null 或全空白时抛出。</exception>
        public void SetSaveSalt(string salt)
            => AesHelper.SetAppSalt(salt);

        // ── 路径 ─────────────────────────────────────────────────────────────
        // 目录结构：{persistentDataPath}/saves/{userId}/{TypeName}_{slot}.sav
        private string UserDir => Path.Combine(Application.persistentDataPath, "saves", $"u_{_currentUserId}");

        /// <summary>
        /// 存档文件名：<c>短类型名_类型全名短哈希_槽位.sav</c>。
        /// 只用短类型名会让不同命名空间下的同名 SaveData 共用一个文件、互相覆盖；
        /// 直接用全名则路径又长又带点号，故保留短名可读性、由哈希提供唯一性。
        /// 哈希取 FullName 而非 AssemblyQualifiedName：后者随程序集改名而变，会让既有存档失联。
        /// </summary>
        /// <typeparam name="T">存档数据类型。</typeparam>
        /// <param name="slot">槽位。</param>
        /// <returns>该类型该槽位的文件名（不含目录）。</returns>
        private static string SlotFileName<T>(int slot) where T : SaveData
            => $"{typeof(T).Name}_{ShortHash(typeof(T).FullName)}_{slot}.sav";

        private string SlotPath<T>(int slot) where T : SaveData
            => Path.Combine(UserDir, SlotFileName<T>(slot));

        private static string BackupPath(string savePath) => savePath + ".bak";

#if UNITY_INCLUDE_TESTS
        /// <summary>
        /// 仅供本仓库测试定位真实落盘路径。测试自行拼命名规则会与实现漂移，
        /// 改名规则时那种测试要么假通过、要么在无关处报错。正式 Player 不编译该入口。
        /// </summary>
        /// <typeparam name="T">存档数据类型。</typeparam>
        /// <param name="slot">槽位。</param>
        /// <returns>当前账号下该存档的主档绝对路径。</returns>
        internal string TestSlotPath<T>(int slot = 0) where T : SaveData => SlotPath<T>(slot);
#endif

        // ── 写档 ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 在主线程发起写档。加密签名后先留存读档失败的文件，再备份可用的旧主档并替换主档。
        /// </summary>
        /// <exception cref="IOException">未被删除作废的写入在留存或落盘时发生 IO 错误。</exception>
        /// <exception cref="UnauthorizedAccessException">没有留存或写入权限。</exception>
        public async UniTask SaveAsync<T>(T data, int slot = 0) where T : SaveData
        {
            string userId     = _currentUserId;
            string userDir    = UserDir; // 捕获当前账号目录，避免线程池上重算依赖 _currentUserId
            string savePath   = SlotPath<T>(slot);
            string backupPath = BackupPath(savePath);

            // 登记本次在途写档令牌：后续仅当匹配作用域（同路径 / 同账号 / 全设备）发生删除时才作废本次写入。
            InFlightSaveToken saveToken = RegisterInFlightSave(userId, savePath);
            try
            {
                var json      = JsonSerializers.Shared.ToJson(data, false);
                var encrypted = AesHelper.Encrypt(AesHelper.Purpose.Save, json);

                // 完整性用 HMAC-SHA256（encrypt-then-MAC）：篡改后无 MAC Key 无法重算合法完整性码。
                // MAC 覆盖「认证头(方案 m + 版本 v + 账号 + 类型全名 + 槽位) + 密文」，把元数据与归属一并
                // 绑进签名——既防篡改 v/m 与方案降级，也让密文离开自己的账号/类型/槽位后失效。
                var envelope = new SaveEnvelope
                {
                    v = data.dataVersion,
                    d = Convert.ToBase64String(encrypted),
                    m = MacSchemeContextBound,
                };
                envelope.h = AesHelper.HmacSha256Hex(
                    AesHelper.Purpose.Save,
                    BuildMacInput(envelope.m, envelope.v, userId, typeof(T).FullName, slot, encrypted));
                var envelopeJson = JsonSerializers.Shared.ToJson(envelope, false);

                // 同一档案串行化：上方 JSON 序列化/加密已在调用线程（主线程）完成，
                // 此处仅串行化文件 IO，不影响主线程序列化语义。
                FileLockEntry fileLock = AcquireFileLock(savePath);
                await fileLock.Semaphore.WaitAsync();
                try
                {
                    bool written = await UniTask.RunOnThreadPool(
                        () => TryWriteSaveFile(saveToken, userDir, envelopeJson, backupPath));

                    // 写完之后才被作废的，文件由随后取得独占锁的删除清掉，这里只需不报"写档成功"。
                    if (!written || IsSaveInvalidated(saveToken))
                    {
                        GameLog.Warning($"[SaveManager] 写档期间存档已被删除，本次写入取消 type={typeof(T).Name} slot={slot}");
                        return;
                    }
                }
                finally
                {
                    ReleaseFileLock(savePath, fileLock);
                }

                GameLog.Log($"[SaveManager] 写档成功 user={userId} type={typeof(T).Name} slot={slot}");
            }
            finally
            {
                UnregisterInFlightSave(saveToken);
            }
        }

        /// <summary>
        /// 在共享 IO 锁内把封包落盘，由线程池调用。作废检查与写盘同处一个锁区间：
        /// 删除先作废令牌、再取独占锁，所以这里要么看到作废而不写，要么写完后被删除清掉，不会复活存档。
        /// </summary>
        /// <param name="token">本次写档的跟踪令牌。</param>
        /// <param name="userDir">发起写档时的账号目录。</param>
        /// <param name="envelopeJson">已加密签名的封包文本。</param>
        /// <param name="backupPath">备份档路径。</param>
        /// <returns>已落盘返回 true；写入已被删除作废返回 false。未作废时的 IO 异常照常抛出。</returns>
        private bool TryWriteSaveFile(InFlightSaveToken token, string userDir, string envelopeJson, string backupPath)
        {
            _saveIoLock.EnterReadLock();
            try
            {
                if (IsSaveInvalidated(token)) return false;

                var storage = FileStorages.Shared;
                storage.EnsureDirectory(userDir);
                // 档案锁和共享 IO 锁覆盖留存及落盘，删除无法插在改名与写入之间。
                bool skipBackup = PreserveUnreadableFiles(storage, token.SavePath, backupPath);
                storage.AtomicWriteText(token.SavePath, envelopeJson, skipBackup ? null : backupPath);
                if (skipBackup) ClearPendingPreservation(token.SavePath);
                return true;
            }
            // 目标存档已被要求删除，写不进去与"取消"等价；令牌未作废时过滤器不命中，真实 IO 错误交给调用方。
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && IsSaveInvalidated(token))
            {
                return false;
            }
            finally
            {
                _saveIoLock.ExitReadLock();
            }
        }

        /// <summary>
        /// 持有档案锁与共享 IO 锁时调用。任一改名失败都要阻止后续写入，并为下次写入保留标记。
        /// </summary>
        /// <returns>主档不可用时返回 true，即使留存已满也不能用它覆盖好备份。</returns>
        private bool PreserveUnreadableFiles(IFileStorage storage, string savePath, string backupPath)
        {
            bool preservePrimary, preserveBackup;
            lock (_pendingPreservation)
            {
                preservePrimary = _pendingPreservation.Contains(savePath);
                preserveBackup = _pendingPreservation.Contains(backupPath);
            }
            if (!preservePrimary && !preserveBackup) return false;

            string movedPrimary = preservePrimary ? PreserveFile(storage, savePath) : null;
            try
            {
                if (preserveBackup) PreserveFile(storage, backupPath);
            }
            catch
            {
                // 第二次改名失败时还原主档，确保调用方仍能原地重试读取两份文件。
                if (movedPrimary != null) storage.MoveFile(movedPrimary, savePath);
                throw;
            }

            // 已移走的文件不会再参与轮换。满额时坏主档仍在原位，必须等新档写成才撤销它的标记。
            if (movedPrimary != null) ClearPendingPreservation(savePath);
            if (preserveBackup) ClearPendingPreservation(backupPath);
            return preservePrimary;
        }

        /// <summary>在同目录中使用第一个空位。满额或原件已不存在时返回 null，已有留存文件不参与轮换。</summary>
        private static string PreserveFile(IFileStorage storage, string path)
        {
            for (int i = 1; i <= MaxPreservedCopies; i++)
            {
                string destination = PreservedPath(path, i);
                // MoveFile 会覆盖目标，因此查找空位与改名必须由同一把档案锁串行化。
                if (storage.FileExists(destination)) continue;
                try
                {
                    storage.MoveFile(path, destination);
                }
                catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                {
                    // 登记之后被外部移除，已无原件可留。继续抛出会让本次运行内的写档一直失败。
                    return null;
                }
                return destination;
            }
            return null;
        }

        private static string PreservedPath(string path, int index) => $"{path}.unreadable-{index}";

        /// <summary>撤销指定文件的标记。主档可用或删除整档时，连同备份一起清除。</summary>
        private void ClearPendingPreservation(string path, string backupPath = null)
        {
            lock (_pendingPreservation)
            {
                _pendingPreservation.Remove(path);
                if (backupPath != null) _pendingPreservation.Remove(backupPath);
            }
        }

        /// <summary>
        /// 同步触发写档（内部 Forget，不阻塞调用方）。
        /// 关键档口（关卡结束、充值等）推荐 await SaveAsync 确保写入完成。
        /// </summary>
        public void Save<T>(T data, int slot = 0) where T : SaveData
            => SaveAsync(data, slot).Forget();

        // ── 读档 ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 在主线程发起读取，优先主档，其次备份。无档或读取失败时返回新实例。
        /// 需要决定是否重试时请使用 <see cref="LoadWithStatusAsync{T}"/>。
        /// </summary>
        public async UniTask<T> LoadAsync<T>(int slot = 0) where T : SaveData, new()
            => (await LoadWithStatusAsync<T>(slot)).Data;

        /// <summary>
        /// 在主线程发起读取，自动迁移可用的数据。读档不改动文件，读取失败的文件在下次写入前留存。
        /// 主档重读成功时清除整个槽位的待留存标记。重试时机由调用方决定。
        /// </summary>
        /// <returns>数据及 <see cref="SaveLoadStatus"/>，无档或读取失败时数据为新实例。</returns>
        public async UniTask<SaveLoadResult<T>> LoadWithStatusAsync<T>(int slot = 0) where T : SaveData, new()
        {
            string savePath = SlotPath<T>(slot);
            string userId = _currentUserId;

            // 设备标识只能在主线程读取，解密所需的密钥须在线程切换前取得。
            AesHelper.DerivedKeys keys = AesHelper.GetKeys(AesHelper.Purpose.Save);

            // 同档案的写入必须等待读取、迁移和留存标记更新全部完成。
            FileLockEntry fileLock = AcquireFileLock(savePath);
            await fileLock.Semaphore.WaitAsync();
            try
            {
                return await UniTask.RunOnThreadPool(() => LoadInternal<T>(slot, savePath, userId, keys));
            }
            finally
            {
                ReleaseFileLock(savePath, fileLock);
            }
        }

        /// <summary>在线程池持有档案锁时依次尝试主档和备份。只有文件读取阶段的 IO 异常可以重试。</summary>
        private SaveLoadResult<T> LoadInternal<T>(int slot, string savePath, string userId, AesHelper.DerivedKeys keys)
            where T : SaveData, new()
        {
            string backupPath = BackupPath(savePath);
            var failure = SaveLoadStatus.NotFound;
            foreach (string path in new[] { savePath, backupPath })
            {
                string raw;
                try
                {
                    raw = ReadSaveFile(path);
                }
                catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                {
                    // 包括检查存在后文件或父目录恰被删除的情况，不能让不存在的源文件阻止下次写入。
                    ClearPendingPreservation(path);
                    continue;
                }
                catch (Exception e)
                {
                    // 存储实现也可能在读取文本时解码失败，仍须尝试备份。
                    if (e is IOException || e is UnauthorizedAccessException)
                        failure = SaveLoadStatus.IoError;
                    else if (failure != SaveLoadStatus.IoError)
                        failure = SaveLoadStatus.InvalidData;
                    GameLog.Warning($"[SaveManager] 读取存档失败 ({path}): {e.Message}");
                    continue;
                }

                // 任一份成功即返回。两份都失败时，任一 IO 错误优先于内容无效，只有都缺失才算无档。
                if (failure != SaveLoadStatus.IoError) failure = SaveLoadStatus.InvalidData;
                SaveEnvelope envelope;
                T result;
                try
                {
                    envelope = JsonSerializers.Shared.FromJson<SaveEnvelope>(raw);
                    if (envelope == null) throw new InvalidDataException("存档封包为空");
                    var encrypted = Convert.FromBase64String(envelope.d);
                    if (!VerifyIntegrity(keys, encrypted, envelope, userId, typeof(T).FullName, slot))
                        throw new InvalidDataException("完整性校验失败");

                    var json = AesHelper.Decrypt(keys, encrypted);
                    result = JsonSerializers.Shared.FromJson<T>(json);
                    if (result == null) throw new InvalidDataException("存档数据为空");
                }
                catch (Exception e)
                {
                    GameLog.Warning($"[SaveManager] 存档内容无效 ({path}): {e.Message}");
                    continue;
                }

                try
                {
                    // 当前版本取自新实例，反序列化后的字段已被磁盘版本覆盖。
                    result.RunMigrationFrom(envelope.v, new T().dataVersion);
                }
                catch (Exception e)
                {
                    // 回调抛出的异常即使是 IOException 也属于迁移代码错误，保留堆栈便于定位。
                    GameLog.Error($"[SaveManager] 存档迁移失败 ({path}) v{envelope.v}: {e}");
                    continue;
                }

                bool primary = path == savePath;
                ClearPendingPreservation(path, primary ? backupPath : null);

                GameLog.Log($"[SaveManager] 读档成功 user={userId} type={typeof(T).Name} slot={slot} v{envelope.v}→{result.dataVersion}");
                return new SaveLoadResult<T>(result, primary ? SaveLoadStatus.LoadedPrimary : SaveLoadStatus.LoadedBackup);
            }

            return new SaveLoadResult<T>(new T(), failure);
        }

        /// <summary>在线程池共享 IO 锁内预登记并读取，解密和迁移留在锁外，避免删除等待回调。</summary>
        private string ReadSaveFile(string path)
        {
            _saveIoLock.EnterReadLock();
            try
            {
                // 在删除能取得独占锁前登记。锁外只会撤销标记，删除期间完成的解析或迁移不会复活标记。
                lock (_pendingPreservation) _pendingPreservation.Add(path);
                // 直接打开文件，避免 File.Exists 将访问受限等 IO 错误也报告成不存在。
                return FileStorages.Shared.ReadText(path);
            }
            finally
            {
                _saveIoLock.ExitReadLock();
            }
        }

        // 完整性校验：只接受 hmac256c，常数时间比较。方案标识不匹配一律拒绝——每多接受一种旧方案
        // 就多一条降级路径（空方案=裸 SHA-256 无密钥可伪造；只覆盖密文的方案元数据未认证）。
        // 认证头里的账号 / 类型 / 槽位取自"当前正在读的这个位置"，而非文件内容：
        // 文件被搬到别的账号或槽位后，重算出的头就与写入时不同，MAC 自然不匹配。
        private static bool VerifyIntegrity(
            AesHelper.DerivedKeys keys,
            byte[] encrypted,
            SaveEnvelope envelope,
            string userId,
            string typeFullName,
            int slot)
        {
            if (envelope.m != MacSchemeContextBound)
            {
                GameLog.Warning($"[SaveManager] 不受支持的完整性方案 m={envelope.m ?? "(空)"}，拒绝加载");
                return false;
            }
            return AesHelper.VerifyHmac(
                keys,
                BuildMacInput(envelope.m, envelope.v, userId, typeFullName, slot, encrypted),
                envelope.h);
        }

        // 构造 MAC 覆盖的字节：认证头(方案 + 版本 + 账号 + 类型全名 + 槽位，换行域分隔) 前置于密文。
        // 换行分隔避免相邻字段拼接歧义（如 "1"+"23" 与 "12"+"3"）；账号经 SanitizeUserId 后不含换行，
        // 类型全名与槽位同理，故换行可安全用作域分隔符。写入与校验两侧共用，保证一致。
        private static byte[] BuildMacInput(
            string scheme,
            int version,
            string userId,
            string typeFullName,
            int slot,
            byte[] encrypted)
        {
            byte[] header = System.Text.Encoding.UTF8.GetBytes(
                $"{scheme}\n{version}\n{userId}\n{typeFullName}\n{slot}\n");
            var buffer = new byte[header.Length + encrypted.Length];
            Buffer.BlockCopy(header, 0, buffer, 0, header.Length);
            Buffer.BlockCopy(encrypted, 0, buffer, header.Length, encrypted.Length);
            return buffer;
        }

        // ── 工具方法 ─────────────────────────────────────────────────────────

        /// <summary>当前账号是否存在指定类型 + 槽位的存档</summary>
        public bool HasSave<T>(int slot = 0) where T : SaveData
            => FileStorages.Shared.FileExists(SlotPath<T>(slot));

        // 删除一律同步、且不获取档案锁：档案锁会被 SaveAsync 持有跨越 await，
        // 主线程若在此阻塞等待它，写入的续体就永远回不到主线程，直接死锁。
        // 因此删除分两步：先作废匹配的在途写入令牌，再持独占 IO 锁删文件（见 _saveIoLock）。
        // 顺序不能颠倒：先删后作废，排队中的写入会在两步之间落盘，把存档复活。
        // 主线程至多等待已经开始的磁盘操作，删除接口得以保持同步语义。

        /// <summary>独占 IO 锁后同步执行删除。调用前须已作废匹配作用域的在途写入。</summary>
        /// <param name="delete">同步删除文件和对应的留存标记，不得再读写存档或等待异步任务。</param>
        private void DeleteExclusively(Action delete)
        {
            _saveIoLock.EnterWriteLock();
            try
            {
                delete();
            }
            finally
            {
                _saveIoLock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 删除当前账号指定类型和槽位的主档、备份及留存文件。
        /// 仅作废目标主档路径对应的在途写入，不影响同账号其他类型或其他槽位的并发写档。
        /// </summary>
        public void DeleteSave<T>(int slot = 0) where T : SaveData
        {
            string targetPath = SlotPath<T>(slot);
            InvalidateInFlightSavesByPath(targetPath);
            string backupPath = BackupPath(targetPath);
            DeleteExclusively(() =>
            {
                DeleteFileAndCopies(targetPath);
                DeleteFileAndCopies(backupPath);
                ClearPendingPreservation(targetPath, backupPath);
            });
            GameLog.Log($"[SaveManager] 已删除存档 user={_currentUserId} type={typeof(T).Name} slot={slot}");
        }

        /// <summary>持有独占 IO 锁时按文件名清理单档，主文件缺失时仍须遍历所有留存位置。</summary>
        private static void DeleteFileAndCopies(string path)
        {
            FileStorages.Shared.TryDeleteFile(path);
            for (int i = 1; i <= MaxPreservedCopies; i++)
                FileStorages.Shared.TryDeleteFile(PreservedPath(path, i));
        }

        /// <summary>
        /// 删除当前账号的全部存档及留存文件。仅作废当前账号下的在途写入。
        /// </summary>
        public void DeleteCurrentUserSaves()
        {
            InvalidateInFlightSavesByUser(_currentUserId);
            string userDir = UserDir;
            DeleteExclusively(() =>
            {
                FileStorages.Shared.DeleteDirectory(userDir, recursive: true);
                // 加上路径分隔符，避免误清目录名前缀相同的其他账号。
                string prefix = userDir + Path.DirectorySeparatorChar;
                lock (_pendingPreservation)
                    _pendingPreservation.RemoveWhere(path => path.StartsWith(prefix, StringComparison.Ordinal));
            });
            GameLog.Log($"[SaveManager] 已删除账号 {_currentUserId} 的全部存档");
        }

        /// <summary>
        /// 删除本设备所有账号的全部存档及留存文件（慎用）。作废当前全部账号的在途写入。
        /// </summary>
        public void DeleteAllSaves()
        {
            InvalidateAllInFlightSaves();
            var root = Path.Combine(Application.persistentDataPath, "saves");
            DeleteExclusively(() =>
            {
                FileStorages.Shared.DeleteDirectory(root, recursive: true);
                lock (_pendingPreservation) _pendingPreservation.Clear();
            });
            GameLog.Log("[SaveManager] 已删除全设备所有存档");
        }

        /// <summary>
        /// 把外部账号 ID 规约成既可读又不碰撞的目录段：<c>净化前缀_原值短哈希</c>。
        /// <para>
        /// 只做字符净化是有损的——"a-b" 与 "a_b" 会落到同一目录互相覆盖存档；只做截断则让长 ID 批量碰撞。
        /// 因此哈希取自<b>原始</b>字符串：前缀负责可读与路径安全，哈希负责唯一性，两者都短，路径长度有界。
        /// </para>
        /// <para>
        /// 净化只保留 ASCII 字母数字与下划线（非 ASCII 账号名会整体落进哈希部分），
        /// 避免不同平台对文件名编码与大小写折叠的差异影响目录归属。
        /// </para>
        /// </summary>
        /// <param name="raw">原始账号 ID。</param>
        /// <returns>规约后的目录段；<paramref name="raw"/> 为 null 或空白时返回 null。</returns>
        private static string CanonicalUserId(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            string sanitized = Regex.Replace(raw, "[^A-Za-z0-9_]", "_");
            if (sanitized.Length > MaxUserIdPrefixLength)
                sanitized = sanitized.Substring(0, MaxUserIdPrefixLength);

            return $"{sanitized}_{ShortHash(raw)}";
        }

        /// <summary>
        /// 取字符串 SHA-256 的前 4 字节十六进制（8 字符）。用于给可读名字补上唯一性，
        /// 不承担任何安全职责——防篡改由存档信封的 HMAC 负责。
        /// </summary>
        /// <param name="value">待摘要的原始字符串。</param>
        /// <returns>8 位小写十六进制。</returns>
        private static string ShortHash(string value)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value));
                var sb = new System.Text.StringBuilder(8);
                for (int i = 0; i < 4; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // ── PlayerPrefs 封装（全局，不区分账号）─────────────────────────────
        // Key 字符串请统一定义在 PlayerSettings 中，避免魔法字符串散落各处

        public void  SetPref(string key, int    value) { PlayerPrefs.SetInt(key, value);         PlayerPrefs.Save(); }
        public void  SetPref(string key, float  value) { PlayerPrefs.SetFloat(key, value);       PlayerPrefs.Save(); }
        public void  SetPref(string key, string value) { PlayerPrefs.SetString(key, value);      PlayerPrefs.Save(); }
        public void  SetPref(string key, bool   value) { PlayerPrefs.SetInt(key, value ? 1 : 0); PlayerPrefs.Save(); }

        public int    GetPref(string key, int    defaultValue = 0)     => PlayerPrefs.GetInt(key, defaultValue);
        public float  GetPref(string key, float  defaultValue = 0f)    => PlayerPrefs.GetFloat(key, defaultValue);
        public string GetPref(string key, string defaultValue = "")    => PlayerPrefs.GetString(key, defaultValue);
        public bool   GetPref(string key, bool   defaultValue = false) => PlayerPrefs.GetInt(key, defaultValue ? 1 : 0) == 1;

        public bool HasPref(string key)    => PlayerPrefs.HasKey(key);
        public void DeletePref(string key) { PlayerPrefs.DeleteKey(key); PlayerPrefs.Save(); }
        public void DeleteAllPrefs()       { PlayerPrefs.DeleteAll();    PlayerPrefs.Save(); }
    }
}
