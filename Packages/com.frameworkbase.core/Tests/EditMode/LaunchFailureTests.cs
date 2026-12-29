using System;
using System.Reflection;
using Framework.Core;
using NUnit.Framework;
using SQLite;

namespace Framework.Tests
{
    /// <summary>
    /// 启动失败归类单测：只有更新检查与下载失败能提示玩家查网络，配置库与其他启动失败各有自己的提示。
    /// </summary>
    public sealed class LaunchFailureTests
    {
        private const string NetworkWord = "网络";

        /// <summary>SQLite 原生库缺失时配置库不可用，业务随后读表抛出类型初始化异常。</summary>
        [Test]
        public void 配置库未就绪后的异常归为本地数据失败()
        {
            var nativeMissing = new TypeInitializationException(
                "SQLite.SQLiteConnection", new DllNotFoundException("e_sqlite3"));
            Assert.AreEqual(LaunchFailureKind.LocalData, LaunchFailureClassifier.FromException(nativeMissing, configReady: false));
        }

        [Test]
        public void 配置库就绪后的读库异常沿内层异常归为本地数据失败()
        {
            Exception wrapped = new TargetInvocationException(SQLiteException.New(SQLite3.Result.Corrupt, "malformed"));
            Assert.AreEqual(LaunchFailureKind.LocalData, LaunchFailureClassifier.FromException(wrapped, configReady: true));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void 更新检查失败归为网络失败(bool configReady)
        {
            var error = new UpdateCheckFailedException("no manifest");
            Assert.AreEqual(LaunchFailureKind.Network, LaunchFailureClassifier.FromException(error, configReady));
        }

        [Test]
        public void 来源不明的异常不归为网络失败()
        {
            var error = new InvalidOperationException("business");
            Assert.AreEqual(LaunchFailureKind.Startup, LaunchFailureClassifier.FromException(error, configReady: true));
        }

        [TestCase(ConfigInstallStatus.DownloadFailed, LaunchFailureKind.Network)]
        [TestCase(ConfigInstallStatus.ValidationFailed, LaunchFailureKind.LocalData)]
        [TestCase(ConfigInstallStatus.ReplaceFailed, LaunchFailureKind.LocalData)]
        [TestCase(ConfigInstallStatus.LoadFailed, LaunchFailureKind.LocalData)]
        public void 配置安装失败只有下载阶段归为网络失败(ConfigInstallStatus status, LaunchFailureKind expected)
        {
            Assert.AreEqual(expected, LaunchFailureClassifier.FromConfigInstall(status));
        }

        [Test]
        public void 只有网络失败的提示要求检查网络()
        {
            StringAssert.Contains(NetworkWord, LaunchFailureText.Get(LaunchFailureKind.Network));
            StringAssert.DoesNotContain(NetworkWord, LaunchFailureText.Get(LaunchFailureKind.LocalData));
            StringAssert.DoesNotContain(NetworkWord, LaunchFailureText.Get(LaunchFailureKind.Startup));
            Assert.AreNotEqual(LaunchFailureText.Get(LaunchFailureKind.LocalData), LaunchFailureText.Get(LaunchFailureKind.Startup));
        }
    }
}
