using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Framework.Core.Telemetry;

namespace Framework.Telemetry.Bugly
{
    /// <summary>
    /// Bugly 崩溃后端（<b>骨架</b>）：把腾讯 Bugly 的<b>原生</b>崩溃 / ANR / OOM 捕获接到框架的
    /// <see cref="ICrashBackend"/>。这正是默认 <c>LocalFileCrashBackend</c> 补不上的那块——原生
    /// 致命崩溃由 Bugly 原生层信号处理器捕获、经 Bugly 自身管道在下次启动上报，框架不搬字节。
    ///
    /// <para>本后端的职责：① <see cref="Install"/> 在隐私同意允许时启动 Bugly 原生捕获，未同意时
    /// 延迟至 <see cref="OnOutboundTelemetryAllowed"/> 触发后再启动；② 把用户 / 自定义键 / 面包屑
    /// 透传给 Bugly 做崩溃归因；③ 把框架捕获的托管异常转发为 Bugly「非致命」记录。
    /// 因原生崩溃走 Bugly 管道，<see cref="TryFlushPendingAsync"/> 对框架而言无事可做（返回 false）。</para>
    ///
    /// <para>装配：由 <see cref="BuglyBootstrap"/> 经 <c>RuntimeInitializeOnLoad(BeforeSceneLoad)</c>
    /// 在 <c>GameEntry.Awake</c> 之前 <c>CrashReporter.Register</c>；且只在 AppId 已配置、原生 SDK 已链接时
    /// 才注册（见 <see cref="BuglyBootstrap.ShouldTakeOver"/>）。真实 SDK 落地步骤见包 README。</para>
    /// </summary>
    public sealed class BuglyCrashBackend : ICrashBackend, IPrivacyAwareCrashBackend
    {
        private readonly BuglyOptions _options;
        private readonly object _stateLock = new object();
        private readonly Dictionary<string, string> _pendingKeys = new Dictionary<string, string>();
        private CrashSessionInfo _session;
        private string _pendingUserId;
        private bool _installed;
        private bool _nativeStarted;

        /// <summary>创建 Bugly 崩溃后端实例。</summary>
        /// <param name="options">Bugly 初始化参数。</param>
        public BuglyCrashBackend(BuglyOptions options)
        {
            _options = options ?? new BuglyOptions();
        }

        /// <inheritdoc />
        public string Name => "bugly";

        /// <summary>原生 Bugly SDK 是否已启动（隐私合规测试校验用）。</summary>
        internal bool IsNativeStarted
        {
            get
            {
                lock (_stateLock) return _nativeStarted;
            }
        }

        /// <inheritdoc />
        public void Install(in CrashSessionInfo session)
        {
            if (!_options.IsConfigured)
            {
                // 兜底守卫：自动装配路径不会带着空 AppId 走到这里（BuglyBootstrap 那种情况下根本不注册），
                // 这里防的是业务手工 new + Register 时漏填。不启动原生捕获，且此时框架的本地落盘后端
                // 已被这次手工注册顶掉，等于没有任何崩溃记录，故必须出声。
                // 级别分环境：Editor / Development Build 属开发常态，用普通日志（不污染"零噪声"启动壳验收）；
                // 正式包维持醒目 Error，避免带着"没有崩溃上报"的包上线而无人察觉。
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                GameLog.Log("[BuglyCrashBackend] 未配置 AppId，Bugly 原生崩溃捕获未启动（开发环境常态，仅托管兜底后端有效）");
#else
                GameLog.Error("[BuglyCrashBackend] 未配置 AppId，Bugly 原生崩溃捕获未启动（仅托管兜底后端有效）");
#endif
                return;
            }

            lock (_stateLock)
            {
                _session = session;
                _installed = true;
            }

            if (!session.AllowOutboundTelemetry)
            {
                GameLog.Log("[BuglyCrashBackend] 隐私同意未完成，延迟启动 Bugly 原生 SDK（等待同意后激活）");
                return;
            }

            StartNativeIfNeeded(session.DeviceId);
        }

