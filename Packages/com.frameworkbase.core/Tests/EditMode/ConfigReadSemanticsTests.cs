using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    }
}
