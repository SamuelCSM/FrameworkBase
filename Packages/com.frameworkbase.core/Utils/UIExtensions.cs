using System;
using System.Runtime.CompilerServices;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Framework
{
    /// <summary>
    /// Unity UI 组件扩展方法
    ///
    /// 设计原则：
    ///   1. 所有方法做 null 守护，调用方无需提前判空
    ///   2. 赋值前做 dirty check，避免触发不必要的 UI 重绘
    ///   3. 以 Extension Method 方式挂载在原生 Unity 类型上，IDE 自动补全发现
    ///   4. 事件绑定统一经过 UITracker，业务层零感知地记录操作路径
    ///
    /// 使用示例（在 UIBase 子类的 OnInit 中）：
    ///   View.btnClose.AddClick(() => Close());           // 普通点击（自动埋点）
    ///   View.btnIcon.AddLongPress(() => OnLongPress());  // 长按
    ///   View.panel.AddDrag(onBegin, onDrag, onEnd);      // 拖拽
    ///   View.progressBar.SetProgress(0.5f);
    ///   View.panelError.SetVisible(false);
    /// </summary>
    public static class UIExtensions
    {
        // ── GameObject ─────────────────────────────────────────────────────

        /// <summary>设置 GameObject 显隐（含 null 检查 + dirty check）</summary>
        public static void SetVisible(this GameObject go, bool visible)
        {
            if (go == null || go.activeSelf == visible) return;
            go.SetActive(visible);
        }

        // ── Component（自动取 .gameObject）────────────────────────────────

        /// <summary>设置组件所在 GameObject 的显隐</summary>
        public static void SetVisible(this Component comp, bool visible)
        {
            if (comp == null) return;
            comp.gameObject.SetVisible(visible);
        }

        // ── Button 点击 ────────────────────────────────────────────────────

        /// <summary>
        /// 经 <c>AddClick</c> 绑定的点击真正生效（未被长按 / 拖拽抑制）时、业务回调执行之前触发，参数为被点击的对象。
        /// 供业务挂点击音效、震动等统一反馈（见 ADR-018）；与 <see cref="UITracker"/> 埋点开关无关。
        /// <c>AppendClick</c> 是在已有绑定上追加的监听，不再重复触发，避免一次点击响两声。只在主线程触发。
        /// </summary>
        public static event Action<GameObject> ClickPerformed;

        /// <summary>触发 <see cref="ClickPerformed"/>；订阅者异常只记日志，不打断业务点击回调。</summary>
        private static void RaiseClickPerformed(GameObject go)
        {
            Action<GameObject> handler = ClickPerformed;
            if (handler == null) return;
            try { handler(go); }
            catch (Exception ex) { GameLog.Error("UIExtensions.ClickPerformed 订阅者异常：" + ex); }
        }

        /// <summary>
        /// 跟踪单个 <see cref="Button"/> 上由 <see cref="AddClick(Button, UnityAction)"/> 绑定的业务回调，
        /// 重复绑定时只替换业务回调本身，避免误删 <c>UITargetRegistry</c> 等框架监听器。
        /// </summary>
        private sealed class ButtonClickSlot
        {
            /// <summary>最近一次通过 <see cref="AddClick(Button, UnityAction)"/> 注册的包装监听。</summary>
            public UnityAction Handler;
        }

        private static readonly ConditionalWeakTable<Button, ButtonClickSlot> _buttonClickSlots =
            new ConditionalWeakTable<Button, ButtonClickSlot>();

        /// <summary>
        /// 替换当前按钮通过 <see cref="AddClick(Button, UnityAction)"/> 绑定的业务点击回调，并自动向 UITracker 上报。
        /// 仅移除上一次由本方法注册的监听，保留 <c>UITargetRegistry</c> 与 Inspector 持久监听等其他订阅者。
        /// </summary>
        /// <param name="btn">目标按钮。</param>
        /// <param name="action">新的点击回调；传 null 表示仅解绑先前通过本方法注册的回调。</param>
        public static void AddClick(this Button btn, UnityAction action)
        {
            if (btn == null) return;

            ButtonClickSlot slot = _buttonClickSlots.GetOrCreateValue(btn);
            if (slot.Handler != null)
            {
                btn.onClick.RemoveListener(slot.Handler);
                slot.Handler = null;
            }

            if (action == null) return;

            UnityAction wrapped = () =>
            {
                if (UIEventListener.ConsumeClickSuppression(btn.gameObject)) return;
                UITracker.Record(btn.gameObject, UIEventType.Click);
                RaiseClickPerformed(btn.gameObject);
                action.Invoke();
            };
            slot.Handler = wrapped;
            btn.onClick.AddListener(wrapped);
        }

        /// <summary>追加点击监听（不清除已有监听，自动埋点；已触发长按或拖拽时同样抑制当次点击）</summary>
        public static void AppendClick(this Button btn, UnityAction action)
        {
            if (btn == null) return;
            btn.onClick.AddListener(() =>
            {
                if (UIEventListener.ConsumeClickSuppression(btn.gameObject)) return;
                UITracker.Record(btn.gameObject, UIEventType.Click);
                action?.Invoke();
            });
        }

        /// <summary>
        /// 为非 Button 组件绑定点击（Component 版，清除旧监听）。
        /// 适用于 Image、RectTransform 等没有 Button 组件的可点击区域。
        /// </summary>
        public static void AddClick(this Component comp, Action action)
        {
            if (comp == null || action == null) return;
            AddClick(comp.gameObject, action);
        }

        /// <summary>
        /// 为非 Button GameObject 绑定点击（GameObject 版，清除旧监听）。
        /// 适用于 panelXxx 等直接持有 GameObject 引用的场景。
        /// </summary>
        public static void AddClick(this GameObject go, Action action)
        {
            if (go == null || action == null) return;
            var listener = UIEventListener.Get(go);
            listener.clickHandler = _ =>
            {
                UITracker.Record(go, UIEventType.Click);
                RaiseClickPerformed(go);
                action.Invoke();
            };
        }

        /// <summary>追加点击监听（Component 版，不清除已有监听）</summary>
        public static void AppendClick(this Component comp, Action action)
        {
            if (comp == null || action == null) return;
            AppendClick(comp.gameObject, action);
        }

        /// <summary>追加点击监听（GameObject 版，不清除已有监听）</summary>
        public static void AppendClick(this GameObject go, Action action)
        {
            if (go == null || action == null) return;
            var listener = UIEventListener.Get(go);
            var existing = listener.clickHandler;
            listener.clickHandler = e =>
            {
                existing?.Invoke(e);
                UITracker.Record(go, UIEventType.Click);
                action.Invoke();
            };
        }

        /// <summary>设置 Selectable 组件是否可交互（含 dirty check）</summary>
        public static void SetInteractable(this Selectable sel, bool interactable)
        {
            if (sel == null || sel.interactable == interactable) return;
            sel.interactable = interactable;
        }

        // ── 长按 ──────────────────────────────────────────────────────────
        // Component 版：适用于 Button、Image 等所有组件（Button IS-A Component）
        // GameObject 版：适用于只有 GameObject 引用的场景（如 panelXxx）

        /// <summary>
        /// 绑定长按回调（触发阈值默认 0.5 秒）。
        /// Component 版，Button / Image / RectTransform 等均可直接调用。
        /// </summary>
        public static void AddLongPress(this Component comp, Action action, float holdTime = 0.5f)
        {
            if (comp == null || action == null) return;
            AddLongPress(comp.gameObject, action, holdTime);
        }

        /// <summary>绑定长按回调（GameObject 版）</summary>
        public static void AddLongPress(this GameObject go, Action action, float holdTime = 0.5f)
        {
            if (go == null || action == null) return;
            var listener = UIEventListener.Get(go);
            listener.LongPressThreshold = holdTime;
            listener.longPressHandler = _ =>
            {
                UITracker.Record(go, UIEventType.LongPress);
                action.Invoke();
            };
        }

        // ── Pointer Down / Up ──────────────────────────────────────────────

        /// <summary>绑定 Pointer 按下回调（Component 版，含自动埋点）</summary>
        public static void AddPointerDown(this Component comp, Action<PointerEventData> action)
        {
            if (comp == null || action == null) return;
            AddPointerDown(comp.gameObject, action);
        }

        /// <summary>绑定 Pointer 按下回调（GameObject 版）</summary>
        public static void AddPointerDown(this GameObject go, Action<PointerEventData> action)
        {
            if (go == null || action == null) return;
            UIEventListener.Get(go).pointerDownHandler = e =>
            {
                UITracker.Record(go, UIEventType.PointerDown);
                action.Invoke(e);
            };
        }

        /// <summary>绑定 Pointer 抬起回调（Component 版，含自动埋点）</summary>
        public static void AddPointerUp(this Component comp, Action<PointerEventData> action)
        {
            if (comp == null || action == null) return;
            AddPointerUp(comp.gameObject, action);
        }

        /// <summary>绑定 Pointer 抬起回调（GameObject 版）</summary>
        public static void AddPointerUp(this GameObject go, Action<PointerEventData> action)
        {
            if (go == null || action == null) return;
            UIEventListener.Get(go).pointerUpHandler = e =>
            {
                UITracker.Record(go, UIEventType.PointerUp);
                action.Invoke(e);
            };
        }

        // ── 拖拽 ──────────────────────────────────────────────────────────

        /// <summary>
        /// 绑定完整拖拽回调（Component 版）。
        /// BeginDrag 和 EndDrag 自动埋点；onDrag 高频回调不埋点以节省性能。
        /// </summary>
        public static void AddDrag(
            this Component comp,
            Action<PointerEventData> onBeginDrag = null,
            Action<PointerEventData> onDrag      = null,
            Action<PointerEventData> onEndDrag   = null)
        {
            if (comp == null) return;
            AddDrag(comp.gameObject, onBeginDrag, onDrag, onEndDrag);
        }

        /// <summary>绑定完整拖拽回调（GameObject 版）</summary>
        public static void AddDrag(
            this GameObject go,
            Action<PointerEventData> onBeginDrag = null,
            Action<PointerEventData> onDrag      = null,
            Action<PointerEventData> onEndDrag   = null)
        {
            if (go == null) return;
            var listener = UIEventListener.Get(go);

            if (onBeginDrag != null)
                listener.beginDragHandler = e =>
                {
                    UITracker.Record(go, UIEventType.BeginDrag);
                    onBeginDrag.Invoke(e);
                };

            if (onDrag != null)
                listener.dragHandler = onDrag;  // 高频，不埋点

            if (onEndDrag != null)
                listener.endDragHandler = e =>
                {
                    UITracker.Record(go, UIEventType.EndDrag);
                    onEndDrag.Invoke(e);
                };
        }

        // ── Pointer Enter / Exit ───────────────────────────────────────────

        /// <summary>绑定鼠标/手指进入区域回调（Component 版）</summary>
        public static void AddPointerEnter(this Component comp, Action<PointerEventData> action)
        {
            if (comp == null || action == null) return;
            UIEventListener.Get(comp.gameObject).pointerEnterHandler = action;
        }

        /// <summary>绑定鼠标/手指进入区域回调（GameObject 版）</summary>
        public static void AddPointerEnter(this GameObject go, Action<PointerEventData> action)
        {
            if (go == null || action == null) return;
            UIEventListener.Get(go).pointerEnterHandler = action;
        }

        /// <summary>绑定鼠标/手指离开区域回调（Component 版）</summary>
        public static void AddPointerExit(this Component comp, Action<PointerEventData> action)
        {
            if (comp == null || action == null) return;
            UIEventListener.Get(comp.gameObject).pointerExitHandler = action;
        }

        /// <summary>绑定鼠标/手指离开区域回调（GameObject 版）</summary>
        public static void AddPointerExit(this GameObject go, Action<PointerEventData> action)
        {
            if (go == null || action == null) return;
            UIEventListener.Get(go).pointerExitHandler = action;
        }

        // ── TMP_Text ───────────────────────────────────────────────────────

        /// <summary>设置 TMP 文字（含 null 检查 + dirty check）</summary>
        public static void SetText(this TMP_Text label, string text)
        {
            if (label == null) return;
            text ??= string.Empty;
            text = Language.ResolveAutoText(text);
            if (label.text == text) return;
            label.text = text;
        }

        /// <summary>设置 TMP 多语言文字。</summary>
        public static void SetLang(this TMP_Text label, string key)
        {
            if (label == null) return;

            if (label is UI.TextMeshProEx ex)
            {
                ex.SetLang(key);
                return;
            }

            label.text = Language.Get(key);
        }

        /// <summary>设置带格式化参数的 TMP 多语言文字。</summary>
        public static void SetLang(this TMP_Text label, string key, params object[] args)
        {
            if (label == null) return;

            if (label is UI.TextMeshProEx ex)
            {
                ex.SetLang(key, args);
                return;
            }

            label.text = Language.Get(key, args);
        }

        /// <summary>缓存单个 <see cref="TMP_Text"/> 最近一次通过数值扩展写入的格式与原始值，避免高频 HUD 每帧分配字符串。</summary>
        private sealed class NumericTextCache
        {
            public byte Kind;
            public long First;
            public long Second;
            public string LastText;
        }

        private const byte NumericKindInt = 1;
        private const byte NumericKindLong = 2;
        private const byte NumericKindPair = 3;
        private const byte NumericKindClock = 4;
        private const int SmallIntCacheSize = 2049;

        private static readonly string[] _smallIntStrings = BuildSmallIntStrings();
        private static readonly ConditionalWeakTable<TMP_Text, NumericTextCache> _numericCaches =
            new ConditionalWeakTable<TMP_Text, NumericTextCache>();

        /// <summary>预生成常见非负整数字符串表（0..2048），覆盖费用、人口、库存、倒计时等高频数值展示。</summary>
        private static string[] BuildSmallIntStrings()
        {
            var table = new string[SmallIntCacheSize];
            for (int i = 0; i < SmallIntCacheSize; i++)
            {
                table[i] = i.ToString();
            }

            return table;
        }

        /// <summary>取非负小整数的预缓存字符串；超出缓存范围时退回常规格式化。</summary>
        private static string FormatCachedInt(int value)
            => (uint)value < SmallIntCacheSize ? _smallIntStrings[value] : value.ToString();

        /// <summary>设置 TMP 整数文字（含最近值脏检查与小整数字符串复用，值未变时零堆分配）。</summary>
        /// <param name="label">目标文本组件。</param>
        /// <param name="value">要显示的整数值。</param>
        public static void SetText(this TMP_Text label, int value)
        {
            if (label == null) return;
            NumericTextCache cache = _numericCaches.GetOrCreateValue(label);
            if (cache.Kind == NumericKindInt && cache.First == value && ReferenceEquals(label.text, cache.LastText))
            {
                return;
            }

            string formatted = FormatCachedInt(value);
            cache.Kind = NumericKindInt;
            cache.First = value;
            cache.Second = 0;
            cache.LastText = formatted;
            if (label.text != formatted)
            {
                label.text = formatted;
            }
        }

        /// <summary>设置 TMP 长整数文字（含最近值脏检查，值未变时零堆分配）。</summary>
        /// <param name="label">目标文本组件。</param>
        /// <param name="value">要显示的长整数值。</param>
        public static void SetText(this TMP_Text label, long value)
        {
            if (label == null) return;
            NumericTextCache cache = _numericCaches.GetOrCreateValue(label);
            if (cache.Kind == NumericKindLong && cache.First == value && ReferenceEquals(label.text, cache.LastText))
            {
                return;
            }

            string formatted = value >= 0 && value < SmallIntCacheSize
                ? _smallIntStrings[(int)value]
                : value.ToString();
            cache.Kind = NumericKindLong;
            cache.First = value;
            cache.Second = 0;
            cache.LastText = formatted;
            if (label.text != formatted)
            {
                label.text = formatted;
            }
        }

        /// <summary>设置 TMP 浮点文字（可指定格式串）。</summary>
        /// <param name="label">目标文本组件。</param>
        /// <param name="value">要显示的浮点值。</param>
        /// <param name="format">标准数值格式串。</param>
        public static void SetText(this TMP_Text label, float value, string format = "0.##")
            => label.SetText(value.ToString(format));

        /// <summary>
        /// 设置形如 <c>current/max</c> 的双整数比值文本（如人口 <c>24/52</c>），两个整数均未变时零堆分配。
        /// </summary>
        /// <param name="label">目标文本组件。</param>
        /// <param name="current">分子数值。</param>
        /// <param name="max">分母数值。</param>
        public static void SetIntPair(this TMP_Text label, int current, int max)
        {
            if (label == null) return;
            NumericTextCache cache = _numericCaches.GetOrCreateValue(label);
            if (cache.Kind == NumericKindPair && cache.First == current && cache.Second == max &&
                ReferenceEquals(label.text, cache.LastText))
            {
                return;
            }

            string formatted = string.Concat(FormatCachedInt(current), "/", FormatCachedInt(max));
            cache.Kind = NumericKindPair;
            cache.First = current;
            cache.Second = max;
            cache.LastText = formatted;
            if (label.text != formatted)
            {
                label.text = formatted;
            }
        }

        /// <summary>
        /// 设置形如 <c>MM:SS</c> 的秒级时钟或倒计时文本（负值夹为 <c>00:00</c>），秒数未变时零堆分配。
        /// </summary>
        /// <param name="label">目标文本组件。</param>
        /// <param name="totalSeconds">总秒数。</param>
        public static void SetClockSeconds(this TMP_Text label, int totalSeconds)
        {
            if (label == null) return;
            int clamped = totalSeconds < 0 ? 0 : totalSeconds;
            NumericTextCache cache = _numericCaches.GetOrCreateValue(label);
            if (cache.Kind == NumericKindClock && cache.First == clamped &&
                ReferenceEquals(label.text, cache.LastText))
            {
                return;
            }

            int minutes = clamped / 60;
            int seconds = clamped % 60;
            string minPart = minutes < 10 ? string.Concat("0", FormatCachedInt(minutes)) : FormatCachedInt(minutes);
            string secPart = seconds < 10 ? string.Concat("0", FormatCachedInt(seconds)) : FormatCachedInt(seconds);
            string formatted = string.Concat(minPart, ":", secPart);
            cache.Kind = NumericKindClock;
            cache.First = clamped;
            cache.Second = 0;
            cache.LastText = formatted;
            if (label.text != formatted)
            {
                label.text = formatted;
            }
        }

        // ── Slider ─────────────────────────────────────────────────────────

        /// <summary>设置 Slider 进度（0~1，含 Clamp + dirty check）</summary>
        public static void SetProgress(this Slider slider, float value)
        {
            if (slider == null) return;
            float v = Mathf.Clamp01(value);
            if (Mathf.Abs(slider.value - v) < 0.001f) return;
            slider.value = v;
        }

        // ── Image ──────────────────────────────────────────────────────────

        /// <summary>设置 Image.fillAmount（0~1，含 dirty check），适用于圆形/扇形进度条</summary>
        public static void SetFillAmount(this Image image, float value)
        {
            if (image == null) return;
            float v = Mathf.Clamp01(value);
            if (Mathf.Abs(image.fillAmount - v) < 0.001f) return;
            image.fillAmount = v;
        }

        // ── Graphic（Image / Text / RawImage 的基类）──────────────────────

        /// <summary>设置颜色（保留原 alpha，含 dirty check）</summary>
        public static void SetColor(this Graphic graphic, Color color)
        {
            if (graphic == null) return;
            color.a = graphic.color.a;
            if (graphic.color == color) return;
            graphic.color = color;
        }

        /// <summary>设置颜色（含 alpha）</summary>
        public static void SetColorFull(this Graphic graphic, Color color)
        {
            if (graphic == null) return;
            if (graphic.color == color) return;
            graphic.color = color;
        }

        /// <summary>设置 alpha（含 dirty check）</summary>
        public static void SetAlpha(this Graphic graphic, float alpha)
        {
            if (graphic == null) return;
            float a = Mathf.Clamp01(alpha);
            if (Mathf.Abs(graphic.color.a - a) < 0.001f) return;
            Color c = graphic.color;
            c.a = a;
            graphic.color = c;
        }

        // ── CanvasGroup ────────────────────────────────────────────────────

        /// <summary>设置 CanvasGroup.alpha（含 Clamp）</summary>
        public static void SetAlpha(this CanvasGroup cg, float alpha)
        {
            if (cg == null) return;
            cg.alpha = Mathf.Clamp01(alpha);
        }

        /// <summary>
        /// 同时设置 CanvasGroup 的可交互性与射线检测。
        /// 常见场景：打开 Loading 时屏蔽所有输入。
        /// </summary>
        public static void SetInteractable(this CanvasGroup cg, bool interactable)
        {
            if (cg == null) return;
            cg.interactable    = interactable;
            cg.blocksRaycasts  = interactable;
        }

        // ── Transform ─────────────────────────────────────────────────────

        /// <summary>等比缩放（含 dirty check）</summary>
        public static void SetScale(this Transform trans, float scale)
        {
            if (trans == null) return;
            Vector3 s = new Vector3(scale, scale, scale);
            if (trans.localScale == s) return;
            trans.localScale = s;
        }

        /// <summary>非等比缩放（z 恒为 1）</summary>
        public static void SetScale(this Transform trans, Vector2 scale)
        {
            if (trans == null) return;
            trans.localScale = new Vector3(scale.x, scale.y, 1f);
        }

        // ── RectTransform ──────────────────────────────────────────────────

        /// <summary>设置 anchoredPosition（含 dirty check，阈值 0.5px）</summary>
        public static void SetAnchoredPosition(this RectTransform rect, Vector2 pos)
        {
            if (rect == null) return;
            if (Mathf.Abs(rect.anchoredPosition.x - pos.x) < 0.5f &&
                Mathf.Abs(rect.anchoredPosition.y - pos.y) < 0.5f) return;
            rect.anchoredPosition = pos;
        }

        /// <summary>设置 sizeDelta</summary>
        public static void SetSizeDelta(this RectTransform rect, Vector2 size)
        {
            if (rect == null) return;
            rect.sizeDelta = size;
        }
    }
}
