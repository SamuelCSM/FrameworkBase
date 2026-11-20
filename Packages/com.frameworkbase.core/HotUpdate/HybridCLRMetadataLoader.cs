using System;
using Cysharp.Threading.Tasks;
using Framework;
using Framework.Serialization;
using HybridCLR;

namespace Framework.HotUpdate
{
    /// <summary>
    /// 加载 HybridCLR AOT 补充元数据（须在热更程序集加载之前执行）。
    /// AOT 补充元数据与本次整包编译出的 IL2CPP 产物强绑定，仅从只读的包内 <c>StreamingAssets</c> 加载，
    /// 不接受来自可写持久化目录的未校验散落文件。
    /// </summary>
    public static class HybridCLRMetadataLoader
    {
        /// <summary>加载全部 manifest 中的 AOT 补充元数据。</summary>
        /// <returns>所有目标程序集的补充元数据均加载成功返回 true。</returns>
        public static async UniTask<bool> LoadAllAsync()
        {
#if UNITY_EDITOR
            GameLog.Log("[HybridCLRMetadataLoader] 编辑器模式：跳过 AOT 元数据加载");
            return true;
#else
            string[] assemblies = await ResolveAssemblyListAsync();
            if (assemblies == null || assemblies.Length == 0)
            {
                GameLog.Warning("[HybridCLRMetadataLoader] 元数据程序集列表为空，跳过");
                return true;
            }

            bool allOk = true;
            foreach (string assemblyName in assemblies)
            {
                if (!await LoadOneAsync(assemblyName))
                    allOk = false;
            }

            return allOk;
#endif
        }

        /// <summary>解析 AOT 补充元数据在 <c>StreamingAssets</c> 中的相对路径。</summary>
        /// <param name="assemblyFileName">AOT 程序集文件名（可省略 <c>.dll</c> 或 <c>.bytes</c> 后缀）。</param>
        /// <returns>指向包内元数据文件的相对路径。</returns>
        internal static string ResolveMetadataRelativePath(string assemblyFileName)
        {
            string bytesFileName = ToBytesFileName(assemblyFileName);
            return PathUtil.Combine(HybridCLRMetadataManifest.StreamingAssetsFolder, bytesFileName);
        }

        /// <summary>读取包内 manifest 列表，不存在或解析失败时回退到内置程序集清单。</summary>
        /// <returns>需要补充元数据的 AOT 程序集文件名列表。</returns>
        private static async UniTask<string[]> ResolveAssemblyListAsync()
        {
            string manifestRelative = PathUtil.Combine(
                HybridCLRMetadataManifest.StreamingAssetsFolder,
                HybridCLRMetadataManifest.ManifestFileName);

            byte[] manifestBytes = await StreamingAssetsBytesReader.ReadAsync(manifestRelative);
            if (manifestBytes != null && manifestBytes.Length > 0)
            {
                try
                {
                    string json = System.Text.Encoding.UTF8.GetString(manifestBytes);
                    var data = JsonSerializers.Shared.FromJson<HybridCLRMetadataManifestData>(json);
                    if (data?.assemblies != null && data.assemblies.Length > 0)
                        return data.assemblies;
                }
                catch (Exception ex)
                {
                    GameLog.Warning($"[HybridCLRMetadataLoader] 解析 manifest 失败，使用内置列表: {ex.Message}");
                }
            }

            return HybridCLRMetadataManifest.PatchedAotAssemblies;
        }

        /// <summary>从包内 <c>StreamingAssets</c> 读取并加载单个 AOT 补充元数据文件。</summary>
        /// <param name="assemblyFileName">AOT 程序集文件名。</param>
        /// <returns>加载成功或已加载返回 true。</returns>
        private static async UniTask<bool> LoadOneAsync(string assemblyFileName)
        {
            string relativePath = ResolveMetadataRelativePath(assemblyFileName);
            byte[] dllBytes = await StreamingAssetsBytesReader.ReadAsync(relativePath);

            if (dllBytes == null || dllBytes.Length == 0)
            {
                GameLog.Error($"[HybridCLRMetadataLoader] 未找到包内 AOT 元数据: {relativePath}");
                return false;
            }

            LoadImageErrorCode err = RuntimeApi.LoadMetadataForAOTAssembly(dllBytes, HomologousImageMode.SuperSet);
            if (err == LoadImageErrorCode.OK || err == LoadImageErrorCode.HOMOLOGOUS_ASSEMBLY_HAS_LOADED)
            {
                GameLog.Log($"[HybridCLRMetadataLoader] 元数据已加载: {assemblyFileName} ({err})");
                return true;
            }

            GameLog.Error($"[HybridCLRMetadataLoader] 加载失败: {assemblyFileName}, code={err}");
            return false;
        }

        /// <summary>将程序集名称规范化为 <c>.dll.bytes</c> 文件名。</summary>
        /// <param name="assemblyFileName">原始程序集名或文件名。</param>
        /// <returns>带 <c>.bytes</c> 后缀的文件名。</returns>
        private static string ToBytesFileName(string assemblyFileName)
        {
            if (assemblyFileName.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase))
                return assemblyFileName;

            return assemblyFileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? assemblyFileName + ".bytes"
                : assemblyFileName + ".dll.bytes";
        }
    }
}
