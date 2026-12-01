using System;
using Framework.Data;
using Framework.Foundation;
using Framework.Tests.ProjectionSample.Data;

namespace Framework.Tests.ProjectionSample.Table
{
    public class SampleTagRefTable : ConfigBase<string, SampleTagRef>
    {
        public SampleTagRefTable()
        {
            // ConfigManager 会按需加载该配置表。
        }

        protected override string GetKey(SampleTagRef item)
        {
            return item.Key;
        }
    }
}
