using System;
using System.Collections.Generic;
using Framework.Core;
using Framework.UI;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>过场遮罩的显隐判断：前后两段切换交接时不露出下面的画面，掀开与释放不会互相覆盖。</summary>
    public sealed class ScreenCoverTests
    {
        private sealed class Surface : IScreenCoverSurface
        {
            public readonly List<string> Calls = new List<string>();
            public void Show(string status) => Calls.Add("show:" + status);
            public void Hide() => Calls.Add("hide");
        }

        [Test]
        public void 后一段先持有再放开前一段_中间不隐藏()
        {
            var surface = new Surface();
            var cover = new ScreenCover(surface);
            IDisposable first = cover.Hold("a");
            IDisposable second = cover.Hold("b");
            first.Dispose();
            Assert.IsTrue(cover.IsCovering);
            CollectionAssert.AreEqual(new[] { "show:a", "show:b" }, surface.Calls);
            second.Dispose();
            Assert.IsFalse(cover.IsCovering);
            Assert.AreEqual("hide", surface.Calls[2]);
        }

        [Test]
        public void 重复释放只算一次()
        {
            var cover = new ScreenCover(new Surface());
            IDisposable first = cover.Hold();
            IDisposable second = cover.Hold();
            first.Dispose();
            first.Dispose();
            Assert.IsTrue(cover.IsCovering);
            second.Dispose();
            Assert.IsFalse(cover.IsCovering);
        }

        [Test]
        public void 掀开期间不盖_释放后切换未完成则重新盖上()
        {
            var cover = new ScreenCover(new Surface());
            IDisposable hold = cover.Hold();
            IDisposable reveal = cover.Reveal();
            Assert.IsFalse(cover.IsCovering);
            IDisposable next = cover.Hold();
            Assert.IsFalse(cover.IsCovering, "掀开期间开始的切换不能挡住正在操作的界面");
            reveal.Dispose();
            Assert.IsTrue(cover.IsCovering);
            hold.Dispose();
            next.Dispose();
            Assert.IsFalse(cover.IsCovering);
        }

        [Test]
        public void 切换已结束时释放掀开不会再盖上()
        {
            var cover = new ScreenCover(new Surface());
            IDisposable hold = cover.Hold();
            IDisposable reveal = cover.Reveal();
            hold.Dispose();
            reveal.Dispose();
            Assert.IsFalse(cover.IsCovering);
        }

        [TestCase(TelemetryErrorCodes.Auth.NetworkOffline, true)]
        [TestCase(TelemetryErrorCodes.Auth.LoginTimeout, true)]
        [TestCase(TelemetryErrorCodes.Auth.InvalidCredential, false)]
        [TestCase("", false)]
        public void 只有连不上服务器才提示检查网络(string errorCode, bool network)
            => Assert.AreEqual(network, LoginFailureText.Get(errorCode).Contains("网络"));
    }
}
