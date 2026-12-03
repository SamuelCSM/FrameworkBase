using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Editor.ExcelTool;
using Framework.Data;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Framework.Tests
{
    /// <summary>枚举口径测试用的普通枚举（含值为 0 的成员）。</summary>
    public enum ConfigTestColor
    {
        Red = 0,
        Green = 1,
        Blue = 2,
    }

    /// <summary>枚举口径测试用的 Flags 枚举。</summary>
    [Flags]
    public enum ConfigTestAccess
    {
        None = 0,
        Read = 1,
        Write = 2,
        Execute = 4,
    }

    /// <summary>没有值为 0 的成员的枚举：非可空列留空会读回未定义值。</summary>
    public enum ConfigTestLevel
    {
        Low = 1,
        High = 2,
    }

    /// <summary>底层类型为 byte 的枚举，验证无符号底层类型的整数解析。</summary>
    public enum ConfigTestByteKind : byte
    {
        Small = 1,
        Large = 200,
    }

    /// <summary>
    /// 枚举统一口径单测（ADR-015）：<see cref="ConfigEnumParser"/> 本身、运行期三条读取路径同口径、
    /// 导出期 <see cref="ExcelDataValidator"/> 逐格校验。
    /// </summary>
    public sealed class ConfigEnumSemanticsTests
    {
        // ─────────────────────────── ConfigEnumParser ───────────────────────────

        /// <summary>精确成员名（忽略首尾空白）合法。</summary>
        [TestCase("Green", ConfigTestColor.Green)]
        [TestCase("  Blue ", ConfigTestColor.Blue)]
        [TestCase("Red", ConfigTestColor.Red)]
        public void 成员名精确匹配(string text, ConfigTestColor expected)
        {
            Assert.AreEqual(expected, ConfigEnumParser.Parse(text, typeof(ConfigTestColor)));
        }

        /// <summary>大小写不符、未知名字、非 Flags 组合、逗号组合一律报错，并列出可选值。</summary>
        [TestCase("green")]
        [TestCase("GREEN")]
        [TestCase("Purple")]
        [TestCase("Red|Green")]
        [TestCase("Red,Green")]
        public void 非法名字报错并列出可选值(string text)
        {
            Assert.IsFalse(ConfigEnumParser.TryParse(text, typeof(ConfigTestColor), out object value, out string error));
            Assert.IsNull(value);
            StringAssert.Contains("Red, Green, Blue", error);
            Assert.Throws<FormatException>(() => ConfigEnumParser.Parse(text, typeof(ConfigTestColor)));
        }

        /// <summary>整数文本只接受已定义值。</summary>
        [Test]
        public void 整数只接受已定义值()
        {
            Assert.AreEqual(ConfigTestColor.Blue, ConfigEnumParser.Parse("2", typeof(ConfigTestColor)));
            Assert.AreEqual(ConfigTestColor.Red, ConfigEnumParser.Parse("0", typeof(ConfigTestColor)));
            Assert.IsFalse(ConfigEnumParser.TryParse("7", typeof(ConfigTestColor), out _, out _));
            Assert.IsFalse(ConfigEnumParser.TryParse("-1", typeof(ConfigTestColor), out _, out _));
            Assert.IsFalse(ConfigEnumParser.TryParse("0", typeof(ConfigTestLevel), out _, out _));
        }

        /// <summary>Flags 枚举用 | 组合，整数须由已定义位组成。</summary>
        [Test]
        public void Flags枚举_竖线组合与位校验()
        {
            Assert.AreEqual(ConfigTestAccess.Read | ConfigTestAccess.Write,
                ConfigEnumParser.Parse("Read|Write", typeof(ConfigTestAccess)));
            Assert.AreEqual(ConfigTestAccess.Read | ConfigTestAccess.Execute,
                ConfigEnumParser.Parse(" Read | Execute ", typeof(ConfigTestAccess)));
            Assert.AreEqual(ConfigTestAccess.Read | ConfigTestAccess.Write | ConfigTestAccess.Execute,
                ConfigEnumParser.Parse("7", typeof(ConfigTestAccess)));
            Assert.AreEqual(ConfigTestAccess.None, ConfigEnumParser.Parse("0", typeof(ConfigTestAccess)));
            Assert.IsFalse(ConfigEnumParser.TryParse("8", typeof(ConfigTestAccess), out _, out _));
            Assert.IsFalse(ConfigEnumParser.TryParse("Read|write", typeof(ConfigTestAccess), out _, out _));
            Assert.IsFalse(ConfigEnumParser.TryParse("Read|", typeof(ConfigTestAccess), out _, out _));
            Assert.IsFalse(ConfigEnumParser.TryParse("Read,Write", typeof(ConfigTestAccess), out _, out string error));
            StringAssert.Contains("[Flags]", error);
        }

        /// <summary>无符号底层类型按无符号解析，负数不合法。</summary>
        [Test]
        public void 无符号底层类型()
        {
            Assert.AreEqual(ConfigTestByteKind.Large, ConfigEnumParser.Parse("200", typeof(ConfigTestByteKind)));
            Assert.AreEqual(ConfigTestByteKind.Small, ConfigEnumParser.Parse("Small", typeof(ConfigTestByteKind)));
            Assert.IsFalse(ConfigEnumParser.TryParse("-56", typeof(ConfigTestByteKind), out _, out _));
        }

        /// <summary>三条运行期入口对同一文本给出同一结果：合法同值，非法同样抛出。</summary>
        [Test]
        public void 运行期三条入口同口径()
        {
            foreach (string text in new[] { "Green", "2", " Red " })
            {
                object expected = ConfigEnumParser.Parse(text, typeof(ConfigTestColor));
                Assert.AreEqual(expected, ConfigCellValueParser.Parse(text, typeof(ConfigTestColor)));
                Assert.AreEqual(expected, GeneralConfigValueParser.Parse(text, typeof(ConfigTestColor)));
            }

            foreach (string text in new[] { "green", "9", "Red|Green" })
            {
                Assert.Throws<FormatException>(() => ConfigCellValueParser.Parse(text, typeof(ConfigTestColor)));
                Assert.Throws<FormatException>(() => GeneralConfigValueParser.Parse(text, typeof(ConfigTestColor)));
            }
        }

        // ─────────────────────────── SQLite 读取路径 ───────────────────────────

        /// <summary>纯标量 + 枚举列的行类型：曾走 SQL CASE 直接映射，未知名字静默读成 0。</summary>
        public sealed class EnumRow
        {
            public int Id { get; set; }
            public ConfigTestColor Color { get; set; }
            public ConfigTestColor? MaybeColor { get; set; }
            public ConfigTestAccess Access { get; set; }
        }

        /// <summary>建一张含枚举文本列的表，列值按导出器的编码规则写入。</summary>
        private static string CreateEnumTable(params (int Id, object Color, object MaybeColor, object Access)[] rows)
        {
            string dbPath = Path.Combine(Path.GetTempPath(), "fw_config_enum_" + Guid.NewGuid().ToString("N") + ".db");
            using (var db = new SQLiteHelper(dbPath))
            {
                db.Execute("CREATE TABLE enums ([Id] INTEGER, [Color] TEXT, [MaybeColor] TEXT, [Access] TEXT)");
                foreach (var row in rows)
                {
                    db.Execute("INSERT INTO enums ([Id], [Color], [MaybeColor], [Access]) VALUES (?, ?, ?, ?)",
                        row.Id,
                        ConfigSqliteCellEncoding.EncodeCell(row.Color, "ConfigTestColor"),
                        ConfigSqliteCellEncoding.EncodeCell(row.MaybeColor, "ConfigTestColor?"),
                        ConfigSqliteCellEncoding.EncodeCell(row.Access, "ConfigTestAccess"));
                }
            }

            return dbPath;
        }

        /// <summary>合法名字、整数、Flags 组合与空单元格按统一口径读回。</summary>
        [Test]
        public void SQLite读取_合法值按统一口径读回()
        {
            string dbPath = CreateEnumTable((1, "Blue", null, "Read|Write"), (2, "1", "Red", null));
            try
            {
                using (var db = new SQLiteHelper(dbPath))
                {
                    List<EnumRow> rows = db.QueryConfigTable<EnumRow>("enums");
                    Assert.AreEqual(ConfigTestColor.Blue, rows[0].Color);
                    Assert.IsNull(rows[0].MaybeColor);
                    Assert.AreEqual(ConfigTestAccess.Read | ConfigTestAccess.Write, rows[0].Access);
                    Assert.AreEqual(ConfigTestColor.Green, rows[1].Color);
                    Assert.AreEqual(ConfigTestColor.Red, rows[1].MaybeColor);
                    Assert.AreEqual(ConfigTestAccess.None, rows[1].Access);
                }
            }
            finally
            {
                File.Delete(dbPath);
            }
        }

        /// <summary>未知名字或大小写不符时读取抛出，绝不静默变成 0。</summary>
        [TestCase("Purple")]
        [TestCase("blue")]
        public void SQLite读取_非法值抛出而非静默为0(string color)
        {
            string dbPath = CreateEnumTable((1, color, null, null));
            try
            {
                using (var db = new SQLiteHelper(dbPath))
                {
                    LogAssert.Expect(LogType.Error, new Regex("配置表 enums 查询失败"));
                    var ex = Assert.Throws<FormatException>(() => db.QueryConfigTable<EnumRow>("enums"));
                    StringAssert.Contains("enums.Color", ex.Message);
                }
            }
            finally
            {
                File.Delete(dbPath);
            }
        }

        // ─────────────────────────── 导出期校验 ───────────────────────────

        /// <summary>构造一张带枚举列的普通表（类型行写全名，便于测试程序集内的枚举被解析）。</summary>
        private static ExcelReader.ExcelSheetData Sheet(string enumTypeName, params object[] values)
        {
            var sheet = new ExcelReader.ExcelSheetData
            {
                SheetName = "enum_sheet",
                SheetKind = ExcelReader.ExcelSheetKind.List,
                FieldNames = new List<string> { "Id", "Value" },
                TypeDefinitions = new List<string> { "int", enumTypeName },
                Comments = new List<string> { "", "" },
            };
            for (int i = 0; i < values.Length; i++)
            {
                sheet.DataRows.Add(new Dictionary<string, object> { ["Id"] = (double)(i + 1), ["Value"] = values[i] });
            }

            return sheet;
        }

        /// <summary>合法值（名字、整数、Flags 组合、数组元素）校验通过。</summary>
        [Test]
        public void 导出校验_合法值通过()
        {
            var validator = new ExcelDataValidator();
            Assert.IsTrue(validator.ValidateSheet(Sheet("Framework.Tests.ConfigTestColor", "Red", "Blue", 1.0)).IsValid);
            Assert.IsTrue(validator.ValidateSheet(Sheet("Framework.Tests.ConfigTestAccess", "Read|Write", DBNull.Value)).IsValid);
            Assert.IsTrue(validator.ValidateSheet(Sheet("Framework.Tests.ConfigTestColor[]", "Red,Blue", "")).IsValid);
            Assert.IsTrue(validator.ValidateSheet(Sheet("Framework.Tests.ConfigTestLevel?", "Low", DBNull.Value)).IsValid);
        }

        /// <summary>非法值报错，信息写明表、行、列与可选值。</summary>
        [Test]
        public void 导出校验_非法值报错含表行列与可选值()
        {
            ExcelDataValidator.ValidationResult result = new ExcelDataValidator()
                .ValidateSheet(Sheet("Framework.Tests.ConfigTestColor", "Red", "green"));
            Assert.IsFalse(result.IsValid);
            string error = result.Errors.Single();
            StringAssert.Contains("enum_sheet", error);
            StringAssert.Contains("第 5 行", error);
            StringAssert.Contains("'Value'", error);
            StringAssert.Contains("Red, Green, Blue", error);
        }

        /// <summary>数组列逐元素校验。</summary>
        [Test]
        public void 导出校验_数组元素逐个校验()
        {
            ExcelDataValidator.ValidationResult result = new ExcelDataValidator()
                .ValidateSheet(Sheet("List<Framework.Tests.ConfigTestColor>", "Red;Purple"));
            Assert.IsFalse(result.IsValid);
            StringAssert.Contains("Purple", result.Errors.Single());
        }

        /// <summary>非可空枚举留空而枚举没有 0 值成员时报错；有 0 值成员时允许留空。</summary>
        [Test]
        public void 导出校验_无零值成员的非可空枚举不能留空()
        {
            var validator = new ExcelDataValidator();
            Assert.IsFalse(validator.ValidateSheet(Sheet("Framework.Tests.ConfigTestLevel", DBNull.Value)).IsValid);
            Assert.IsTrue(validator.ValidateSheet(Sheet("Framework.Tests.ConfigTestColor", DBNull.Value)).IsValid);
        }

        /// <summary>简单类型名按生成代码的 using 集合解析到框架枚举（UILayer 位于 Framework 命名空间）。</summary>
        [Test]
        public void 导出校验_简单类型名按生成代码可见性解析()
        {
            var resolver = new ConfigEnumTypeResolver();
            Assert.IsTrue(resolver.TryResolveColumn("UILayer", out Type enumType, out ConfigEnumColumnShape shape, out _));
            Assert.AreEqual(typeof(UILayer), enumType);
            Assert.AreEqual(ConfigEnumColumnShape.Scalar, shape);
            Assert.IsTrue(resolver.TryResolveColumn("UILayer?", out _, out shape, out _));
            Assert.AreEqual(ConfigEnumColumnShape.Nullable, shape);
            Assert.IsFalse(resolver.TryResolveColumn("int", out _, out _, out string error));
            Assert.IsNull(error);

            Assert.IsFalse(new ExcelDataValidator().ValidateSheet(Sheet("UILayer", "popup")).IsValid);
            Assert.IsTrue(new ExcelDataValidator().ValidateSheet(Sheet("UILayer", "Popup")).IsValid);
        }

        /// <summary>general 表按每个键的 ValueType 校验枚举值。</summary>
        [Test]
        public void 导出校验_general表枚举值()
        {
            var sheet = new ExcelReader.ExcelSheetData
            {
                SheetName = "demo_general",
                SheetKind = ExcelReader.ExcelSheetKind.General,
                FieldNames = new List<string> { "Mode", "Count" },
                TypeDefinitions = new List<string> { "Framework.Tests.ConfigTestColor", "int" },
                Comments = new List<string> { "", "" },
            };
            sheet.GeneralRows.Add(new ExcelReader.GeneralConfigRow { Key = "Mode", ValueType = "Framework.Tests.ConfigTestColor", Value = "Grey" });
            sheet.GeneralRows.Add(new ExcelReader.GeneralConfigRow { Key = "Count", ValueType = "int", Value = 3.0 });
            sheet.DataRows.Add(new Dictionary<string, object> { ["Mode"] = "Grey", ["Count"] = 3.0 });

            ExcelDataValidator.ValidationResult result = new ExcelDataValidator().ValidateSheet(sheet);
            Assert.IsFalse(result.IsValid);
            StringAssert.Contains("'Mode'", result.Errors.Single());
        }
    }
}
