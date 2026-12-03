using System;
using System.Collections.Generic;
using SQLite;
using Framework;
using Framework.Data;
using Framework.Foundation;

namespace Framework.Tests.ProjectionSample.Data
{
    [Table("sample_tag_ref")]
    [Serializable]
    public class SampleTagRef
    {
        [PrimaryKey]
        [Column("Key")]
        public string Key { get; set; }

        [Column("Weight")]
        public int Weight { get; set; }

        [Column("Scale")]
        public float Scale { get; set; }

    }

}
