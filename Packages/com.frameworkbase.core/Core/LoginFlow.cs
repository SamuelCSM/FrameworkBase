using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using Framework.Core.Auth;
using Framework.Input;
using Framework.UI;
using UnityEngine;

namespace Framework.Core
{
    /// <summary>
    /// 登录流程编排：恢复旧会话、自动访客登录或随包 LoginView，驱动 AuthManager。
    /// </summary>
    public static class LoginFlow
    {
        /// <summary>登录鉴权期间的输入屏蔽句柄。</summary>
        private static InputBlockHandle authInputBlock;

        /// <summary>
        /// 显示登录界面并等待一次成功登录。
        /// 若 AppConfig.AutoGuestLogin 为 true，跳过登录界面直接以访客身份自动登录；失败时在加载画面上说明原因，玩家点重试后再来。
        /// </summary>
        public static async UniTask<LoginResult> RunAsync(LoginView prefab, Transform parent, LoadingWindow loading, CancellationToken cancellationToken = default)
        {
            if (prefab == null)
                throw new ArgumentNullException(nameof(prefab));
            if (parent == null)
                throw new ArgumentNullException(nameof(parent));

            while (true)
            {
                LoginResult automatic = await TryAutomaticLoginAsync();
                if (automatic.Success)
                    return automatic;
                if (!AppConfig.Load().AutoGuestLogin)
                    return await RunInteractiveAsync(prefab, parent);

                GameLog.Warning($"[LoginFlow] 自动登录失败，等待玩家重试 code={automatic.ErrorCode} message={automatic.ErrorMessage}");
                if (loading == null)
                    throw new InvalidOperationException("自动登录失败，且没有可显示原因的加载画面。");
                await loading.WaitForRetryAsync(LoginFailureText.Get(automatic.ErrorCode), cancellationToken);
            }
        }

        /// <summary>不需要登录界面的登录：先恢复旧会话，再按配置以访客身份登录。</summary>
        private static async UniTask<LoginResult> TryAutomaticLoginAsync()
        {
            // 冷启动会话恢复（记住登录）：上次登录持久化的会话在此静默重登，命中即跳过登录界面。
            // 无持久会话 / 令牌失效 / 账号无令牌 时静默失败，继续走下面的自动访客登录或手动登录。
            using (InputBlockScope.Begin("RestoreSession"))
            {
                LoginResult restored = await GameEntry.Auth.TryRestorePersistedSessionAsync();
                // 自动访客登录：内网测试包跳过登录界面，资源加载完直接进游戏
                if (restored.Success || !AppConfig.Load().AutoGuestLogin)
                    return restored;
            }

            using (InputBlockScope.Begin("AutoGuestLogin"))
            {
                return await GameEntry.Auth.LoginGuestAsync();
            }
        }

        /// <summary>打开随包登录界面，直到登录成功。</summary>
        private static async UniTask<LoginResult> RunInteractiveAsync(LoginView prefab, Transform parent)
        {
            var go = UnityEngine.Object.Instantiate(prefab.gameObject, parent);
            var view = go.GetComponent<LoginView>();
            var window = new LoginWindow(view);
            window.SetVersionFromLocal();

            var presenter = new LoginAuthPopupPresenter(window);
            GameEntry.Auth.SetPopupPresenter(presenter);

            var loginTcs = new UniTaskCompletionSource<LoginResult>();
            bool loginCompleted = false;
            IDisposable stateSubscription = SubscribeAuthState(window);

            window.BindLoginActions(
                onGuestLogin: () => RunLoginAsync(
                    LoginMode.Guest, string.Empty, string.Empty, window, loginTcs, () => loginCompleted, v => loginCompleted = v).Forget(),
                onAccountLogin: () => RunLoginAsync(
                    LoginMode.Account,
                    window.GetAccount(),
                    window.GetPassword(),
                    window,
                    loginTcs,
                    () => loginCompleted,
                    v => loginCompleted = v).Forget());

            try
            {
                LoginResult result = await loginTcs.Task;
                await window.HideAsync();
                return result;
            }
            finally
            {
                ReleaseAuthInputBlock();
                stateSubscription?.Dispose();
                GameEntry.Auth.SetPopupPresenter(new LogOnlyAuthPopupPresenter());
            }
        }

        private static IDisposable SubscribeAuthState(LoginWindow window)
        {
            void Handler(LoginStateSnapshot snapshot)
            {
                switch (snapshot.State)
                {
                    case LoginFlowState.Preparing:
                    case LoginFlowState.Connecting:
                    case LoginFlowState.Authenticating:
                        EnsureAuthInputBlock();
                        window.SetStatus(Language.GetOrDefault("#1_login_authenticating", "正在登录..."));
                        window.SetInteractable(false);
                        break;
                    case LoginFlowState.Failed:
                    case LoginFlowState.Cancelled:
                        ReleaseAuthInputBlock();
                        window.SetInteractable(true);
                        window.SetStatus(Language.GetOrDefault("#1_login_failed", "登录失败，请重试"));
                        break;
                    case LoginFlowState.Success:
                        ReleaseAuthInputBlock();
                        window.SetStatus(Language.GetOrDefault("#1_login_success", "登录成功"));
                        break;
                    default:
                        ReleaseAuthInputBlock();
                        window.SetInteractable(true);
                        break;
                }
            }

            GameEntry.Auth.OnStateChanged += Handler;
            return new AuthStateSubscription(() => GameEntry.Auth.OnStateChanged -= Handler);
        }

        private static async UniTaskVoid RunLoginAsync(
            LoginMode mode,
            string account,
            string password,
            LoginWindow window,
            UniTaskCompletionSource<LoginResult> loginTcs,
            Func<bool> isCompleted,
            Action<bool> setCompleted)
        {
            if (isCompleted())
                return;

            window.HideError();
            window.SetInteractable(false);

            LoginResult result;
            using (InputBlockScope.Begin("LoginRequest"))
            {
                result = mode == LoginMode.Guest
                    ? await GameEntry.Auth.LoginGuestAsync()
                    : await GameEntry.Auth.LoginAccountAsync(account, password);
            }

            window.SetInteractable(true);

            if (result.Success && !isCompleted())
            {
                setCompleted(true);
                loginTcs.TrySetResult(result);
            }
        }

        private sealed class AuthStateSubscription : IDisposable
        {
            private readonly Action _dispose;
            public AuthStateSubscription(Action dispose) => _dispose = dispose;
            public void Dispose() => _dispose?.Invoke();
        }

        /// <summary>
        /// 确保登录鉴权期间已压入输入屏蔽层。
        /// </summary>
        private static void EnsureAuthInputBlock()
        {
            if (authInputBlock != null && authInputBlock.IsActive)
            {
                return;
            }

            authInputBlock = GameEntry.Input?.Blocks.Push("LoginAuthenticating");
        }

        /// <summary>
        /// 解除登录鉴权期间的输入屏蔽层。
        /// </summary>
        private static void ReleaseAuthInputBlock()
        {
            authInputBlock?.Dispose();
            authInputBlock = null;
        }
    }
}
