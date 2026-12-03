using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Editor.ExcelTool;
using Framework.Data;
using NUnit.Framework;
using SQLite;

namespace Framework.Tests
{
    /// <summary>
    /// 配表读取语义单测（ADR-015）：同一份 SQLite 数据经"直接映射路径"（纯标量行类型）与
    /// "强类型解析路径"（行类型含数组列）读回的行序与取值必须一致。
    /// 每个用例都成对声明"无数组列 / 有数组列"两种行类型，读取同一张表。
    /// </summary>
    public sealed class ConfigReadSemanticsTests
    {
        private string _dbPath;

        /// <summary>每个用例使用独立的临时库文件，互不干扰。</summary>
        [SetUp]
        public void SetUp()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), "fw_config_semantics_" + Guid.NewGuid().ToString("N") + ".db");
        }

        /// <summary>删除临时库文件。</summary>
        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }

        // ─────────────────────────── 行序 ───────────────────────────

        /// <summary>无主键表、无数组列（直接映射路径）。</summary>
        public sealed class ListScalarRow
        {
            public int ParentId { get; set; }
            public int ChildId { get; set; }
        }

        /// <summary>无主键表、有数组列（强类型解析路径）。</summary>
        public sealed class ListArrayRow
        {
            public int ParentId { get; set; }
            public int ChildId { get; set; }
            public int[] Tags { get; set; }
        }

        /// <summary>无主键表的加载器，供 <see cref="ConfigListBase{TValue}"/> 端到端验证。</summary>
        private sealed class ListScalarTable : ConfigListBase<ListScalarRow> { }

        /// <summary>
        /// 建一张"全表扫描序 ≠ 插入序"成为可能的无主键表：覆盖索引让 SQLite 可以改走索引扫描，
        /// 不带 ORDER BY 的读取因此可能按 ChildId 序返回。行序契约要求两条路径都按 Excel（插入）序。
        /// </summary>
        private void CreateListTableWithCoveringIndex()
        {
            using (var db = new SQLiteHelper(_dbPath))
            {
                db.Execute("CREATE TABLE relation (ParentId INTEGER, ChildId INTEGER, Tags TEXT)");
                db.Execute("CREATE INDEX ix_relation_child ON relation (ChildId, ParentId)");
                db.Execute("INSERT INTO relation (ParentId, ChildId, Tags) VALUES (1, 30, '1')");
                db.Execute("INSERT INTO relation (ParentId, ChildId, Tags) VALUES (2, 10, '2')");
                db.Execute("INSERT INTO relation (ParentId, ChildId, Tags) VALUES (3, 20, '3')");
            }
        }

        /// <summary>无数组列的 List 表行序 = 插入（Excel）行序，不受覆盖索引影响。</summary>
        [Test]
        public void List表_无数组列_行序等于插入序()
        {
            CreateListTableWithCoveringIndex();
            using (var db = new SQLiteHelper(_dbPath))
            {
                List<ListScalarRow> rows = db.QueryConfigTable<ListScalarRow>("relation");
                CollectionAssert.AreEqual(new[] { 1, 2, 3 }, rows.Select(r => r.ParentId).ToArray());
            }
        }

        /// <summary>有数组列的 List 表与无数组列的读回同一行序。</summary>
        [Test]
        public void List表_有数组列_行序与无数组列一致()
        {
            CreateListTableWithCoveringIndex();
            using (var db = new SQLiteHelper(_dbPath))
            {
                List<ListArrayRow> rows = db.QueryConfigTable<ListArrayRow>("relation");
                CollectionAssert.AreEqual(new[] { 1, 2, 3 }, rows.Select(r => r.ParentId).ToArray());
                CollectionAssert.AreEqual(new[] { 30, 10, 20 }, rows.Select(r => r.ChildId).ToArray());
            }
        }

        /// <summary>ConfigListBase 端到端：Items 与 GetAll 都保持插入序。</summary>
        [Test]
        public void ConfigListBase_行序等于插入序()
        {
            CreateListTableWithCoveringIndex();
            var table = new ListScalarTable();
            table.Load(_dbPath, "relation");
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, table.Items.Select(r => r.ParentId).ToArray());
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, table.GetAll().Select(r => r.ParentId).ToArray());
        }

        /// <summary>有同名 rowid 列时改用其它行号别名，仍按插入序读取。</summary>
        public sealed class ShadowedRowIdRow
        {
            [Column("rowid")]
            public int RowIdColumn { get; set; }
            public int Value { get; set; }
        }

        /// <summary>rowid 被同名列遮蔽时按 _rowid_ 排序，而不是按该列排序。</summary>
        [Test]
        public void List表_rowid被同名列遮蔽_仍按行号排序()
        {
            using (var db = new SQLiteHelper(_dbPath))
            {
                db.Execute("CREATE TABLE shadow ([rowid] INTEGER, Value INTEGER)");
                db.Execute("INSERT INTO shadow ([rowid], Value) VALUES (9, 1)");
                db.Execute("INSERT INTO shadow ([rowid], Value) VALUES (1, 2)");
                List<ShadowedRowIdRow> rows = db.QueryConfigTable<ShadowedRowIdRow>("shadow");
                CollectionAssert.AreEqual(new[] { 1, 2 }, rows.Select(r => r.Value).ToArray());
            }
        }

        /// <summary>字符串主键表、无数组列。</summary>
        public sealed class KeyedScalarRow
        {
            [PrimaryKey]
            public string Key { get; set; }
            public int Value { get; set; }
        }

        /// <summary>字符串主键表、有数组列。</summary>
        public sealed class KeyedArrayRow
        {
            [PrimaryKey]
            public string Key { get; set; }
            public int Value { get; set; }
            public int[] Tags { get; set; }
        }

        /// <summary>主键表两条路径都按主键序读出（TEXT 主键的存储序是插入序，不带 ORDER BY 时两者不同）。</summary>
        [Test]
        public void 主键表_两条路径都按主键排序()
        {
            using (var db = new SQLiteHelper(_dbPath))
            {
                db.Execute("CREATE TABLE keyed ([Key] TEXT PRIMARY KEY, Value INTEGER, Tags TEXT)");
                db.Execute("INSERT INTO keyed ([Key], Value, Tags) VALUES ('c', 3, '')");
                db.Execute("INSERT INTO keyed ([Key], Value, Tags) VALUES ('a', 1, '')");
                db.Execute("INSERT INTO keyed ([Key], Value, Tags) VALUES ('b', 2, '')");

                CollectionAssert.AreEqual(new[] { "a", "b", "c" },
                    db.QueryConfigTable<KeyedScalarRow>("keyed").Select(r => r.Key).ToArray());
                CollectionAssert.AreEqual(new[] { "a", "b", "c" },
                    db.QueryConfigTable<KeyedArrayRow>("keyed").Select(r => r.Key).ToArray());
            }
        }

        // ─────────────────────────── 空单元格 ───────────────────────────

        /// <summary>空单元格矩阵的列定义：列名、配表类型名、非空行的原始 Excel 值（数值按 ExcelDataReader 习惯给 double）。</summary>
        private static readonly (string Name, string Type, object Value)[] CellColumns =
        {
            ("Marker", "int", 2.0),
            ("I", "int", 42.0),
            ("L", "long", 9000000000.0),
            ("B", "bool", true),
            ("S", "string", "text"),
            ("F", "float", 1.5),
            ("D", "double", 2.25),
            ("NI", "int?", 7.0),
            ("NL", "long?", 8.0),
            ("NB", "bool?", "true"),
            ("ND", "double?", 3.5),
            ("Ints", "int[]", "1,2,3"),
            ("IntList", "List<int>", "4;5"),
            ("Strs", "string[]", "a,b"),
        };

        /// <summary>纯标量列行类型（直接映射路径）。</summary>
        public class CellScalarRow
        {
            public int Marker { get; set; }
            public int I { get; set; }
            public long L { get; set; }
            public bool B { get; set; }
            public string S { get; set; }
            public float F { get; set; }
            public double D { get; set; }
            public int? NI { get; set; }
            public long? NL { get; set; }
            public bool? NB { get; set; }
            public double? ND { get; set; }
        }

        /// <summary>含集合列的行类型（强类型解析路径），标量部分与 <see cref="CellScalarRow"/> 相同。</summary>
        public sealed class CellArrayRow : CellScalarRow
        {
            public int[] Ints { get; set; }
            public List<int> IntList { get; set; }
            public string[] Strs { get; set; }
        }

        /// <summary>
        /// 按导出器的同一编码规则（<see cref="ConfigSqliteCellEncoding"/>）建表并写入两行：
        /// Marker=1 的行除 Marker 外全空（string 列给纯空白），Marker=2 的行全部有值。
        /// </summary>
        private void CreateCellMatrixTable()
        {
            using (var db = new SQLiteHelper(_dbPath))
            {
                string columns = string.Join(", ",
                    CellColumns.Select(c => $"[{c.Name}] {ConfigSqliteCellEncoding.GetSqlColumnType(c.Type)}"));
                db.Execute($"CREATE TABLE cells ({columns})");

                string names = string.Join(", ", CellColumns.Select(c => $"[{c.Name}]"));
                string marks = string.Join(", ", CellColumns.Select(_ => "?"));
                string insert = $"INSERT INTO cells ({names}) VALUES ({marks})";

                object[] emptyRow = CellColumns
                    .Select(c => c.Name == "Marker"
                        ? ConfigSqliteCellEncoding.EncodeCell(1.0, c.Type)
                        : ConfigSqliteCellEncoding.EncodeCell(c.Name == "S" ? (object)"   " : DBNull.Value, c.Type))
                    .ToArray();
                object[] fullRow = CellColumns.Select(c => ConfigSqliteCellEncoding.EncodeCell(c.Value, c.Type)).ToArray();
                db.Execute(insert, emptyRow);
                db.Execute(insert, fullRow);
            }
        }

        /// <summary>断言空行的标量部分符合 ADR-015 空值语义表。</summary>
        private static void AssertEmptyScalars(CellScalarRow row)
        {
            Assert.AreEqual(1, row.Marker);
            Assert.AreEqual(0, row.I);
            Assert.AreEqual(0L, row.L);
            Assert.AreEqual(false, row.B);
            Assert.AreEqual(string.Empty, row.S, "string 空单元格读回空串而非 null");
            Assert.AreEqual(0f, row.F);
            Assert.AreEqual(0d, row.D);
            Assert.IsNull(row.NI);
            Assert.IsNull(row.NL);
            Assert.IsNull(row.NB);
            Assert.IsNull(row.ND);
        }

        /// <summary>断言满行的标量部分读回原值。</summary>
        private static void AssertFullScalars(CellScalarRow row)
        {
            Assert.AreEqual(2, row.Marker);
            Assert.AreEqual(42, row.I);
            Assert.AreEqual(9000000000L, row.L);
            Assert.AreEqual(true, row.B);
            Assert.AreEqual("text", row.S);
            Assert.AreEqual(1.5f, row.F);
            Assert.AreEqual(2.25d, row.D);
            Assert.AreEqual(7, row.NI);
            Assert.AreEqual(8L, row.NL);
            Assert.AreEqual(true, row.NB);
            Assert.AreEqual(3.5d, row.ND);
        }

        /// <summary>导出编码：只有 string 列的空单元格写空文本，其余列写 NULL。</summary>
        [Test]
        public void 导出编码_只有string空单元格存空文本_其余存NULL()
        {
            Assert.AreEqual(string.Empty, ConfigSqliteCellEncoding.EncodeCell(null, "string"));
            Assert.AreEqual(string.Empty, ConfigSqliteCellEncoding.EncodeCell("  ", "string"));
            foreach (string type in new[] { "int", "long", "bool", "float", "int?", "int[]", "List<int>", "string[]", "SomeEnum" })
            {
                Assert.IsNull(ConfigSqliteCellEncoding.EncodeCell(DBNull.Value, type), type);
            }

            Assert.AreEqual(string.Empty, ConfigSqliteCellEncoding.EncodeGeneralValue(null, "string"));
            Assert.IsNull(ConfigSqliteCellEncoding.EncodeGeneralValue("", "int"));
        }

        /// <summary>直接映射路径：空单元格按语义表读回，满行读回原值。</summary>
        [Test]
        public void 空单元格_无数组列_按统一语义读回()
        {
            CreateCellMatrixTable();
            using (var db = new SQLiteHelper(_dbPath))
            {
                List<CellScalarRow> rows = db.QueryConfigTable<CellScalarRow>("cells");
                Assert.AreEqual(2, rows.Count);
                AssertEmptyScalars(rows[0]);
                AssertFullScalars(rows[1]);
            }
        }

        /// <summary>强类型解析路径：标量部分与直接映射路径完全一致，集合列空单元格读回空集合。</summary>
        [Test]
        public void 空单元格_有数组列_与无数组列语义一致()
        {
            CreateCellMatrixTable();
            using (var db = new SQLiteHelper(_dbPath))
            {
                List<CellArrayRow> rows = db.QueryConfigTable<CellArrayRow>("cells");
                Assert.AreEqual(2, rows.Count);
                AssertEmptyScalars(rows[0]);
                Assert.IsNotNull(rows[0].Ints);
                CollectionAssert.IsEmpty(rows[0].Ints);
                Assert.IsNotNull(rows[0].IntList);
                CollectionAssert.IsEmpty(rows[0].IntList);
                Assert.IsNotNull(rows[0].Strs);
                CollectionAssert.IsEmpty(rows[0].Strs);

                AssertFullScalars(rows[1]);
                CollectionAssert.AreEqual(new[] { 1, 2, 3 }, rows[1].Ints);
                CollectionAssert.AreEqual(new List<int> { 4, 5 }, rows[1].IntList);
                CollectionAssert.AreEqual(new[] { "a", "b" }, rows[1].Strs);
            }
        }

        /// <summary>
        /// 下游兼容锁：只用 int / bool / string / int[] 四类列的表（如帧同步战斗配表）。
        /// </summary>
        public sealed class CompatScalarRow
        {
            public int I { get; set; }
            public bool B { get; set; }
            public string S { get; set; }
        }

        /// <summary>下游兼容锁的有数组列版本。</summary>
        public sealed class CompatArrayRow
        {
            public int I { get; set; }
            public bool B { get; set; }
            public string S { get; set; }
            public int[] A { get; set; }
        }

        /// <summary>四类列的空单元格在两条路径上分别读回 0 / false / "" / 空数组，数组按英文逗号分隔。</summary>
        [Test]
        public void 下游兼容_四类列空单元格与逗号数组语义不变()
        {
            using (var db = new SQLiteHelper(_dbPath))
            {
                db.Execute("CREATE TABLE compat ([I] INTEGER, [B] INTEGER, [S] TEXT, [A] TEXT)");
                const string insert = "INSERT INTO compat ([I], [B], [S], [A]) VALUES (?, ?, ?, ?)";
                db.Execute(insert,
                    ConfigSqliteCellEncoding.EncodeCell(null, "int"),
                    ConfigSqliteCellEncoding.EncodeCell(null, "bool"),
                    ConfigSqliteCellEncoding.EncodeCell(null, "string"),
                    ConfigSqliteCellEncoding.EncodeCell(null, "int[]"));
                db.Execute(insert,
                    ConfigSqliteCellEncoding.EncodeCell(5.0, "int"),
                    ConfigSqliteCellEncoding.EncodeCell("1", "bool"),
                    ConfigSqliteCellEncoding.EncodeCell("x", "string"),
                    ConfigSqliteCellEncoding.EncodeCell("10,20", "int[]"));

                CompatScalarRow emptyScalar = db.QueryConfigTable<CompatScalarRow>("compat")[0];
                Assert.AreEqual(0, emptyScalar.I);
                Assert.AreEqual(false, emptyScalar.B);
                Assert.AreEqual(string.Empty, emptyScalar.S);

                List<CompatArrayRow> arrayRows = db.QueryConfigTable<CompatArrayRow>("compat");
                Assert.AreEqual(0, arrayRows[0].I);
                Assert.AreEqual(false, arrayRows[0].B);
                Assert.AreEqual(string.Empty, arrayRows[0].S);
                Assert.IsNotNull(arrayRows[0].A);
                CollectionAssert.IsEmpty(arrayRows[0].A);
                Assert.AreEqual(5, arrayRows[1].I);
                Assert.AreEqual(true, arrayRows[1].B);
                Assert.AreEqual("x", arrayRows[1].S);
                CollectionAssert.AreEqual(new[] { 10, 20 }, arrayRows[1].A);
            }
        }

        /// <summary>general 表与普通表共用空值语义：两种解析器对 NULL / 空文本读回同一结果。</summary>
        [Test]
        public void general表_空值语义与普通表一致()
        {
            foreach (Type type in new[] { typeof(int), typeof(bool), typeof(string), typeof(int?), typeof(int[]), typeof(List<int>) })
            {
                foreach (string text in new[] { null, "", "  " })
                {
                    object general = GeneralConfigValueParser.Parse(text, type);
                    object cell = ConfigCellValueParser.Parse(text, type);
                    if (general is System.Collections.ICollection generalCollection)
                    {
                        Assert.AreEqual(0, generalCollection.Count, type.Name);
                        Assert.AreEqual(0, ((System.Collections.ICollection)cell).Count, type.Name);
                    }
                    else
                    {
                        Assert.AreEqual(cell, general, $"{type.Name} '{text}'");
                    }
                }
            }
        }
    }
}
