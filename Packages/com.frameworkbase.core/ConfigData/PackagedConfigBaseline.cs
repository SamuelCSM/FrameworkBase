using System;
using System.IO;
using System.Security.Cryptography;

namespace Framework
{
    /// <summary>
    /// 记录持久化配置库对应哪一份随包基线，覆盖安装新包后据此更新配置库。
    /// 用内容指纹而不是文件时间或版本号：安卓包内文件没有可靠时间，测试包也常常内容变了而版本号没变。
    /// </summary>
    internal static class PackagedConfigBaseline
    {
        /// <summary>某个配置库的基线记录文件，与库放在一起。</summary>
        internal static string RecordPath(string dbPath) => dbPath + ".baseline";

        /// <summary>
        /// 要不要用安装包里的库换掉本地的库。
        /// </summary>
        /// <param name="recorded">本地库安装时对应的随包指纹；旧版本留下的库没有记录，为空。</param>
        /// <param name="packaged">现在安装包里的库的指纹。</param>
        /// <param name="current">本地库现在的指纹。</param>
        /// <param name="hotUpdateIsNewer">本地资源已热更到比安装包更高的版本。</param>
        internal static bool ShouldReplace(string recorded, string packaged, string current, bool hotUpdateIsNewer)
            => recorded != packaged && current != packaged && !hotUpdateIsNewer;

        /// <summary>文件内容的 SHA-256。</summary>
        internal static string Fingerprint(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
        }

        /// <summary>读取记录；没有或读不出时返回空串，按没有记录处理。</summary>
        internal static string ReadRecorded(string dbPath)
        {
            try
            {
                string path = RecordPath(dbPath);
                return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
            }
            catch (Exception ex)
            {
                GameLog.Warning($"[ConfigManager] 读取配置库基线记录失败：{ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>记下本地库对应的随包指纹，内容没变时不写盘。写失败只告警，下次启动会重新比较。</summary>
        internal static void Record(string dbPath, string packaged)
        {
            if (ReadRecorded(dbPath) == packaged) return;
            try
            {
                File.WriteAllText(RecordPath(dbPath), packaged);
            }
            catch (Exception ex)
            {
                GameLog.Warning($"[ConfigManager] 写入配置库基线记录失败：{ex.Message}");
            }
        }
    }
}
