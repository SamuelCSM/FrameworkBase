using System;
using System.Collections.Generic;
using SQLite;
using Framework;
using Framework.Data;
using Framework.Foundation;

namespace Framework.Tests.ProjectionSample.Data
{
    [Table("sample_rule_general")]
    [GeneralConfig]
    [Serializable]
    public class SampleRuleGeneral
    {
        [Column("StartGold")]
        public int StartGold { get; set; }

        [Column("Title")]
        public string Title { get; set; }

        [Column("Enabled")]
        public bool Enabled { get; set; }

    }

}
