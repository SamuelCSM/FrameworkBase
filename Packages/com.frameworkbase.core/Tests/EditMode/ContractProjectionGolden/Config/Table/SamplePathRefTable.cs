using System;
using Framework.Data;
using Framework.Foundation;
using Framework.Tests.ProjectionSample.Data;

namespace Framework.Tests.ProjectionSample.Table
{
    public class SamplePathRefTable : ConfigListBase<SamplePathRef>
    {
        public SamplePathRefTable()
        {
            // ConfigManager 会按需加载该配置表。
        }

    }
}
