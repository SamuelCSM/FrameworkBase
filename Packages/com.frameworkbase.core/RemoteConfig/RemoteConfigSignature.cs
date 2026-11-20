using System;
using System.Globalization;
using System.Text;
using Framework.Core;
using Framework.HotUpdate;
using Framework.Serialization;

namespace Framework.RemoteConfig
{
    /// <summary>
    /// 远程配置签名信封的校验。
    /// <para>
    /// 远端配置能改灰度、开关和数值，是一条实打实的远程控制通道；TLS 只保证"这段字节来自那个域名"，
    /// 挡不住 CDN 被投毒、后台账号被盗，也挡不住本地缓存被改后在下次启动被原样信任。
    /// 因此配了公钥就要求载荷自带签名，签名覆盖由 <see cref="BuildSigningBytes"/> 构造的规范化字节
    /// （同时绑定 <c>KeyId</c>、<c>ExpiresAtUnixSeconds</c> 与原始 <c>Payload</c> 字符串），
    /// 防止篡改载荷、篡改过期时刻延长重放窗口或替换密钥标识。
    /// </para>
    /// <para>
    /// 未配置公钥时不启用（返回原样载荷）：远程配置本就是可选能力，模板与开发期没有签名服务，
    /// 强制启用只会让这条路整个不可用。启用与否由 <c>AppConfig.RemoteConfigPublicKeys</c> 决定。
    /// </para>
    /// </summary>
    public static class RemoteConfigSignature
    {
        /// <summary>规范化签名输入格式版本号，确保签名语义可演进且不可被跨格式重放。</summary>
        private const string SigningFormatVersion = "v1";

        /// <summary>
        /// 签名信封。服务端把真实配置 JSON 原样放进 <see cref="Payload"/>，
        /// 并用私钥对 <see cref="BuildSigningBytes"/> 产出的 UTF-8 字节做 RSA-SHA256 签名。
        /// </summary>
        [Serializable]
        public sealed class SignedEnvelope
        {
            /// <summary>选择信任根用的密钥 ID，须与 AppConfig 公钥环中的条目匹配。</summary>
            public string KeyId = string.Empty;

            /// <summary>旧版客户端校验 Payload 原始 UTF-8 字节的 RSA-SHA256 签名。</summary>
            public string Signature = string.Empty;

            /// <summary>新版客户端校验 KeyId、有效期和 Payload 的规范化签名。</summary>
            public string MetadataSignature;

            /// <summary>真实配置 JSON 文本（原样字符串，不做二次转义之外的任何改动）。</summary>
            public string Payload = string.Empty;

            /// <summary>过期时刻（Unix 秒）；0 表示不设过期，负值非法。用于限制一份被截获的旧配置能被重放多久。</summary>
            public long ExpiresAtUnixSeconds;
        }

        /// <summary>发布端用同一把密钥为两代客户端生成一份信封。</summary>
        public static SignedEnvelope CreateSignedEnvelope(string keyId, long expiresAtUnixSeconds, string payload,
            Func<byte[], string> sign)
        {
            if (sign == null) throw new ArgumentNullException(nameof(sign));
            byte[] canonical = BuildSigningBytes(keyId, expiresAtUnixSeconds, payload);
            return new SignedEnvelope
            {
                KeyId = keyId,
                ExpiresAtUnixSeconds = expiresAtUnixSeconds,
                Payload = payload,
                Signature = sign(Encoding.UTF8.GetBytes(payload)),
                MetadataSignature = sign(canonical)
            };
        }

        /// <summary>
        /// 构造远程配置签名信封的规范化待签名字节。
        /// 将签名版本、<paramref name="keyId"/>、<paramref name="expiresAtUnixSeconds"/> 与原始
        /// <paramref name="payload"/> 一并纳入签名边界，确保过期时间与密钥标识同样受密码学保护。
        /// </summary>
        /// <param name="keyId">签名密钥标识（不得包含换行符）。</param>
        /// <param name="expiresAtUnixSeconds">过期时刻（Unix 秒，0 表示不设过期）。</param>
        /// <param name="payload">原始配置 JSON 文本。</param>
        /// <returns>供 RSA-SHA256 签名与验签使用的 UTF-8 字节数组。</returns>
        /// <exception cref="ArgumentException"><paramref name="keyId"/> 包含换行符或 <paramref name="expiresAtUnixSeconds"/> 为负数时抛出。</exception>
        public static byte[] BuildSigningBytes(string keyId, long expiresAtUnixSeconds, string payload)
        {
            if (string.IsNullOrWhiteSpace(keyId))
                throw new ArgumentException("KeyId 不能为空。", nameof(keyId));
            if (keyId.IndexOf('\n') >= 0 || keyId.IndexOf('\r') >= 0)
                throw new ArgumentException("KeyId 不得包含换行符。", nameof(keyId));
            if (expiresAtUnixSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(expiresAtUnixSeconds), "ExpiresAtUnixSeconds 不得为负数。");
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));

