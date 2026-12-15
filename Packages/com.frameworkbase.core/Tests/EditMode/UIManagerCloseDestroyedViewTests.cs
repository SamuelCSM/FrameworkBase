using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Framework.Tests
{
    /// <summary>
    /// 关闭界面对象已被引擎先行销毁的窗口：进程退出或场景整体卸载时，引擎销毁对象的顺序不定，
    /// 持有窗口的业务对象可能在界面对象之后才去关闭它。此时关闭回调、生命周期事件与登记清理照常完成，
    /// 不得访问已销毁的对象。用代码工厂窗口隔离 Addressables，Bootstrap 只注入根 Canvas 不跑 Awake。
    /// </summary>
    public class UIManagerCloseDestroyedViewTests
    {
        private sealed class TestView : UIView { }

        private sealed class CountingWindow : UIBase<TestView>
        {
            public int Closed;
            public int Destroyed;

            protected override UIAnimationConfig AnimConfig => UIAnimationConfig.None;

            protected override void OnClose() => Closed++;
            protected override void OnDestroy() => Destroyed++;
        }

        private GameObject _bootstrapRoot;
        private UIManager _ui;
        private readonly List<GameObject> _built = new List<GameObject>();
        private readonly List<UIWindowPhase> _phases = new List<UIWindowPhase>();
        private IDisposable _lifecycle;

        [SetUp]
        public void SetUp()
        {
            _built.Clear();
            _phases.Clear();

            _bootstrapRoot = new GameObject("UIRoot", typeof(Canvas));
            var bootstrap = _bootstrapRoot.AddComponent<UIBootstrap>();
            var so = new SerializedObject(bootstrap);
            so.FindProperty("_uiRootCanvas").objectReferenceValue = _bootstrapRoot.GetComponent<Canvas>();
            so.ApplyModifiedPropertiesWithoutUndo();

            _ui = new UIManager();
            _ui.OnInit();
            _ui.SetBootstrap(bootstrap);
            _ui.RegisterCodeUI<CountingWindow>(BuildWindowRoot, UILayer.Popup);
            _lifecycle = _ui.SubscribeWindowLifecycle(e => _phases.Add(e.Phase));
        }

        [TearDown]
        public void TearDown()
        {
            _lifecycle?.Dispose();
            // 先销毁界面对象再关管理器：关管理器本身也要容忍已销毁的界面对象
            foreach (GameObject go in _built)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _ui.OnShutdown();
            UnityEngine.Object.DestroyImmediate(_bootstrapRoot);
        }

        [Test]
        public void 同步关闭_界面对象已销毁_照常回调并清理登记()
        {
            CountingWindow window = OpenThenDestroyView();

            Assert.DoesNotThrow(() => _ui.CloseUI(window));

            AssertClosedAndUnregistered(window);
        }

        [Test]
        public void 异步关闭_界面对象已销毁_照常回调并清理登记()
        {
            CountingWindow window = OpenThenDestroyView();

            Assert.DoesNotThrow(() => _ui.CloseUIAsync(window).GetAwaiter().GetResult());

            AssertClosedAndUnregistered(window);
        }

        [Test]
        public void 界面对象已销毁的窗口关闭后_再次打开会重新构建()
        {
            CountingWindow first = OpenThenDestroyView();
            _ui.CloseUI(first);

            CountingWindow second = _ui.OpenUIAsync<CountingWindow>().GetAwaiter().GetResult();

            Assert.IsNotNull(second);
            Assert.AreNotSame(first, second, "登记已清理，不得复用界面对象已销毁的旧窗口");
            Assert.AreEqual(2, _built.Count);
            Assert.IsTrue(_built[1] != null && _built[1].activeSelf);
        }

        [Test]
        public void 关闭管理器_界面对象已销毁_仍回调窗口关闭()
        {
            CountingWindow window = OpenThenDestroyView();

            Assert.DoesNotThrow(() => _ui.OnShutdown());

            Assert.IsFalse(window.IsOpened);
            Assert.AreEqual(1, window.Closed);
        }

        private CountingWindow OpenThenDestroyView()
        {
            CountingWindow window = _ui.OpenUIAsync<CountingWindow>().GetAwaiter().GetResult();
            Assert.IsNotNull(window);
            Assert.IsTrue(window.IsOpened);
            Assert.AreEqual(1, _built.Count);
            UnityEngine.Object.DestroyImmediate(_built[0]);
            _phases.Clear();
            return window;
        }

        private void AssertClosedAndUnregistered(CountingWindow window)
        {
            Assert.IsFalse(window.IsOpened);
            Assert.AreEqual(1, window.Closed, "OnClose 须照常回调，业务在此释放本局引用");
            Assert.AreEqual(1, window.Destroyed, "界面对象不能回收复用，窗口逻辑须随之销毁");
            CollectionAssert.AreEqual(new[] { UIWindowPhase.Closing, UIWindowPhase.Closed }, _phases);
            Assert.IsFalse(_ui.IsUIOpened<CountingWindow>());
            Assert.AreEqual(0, _ui.GetStackDepth());
            Assert.IsNull(_ui.GetTopUI());
        }

        private GameObject BuildWindowRoot(Transform parent)
        {
            var go = new GameObject("CountingWindow", typeof(RectTransform), typeof(TestView));
            go.transform.SetParent(parent, false);
            _built.Add(go);
            return go;
        }
    }
}
