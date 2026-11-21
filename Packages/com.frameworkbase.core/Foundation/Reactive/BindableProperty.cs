using System;
using System.Collections.Generic;

namespace Framework
{
    /// <summary>
    /// 只读可观察值：UI 等消费方只拿这个视图，写入权留在数据持有方。
    /// 属 Foundation 层中立数据结构，不含任何业务语义。
    /// </summary>
    /// <typeparam name="T">值类型。</typeparam>
    public interface IReadOnlyBindableProperty<out T>
    {
        /// <summary>当前值。</summary>
        T Value { get; }

        /// <summary>
        /// 订阅值变化。返回的句柄 Dispose 即退订，可在通知回调内安全退订。
        /// </summary>
        /// <param name="onChanged">值变化回调，参数为变化后的值。</param>
        /// <param name="invokeImmediately">true 时订阅后立即以当前值回调一次，省去绑定处手写首帧刷新。</param>
        /// <returns>退订句柄。</returns>
        IDisposable Subscribe(Action<T> onChanged, bool invokeImmediately = true);
    }

    /// <summary>
    /// 可观察值（Foundation 层，纯 C#，不依赖 UnityEngine）。值真正变化时才通知，按订阅顺序同步回调。
    /// <para>
    /// 通知期间的重入写入不会让排在后面的订阅者收到旧值：嵌套写入只记一个"待再通知"标记，
    /// 本轮结束后统一以最新值再通知一轮，所有订阅者最终看到的都是同一个最新值。
    /// </para>
    /// <para>
    /// 订阅表采用写时复制：订阅/退订分配新数组（低频），通知只遍历当时的数组引用（高频、零分配），
    /// 回调内增删订阅不影响本轮遍历。只在主线程使用，不做线程同步。
    /// </para>
    /// </summary>
    /// <typeparam name="T">值类型。</typeparam>
    public sealed class BindableProperty<T> : IReadOnlyBindableProperty<T>
    {
        /// <summary>单次写入允许的最大重通知轮数；超过说明订阅者之间在互相改写形成环，强制停下并报告。</summary>
        private const int MaxNotifyPasses = 16;

        private static readonly Action<T>[] Empty = new Action<T>[0];

        private readonly IEqualityComparer<T> _comparer;
        private T _value;
        private Action<T>[] _observers = Empty;
        private bool _notifying;
        private bool _pendingNotify;

        /// <summary>
        /// 订阅者回调异常出口；单个订阅者异常不打断其余订阅者。默认写入 <see cref="GameLog"/>，
        /// 测试或组合根可替换为诊断上报。
        /// </summary>
        public Action<Exception> ObserverErrorSink { get; set; } = GameLog.Exception;

        /// <summary>以初始值与可选比较器构造；比较器为空时使用 <see cref="EqualityComparer{T}.Default"/>。</summary>
        /// <param name="initialValue">初始值，不触发通知。</param>
        /// <param name="comparer">判定"值是否变化"的比较器。</param>
        public BindableProperty(T initialValue = default, IEqualityComparer<T> comparer = null)
        {
            _value = initialValue;
            _comparer = comparer ?? EqualityComparer<T>.Default;
        }

        /// <summary>当前订阅者数量（诊断与测试用）。</summary>
        public int ObserverCount => _observers.Length;

        /// <summary>当前值；写入与当前值不等时通知全部订阅者，相等时为空操作。</summary>
        public T Value
        {
            get => _value;
            set
            {
                if (_comparer.Equals(_value, value)) return;
                _value = value;
                Notify();
            }
        }

        /// <summary>写入但不通知；用于批量初始化后再统一 <see cref="ForceNotify"/>，或回填服务端回显值避免回环。</summary>
        /// <param name="value">新值。</param>
        public void SetValueWithoutNotify(T value) => _value = value;

        /// <summary>不论值是否变化都以当前值通知一轮；用于引用类型内部被原地修改后的刷新。</summary>
        public void ForceNotify() => Notify();

        /// <inheritdoc />
        public IDisposable Subscribe(Action<T> onChanged, bool invokeImmediately = true)
        {
            if (onChanged == null) throw new ArgumentNullException(nameof(onChanged));

            Action<T>[] current = _observers;
            var next = new Action<T>[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = onChanged;
            _observers = next;

            var subscription = new Subscription(this, onChanged);
            if (invokeImmediately) Invoke(onChanged, _value);
            return subscription;
        }

        /// <summary>移除指定订阅；同一委托订阅多次时只移除最后登记的那一份，与 Subscribe 次数一一对应。</summary>
        private void Unsubscribe(Action<T> onChanged)
        {
            Action<T>[] current = _observers;
            int index = Array.LastIndexOf(current, onChanged);
            if (index < 0) return;
            if (current.Length == 1)
            {
                _observers = Empty;
                return;
            }

            var next = new Action<T>[current.Length - 1];
            if (index > 0) Array.Copy(current, 0, next, 0, index);
            if (index < current.Length - 1) Array.Copy(current, index + 1, next, index, current.Length - index - 1);
            _observers = next;
        }

        /// <summary>
        /// 通知主循环。处于通知中时只登记待再通知，由最外层循环收口，保证订阅者按顺序看到同一个最新值。
        /// </summary>
        private void Notify()
        {
            if (_notifying)
            {
                _pendingNotify = true;
                return;
            }

            _notifying = true;
            try
            {
                int passes = 0;
                do
                {
                    _pendingNotify = false;
                    if (++passes > MaxNotifyPasses)
                    {
                        Report(new InvalidOperationException(
                            $"BindableProperty<{typeof(T).Name}> 重通知超过 {MaxNotifyPasses} 轮，订阅者之间存在互相改写的环，已停止通知。"));
                        break;
                    }

                    // 每一轮都读最新的订阅表与值：上一轮回调里的退订/改写在下一轮生效
                    Action<T>[] snapshot = _observers;
                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        // 本轮内被再次改写时剩余订阅者跳过旧值，直接等下一轮拿最新值
                        if (_pendingNotify) break;
                        Invoke(snapshot[i], _value);
                    }
                }
                while (_pendingNotify);
            }
            finally
            {
                _notifying = false;
                _pendingNotify = false;
            }
        }

        /// <summary>隔离单个订阅者异常，交给 <see cref="ObserverErrorSink"/>。</summary>
        private void Invoke(Action<T> observer, T value)
        {
            try { observer(value); }
            catch (Exception ex) { Report(ex); }
        }

        /// <summary>上报异常；出口自身抛出时吞掉，避免诊断路径打断通知。</summary>
        private void Report(Exception ex)
        {
            try { ObserverErrorSink?.Invoke(ex); }
            catch { /* 出口自身异常不得再抛 */ }
        }

        /// <summary>返回当前值的字符串形式，便于日志与调试面板直接打印。</summary>
        public override string ToString() => _value?.ToString() ?? "null";

        /// <summary>退订句柄；Dispose 幂等。</summary>
        private sealed class Subscription : IDisposable
        {
            private BindableProperty<T> _owner;
            private readonly Action<T> _callback;

            /// <summary>记录所属属性与回调，Dispose 时据此退订。</summary>
            public Subscription(BindableProperty<T> owner, Action<T> callback)
            {
                _owner = owner;
                _callback = callback;
            }

            /// <summary>退订；重复调用无副作用。</summary>
            public void Dispose()
            {
                BindableProperty<T> owner = _owner;
                if (owner == null) return;
                _owner = null;
                owner.Unsubscribe(_callback);
            }
        }
    }
}
