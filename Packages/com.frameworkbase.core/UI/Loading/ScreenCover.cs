using System;

namespace Framework.UI
{
    /// <summary>过场遮罩的画面。实现须能在淡出途中立即重新显示。</summary>
    public interface IScreenCoverSurface
    {
        /// <summary>立即盖满全屏并挡住输入；已经盖着时只更新说明。</summary>
        /// <param name="status">显示给玩家的说明，空则保持原样。</param>
        void Show(string status);

        /// <summary>淡出并停止挡输入。</summary>
        void Hide();
    }

    /// <summary>
    /// 过场遮罩的显隐判断（纯 C#）：切换界面或场景的一方持有它，全部放开后才露出下面的画面，前后两段切换因此可以首尾相接、中间不露空。
    /// 切换途中要玩家操作的界面（如隐私同意）用 <see cref="Reveal"/> 暂时掀开。仅在主线程使用。
    /// </summary>
    public sealed class ScreenCover
    {
        private readonly IScreenCoverSurface _surface;
        private int _holds;
        private int _reveals;
        private string _status;

        /// <summary>绑定画面；创建时视为没有盖着。</summary>
        public ScreenCover(IScreenCoverSurface surface)
            => _surface = surface ?? throw new ArgumentNullException(nameof(surface));

        /// <summary>此刻是否应当盖着。</summary>
        public bool IsCovering { get; private set; }

        /// <summary>开始一段切换。必须在目标画面就绪、失败或取消时释放返回值，重复释放无副作用。</summary>
        /// <param name="status">显示给玩家的说明，空则沿用当前的。</param>
        public IDisposable Hold(string status = null)
        {
            _holds++;
            if (!string.IsNullOrEmpty(status)) _status = status;
            Refresh(statusChanged: true);
            return new Lease(() => { _holds--; Refresh(statusChanged: false); });
        }

        /// <summary>遮罩下的界面需要玩家看到或操作时掀开，释放后如仍有切换在进行会重新盖上。</summary>
        public IDisposable Reveal()
        {
            _reveals++;
            Refresh(statusChanged: false);
            return new Lease(() => { _reveals--; Refresh(statusChanged: false); });
        }

        private void Refresh(bool statusChanged)
        {
            bool cover = _holds > 0 && _reveals == 0;
            if (cover == IsCovering && !(cover && statusChanged)) return;
            IsCovering = cover;
            if (cover) _surface.Show(_status);
            else _surface.Hide();
        }

        private sealed class Lease : IDisposable
        {
            private Action _release;

            internal Lease(Action release) => _release = release;

            public void Dispose()
            {
                Action release = _release;
                _release = null;
                release?.Invoke();
            }
        }
    }
}
