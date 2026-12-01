using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Editor.ExcelTool;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 契约投影测试样例（ADR-016）：四张内存工作表覆盖 Keyed(int 主键)/Keyed(string 主键)/List/General、
    /// 排除列、指纹、聚合组。生成物作为黄金文件提交在 <see cref="GoldenRoot"/> 下并参与测试程序集编译，
    /// 因此同时锁住"输出逐字确定"与"生成代码可编译、行为正确"。
    /// </summary>
    internal static class ContractProjectionSample
    {
        /// <summary>黄金文件根目录（工程相对路径）。</summary>
        public const string GoldenRoot = "Packages/com.frameworkbase.core/Tests/EditMode/ContractProjectionGolden";

        /// <summary>样例配置生成代码的根命名空间（对应项目里的 HotUpdate.Config）。</summary>
        public const string ConfigNamespace = "Framework.Tests.ProjectionSample";

        /// <summary>构造一张普通表/List 表。</summary>
        private static ExcelReader.ExcelSheetData Table(
            string name,
            ExcelReader.ExcelSheetKind kind,
            (string Field, string Type, string Comment)[] columns,
            params object[][] rows)
        {
            var sheet = new ExcelReader.ExcelSheetData
            {
                SheetName = name,
                SheetKind = kind,
                FieldNames = columns.Select(c => c.Field).ToList(),
                TypeDefinitions = columns.Select(c => c.Type).ToList(),
                Comments = columns.Select(c => c.Comment).ToList(),
            };
            foreach (object[] row in rows)
            {
                var data = new Dictionary<string, object>();
                for (int i = 0; i < columns.Length; i++)
                {
                    data[columns[i].Field] = row[i];
                }

                sheet.DataRows.Add(data);
            }

            return sheet;
        }

        /// <summary>样例工作表，按表名索引。</summary>
        public static Dictionary<string, ExcelReader.ExcelSheetData> Sheets()
        {
            var general = new ExcelReader.ExcelSheetData
            {
                SheetName = "sample_rule_general",
                SheetKind = ExcelReader.ExcelSheetKind.General,
                FieldNames = new List<string> { "StartGold", "Title", "Enabled" },
                TypeDefinitions = new List<string> { "int", "string", "bool" },
                Comments = new List<string> { "开局金币", "标题 <仅展示>", "是否启用" },
            };
            general.DataRows.Add(new Dictionary<string, object> { ["StartGold"] = 100.0, ["Title"] = "t", ["Enabled"] = true });

            return new Dictionary<string, ExcelReader.ExcelSheetData>(StringComparer.OrdinalIgnoreCase)
            {
                ["sample_unit_ref"] = Table("sample_unit_ref", ExcelReader.ExcelSheetKind.Table, new[]
                {
                    ("Id", "int", "单位ID"),
                    ("Name", "string", "名字（只给人看）"),
                    ("Hp", "int", "生命"),
                    ("Speed", "long", "速度"),
                    ("Flying", "bool", "是否飞行"),
                    ("Tags", "int[]", "标签"),
                    ("Note", "string", "备注"),
                }),
                ["sample_path_ref"] = Table("sample_path_ref", ExcelReader.ExcelSheetKind.List, new[]
                {
                    ("Lane", "int", "路线"),
                    ("Step", "int", "步序"),
                    ("Points", "int[]", "坐标"),
                }),
                ["sample_rule_general"] = general,
                ["sample_tag_ref"] = Table("sample_tag_ref", ExcelReader.ExcelSheetKind.Table, new[]
                {
                    ("Key", "string", "标签键"),
                    ("Weight", "int", "权重"),
                    ("Scale", "float", "缩放（无指纹的表允许浮点）"),
                }),
            };
        }

        /// <summary>样例投影请求：三张表进同一组并启用指纹，字符串主键表单独、不启用指纹。</summary>
        public static ConfigContractProjectionRequest Request()
        {
            string contractDir = GoldenRoot + "/Contract";
            const string contractNamespace = ConfigNamespace + ".Contract";
            return new ConfigContractProjectionRequest
            {
                ConfigNamespace = ConfigNamespace,
                ProjectionOutputDirectory = GoldenRoot + "/Projection",
                ProjectionNamespace = ConfigNamespace + ".Projection",
                Sheets = Sheets(),
                Tables = new[]
                {
                    new ConfigContractProjectionAsset.TableRule
                    {
                        TableName = "sample_unit_ref", OutputDirectory = contractDir, Namespace = contractNamespace,
                        ClassName = "SampleUnitRow", ExcludedColumns = new List<string> { "Name", "Note" },
                        GenerateFingerprint = true, Group = "sample",
                    },
                    new ConfigContractProjectionAsset.TableRule
                    {
                        TableName = "sample_path_ref", OutputDirectory = contractDir, Namespace = contractNamespace,
                        ClassName = "SamplePathRow", GenerateFingerprint = true, Group = "sample",
                    },
                    new ConfigContractProjectionAsset.TableRule
                    {
                        TableName = "sample_rule_general", OutputDirectory = contractDir, Namespace = contractNamespace,
                        ClassName = "SampleRule", GenerateFingerprint = true, Group = "sample",
                    },
                    new ConfigContractProjectionAsset.TableRule
                    {
                        TableName = "sample_tag_ref", OutputDirectory = contractDir, Namespace = contractNamespace,
                        ClassName = "SampleTagRow",
                    },
                },
                Groups = new[]
                {
                    new ConfigContractProjectionAsset.GroupRule
                    {
                        GroupName = "sample", ClassName = "SampleConfigSet", OutputDirectory = contractDir,
                    },
                },
            };
        }

        /// <summary>
        /// 全部黄金文件：标准代码生成器（关闭注释以去掉时间戳）产出的数据/表加载类 + 契约投影产物。
        /// </summary>
        public static List<ConfigContractGeneratedFile> ExpectedFiles()
        {
            var files = new List<ConfigContractGeneratedFile>();
            var codeGenerator = new CodeGenerator(new CodeGenerator.GeneratorConfig
            {
                Namespace = ConfigNamespace,
                DataOutputPath = GoldenRoot + "/Config/Data",
                TableOutputPath = GoldenRoot + "/Config/Table",
                GenerateComments = false,
            });
            foreach (ExcelReader.ExcelSheetData sheet in Sheets().Values.OrderBy(s => s.SheetName, StringComparer.Ordinal))
            {
                CodeGenerator.GenerateResult generated = codeGenerator.GenerateConfigClass(sheet);
                files.Add(new ConfigContractGeneratedFile { Path = generated.DataClassPath, Content = Lf(generated.DataClassCode) });
                if (generated.TableClassPath != null)
                {
                    files.Add(new ConfigContractGeneratedFile { Path = generated.TableClassPath, Content = Lf(generated.TableClassCode) });
                }
            }

            ConfigContractProjectionResult result = ConfigContractProjectionGenerator.Generate(Request());
            Assert.IsTrue(result.Success, string.Join("\n", result.Errors));
            files.AddRange(result.Files);
            return files;
        }

        /// <summary>CodeGenerator 用平台换行；黄金文件统一 \n。</summary>
        public static string Lf(string text) => text.Replace("\r\n", "\n");
    }

    /// <summary>契约投影生成器的规则校验、确定性与黄金文件测试。</summary>
    public sealed class ConfigContractProjectionTests
    {
        /// <summary>
        /// 生成物与提交的黄金文件逐字一致。不一致时把实际输出写到 Logs/ContractProjectionGolden 下供比对/更新。
        /// </summary>
        [Test]
        public void 黄金文件逐字一致()
        {
            var mismatches = new List<string>();
            foreach (ConfigContractGeneratedFile file in ContractProjectionSample.ExpectedFiles())
            {
                string onDisk = File.Exists(file.Path) ? File.ReadAllText(file.Path).Replace("\r", string.Empty) : null;
                if (onDisk == file.Content)
                {
                    continue;
                }

                mismatches.Add(file.Path);
                string actualPath = Path.Combine("Logs", "ContractProjectionGolden",
                    file.Path.Substring(ContractProjectionSample.GoldenRoot.Length + 1));
                Directory.CreateDirectory(Path.GetDirectoryName(actualPath));
                File.WriteAllText(actualPath, file.Content, new System.Text.UTF8Encoding(false));
            }

            Assert.IsEmpty(mismatches, "黄金文件不一致，实际输出已写入 Logs/ContractProjectionGolden：\n" + string.Join("\n", mismatches));
        }

        /// <summary>同一输入两次生成逐字节相同；不含时间戳与 \r。</summary>
        [Test]
        public void 输出确定_无时间戳_换行为LF()
        {
            ConfigContractProjectionResult first = ConfigContractProjectionGenerator.Generate(ContractProjectionSample.Request());
            ConfigContractProjectionResult second = ConfigContractProjectionGenerator.Generate(ContractProjectionSample.Request());
            CollectionAssert.AreEqual(first.Files.Select(f => f.Path), second.Files.Select(f => f.Path));
            CollectionAssert.AreEqual(first.Files.Select(f => f.Content), second.Files.Select(f => f.Content));
            foreach (ConfigContractGeneratedFile file in first.Files)
            {
                StringAssert.StartsWith(ConfigContractProjectionGenerator.Marker + "\n", file.Content);
                StringAssert.DoesNotContain("\r", file.Content);
                StringAssert.DoesNotContain("生成时间", file.Content);
            }
        }

        /// <summary>契约行类与聚合类只引用 System（启用指纹时加 Framework.Determinism）。</summary>
        [Test]
        public void 契约文件只引用System与Determinism()
        {
            ConfigContractProjectionResult result = ConfigContractProjectionGenerator.Generate(ContractProjectionSample.Request());
            foreach (ConfigContractGeneratedFile file in result.Files.Where(f => f.Path.Contains("/Contract/")))
            {
                string[] usings = file.Content.Split('\n').Where(l => l.StartsWith("using ", StringComparison.Ordinal)).ToArray();
                CollectionAssert.IsSubsetOf(usings,
                    new[] { "using System;", "using System.Collections.Generic;", "using Framework.Determinism;" }, file.Path);
            }

            string tagContract = result.Files.Single(f => f.Path.EndsWith("/SampleTagRow.cs", StringComparison.Ordinal)).Content;
            StringAssert.DoesNotContain("Framework.Determinism", tagContract, "未启用指纹的表不引用 Determinism");
        }

        /// <summary>未登记任何表时不生成任何文件。</summary>
        [Test]
        public void 未登记表_不生成()
        {
            ConfigContractProjectionResult result = ConfigContractProjectionGenerator.Generate(new ConfigContractProjectionRequest());
            Assert.IsTrue(result.Success);
            Assert.IsEmpty(result.Files);
        }

        /// <summary>改一条规则后生成，断言报错且不产出任何文件。</summary>
        private static string ExpectError(Action<ConfigContractProjectionRequest> mutate)
        {
            ConfigContractProjectionRequest request = ContractProjectionSample.Request();
            mutate(request);
            ConfigContractProjectionResult result = ConfigContractProjectionGenerator.Generate(request);
            Assert.IsFalse(result.Success);
            Assert.IsEmpty(result.Files);
            return string.Join("\n", result.Errors);
        }

        /// <summary>启用指纹的表含浮点列导表期报错。</summary>
        [Test]
        public void 规则校验_指纹表禁止浮点()
        {
            string error = ExpectError(r => r.Tables.Single(t => t.TableName == "sample_tag_ref").GenerateFingerprint = true);
            StringAssert.Contains("Scale", error);
            StringAssert.Contains("浮点", error);
        }

        /// <summary>排除列不存在、排除主键都报错。</summary>
        [Test]
        public void 规则校验_排除列()
        {
            StringAssert.Contains("Nope",
                ExpectError(r => r.Tables[0].ExcludedColumns.Add("Nope")));
            StringAssert.Contains("主键",
                ExpectError(r => r.Tables[0].ExcludedColumns.Add("Id")));
        }

        /// <summary>不支持的列类型（如枚举）报错并提示排除。</summary>
        [Test]
        public void 规则校验_不支持的类型()
        {
            string error = ExpectError(r => r.Sheets["sample_path_ref"].TypeDefinitions[1] = "UILayer");
            StringAssert.Contains("UILayer", error);
            StringAssert.Contains("排除", error);
        }

        /// <summary>登记的表在 Excel 中不存在、组未声明、组内命名空间不一致都报错。</summary>
        [Test]
        public void 规则校验_表与组()
        {
            StringAssert.Contains("找不到",
                ExpectError(r => r.Tables[3].TableName = "missing_ref"));
            StringAssert.Contains("未在 Groups 中声明",
                ExpectError(r => r.Tables[3].Group = "other"));
            StringAssert.Contains("命名空间不一致",
                ExpectError(r => r.Tables[1].Namespace = "Other.Contract"));
        }

        /// <summary>列属性名与契约类保留成员冲突时报错。</summary>
        [Test]
        public void 规则校验_保留成员名()
        {
            string error = ExpectError(r => r.Sheets["sample_path_ref"].FieldNames[1] = "SourceTable");
            StringAssert.Contains("SourceTable", error);
        }
    }
}