        /// <inheritdoc />
        public void OnOutboundTelemetryAllowed(string deviceId)
        {
            if (!_options.IsConfigured)
                return;

            lock (_stateLock)
            {
                if (!_installed || _nativeStarted)
                    return;
            }

            StartNativeIfNeeded(deviceId);
        }

        /// <inheritdoc />
        public void SetUser(string userId)
        {
            string normalized = userId ?? string.Empty;
            lock (_stateLock)
            {
                if (!_nativeStarted)
                {
                    _pendingUserId = normalized;
                    return;
                }
            }

            BuglyNative.SetUser(normalized);
        }

        /// <inheritdoc />
        public void SetCustomKey(string key, string value)
        {
            if (string.IsNullOrEmpty(key))
                return;

            string normalized = value ?? string.Empty;
            lock (_stateLock)
            {
                if (!_nativeStarted)
                {
                    _pendingKeys[key] = normalized;
                    return;
                }
            }

            BuglyNative.SetKeyValue(key, normalized);
        }

        /// <inheritdoc />
        public void LeaveBreadcrumb(string message)
        {
            if (string.IsNullOrEmpty(message) || !IsNativeStarted)
                return;

            BuglyNative.Log(message);
        }

        /// <inheritdoc />
        public void RecordManagedException(in ManagedExceptionInfo error)
        {
            if (!IsNativeStarted)
                return;

            // 首行作为异常名，其余作为原因；托管栈原样带上。Bugly 记为非致命，可在后台单独看。
            string message = error.Message ?? string.Empty;
            int split = message.IndexOf(':');
            string name = split > 0 ? message.Substring(0, split) : "ManagedException";
            BuglyNative.ReportException(name, message, error.StackTrace ?? string.Empty);
        }

        /// <inheritdoc />
        public UniTask<bool> TryFlushPendingAsync()
        {
            // 原生致命崩溃由 Bugly 在原生层落盘并经自身管道下次启动上报——框架侧无积压可冲刷。
            return UniTask.FromResult(false);
        }

        /// <summary>幂等启动 Bugly 原生 SDK，并回放启动前缓存的归因用户与自定义键值。</summary>
        /// <param name="deviceId">隐私同意后允许上报的设备标识。</param>
        private void StartNativeIfNeeded(string deviceId)
        {
            CrashSessionInfo session;
            string pendingUser;
            KeyValuePair<string, string>[] pendingKeys;

            lock (_stateLock)
            {
                if (_nativeStarted)
                    return;

                _nativeStarted = true;
                session = _session;
                pendingUser = _pendingUserId;
                _pendingUserId = null;

                if (_pendingKeys.Count > 0)
                {
                    pendingKeys = new KeyValuePair<string, string>[_pendingKeys.Count];
                    int idx = 0;
                    foreach (KeyValuePair<string, string> pair in _pendingKeys)
                        pendingKeys[idx++] = pair;
                    _pendingKeys.Clear();
                }
                else
                {
                    pendingKeys = null;
                }
            }

            BuglyNative.Start(_options.AppId, _options.IsDebug, _options.Region);

            // 把早期即知的会话维度作为自定义键透传，Bugly 崩溃报告即可按构建/渠道/设备聚合。
            BuglyNative.SetKeyValue("app_version", session.AppVersion);
            BuglyNative.SetKeyValue("build_type", session.BuildType);
            if (!string.IsNullOrEmpty(_options.Channel))
                BuglyNative.SetKeyValue("channel", _options.Channel);
            if (!string.IsNullOrEmpty(deviceId))
                BuglyNative.SetKeyValue("device_id", deviceId);

            if (pendingUser != null)
                BuglyNative.SetUser(pendingUser);
            if (pendingKeys != null)
            {
                for (int i = 0; i < pendingKeys.Length; i++)
                    BuglyNative.SetKeyValue(pendingKeys[i].Key, pendingKeys[i].Value);
            }

            GameLog.Log($"[BuglyCrashBackend] Bugly 已装载（region={_options.Region}, debug={_options.IsDebug}）");
        }
    }
}
