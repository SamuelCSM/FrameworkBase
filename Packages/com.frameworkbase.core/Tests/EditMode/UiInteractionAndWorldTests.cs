using System;
using NUnit.Framework;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Framework.Tests
{
    /// <summary>
    /// L1 UI 交互抑制、兜底长按、数值扩展缓存与世界空间投影单测。
    /// </summary>
    public class UiInteractionAndWorldTests
    {
        [Test]
        public void 按钮长按到点后松手_触发长按且抑制当次Button点击_下次短按恢复正常()
        {
            var go = new GameObject("CardButton", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            var eventSystemGo = new GameObject("EventSystem", typeof(EventSystem));
            try
            {
                Button btn = go.GetComponent<Button>();
                int clickCount = 0;
                int longPressCount = 0;

                btn.AddClick(() => clickCount++);
                btn.AddLongPress(() => longPressCount++, holdTime: 0.4f);

                UIEventListener listener = UIEventListener.Get(go);
                var pointer = new PointerEventData(eventSystemGo.GetComponent<EventSystem>());

                // 第一次按压：按住超过 0.4s，无 TimerManager 时走本地兜底时钟触发长按，松手同帧不触发 Button 点击
                listener.OnPointerDown(pointer);
                listener.AdvanceFallbackClock(0.45f);
                listener.OnPointerUp(pointer);
                btn.onClick.Invoke();

                Assert.AreEqual(1, longPressCount, "长按超过阈值应触发一次长按回调");
                Assert.AreEqual(0, clickCount, "已触发长按的同一次按压松手不得误触 Button 点击");

                // 第二次按压：短按未满阈值即松手，应正常触发点击而不触发长按
                listener.OnPointerDown(pointer);
                listener.AdvanceFallbackClock(0.1f);
                listener.OnPointerUp(pointer);
                btn.onClick.Invoke();

                Assert.AreEqual(1, longPressCount);
                Assert.AreEqual(1, clickCount, "后续正常短按应恢复触发 Button 点击");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(eventSystemGo);
            }
        }

        [Test]
        public void 按钮进入拖拽后松手_抑制当次Button点击且取消挂起长按()
        {
            var go = new GameObject("DragButton", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            var eventSystemGo = new GameObject("EventSystem", typeof(EventSystem));
            try
            {
                Button btn = go.GetComponent<Button>();
                int clickCount = 0;
                int longPressCount = 0;
                int dragEndCount = 0;

                btn.AddClick(() => clickCount++);
                btn.AddLongPress(() => longPressCount++, holdTime: 0.3f);
                btn.AddDrag(onEndDrag: _ => dragEndCount++);

                UIEventListener listener = UIEventListener.Get(go);
                var pointer = new PointerEventData(eventSystemGo.GetComponent<EventSystem>());

                listener.OnPointerDown(pointer);
                listener.OnBeginDrag(pointer);
                listener.AdvanceFallbackClock(0.5f);
                listener.OnPointerUp(pointer);
                listener.OnEndDrag(pointer);
                btn.onClick.Invoke();

                Assert.AreEqual(0, longPressCount, "进入拖拽后应立即取消长按计时");
                Assert.AreEqual(1, dragEndCount, "结束拖拽回调应正常执行");
                Assert.AreEqual(0, clickCount, "拖拽松手同帧不得触发 Button 点击");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(eventSystemGo);
            }
        }

        [Test]
        public void 非Button节点长按后松手_抑制OnPointerClick()
        {
            var go = new GameObject("CardImage", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            var eventSystemGo = new GameObject("EventSystem", typeof(EventSystem));
            try
            {
                int clickCount = 0;
                int longPressCount = 0;

                go.AddClick(() => clickCount++);
                go.AddLongPress(() => longPressCount++, holdTime: 0.25f);

                UIEventListener listener = UIEventListener.Get(go);
                listener.ClickCooldown = 0f;
                var pointer = new PointerEventData(eventSystemGo.GetComponent<EventSystem>());

                listener.OnPointerDown(pointer);
                listener.AdvanceFallbackClock(0.3f);
                listener.OnPointerUp(pointer);
                listener.OnPointerClick(pointer);

                Assert.AreEqual(1, longPressCount);
                Assert.AreEqual(0, clickCount, "非 Button 节点已触发长按时不得再触发点击");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(eventSystemGo);
            }
        }

        [Test]
        public void 数值TMP扩展_格式化正确且外部覆写后能恢复同步()
        {
            var go = new GameObject("Label", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
            try
            {
                var label = go.GetComponent<TextMeshProUGUI>();

                label.SetText(326);
                Assert.AreEqual("326", label.text);

                // 外部直接改写 text 后，再次以相同数值调用 SetText 应识别失效并恢复
                label.text = "--";
                label.SetText(326);
                Assert.AreEqual("326", label.text);

                label.SetIntPair(24, 52);
                Assert.AreEqual("24/52", label.text);

                label.SetClockSeconds(202);
                Assert.AreEqual("03:22", label.text);

                label.SetClockSeconds(-5);
                Assert.AreEqual("00:00", label.text);

                // 预热一次后，重复写入相同整数 / 比值 / 秒数在当前线程应为零字节堆分配
                label.SetIntPair(24, 52);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    label.SetIntPair(24, 52);
                }

                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.AreEqual(0L, allocated, "相同数值重复刷新 TMP 文本不应产生托管堆分配");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void 世界空间投影_相机背面剔除与距离缩放夹取正确()
        {
            var camGo = new GameObject("WorldCamera", typeof(Camera));
            var canvasGo = new GameObject("RootCanvas", typeof(RectTransform), typeof(Canvas));
            try
            {
                Camera cam = camGo.GetComponent<Camera>();
                cam.transform.position = new Vector3(0f, 10f, -10f);
                cam.transform.LookAt(Vector3.zero);

                Canvas canvas = canvasGo.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                RectTransform container = canvasGo.GetComponent<RectTransform>();
                container.sizeDelta = new Vector2(1920f, 1080f);

                // 视野正中心（原点）在相机前方，应成功投影
                bool frontOk = UIWorldUtility.TryWorldToCanvasLocalPoint(
                    cam, canvas, container, Vector3.zero, out _, out float depth);
                Assert.IsTrue(frontOk, "相机前方目标点应成功换算到画布局部坐标");
                Assert.Greater(depth, 10f);

                // 相机后方点（z = -30, y = 20）应返回 false 避免镜像幽灵坐标
                bool behindOk = UIWorldUtility.TryWorldToCanvasLocalPoint(
                    cam, canvas, container, new Vector3(0f, 20f, -30f), out _, out _);
                Assert.IsFalse(behindOk, "相机背面目标点应被直接剔除");

                Assert.AreEqual(1f, UIWorldUtility.CalculateDistanceScale(20f, 20f, 0.6f, 1.2f), 1e-4f);
                Assert.AreEqual(0.6f, UIWorldUtility.CalculateDistanceScale(100f, 20f, 0.6f, 1.2f), 1e-4f);
                Assert.AreEqual(1.2f, UIWorldUtility.CalculateDistanceScale(5f, 20f, 0.6f, 1.2f), 1e-4f);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(canvasGo);
            }
        }
    }
}