            string canonical = string.Concat(
                SigningFormatVersion,
                "\n",
                keyId,
                "\n",
                expiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture),
                "\n",
                payload);
            return Encoding.UTF8.GetBytes(canonical);
        }

        /// <summary>
        /// 校验并拆出配置载荷。
        /// </summary>
        /// <param name="raw">后端取回或磁盘缓存读出的原始文本。</param>
        /// <param name="config">应用配置，提供公钥环；为 null 视为未配置公钥。</param>
        /// <param name="nowUnixSeconds">当前时间（Unix 秒），用于过期判定。</param>
        /// <param name="payload">校验通过时返回真实配置 JSON。</param>
        /// <param name="rejectReason">校验失败时返回原因；未启用签名时为 null。</param>
        /// <returns>可以使用 <paramref name="payload"/> 时返回 true。</returns>
        public static bool TryUnwrap(
            string raw,
            AppConfigAsset config,
            long nowUnixSeconds,
            out string payload,
            out string rejectReason)
        {
            payload = raw;
            rejectReason = null;

            if (!IsEnabled(config))
                return true;

            if (string.IsNullOrWhiteSpace(raw))
            {
                rejectReason = "载荷为空";
                return false;
            }

            SignedEnvelope envelope;
            try
            {
                envelope = JsonSerializers.Shared.FromJson<SignedEnvelope>(raw);
            }
            catch (Exception ex)
            {
                rejectReason = $"签名信封无法解析：{ex.Message}";
                return false;
            }

            if (envelope == null || string.IsNullOrWhiteSpace(envelope.KeyId))
            {
                rejectReason = "签名信封缺少 KeyId";
                return false;
            }
            if (envelope.KeyId.IndexOf('\n') >= 0 || envelope.KeyId.IndexOf('\r') >= 0)
            {
                rejectReason = "签名信封 KeyId 含非法换行符";
                return false;
            }
            if (envelope.ExpiresAtUnixSeconds < 0)
            {
                rejectReason = $"签名信封过期时间非法（expiresAt={envelope.ExpiresAtUnixSeconds}）";
                return false;
            }
            if (string.IsNullOrWhiteSpace(envelope.Signature) || string.IsNullOrEmpty(envelope.Payload))
            {
                rejectReason = "签名信封缺少 Signature 或 Payload";
                return false;
            }

            // 复用热更同一套 KeyId → 公钥解析：新旧公钥并存与分阶段轮换的语义完全一致。
            string publicKey = UpdateSecurity.ResolvePublicKey(envelope.KeyId, null, config.RemoteConfigPublicKeys);
            if (string.IsNullOrWhiteSpace(publicKey))
            {
                rejectReason = $"未找到 KeyId={envelope.KeyId} 对应的远程配置验签公钥";
                return false;
            }

            byte[] signingBytes = BuildSigningBytes(envelope.KeyId, envelope.ExpiresAtUnixSeconds, envelope.Payload);
            // 过渡版曾把规范化签名放在 Signature。两种格式一律验证完整元数据。
            string signature = string.IsNullOrEmpty(envelope.MetadataSignature)
                ? envelope.Signature
                : envelope.MetadataSignature;
            if (!UpdateSecurity.VerifyManifestSignature(signingBytes, signature, publicKey))
            {
                rejectReason = "RSA-SHA256 签名不匹配";
                return false;
            }

            // 过期判定放在验签之后：先确认这份声明本身可信，再看它声明的时效。
            if (envelope.ExpiresAtUnixSeconds > 0 && nowUnixSeconds > envelope.ExpiresAtUnixSeconds)
            {
                rejectReason = $"配置已过期（expiresAt={envelope.ExpiresAtUnixSeconds}）";
                return false;
            }

            payload = envelope.Payload;
            return true;
        }

        /// <summary>是否启用签名校验：配置了任一远程配置公钥即启用。</summary>
        /// <param name="config">应用配置。</param>
        /// <returns>启用返回 true。</returns>
        public static bool IsEnabled(AppConfigAsset config)
            => config?.RemoteConfigPublicKeys != null && config.RemoteConfigPublicKeys.Length > 0;
    }
}
