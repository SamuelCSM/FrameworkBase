using System;
using System.Collections.Generic;
using SQLite;
using Framework;
using Framework.Data;
using Framework.Foundation;

namespace Framework.Tests.ProjectionSample.Data
{
    [Table("sample_path_ref")]
    [Serializable]
    public class SamplePathRef
    {
        [Column("Lane")]
        public int Lane { get; set; }

        [Column("Step")]
        public int Step { get; set; }

        [Column("Points")]
        public int[] Points { get; set; }

    }

}
