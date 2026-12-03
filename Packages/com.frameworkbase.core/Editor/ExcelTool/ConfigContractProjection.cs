using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Framework;
using Framework.Editor;
using UnityEditor;
using UnityEngine;

namespace Editor.ExcelTool
{
    /// <summary>
    /// 配表契约投影的编辑器入口（L1 编辑器能力，ADR-016）：读规则资产与 Excel，调用
    /// <see cref="ConfigContractProjectionGenerator"/>，写出产物或与磁盘逐字比对。
    /// <para>
    /// 接入方式：经 <see cref="IConfigArtifactExporter"/> 随 <c>ConfigPipeline</c> 导表自动生成，经
    /// <see cref="IBuildValidator"/> 在 CI 资源门禁中逐字比对。项目没有规则资产或资产里没有登记表时两者都直接通过。
    /// </para>
    /// </summary>
    public static class ConfigContractProjection
    {
        /// <summary>规则资产的固定路径（项目侧）；包内不提供默认资产，即默认关闭。</summary>
        public const string AssetPath = "Assets/Editor/ExcelTool/ConfigContractProjection.asset";

        /// <summary>Excel 源目录，与 ConfigPipeline 一致。</summary>
        public const string ExcelFolder = "Assets/RefData_Excel";

        /// <summary>生成文件编码：UTF-8 无 BOM，跨平台字节一致。</summary>
        private static readonly Encoding FileEncoding = new UTF8Encoding(false);

        /// <summary>手动重新生成契约投影；规则或表结构有误时弹窗列出全部错误。</summary>
        [MenuItem("Framework/Config/Generate Contract Projections")]
        public static void GenerateMenu()
        {
            bool ok = Export(out string report);
            EditorUtility.DisplayDialog(ok ? "契约投影" : "契约投影失败", report, "确定");
        }

        /// <summary>
        /// 生成并写出全部契约投影：内容未变的文件不改写；带标记但已不在规则里的残留文件删除。
        /// 导表管线在标准代码生成之后调用。
        /// </summary>
        /// <param name="report">结果说明或错误列表。</param>
        /// <returns>成功（含未登记任何表）返回 true。</returns>
        public static bool Export(out string report)
        {
            ConfigContractProjectionAsset asset = AssetDatabase.LoadAssetAtPath<ConfigContractProjectionAsset>(AssetPath);
            if (!HasRules(asset))
            {
                report = "未登记契约投影，跳过。";
                return true;
            }

            ConfigContractProjectionResult result = GenerateFromProject(asset);
            if (!result.Success)
            {
                report = string.Join("\n", result.Errors);
                return false;
            }

            int written = 0;
            foreach (ConfigContractGeneratedFile file in result.Files)
            {
                string fullPath = ToFullPath(file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
                if (ConfigExportFileWriter.WriteAllTextIfChanged(fullPath, file.Content, FileEncoding, NormalizeNewlines))
                {
                    written++;
                }
            }

            List<string> stale = FindStaleFiles(asset, result);
            foreach (string path in stale)
            {
                File.Delete(ToFullPath(path));
                string meta = ToFullPath(path) + ".meta";
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                }
            }

            report = $"契约投影 {result.Files.Count} 个文件，写入 {written} 个，清理残留 {stale.Count} 个。";
            return true;
        }

        /// <summary>
        /// 从 Excel 重新生成并与磁盘逐字比对（忽略 \r）。缺文件、内容不同、带标记的残留文件都判失败，
        /// 使"改了表没重新导出"在 CI 失败。CI 资源门禁经 <see cref="IBuildValidator"/> 调用。
        /// </summary>
        /// <param name="report">结果说明或差异列表。</param>
        /// <returns>一致（含未登记任何表）返回 true。</returns>
        public static bool Verify(out string report)
        {
            ConfigContractProjectionAsset asset = AssetDatabase.LoadAssetAtPath<ConfigContractProjectionAsset>(AssetPath);
            if (!HasRules(asset))
            {
                report = "未登记契约投影，跳过。";
                return true;
            }

            ConfigContractProjectionResult result = GenerateFromProject(asset);
            if (!result.Success)
            {
                report = "契约投影规则或表结构有误：\n" + string.Join("\n", result.Errors);
                return false;
            }

            var problems = new List<string>();
            foreach (ConfigContractGeneratedFile file in result.Files)
            {
                string fullPath = ToFullPath(file.Path);
                if (!File.Exists(fullPath))
                {
                    problems.Add($"缺少生成文件：{file.Path}");
                }
                else if (!string.Equals(
                             NormalizeNewlines(File.ReadAllText(fullPath, FileEncoding)),
                             file.Content,
                             StringComparison.Ordinal))
                {
                    problems.Add($"生成文件与 Excel 不一致：{file.Path}");
                }
            }

            problems.AddRange(FindStaleFiles(asset, result).Select(p => $"残留的契约投影文件（已无对应规则）：{p}"));
            if (problems.Count > 0)
            {
                report = "契约投影未与配表同步，请执行 Framework/Config/Export All 后提交：\n" + string.Join("\n", problems);
                return false;
            }

            report = $"契约投影 {result.Files.Count} 个文件与 Excel 一致。";
            return true;
        }

