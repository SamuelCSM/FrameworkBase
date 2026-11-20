using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Framework.Network;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 强联网移动端硬化回归测试：入站队列上限、每帧预算、连接世代隔离、请求取消、SeqId 回绕及 IPv6 优先。
    /// </summary>
    public class NetworkHardeningTests
    {
        [Test]
        public void 消息队列达到上限_拒绝继续入队()
        {
            var dispatcher = new MessageDispatcher { MaxPendingMessages = 2 };
            Assert.IsTrue(dispatcher.TryEnqueueMessage(1, 1, 1, new byte[] { 1 }, 0));
            Assert.IsTrue(dispatcher.TryEnqueueMessage(1, 1, 2, new byte[] { 2 }, 0));
            Assert.IsFalse(dispatcher.TryEnqueueMessage(1, 1, 3, new byte[] { 3 }, 0));
            Assert.AreEqual(2, dispatcher.GetPendingMessageCount());
        }

        [Test]
        public void 消息队列达到字节预算_条数未满也拒绝入队()
        {
            var dispatcher = new MessageDispatcher { MaxPendingMessages = 1000, MaxPendingBytes = 1024 };

            Assert.IsTrue(dispatcher.TryEnqueueMessage(1, 1, 1, new byte[600], 0));
            // 条数远未到上限，但字节预算已满：只数包数挡不住大包积压。
            Assert.IsFalse(dispatcher.TryEnqueueMessage(1, 1, 2, new byte[600], 0));
            Assert.AreEqual(600, dispatcher.PendingBytes);
        }

        [Test]
        public void 消息出队后_释放字节预算()
        {
            var dispatcher = new MessageDispatcher { MaxPendingMessages = 1000, MaxPendingBytes = 1024 };
            Assert.IsTrue(dispatcher.TryEnqueueMessage(1, 1, 1, new byte[600], 0));

            dispatcher.ProcessMessageQueue();

            // 不在出队时归还额度的话，一轮突发之后队列虽空、额度却被占死。
            Assert.AreEqual(0, dispatcher.PendingBytes);
            Assert.IsTrue(dispatcher.TryEnqueueMessage(1, 1, 2, new byte[600], 0));
        }

        [Test]
        public void 每帧数量预算_只处理预算内消息()
        {
            var dispatcher = new MessageDispatcher
            {
                MaxPendingMessages = 8,
                MaxMessagesPerFrame = 2,
                MaxProcessingMilliseconds = 0,
            };
            for (int i = 0; i < 5; i++)
                Assert.IsTrue(dispatcher.TryEnqueueMessage(3, 1, 1, new byte[] { (byte)i }, (ushort)(i + 1)));

            int completed = 0;
            dispatcher.ProcessMessageQueue(
                onSeqResponse: (epoch, seq, payload) => completed++);

            Assert.AreEqual(2, completed);
            Assert.AreEqual(3, dispatcher.GetPendingMessageCount());
        }

        [Test]
        public void 消息响应回调_保留入队时连接Epoch()
        {
            var dispatcher = new MessageDispatcher();
            Assert.IsTrue(dispatcher.TryEnqueueMessage(42, 1, 2, new byte[] { 9 }, 7));

            int observedEpoch = 0;
            dispatcher.ProcessMessageQueue(
                onSeqResponse: (epoch, seq, payload) => observedEpoch = epoch);

            Assert.AreEqual(42, observedEpoch);
        }

        [Test]
        public void 请求完成必须同时匹配Epoch与SeqId()
        {
            var tracker = new NetworkRequestTracker();
            bool completed = false;
            ushort seqId = tracker.Register(
                connectionEpoch: 10,
                onResponse: _ => completed = true,
                onTimeout: null,
                onCancelled: null,
                config: NetworkRequestConfig.Silent);

            Assert.IsFalse(tracker.TryComplete(9, seqId, new byte[] { 1 }));
            Assert.IsFalse(completed);
            Assert.IsTrue(tracker.HasPending(10, seqId));

            Assert.IsTrue(tracker.TryComplete(10, seqId, new byte[] { 1 }));
            Assert.IsTrue(completed);
        }

        [Test]
        public void 取消令牌只在主线程Update转换为取消终态()
        {
            var tracker = new NetworkRequestTracker();
            using (var cts = new CancellationTokenSource())
            {
                bool cancelled = false;
                ushort seqId = tracker.Register(
                    connectionEpoch: 1,
                    onResponse: null,
                    onTimeout: null,
                    onCancelled: () => cancelled = true,
                    config: NetworkRequestConfig.Silent,
                    cancellationToken: cts.Token);

                cts.Cancel();
                Assert.IsTrue(tracker.HasPending(1, seqId));
                Assert.IsFalse(cancelled);

                tracker.Update(0f);
                Assert.IsFalse(tracker.HasPending(1, seqId));
                Assert.IsTrue(cancelled);
            }
        }

        [Test]
        public void SeqId从65535回绕到1且跳过占用项()
        {
            var tracker = new NetworkRequestTracker();
            FieldInfo field = typeof(NetworkRequestTracker).GetField(
                "_nextSeqId",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            field.SetValue(tracker, (ushort)65534);

            ushort last = tracker.Register(1, null, null, null, NetworkRequestConfig.Silent);
            ushort wrapped = tracker.Register(1, null, null, null, NetworkRequestConfig.Silent);

            Assert.AreEqual(ushort.MaxValue, last);
            Assert.AreEqual(1, wrapped);
        }

        [Test]
        public void DNS地址排序_IPv6优先并去重()
        {
            IPAddress ipv4 = IPAddress.Parse("192.0.2.1");
            IPAddress ipv6 = IPAddress.Parse("2001:db8::1");
            IPAddress[] ordered = Framework.Network.TcpClient.OrderAddresses(
                new[] { ipv4, ipv6, ipv4 }).ToArray();

            Assert.AreEqual(2, ordered.Length);
            Assert.AreEqual(AddressFamily.InterNetworkV6, ordered[0].AddressFamily);
            Assert.AreEqual(AddressFamily.InterNetwork, ordered[1].AddressFamily);
        }

        [Test]
        public void 未连接发送_立即返回背压失败()
        {
            var client = new Framework.Network.TcpClient();
            Assert.IsFalse(client.Send(new byte[] { 1, 2, 3 }));
        }

        [Test]
        public void 等待遮罩引用归零时触发隐藏_含并发重叠与CancelAll()
        {
            var tracker = new NetworkRequestTracker();
            int showCount = 0;
            int hideCount = 0;
            tracker.OnShowWaiting += () => showCount++;
            tracker.OnHideWaiting += () => hideCount++;

            var loadingConfig = new NetworkRequestConfig { ShowLoadingDelayMs = 0, TimeoutMs = 10000 };
            ushort seq1 = tracker.Register(1, null, null, null, loadingConfig);
            ushort seq2 = tracker.Register(1, null, null, null, loadingConfig);
            Assert.AreEqual(1, showCount, "并发多个展示遮罩的请求只触发一次 OnShowWaiting");
            Assert.AreEqual(0, hideCount);

            Assert.IsTrue(tracker.TryComplete(1, seq1, Array.Empty<byte>()));
            Assert.AreEqual(0, hideCount, "仍有其他展示遮罩的请求在途时不得提前隐藏");

            Assert.IsTrue(tracker.TryComplete(1, seq2, Array.Empty<byte>()));
            Assert.AreEqual(1, hideCount, "最后一个请求完成时必须触发 OnHideWaiting");

            // 再次注册并通过 CancelAll 清空：同样必须触发一次隐藏且不重复触发。
            tracker.Register(1, null, null, null, loadingConfig);
            Assert.AreEqual(2, showCount);
            tracker.CancelAll();
            Assert.AreEqual(2, hideCount, "CancelAll 清空所有在途请求后必须触发一次 OnHideWaiting");
        }
    }
}
