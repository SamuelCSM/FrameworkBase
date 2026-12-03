using System;
using Framework.Data;
using Framework.Foundation;
using Framework.Tests.ProjectionSample.Data;

namespace Framework.Tests.ProjectionSample.Table
{
    public class SampleUnitRefTable : ConfigBase<int, SampleUnitRef>
    {
        public SampleUnitRefTable()
        {
            // ConfigManager 会按需加载该配置表。
        }

        protected override int GetKey(SampleUnitRef item)
        {
            return item.Id;
        }
    }
}
