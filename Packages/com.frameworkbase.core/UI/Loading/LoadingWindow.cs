using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Framework.UI
{
    /// <summary>
    /// 加载界面控制层（纯 C#，不继承 MonoBehaviour）
    ///
    /// 职责：
    ///   驱动 LoadingView 展示启动流程的每个阶段状态，
    ///   包括进度更新、错误处理、强制更新引导。
    ///
    /// 设计原则：
    ///   • 不依赖 UIManager / Addressables（在 Step 2 之前就需要显示）
    ///   • 所有 UI 操作通过 UIExtensions 扩展方法调用，零 null 检查噪音
    ///   • 启动完成后不销毁，作为 ScreenCover 的画面在登录与切换场景时复用
    ///
    /// 典型调用顺序（对应 GameEntry 9 步流程）：
    ///   var loading = new LoadingWindow(view);
    ///   loading.SetStatus("初始化...");
    ///   loading.ShowDownload(totalBytes);
    ///   loading.UpdateDownloadProgress(progress, downloaded, total);
    ///   loading.HideDownload();
    ///   loading.CompleteLaunch();
    /// </summary>
    public class LoadingWindow : IScreenCoverSurface
    {
        private readonly LoadingView _view;

        private const float FadeDuration = 0.3f;

        /// <summary>场景刚就绪的那一帧往往很长，限制单帧步进，否则淡出会一帧跳完。</summary>
        private const float MaxFadeStep = 0.05f;

        /// <summary>每次显示或隐藏加一，正在进行的淡出据此发现自己已作废。</summary>
        private int _fade;

        public LoadingWindow(LoadingView view)
        {
            _view = view;
            if (_view == null)
            {
                GameLog.Error("[LoadingWindow] LoadingView 为 null，请在 GameEntry Inspector 中赋值");
                return;
            }

            _view.progressBar.SetProgress(0f);
            _view.statusText.SetText("正在启动...");
            _view.gameObject.SetVisible(true);
        }

        // ── 状态文字 ──────────────────────────────────────────────────────
        /// <summary>设置状态说明文字，例如"正在检查更新..."</summary>
        public void SetStatus(string message)
            => _view?.statusText.SetText(message);

        // ── 进度条 ────────────────────────────────────────────────────────
        /// <summary>设置进度条（0~1）并同步更新百分比文字</summary>
        public void SetProgress(float progress)
        {
            if (_view == null) return;
            _view.progressBar.SetProgress(progress);
            _view.progressText.SetText($"{Mathf.RoundToInt(Mathf.Clamp01(progress) * 100)}%");
        }

        // ── 下载进度 ──────────────────────────────────────────────────────
        /// <summary>显示下载信息区域并展示总大小</summary>
        public void ShowDownload(long totalBytes)
        {
            if (_view == null) return;
            _view.downloadText.SetVisible(true);
            _view.downloadText.SetText($"待下载：{FileUtils.FormatBytes(totalBytes)}");
        }

        /// <summary>更新下载进度（progress 0~1，同时显示字节数）</summary>
        public void UpdateDownloadProgress(float progress, long downloadedBytes, long totalBytes)
        {
            SetProgress(progress);
            _view?.downloadText.SetText(
                $"{FileUtils.FormatBytes(downloadedBytes)} / {FileUtils.FormatBytes(totalBytes)}");
        }

        /// <summary>隐藏下载信息区域（下载完成后调用）</summary>
        public void HideDownload()
            => _view?.downloadText.SetVisible(false);

        // ── 版本号 ────────────────────────────────────────────────────────
        /// <summary>设置左下角版本号（应用版本 / 资源版本 / 代码版本）</summary>
        public void SetVersion(string appVersion, int resourceVersion, int codeVersion)
            => _view?.versionText.SetText(
                $"v{appVersion}  |  Res.{resourceVersion}  |  Code.{codeVersion}");

        // ── 错误面板 ──────────────────────────────────────────────────────
        /// <summary>
        /// 显示错误面板。
        /// onRetry 不为 null 时显示重试按钮；为 null 时仅显示退出按钮。
        /// </summary>
        public void ShowError(string message, Action onRetry = null)
        {
            if (_view?.errorPanel == null) return;

            SetProgress(0f);
            _view.errorMessageText.SetText(message);

            bool hasRetry = onRetry != null;
            _view.retryButton.SetVisible(hasRetry);
            if (hasRetry)
                _view.retryButton.AddClick(() => { HideError(); onRetry?.Invoke(); });

            _view.exitButton.AddClick(() => Application.Quit());
            _view.errorPanel.SetVisible(true);
        }

        /// <summary>显示错误面板，直到玩家点击重试。</summary>
        public async UniTask WaitForRetryAsync(string message, CancellationToken cancellationToken = default)
        {
            var retry = new UniTaskCompletionSource();
            ShowError(message, () => retry.TrySetResult());
            await retry.Task.AttachExternalCancellation(cancellationToken);
        }

        /// <summary>隐藏错误面板</summary>
        public void HideError()
            => _view?.errorPanel.SetVisible(false);

        // ── 强制更新面板 ──────────────────────────────────────────────────
        /// <summary>显示强制更新面板（整包更新时调用）</summary>
        public void ShowForceUpdate(string description, string updateUrl = null)
        {
            if (_view?.forceUpdatePanel == null) return;

            _view.updateDescText.SetText(description);

            bool hasUrl = !string.IsNullOrEmpty(updateUrl);
            _view.updateButton.SetVisible(hasUrl);
            if (hasUrl)
                _view.updateButton.AddClick(() => Application.OpenURL(updateUrl));

            _view.forceUpdatePanel.SetVisible(true);
        }

        // ── 过场遮罩 ──────────────────────────────────────────────────────
        /// <summary>
        /// 启动流程完成：画面留着，由持有者决定何时淡出。之后的登录与切换没有可报告的进度，收起进度条，免得停在某个数字像卡住。
        /// </summary>
        public void CompleteLaunch()
        {
            if (_view == null) return;
            _view.progressBar.SetVisible(false);
            _view.progressText.SetVisible(false);
        }

        /// <inheritdoc/>
        public void Show(string status)
        {
            _fade++;
            if (_view == null) return;
            if (!string.IsNullOrEmpty(status)) SetStatus(status);
            _view.canvasGroup.SetAlpha(1f);
            if (_view.canvasGroup != null) _view.canvasGroup.blocksRaycasts = true;
            _view.gameObject.SetVisible(true);
        }

        /// <inheritdoc/>
        public void Hide()
        {
            if (_view == null) return;
            HideError();
            if (_view.canvasGroup != null) _view.canvasGroup.blocksRaycasts = false;
            FadeOutAsync(++_fade).Forget();
        }

        /// <summary>
        /// 淡出后停用。途中再次显示会使本次淡出作废；用不受时间缩放影响的时钟，暂停中的对局也能正常过场。
        /// </summary>
        private async UniTaskVoid FadeOutAsync(int fade)
        {
            float elapsed = 0f;
            while (elapsed < FadeDuration)
            {
                await UniTask.Yield();
                if (fade != _fade || _view == null) return;
                elapsed += Mathf.Min(Time.unscaledDeltaTime, MaxFadeStep);
                _view.canvasGroup.SetAlpha(1f - Mathf.Clamp01(elapsed / FadeDuration));
            }

            _view.gameObject.SetVisible(false);
        }
    }
}
