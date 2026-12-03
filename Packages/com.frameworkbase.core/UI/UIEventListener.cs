using System;
using Framework.Core;
using UnityEngine;
using UnityEngine.EventSystems;

namespace Framework
{
    /// <summary>
    /// L1 UI 事件拦截组件：为任意 <see cref="GameObject"/> 提供统一的指针事件分发
    /// （点击防连击、长按、按下/抬起、开始拖拽/拖拽中/结束拖拽、指针移入/移出），
    /// 并在同一按压周期已触发长按或进入拖拽时自动抑制后续点击回调。
    /// <para>
    /// 业务层不直接挂载或操作本组件，统一经 <see cref="UIExtensions"/> 扩展方法绑定，
    /// 由扩展层统一完成 <see cref="UITracker"/> 埋点记录。
    /// </para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class UIEventListener : MonoBehaviour,
        IPointerClickHandler,
        IPointerDownHandler,
        IPointerUpHandler,
        IBeginDragHandler,
        IDragHandler,
        IEndDragHandler,
        IPointerEnterHandler,
        IPointerExitHandler
    {
        // ── 配置 ──────────────────────────────────────────────────────────
        /// <summary>防连击冷却时间（秒），仅对非 <see cref="UnityEngine.UI.Button"/> 的点击生效。</summary>
        public float ClickCooldown = 0.3f;

        /// <summary>长按触发阈值（秒，不受 <see cref="Time.timeScale"/> 影响）。</summary>
        public float LongPressThreshold = 0.5f;

        // ── 回调（由 UIExtensions 赋值，不对外暴露）──────────────────────
        internal Action<PointerEventData> clickHandler;
        internal Action<PointerEventData> longPressHandler;
        internal Action<PointerEventData> pointerDownHandler;
        internal Action<PointerEventData> pointerUpHandler;
        internal Action<PointerEventData> beginDragHandler;
        internal Action<PointerEventData> dragHandler;
        internal Action<PointerEventData> endDragHandler;
        internal Action<PointerEventData> pointerEnterHandler;
        internal Action<PointerEventData> pointerExitHandler;

        // ── 状态 ──────────────────────────────────────────────────────────
        private float _lastClickTime = -999f;
        private bool _isPointerDown;
        private bool _isDragging;

        /// <summary>当前按压周期是否已触发长按或拖拽，用于在松手同帧抑制误触点击。</summary>
        private bool _suppressClickForCurrentPress;

        /// <summary>松手或结束拖拽时的帧号，防止拖出按钮区域松手后残留标志吞掉下一帧的合法点击。</summary>
        private int _suppressClickFrame = -1;

        /// <summary>由 <see cref="TimerManager"/> 调度的长按定时器 ID（-1 表示未使用）。</summary>
        private int _longPressTimerId = -1;

        /// <summary>当 <see cref="GameEntry.Timer"/> 未就绪时启用本地非缩放时钟倒计时。</summary>
        private bool _useFallbackLongPressClock;

        /// <summary>本地非缩放时钟剩余秒数。</summary>
        private float _fallbackLongPressRemaining;

        /// <summary>长按触发时回传的指针事件数据，按下时记录。</summary>
        private PointerEventData _longPressEventData;

        // ── 静态工厂与点击抑制查询 ────────────────────────────────────────

        /// <summary>
        /// 获取或按需挂载目标 <see cref="GameObject"/> 上的 <see cref="UIEventListener"/>。
        /// </summary>
        /// <param name="go">目标节点；为 null 时返回 null。</param>
        /// <returns>目标节点上的监听器实例。</returns>
        public static UIEventListener Get(GameObject go)
        {
            if (go == null) return null;
            var listener = go.GetComponent<UIEventListener>();
            return listener != null ? listener : go.AddComponent<UIEventListener>();
        }

        /// <summary>
        /// 消费当前按压周期产生的 <see cref="UnityEngine.UI.Button"/> 点击抑制标记。
        /// 供 <see cref="UIExtensions.AddClick(UnityEngine.UI.Button, UnityEngine.Events.UnityAction)"/>
        /// 在 <c>Button.onClick</c> 触发前调用：若当次按压已触发长按或拖拽，则在松手同帧拦截点击。
        /// </summary>
        /// <param name="go">按钮所在节点。</param>
        /// <returns>需要抑制本次点击时返回 true。</returns>
        internal static bool ConsumeClickSuppression(GameObject go)
        {
            if (go == null) return false;
            var listener = go.GetComponent<UIEventListener>();
            if (listener == null || !listener._suppressClickForCurrentPress) return false;

            bool activeThisRelease = listener._isPointerDown || listener._suppressClickFrame == Time.frameCount;
            listener._suppressClickForCurrentPress = false;
            listener._suppressClickFrame = -1;
            return activeThisRelease;
        }

        // ── IPointerClickHandler ──────────────────────────────────────────

        /// <summary>
        /// 处理非 <see cref="UnityEngine.UI.Button"/> 节点的指针点击；已进入拖拽、已触发长按或处于冷却期内时忽略。
        /// </summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnPointerClick(PointerEventData eventData)
        {
            // Button 的普通点击经 UIExtensions.AddClick 走 Button.onClick，在那里通过 ConsumeClickSuppression 统一拦截
            if (GetComponent<UnityEngine.UI.Button>() != null) return;

            if (_isDragging || ConsumeSelfClickSuppression()) return;

            float now = Time.unscaledTime;
            if (now - _lastClickTime < ClickCooldown) return;
            _lastClickTime = now;

            clickHandler?.Invoke(eventData);
        }

        // ── IPointerDownHandler ───────────────────────────────────────────

        /// <summary>处理指针按下：重置当次按压的点击抑制状态，并在存在长按监听时启动计时。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnPointerDown(PointerEventData eventData)
        {
            _isPointerDown = true;
            _isDragging = false;
            _suppressClickForCurrentPress = false;
            _suppressClickFrame = -1;

            pointerDownHandler?.Invoke(eventData);

            if (longPressHandler != null)
            {
                CancelLongPress();
                _longPressEventData = eventData;
                float threshold = Mathf.Max(0.01f, LongPressThreshold);
                if (GameEntry.Timer != null)
                {
                    _longPressTimerId = GameEntry.Timer.AddTimer(OnLongPressElapsed, threshold, useRealTime: true);
                }
                else
                {
                    // 单测或独立预览场景未初始化 GameEntry.Timer 时，回退至组件自身的非缩放时钟推进
                    _useFallbackLongPressClock = true;
                    _fallbackLongPressRemaining = threshold;
                }
            }
        }

        // ── IPointerUpHandler ─────────────────────────────────────────────

        /// <summary>处理指针抬起：锁定当帧抑制窗口并取消尚未到点的长按计时。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnPointerUp(PointerEventData eventData)
        {
            _isPointerDown = false;
            if (_suppressClickForCurrentPress)
            {
                _suppressClickFrame = Time.frameCount;
            }

            CancelLongPress();
            pointerUpHandler?.Invoke(eventData);
        }

        // ── IBeginDragHandler ─────────────────────────────────────────────

        /// <summary>处理开始拖拽：标记本次按压抑制松手点击并取消长按计时。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnBeginDrag(PointerEventData eventData)
        {
            _isDragging = true;
            _suppressClickForCurrentPress = true;
            _suppressClickFrame = Time.frameCount;
            CancelLongPress();
            beginDragHandler?.Invoke(eventData);
        }

        // ── IDragHandler ──────────────────────────────────────────────────

        /// <summary>处理拖拽移动。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnDrag(PointerEventData eventData)
            => dragHandler?.Invoke(eventData);

        // ── IEndDragHandler ───────────────────────────────────────────────

        /// <summary>处理结束拖拽：保持同帧抑制窗口以拦截紧随其后的点击事件。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnEndDrag(PointerEventData eventData)
        {
            _isDragging = false;
            if (_suppressClickForCurrentPress)
            {
                _suppressClickFrame = Time.frameCount;
            }

            endDragHandler?.Invoke(eventData);
        }

        // ── IPointerEnterHandler / IPointerExitHandler ────────────────────

        /// <summary>处理指针移入目标区域。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnPointerEnter(PointerEventData eventData)
            => pointerEnterHandler?.Invoke(eventData);

        /// <summary>处理指针移出目标区域。</summary>
        /// <param name="eventData">指针事件数据。</param>
        public void OnPointerExit(PointerEventData eventData)
            => pointerExitHandler?.Invoke(eventData);

        // ── 兜底时钟与测试推进 ────────────────────────────────────────────

        /// <summary>当全局 <see cref="TimerManager"/> 不存在时，每帧按非缩放时间推进长按倒计时。</summary>
        private void Update()
        {
            if (!_useFallbackLongPressClock) return;
            AdvanceFallbackClock(Time.unscaledDeltaTime);
        }

        /// <summary>
        /// 推进本地兜底长按时钟，供运行时 <see cref="Update"/> 与 EditMode 单测确定性驱动共用。
        /// </summary>
        /// <param name="unscaledDeltaSeconds">推进的非缩放秒数。</param>
        internal void AdvanceFallbackClock(float unscaledDeltaSeconds)
        {
            if (!_useFallbackLongPressClock || unscaledDeltaSeconds <= 0f) return;
            if (!_isPointerDown || _isDragging)
            {
                CancelLongPress();
                return;
            }

            _fallbackLongPressRemaining -= unscaledDeltaSeconds;
            if (_fallbackLongPressRemaining <= 0f)
            {
                _useFallbackLongPressClock = false;
                _fallbackLongPressRemaining = 0f;
                OnLongPressElapsed();
            }
        }

        // ── 长按触发与清理 ────────────────────────────────────────────────

        /// <summary>长按计时到点回调：仍处于按下且未拖拽时触发长按，并标记抑制松手点击。</summary>
        private void OnLongPressElapsed()
        {
            _longPressTimerId = -1;
            _useFallbackLongPressClock = false;
            if (!_isPointerDown || _isDragging) return;

            _suppressClickForCurrentPress = true;
            _suppressClickFrame = Time.frameCount;
            longPressHandler?.Invoke(_longPressEventData);
        }

        /// <summary>消费自身非 Button 点击的抑制标记。</summary>
        private bool ConsumeSelfClickSuppression()
        {
            if (!_suppressClickForCurrentPress) return false;
            bool activeThisRelease = _isPointerDown || _suppressClickFrame == Time.frameCount;
            _suppressClickForCurrentPress = false;
            _suppressClickFrame = -1;
            return activeThisRelease;
        }

        /// <summary>组件禁用时清空按压/拖拽状态并回收未完成的长按计时。</summary>
        private void OnDisable()
        {
            _isPointerDown = false;
            _isDragging = false;
            _suppressClickForCurrentPress = false;
            _suppressClickFrame = -1;
            CancelLongPress();
        }

        /// <summary>取消挂起的长按计时器与本地兜底时钟。</summary>
        private void CancelLongPress()
        {
            _useFallbackLongPressClock = false;
            _fallbackLongPressRemaining = 0f;
            _longPressEventData = null;

            if (_longPressTimerId == -1) return;
            GameEntry.Timer?.CancelTimer(_longPressTimerId);
            _longPressTimerId = -1;
        }
    }
}
