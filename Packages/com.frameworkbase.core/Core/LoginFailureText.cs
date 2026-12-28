using System;
using Framework.Core.Auth;

namespace Framework.Core
{
    /// <summary>自动登录失败时给玩家的说明。后端返回的原始消息可能是技术细节，只写日志，不在这里显示。</summary>
    public static class LoginFailureText
    {
        /// <summary>是否因为连不上服务器而失败。</summary>
        public static bool IsNetworkFailure(string errorCode)
            => string.Equals(errorCode, TelemetryErrorCodes.Auth.NetworkOffline, StringComparison.Ordinal)
               || string.Equals(errorCode, TelemetryErrorCodes.Auth.LoginTimeout, StringComparison.Ordinal);

        /// <summary>按登录错误码取提示。</summary>
        public static string Get(string errorCode) => IsNetworkFailure(errorCode)
            ? Language.GetOrDefault("#1_login_server_unreachable", "连接不上服务器，请检查网络后重试")
            : Language.GetOrDefault("#1_login_failed", "登录失败，请重试");
    }
}
