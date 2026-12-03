using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Editor.ExcelTool;
using Framework.Data;
using Framework.Determinism;
using Framework.Tests.ProjectionSample.Contract;
using Framework.Tests.ProjectionSample.Data;
using Framework.Tests.ProjectionSample.Projection;
using Framework.Tests.ProjectionSample.Table;
using NUnit.Framework;

namespace Framework.Tests
{
    /// <summary>
    /// 契约投影生成代码的行为测试（ADR-016）：直接使用提交在 ContractProjectionGolden 下、参与编译的黄金产物，
    /// 验证主键排序、表序保持、数组复制、排除列与指纹口径。
    /// </summary>
    public sealed class ConfigContractProjectionBehaviorTests
    {
        /// <summary>构造一行单位数据。</summary>
        private static SampleUnitRef Unit(int id, string name = "n", int[] tags = null)
        {
            return new SampleUnitRef { Id = id, Name = name, Hp = id * 10, Speed = id * 100L, Flying = id % 2 == 0, Tags = tags ?? new[] { id }, Note = "note" };
        }

        /// <summary>Keyed 整数主键：映射结果按主键数值升序，与输入顺序无关。</summary>
        [Test]
        public void Keyed表_按整数主键升序()
        {
            List<SampleUnitRow> rows = SampleUnitRowProjection.MapAll(new[] { Unit(30), Unit(4), Unit(200) });
            CollectionAssert.AreEqual(new[] { 4, 30, 200 }, rows.Select(r => r.Id).ToArray());
        }

        /// <summary>Keyed 字符串主键：按序数比较升序（大写字母排在小写之前）。</summary>
        [Test]
        public void Keyed表_按字符串主键序数升序()
        {
            List<SampleTagRow> rows = SampleTagRowProjection.MapAll(new[]
            {
                new SampleTagRef { Key = "b" }, new SampleTagRef { Key = "B" }, new SampleTagRef { Key = "a" },
            });
            CollectionAssert.AreEqual(new[] { "B", "a", "b" }, rows.Select(r => r.Key).ToArray());
        }

        /// <summary>List 表保持输入顺序。</summary>
        [Test]
        public void List表_保持表序()
        {
            List<SamplePathRow> rows = SamplePathRowProjection.MapAll(new[]
            {
                new SamplePathRef { Lane = 2, Step = 1 }, new SamplePathRef { Lane = 1, Step = 9 }, new SamplePathRef { Lane = 2, Step = 0 },
            });
            CollectionAssert.AreEqual(new[] { 1, 9, 0 }, rows.Select(r => r.Step).ToArray());
        }

        /// <summary>数组复制后交出；null/空数组映射为非 null 空集合；string null 映射为空串。</summary>
        [Test]
        public void 映射_数组复制_空值规整()
        {
            SampleUnitRef source = Unit(1, tags: new[] { 7, 8 });
            SampleUnitRow row = SampleUnitRowProjection.Map(source);
            source.Tags[0] = 99;
            CollectionAssert.AreEqual(new[] { 7, 8 }, row.Tags);

            source.Tags = null;
            Assert.IsNotNull(SampleUnitRowProjection.Map(source).Tags);
            CollectionAssert.IsEmpty(SampleUnitRowProjection.Map(source).Tags);
            Assert.AreEqual(string.Empty, SampleRuleProjection.Map(new SampleRuleGeneral { Title = null }).Title);
        }

        /// <summary>排除列不出现在契约类上；契约类带表名/形态/主键元数据。</summary>
        [Test]
        public void 契约类_排除列不存在_带表元数据()
        {
            Assert.IsNull(typeof(SampleUnitRow).GetProperty("Name"));
            Assert.IsNull(typeof(SampleUnitRow).GetProperty("Note"));
            Assert.AreEqual("sample_unit_ref", SampleUnitRow.SourceTable);
            Assert.AreEqual("Keyed", SampleUnitRow.SourceShape);
            Assert.AreEqual("Id", SampleUnitRow.PrimaryKey);
            Assert.IsNull(SamplePathRow.PrimaryKey);
            CollectionAssert.AreEqual(
                new[] { "sample_unit_ref", "sample_path_ref", "sample_rule_general" },
                SampleConfigSet.Tables.Select(t => t.TableName).ToArray());
        }

