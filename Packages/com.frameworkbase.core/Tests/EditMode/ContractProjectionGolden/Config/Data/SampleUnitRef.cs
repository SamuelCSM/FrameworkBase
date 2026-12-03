using System;
using System.Collections.Generic;
using SQLite;
using Framework;
using Framework.Data;
using Framework.Foundation;

namespace Framework.Tests.ProjectionSample.Data
{
    [Table("sample_unit_ref")]
    [Serializable]
    public class SampleUnitRef
    {
        [PrimaryKey]
        [Column("Id")]
        public int Id { get; set; }

        [Column("Name")]
        public string Name { get; set; }

        [Column("Hp")]
        public int Hp { get; set; }

        [Column("Speed")]
        public long Speed { get; set; }

        [Column("Flying")]
        public bool Flying { get; set; }

        [Column("Tags")]
        public int[] Tags { get; set; }

        [Column("Note")]
        public string Note { get; set; }

    }

}