        /// <summary>
        /// 由规则资产与 Excel 组装生成请求并生成。校验登记的表进入通用客户端代码生成——否则映射器引用的
        /// 生成类不存在。
        /// </summary>
        private static ConfigContractProjectionResult GenerateFromProject(ConfigContractProjectionAsset asset)
        {
            var errors = new List<string>();
            var registered = new HashSet<string>(
                asset.Tables.Where(t => t != null && !string.IsNullOrWhiteSpace(t.TableName)).Select(t => t.TableName.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var sheets = new Dictionary<string, ExcelReader.ExcelSheetData>(StringComparer.OrdinalIgnoreCase);

            ConfigExportRuleResolver exportRules = ConfigExportRuleResolver.LoadDefault();
            var reader = new ExcelReader();
            if (Directory.Exists(ExcelFolder))
            {
                IEnumerable<string> files = Directory.GetFiles(ExcelFolder, "*.xlsx", SearchOption.AllDirectories)
                    .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal))
                    .OrderBy(f => f, StringComparer.Ordinal);
                foreach (string file in files)
                {
                    foreach (ExcelReader.ExcelSheetData sheet in reader.ReadExcel(file))
                    {
                        if (!registered.Contains(sheet.SheetName))
                        {
                            continue;
                        }

                        sheet.SheetKind = exportRules.ResolveSheetKind(sheet.SheetName, sheet.SheetKind);
                        if (ConfigShardCatalog.IsFrameworkBootstrapTable(sheet.SheetName))
                        {
                            errors.Add($"契约投影 {sheet.SheetName}: 框架 Bootstrap 表不生成热更配置类，不支持契约投影");
                        }
                        else if (!exportRules.ShouldGenerateClientCode(sheet.SheetName))
                        {
                            errors.Add($"契约投影 {sheet.SheetName}: 该表不进入客户端代码生成（导出目标 {exportRules.GetTarget(sheet.SheetName)}），映射器无生成类可引用");
                        }

                        sheets[sheet.SheetName] = sheet;
                    }
                }
            }

            ConfigContractProjectionResult result = ConfigContractProjectionGenerator.Generate(new ConfigContractProjectionRequest
            {
                ProjectionOutputDirectory = asset.ProjectionOutputDirectory,
                ProjectionNamespace = asset.ProjectionNamespace,
                Tables = asset.Tables,
                Groups = asset.Groups ?? new List<ConfigContractProjectionAsset.GroupRule>(),
                Sheets = sheets,
            });

            if (errors.Count > 0)
            {
                result.Errors.InsertRange(0, errors);
                result.Files.Clear();
            }

            return result;
        }

        /// <summary>
        /// 在规则涉及的全部输出目录（顶层，不递归）里找带生成标记、但本次不再生成的 .cs 文件。
        /// 只认首行标记，手写文件与其它生成器的产物不受影响。
        /// </summary>
        private static List<string> FindStaleFiles(ConfigContractProjectionAsset asset, ConfigContractProjectionResult result)
        {
            var expected = new HashSet<string>(result.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> directories = asset.Tables
                .Where(t => t != null && !string.IsNullOrWhiteSpace(t.OutputDirectory))
                .Select(t => t.OutputDirectory)
                .Concat((asset.Groups ?? new List<ConfigContractProjectionAsset.GroupRule>())
                    .Where(g => g != null && !string.IsNullOrWhiteSpace(g.OutputDirectory))
                    .Select(g => g.OutputDirectory))
                .Append(asset.ProjectionOutputDirectory)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim().Replace('\\', '/').TrimEnd('/'))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var stale = new List<string>();
            foreach (string directory in directories)
            {
                string fullDirectory = ToFullPath(directory);
                if (!Directory.Exists(fullDirectory))
                {
                    continue;
                }

                foreach (string file in Directory.GetFiles(fullDirectory, "*.cs", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal))
                {
                    string relative = $"{directory}/{Path.GetFileName(file)}";
                    if (expected.Contains(relative))
                    {
                        continue;
                    }

                    string firstLine;
                    using (var stream = new StreamReader(file, FileEncoding))
                    {
                        firstLine = stream.ReadLine();
                    }

                    if (string.Equals(firstLine?.TrimEnd('\r'), ConfigContractProjectionGenerator.Marker, StringComparison.Ordinal))
                    {
                        stale.Add(relative);
                    }
                }
            }

            return stale;
        }

        /// <summary>资产存在且至少登记了一张表。</summary>
        private static bool HasRules(ConfigContractProjectionAsset asset)
        {
            return asset != null && asset.Tables != null && asset.Tables.Any(t => t != null && !string.IsNullOrWhiteSpace(t.TableName));
        }

        /// <summary>工程相对路径 → 绝对路径（编辑器进程的当前目录即工程根）。</summary>
        private static string ToFullPath(string projectRelativePath)
        {
            return Path.GetFullPath(projectRelativePath);
        }

        /// <summary>去掉 \r，容忍 Windows 工作区的 CRLF 检出。</summary>
        private static string NormalizeNewlines(string content)
        {
            return content?.Replace("\r", string.Empty);
        }
    }

    /// <summary>把契约投影接入 ConfigPipeline（ADR-008 形态 C 的导出器发现机制）；排在模块配置编译器之后。</summary>
    internal sealed class ConfigContractProjectionExporter : IConfigArtifactExporter
    {
        /// <inheritdoc />
        public int Order => 100;

        /// <inheritdoc />
        public string DisplayName => "配表契约投影";

        /// <inheritdoc />
        public bool Export(out string report) => ConfigContractProjection.Export(out report);
    }

    /// <summary>把契约投影的逐字比对接入 CI 资源门禁。</summary>
    internal sealed class ConfigContractProjectionBuildValidator : IBuildValidator
    {
        /// <inheritdoc />
        public string DisplayName => "配表契约投影同步";

        /// <inheritdoc />
        public bool Validate(out string report) => ConfigContractProjection.Verify(out report);
    }
}
