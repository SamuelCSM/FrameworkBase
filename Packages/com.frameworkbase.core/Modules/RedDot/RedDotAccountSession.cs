using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Framework.Foundation;
using Framework.Save;

namespace Framework.RedDot
{
    /// <summary>账号级本地弱提示存档；只保存 ID + 已看版本，不保存红点计数或聚合结果。</summary>
    [Serializable]
    public sealed class RedDotSeenSave : SaveData
    {
        /// <summary>当前账号需要持久化的 LocalAccount 已看版本列表。</summary>
        public List<RedDotSeenSaveRecord> records = new List<RedDotSeenSaveRecord>();
    }

    /// <summary>SaveManager 序列化用的已看记录 DTO。</summary>
    [Serializable]
    public sealed class RedDotSeenSaveRecord
    {
        /// <summary>弱提示 Signal 的稳定 ID。</summary>
        public int signalId;

        /// <summary>当前账号已确认的最高内容版本。</summary>
        public int lastSeenVersion;
    }

    /// <summary>
    /// 把 RedDotService 的 LocalAccount 已看版本接到现有 SaveManager 账号隔离目录。
    /// GameEntry 在身份绑定后加载、身份清除前保存；应用切后台时另做一次不清运行态的检查点保存。
    /// </summary>
    public static class RedDotAccountSession
    {
        /// <summary>当前身份是否成功加载过红点账号存档；只有活跃会话退出时才写回。</summary>
        private static bool _active;

        /// <summary>业务可选注册的 ServerAccount 已看同步后端；为空时仅走 Session/LocalAccount。</summary>
        private static IRedDotSeenSyncBackend _serverBackend;

        /// <summary>ServerAccount 同步的可选诊断出口。</summary>
        private static Action<Exception> _serverErrorSink;

        /// <summary>当前账号会话的服务端同步编排器；随身份切换重建。</summary>
        private static RedDotServerSeenSync _serverSync;

        /// <summary>
        /// 注册（或清除）ServerAccount 已看同步后端。业务在登录框架初始化后调用一次即可；
        /// 之后每次账号会话都会自动拉取合并与回推。传入 null 关闭服务端同步。
        /// </summary>
        public static void ConfigureServerSync(IRedDotSeenSyncBackend backend, Action<Exception> errorSink = null)
        {
            _serverBackend = backend;
            _serverErrorSink = errorSink;
        }

        /// <summary>重置旧运行态并加载当前 SaveManager 账号目录中的 LocalAccount 已看版本。</summary>
        public static async UniTask BeginAsync(RedDotService service)
        {
            if (service == null || !service.IsInitialized) return;
            service.ResetAccountState();

            RedDotSeenSave save = await SaveManager.Instance.LoadAsync<RedDotSeenSave>();
            var records = new List<RedDotSeenRecord>();
            if (save?.records != null)
            {
                for (int i = 0; i < save.records.Count; i++)
                {
                    RedDotSeenSaveRecord item = save.records[i];
                    if (item == null) continue;
                    records.Add(new RedDotSeenRecord(item.signalId, item.lastSeenVersion));
                }
            }
            service.ImportSeen(RedDotSeenSaveMode.LocalAccount, records);
            _active = true;

            // 注册了后端才做服务端同步：拉取→取 max 合并→本地领先回推→订阅会话内变更。
            if (_serverBackend != null)
            {
                _serverSync = new RedDotServerSeenSync(service, _serverBackend, errorSink: _serverErrorSink);
                await _serverSync.BeginAsync();
            }
        }

        /// <summary>
        /// 检查点保存：落盘当前账号 LocalAccount 已看版本并尽力回推 ServerAccount 待推进度，<b>不清运行态</b>。
        /// 用于应用切后台——移动端进入后台后进程可能被系统直接杀掉，<see cref="End"/> 不再有机会执行。
        /// 未处于活跃账号会话时为空操作。
        /// </summary>
        public static void Checkpoint(RedDotService service)
        {
            if (!_active || service == null || !service.IsInitialized) return;
            SaveLocalSeen(service);
            // 回推是尽力而为：切后台后网络可能随时被挂起，失败会重新置为待推，等下次切后台或登出时再推。
            _serverSync?.FlushAsync().Forget();
        }

        /// <summary>异步触发当前账号已看版本落盘，并同步清空运行态；SaveManager 会捕获当前账号路径。</summary>
        public static void End(RedDotService service)
        {
            if (service == null || !service.IsInitialized)
            {
                _active = false;
                return;
            }

            if (_active)
                SaveLocalSeen(service);

            // 清账号态前捕获 ServerAccount 视图并最终回推：快照与运行态解耦，不受随后 ResetAccountState 影响。
            if (_serverSync != null)
            {
                RedDotServerSeenSync sync = _serverSync;
                _serverSync = null;
                IReadOnlyList<RedDotSeenRecord> serverSeen = service.ExportSeen(RedDotSeenSaveMode.ServerAccount);
                FinalizeServerSyncAsync(sync, serverSeen).Forget();
            }

            service.ResetAccountState();
            _active = false;
        }

        /// <summary>导出 LocalAccount 已看版本并异步写入当前账号存档；SaveManager 在调用时即捕获账号路径。</summary>
        private static void SaveLocalSeen(RedDotService service)
        {
            IReadOnlyList<RedDotSeenRecord> exported = service.ExportSeen(RedDotSeenSaveMode.LocalAccount);
            var save = new RedDotSeenSave();
            for (int i = 0; i < exported.Count; i++)
            {
                save.records.Add(new RedDotSeenSaveRecord
                {
                    signalId = exported[i].SignalId,
                    lastSeenVersion = exported[i].LastSeenVersion,
                });
            }
            SaveManager.Instance.Save(save);
        }

        /// <summary>登出收尾：最终回推捕获的 ServerAccount 快照，再释放会话订阅。</summary>
        private static async UniTask FinalizeServerSyncAsync(
            RedDotServerSeenSync sync, IReadOnlyList<RedDotSeenRecord> serverSeen)
        {
            try
            {
                if (serverSeen != null && serverSeen.Count > 0)
                    await sync.PushSnapshotAsync(serverSeen);
            }
            finally
            {
                sync.Dispose();
            }
        }
    }
}
