using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Framework.Tests
{
    /// <summary>
    /// UIManager 打开失败路径单测：窗口 OnInit 抛异常时，已构建的界面对象须按来源回收、不留登记；
    /// OnOpen 抛异常时按"打开后立即关闭"收尾，注销窗口、恢复被覆盖的栈顶、回收界面对象。两种情况异常都原样抛给调用方。
    /// 用代码工厂窗口隔离 Addressables，Bootstrap 只注入根 Canvas 不跑 Awake。
    /// </summary>
    public class UIManagerOpenFailureTests
    {
        private sealed class TestView : UIView { }

        private sealed class TrackedDisposable : IDisposable
        {
            public bool Disposed;
            public void Dispose() => Disposed = true;
        }

        private sealed class InitFailWindow : UIBase<TestView>
        {
            public static readonly InvalidOperationException Failure =
                new InvalidOperationException("OnInit 主题缺失");
            public static readonly List<TrackedDisposable> Registered = new List<TrackedDisposable>();
            public static readonly List<InitFailWindow> Created = new List<InitFailWindow>();

            public InitFailWindow() => Created.Add(this);

            protected override void OnInit()
            {
                Registered.Add(AutoDispose(new TrackedDisposable()));
                throw Failure;
            }
        }

        private sealed class OpenFailWindow : UIBase<TestView>
        {
            public static readonly InvalidOperationException Failure =
                new InvalidOperationException("OnOpen 数据缺失");
            public static readonly List<OpenFailWindow> Created = new List<OpenFailWindow>();
            public int Closed;
            public int Destroyed;

            public OpenFailWindow() => Created.Add(this);

            protected override UIAnimationConfig AnimConfig => UIAnimationConfig.None;
            protected override void OnOpen(object userData) => throw Failure;
            protected override void OnClose() => Closed++;
            protected override void OnDestroy() => Destroyed++;
        }

        private sealed class StackWindow : UIBase<TestView>
        {
            protected override UIAnimationConfig AnimConfig => UIAnimationConfig.None;
        }

        private GameObject _bootstrapRoot;
        private UIManager _ui;
        private readonly List<GameObject> _built = new List<GameObject>();
        private readonly List<UIWindowLifecycleEvent> _events = new List<UIWindowLifecycleEvent>();
        private IDisposable _lifecycle;

        [SetUp]
        public void SetUp()
        {
            InitFailWindow.Registered.Clear();
            InitFailWindow.Created.Clear();
            OpenFailWindow.Created.Clear();
            _built.Clear();
            _events.Clear();

            _bootstrapRoot = new GameObject("UIRoot", typeof(Canvas));
            var bootstrap = _bootstrapRoot.AddComponent<UIBootstrap>();
            var so = new SerializedObject(bootstrap);
            so.FindProperty("_uiRootCanvas").objectReferenceValue = _bootstrapRoot.GetComponent<Canvas>();
            so.ApplyModifiedPropertiesWithoutUndo();

            _ui = new UIManager();
            _ui.OnInit();
            _ui.SetBootstrap(bootstrap);
            _lifecycle = _ui.SubscribeWindowLifecycle(e => _events.Add(e));
        }

        [TearDown]
        public void TearDown()
        {
            _lifecycle?.Dispose();
            _ui.OnShutdown();
            foreach (GameObject go in _built)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            UnityEngine.Object.DestroyImmediate(_bootstrapRoot);
        }

        [Test]
        public void OnInit抛异常时回收界面对象清理登记并原样抛出()
        {
            _ui.RegisterCodeUI<InitFailWindow>(BuildWindowRoot, UILayer.Popup);

            var thrown = Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<InitFailWindow>().GetAwaiter().GetResult());

            Assert.AreSame(InitFailWindow.Failure, thrown, "调用方须拿到 OnInit 抛出的原异常");
            Assert.AreEqual(1, _built.Count);
            Assert.IsTrue(_built[0] == null, "工厂构建的界面对象须被销毁");
            Assert.IsFalse(_ui.IsUIOpened<InitFailWindow>());
            Assert.AreEqual(0, _ui.GetUICount<InitFailWindow>());
            Assert.AreEqual(0, _ui.GetStackDepth());
            Assert.IsNull(_ui.GetTopUI());
            Assert.IsEmpty(_events, "初始化失败的窗口不得发布任何生命周期事件");
        }

        [Test]
        public void OnInit抛异常时释放其已托管的句柄且窗口不算已初始化()
        {
            _ui.RegisterCodeUI<InitFailWindow>(BuildWindowRoot, UILayer.Popup);

            Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<InitFailWindow>().GetAwaiter().GetResult());

            Assert.AreEqual(1, InitFailWindow.Registered.Count);
            Assert.IsTrue(InitFailWindow.Registered[0].Disposed, "OnInit 中经 AutoDispose 托管的句柄须随失败释放");
            Assert.AreEqual(1, InitFailWindow.Created.Count);
            Assert.IsFalse(InitFailWindow.Created[0].IsInitialized);
        }

        [Test]
        public void OnInit失败后不残留在途任务再次打开会重新构建()
        {
            _ui.RegisterCodeUI<InitFailWindow>(BuildWindowRoot, UILayer.Popup);

            Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<InitFailWindow>().GetAwaiter().GetResult());
            Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<InitFailWindow>().GetAwaiter().GetResult());

            Assert.AreEqual(2, _built.Count, "第二次打开须重新走构建，而不是复用失败的在途任务");
            Assert.IsTrue(_built[0] == null && _built[1] == null);
        }

        [Test]
        public void OnOpen抛异常时关闭注销窗口回收界面对象并原样抛出()
        {
            _ui.RegisterCodeUI<OpenFailWindow>(BuildWindowRoot, UILayer.Popup);

            var thrown = Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<OpenFailWindow>().GetAwaiter().GetResult());

            Assert.AreSame(OpenFailWindow.Failure, thrown, "调用方须拿到 OnOpen 抛出的原异常");
            Assert.AreEqual(1, _built.Count);
            Assert.IsTrue(_built[0] == null, "半打开的界面对象不得留在场景或放回池");
            Assert.IsFalse(_ui.IsUIOpened<OpenFailWindow>());
            Assert.AreEqual(0, _ui.GetUICount<OpenFailWindow>());
            Assert.AreEqual(0, _ui.GetStackDepth());
            Assert.IsNull(_ui.GetTopUI());

            OpenFailWindow window = OpenFailWindow.Created[0];
            Assert.IsFalse(window.IsOpened);
            Assert.AreEqual(1, window.Closed, "OnClose 须回调，以撤销 OnOpen 已完成的部分");
            Assert.AreEqual(1, window.Destroyed);
            CollectionAssert.AreEqual(
                new[] { UIWindowPhase.Opening, UIWindowPhase.Closing, UIWindowPhase.Closed },
                _events.ConvertAll(e => e.Phase),
                "已发布的 Opening 须有配对的 Closing / Closed，且不得发布 Ready");
        }

        [Test]
        public void OnOpen抛异常时恢复被覆盖的栈顶()
        {
            _ui.RegisterCodeUI<StackWindow>(BuildWindowRoot, UILayer.Popup);
            _ui.RegisterCodeUI<OpenFailWindow>(BuildWindowRoot, UILayer.Popup);
            StackWindow below = _ui.OpenUIAsync<StackWindow>().GetAwaiter().GetResult();
            GameObject belowRoot = _built[0];

            Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<OpenFailWindow>().GetAwaiter().GetResult());

            Assert.AreEqual(1, _ui.GetStackDepth());
            Assert.AreSame(below, _ui.GetTopUI());
            Assert.IsTrue(belowRoot.activeSelf, "入栈时被隐藏的页面须在失败窗口出栈后恢复显示");
        }

        [Test]
        public void OnOpen失败后不残留在途任务再次打开会重新构建()
        {
            _ui.RegisterCodeUI<OpenFailWindow>(BuildWindowRoot, UILayer.Popup);

            Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<OpenFailWindow>().GetAwaiter().GetResult());
            Assert.Throws<InvalidOperationException>(
                () => _ui.OpenUIAsync<OpenFailWindow>().GetAwaiter().GetResult());

            Assert.AreEqual(2, OpenFailWindow.Created.Count, "第二次打开须新建窗口，而不是返回登记里残留的失败窗口");
            Assert.AreEqual(2, _built.Count);
            Assert.IsTrue(_built[0] == null && _built[1] == null);
        }

        private GameObject BuildWindowRoot(Transform parent)
        {
            var go = new GameObject("InitFailWindow", typeof(RectTransform), typeof(TestView));
            go.transform.SetParent(parent, false);
            _built.Add(go);
            return go;
        }
    }
}