        /// <summary>行指纹按声明列顺序喂入（数组先长度后元素），与手工喂入结果相同。</summary>
        [Test]
        public void 指纹_按声明列顺序喂入()
        {
            SampleUnitRow row = SampleUnitRowProjection.Map(Unit(2, tags: new[] { 5, 6 }));
            var actual = new StateHasher();
            row.AppendFingerprint(actual);

            var expected = new StateHasher();
            expected.Add(2).Add(20).Add(200L).Add(true).Add(2).Add(5).Add(6);
            Assert.AreEqual(expected.Value, actual.Value);
        }

        /// <summary>排除列的改动不影响指纹；参与列的改动改变指纹。</summary>
        [Test]
        public void 指纹_排除列不参与()
        {
            ulong Fingerprint(SampleUnitRef source)
            {
                var hasher = new StateHasher();
                SampleUnitRowProjection.Map(source).AppendFingerprint(hasher);
                return hasher.Value;
            }

            ulong baseline = Fingerprint(Unit(3, name: "甲"));
            Assert.AreEqual(baseline, Fingerprint(Unit(3, name: "乙")));
            SampleUnitRef changed = Unit(3, name: "甲");
            changed.Hp += 1;
            Assert.AreNotEqual(baseline, Fingerprint(changed));
        }

        /// <summary>
        /// 端到端：按导出器编码写库 → 表加载器读取 → 组映射器组装；Keyed 按主键、List 按 Excel 行序，
        /// 组指纹稳定且等于逐表手工喂入。
        /// </summary>
        [Test]
        public void 聚合_从已加载的表组装_指纹稳定()
        {
            string dbPath = Path.Combine(Path.GetTempPath(), "fw_projection_" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var db = new SQLiteHelper(dbPath))
                {
                    db.Execute("CREATE TABLE sample_unit_ref ([Id] INTEGER PRIMARY KEY, [Name] TEXT, [Hp] INTEGER, [Speed] INTEGER, [Flying] INTEGER, [Tags] TEXT, [Note] TEXT)");
                    foreach (int id in new[] { 3, 1, 2 })
                    {
                        db.Execute("INSERT INTO sample_unit_ref VALUES (?, ?, ?, ?, ?, ?, ?)",
                            id, "n", id * 10, id * 100L,
                            ConfigSqliteCellEncoding.EncodeCell(id == 2, "bool"),
                            ConfigSqliteCellEncoding.EncodeCell(id == 1 ? null : $"{id},{id}", "int[]"),
                            "");
                    }

                    db.Execute("CREATE TABLE sample_path_ref ([Lane] INTEGER, [Step] INTEGER, [Points] TEXT)");
                    db.Execute("INSERT INTO sample_path_ref VALUES (2, 0, '1,2')");
                    db.Execute("INSERT INTO sample_path_ref VALUES (1, 5, NULL)");
                }

                var units = new SampleUnitRefTable();
                units.Load(dbPath, "sample_unit_ref");
                var paths = new SamplePathRefTable();
                paths.Load(dbPath, "sample_path_ref");
                var rule = new SampleRuleGeneral { StartGold = 100, Title = "t", Enabled = true };

                SampleConfigSet set = SampleConfigSetProjection.FromTables(units, paths, rule);
                CollectionAssert.AreEqual(new[] { 1, 2, 3 }, set.SampleUnitRef.Select(r => r.Id).ToArray());
                CollectionAssert.AreEqual(new[] { 2, 1 }, set.SamplePathRef.Select(r => r.Lane).ToArray());
                CollectionAssert.IsEmpty(set.SampleUnitRef[0].Tags);
                Assert.AreEqual(100, set.SampleRuleGeneral.StartGold);

                var expected = new StateHasher();
                expected.Add("sample_unit_ref");
                SampleUnitRow.AppendFingerprint(expected, set.SampleUnitRef);
                expected.Add("sample_path_ref");
                SamplePathRow.AppendFingerprint(expected, set.SamplePathRef);
                expected.Add("sample_rule_general");
                set.SampleRuleGeneral.AppendFingerprint(expected);
                Assert.AreEqual(expected.Value, set.ComputeFingerprint());
                Assert.AreEqual(set.ComputeFingerprint(), SampleConfigSetProjection.FromTables(units, paths, rule).ComputeFingerprint());
            }
            finally
            {
                File.Delete(dbPath);
            }
        }

        /// <summary>General 未赋值时组指纹明确报错，而不是喂入一个空值。</summary>
        [Test]
        public void 聚合_General未赋值_指纹报错()
        {
            Assert.Throws<InvalidOperationException>(() => new SampleConfigSet().ComputeFingerprint());
        }
    }
}
