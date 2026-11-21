using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 可观察值单测：变化才通知、立即回调、退订幂等、通知中退订、重入写入的最终一致、异常隔离与改写环保护。
    /// </summary>
    public class BindablePropertyTests
    {
        /// <summary>构造一个异常记录到列表的属性，避免默认出口写 Unity 日志干扰测试判定。</summary>
        private static BindableProperty<int> NewProperty(List<Exception> errors, int initial = 0)
            => new BindableProperty<int>(initial) { ObserverErrorSink = errors.Add };

        [Test]
        public void 值变化才通知_相等写入为空操作()
        {
            var errors = new List<Exception>();
            BindableProperty<int> p = NewProperty(errors);
            var seen = new List<int>();
            p.Subscribe(seen.Add, invokeImmediately: false);

            p.Value = 1;
            p.Value = 1;
            p.Value = 2;

            CollectionAssert.AreEqual(new[] { 1, 2 }, seen);
            Assert.IsEmpty(errors);
        }

        [Test]
        public void 订阅立即回调当前值_可关闭()
        {
            BindableProperty<int> p = NewProperty(new List<Exception>(), initial: 7);
            var immediate = new List<int>();
            var deferred = new List<int>();

            p.Subscribe(immediate.Add);
            p.Subscribe(deferred.Add, invokeImmediately: false);

            CollectionAssert.AreEqual(new[] { 7 }, immediate);
            Assert.IsEmpty(deferred);
        }

        [Test]
        public void 退订幂等_不再收到通知()
        {
            BindableProperty<int> p = NewProperty(new List<Exception>());
            var seen = new List<int>();
            IDisposable sub = p.Subscribe(seen.Add, invokeImmediately: false);

            sub.Dispose();
            sub.Dispose();
            p.Value = 5;

            Assert.IsEmpty(seen);
            Assert.AreEqual(0, p.ObserverCount);
        }

        [Test]
        public void 通知中退订自身_本轮其余订阅者照常收到()
        {
            BindableProperty<int> p = NewProperty(new List<Exception>());
            var order = new List<string>();
            IDisposable first = null;
            first = p.Subscribe(v => { order.Add("first"); first.Dispose(); }, invokeImmediately: false);
            p.Subscribe(v => order.Add("second"), invokeImmediately: false);

            p.Value = 1;
            p.Value = 2;

            CollectionAssert.AreEqual(new[] { "first", "second", "second" }, order);
        }

        [Test]
        public void 通知中重入写入_所有订阅者最终看到同一个最新值()
        {
            BindableProperty<int> p = NewProperty(new List<Exception>());
            var lastSeenBySecond = new List<int>();
            // 第一个订阅者把 1 规范化成 10，第二个订阅者不应在 10 之后再收到过期的 1
            p.Subscribe(v => { if (v == 1) p.Value = 10; }, invokeImmediately: false);
            p.Subscribe(lastSeenBySecond.Add, invokeImmediately: false);

            p.Value = 1;

            Assert.AreEqual(10, p.Value);
            Assert.AreEqual(10, lastSeenBySecond[lastSeenBySecond.Count - 1], "最后一次通知必须携带最新值");
            CollectionAssert.DoesNotContain(lastSeenBySecond, 1, "被同轮改写的旧值不应再下发");
        }

        [Test]
        public void 订阅者异常被隔离_其余订阅者照常通知()
        {
            var errors = new List<Exception>();
            BindableProperty<int> p = NewProperty(errors);
            var seen = new List<int>();
            p.Subscribe(_ => throw new InvalidOperationException("boom"), invokeImmediately: false);
            p.Subscribe(seen.Add, invokeImmediately: false);

            Assert.DoesNotThrow(() => p.Value = 3);

            CollectionAssert.AreEqual(new[] { 3 }, seen);
            Assert.AreEqual(1, errors.Count);
        }

        [Test]
        public void 订阅者互相改写成环_有限轮后停止并报告()
        {
            var errors = new List<Exception>();
            BindableProperty<int> p = NewProperty(errors);
            p.Subscribe(v => p.Value = v + 1, invokeImmediately: false);

            Assert.DoesNotThrow(() => p.Value = 1);

            Assert.AreEqual(1, errors.Count, "环必须被截断并报告一次");
            Assert.IsInstanceOf<InvalidOperationException>(errors[0]);
        }

        [Test]
        public void ForceNotify_值未变也通知_SetValueWithoutNotify不通知()
        {
            BindableProperty<int> p = NewProperty(new List<Exception>());
            var seen = new List<int>();
            p.Subscribe(seen.Add, invokeImmediately: false);

            p.SetValueWithoutNotify(4);
            Assert.IsEmpty(seen);
            p.ForceNotify();

            CollectionAssert.AreEqual(new[] { 4 }, seen);
        }

        [Test]
        public void 只读视图协变_可按基类型订阅()
        {
            var p = new BindableProperty<string>("a");
            IReadOnlyBindableProperty<object> view = p;
            var seen = new List<object>();
            view.Subscribe(seen.Add);
            p.Value = "b";

            CollectionAssert.AreEqual(new object[] { "a", "b" }, seen);
        }
    }
}
