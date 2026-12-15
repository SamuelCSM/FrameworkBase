using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Framework.Tests
{
    /// <summary>
    /// UIManager 打开失败路径单测：窗口 OnInit 抛异常时，已构建的界面对象须按来源回收、不留登记，
    /// 异常原样抛给调用方。用代码工厂窗口隔离 Addressables，Bootstrap 只注入根 Canvas 不跑 Awake。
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

        private GameObject BuildWindowRoot(Transform parent)
        {
            var go = new GameObject("InitFailWindow", typeof(RectTransform), typeof(TestView));
            go.transform.SetParent(parent, false);
            _built.Add(go);
            return go;
        }
    }
}
