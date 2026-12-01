using System;
using System.Collections.Generic;
using UnityEngine;

namespace Editor.ExcelTool
{
    /// <summary>
    /// 配表契约投影规则资产（L1 编辑器能力，ADR-016）：按表登记"再多生成一份纯 C# 契约产物"。
    /// <para>
    /// 与 <see cref="ConfigExportRuleAsset"/> 并列而非合并：后者决定表进不进哪条管线、什么形态，本资产只决定
    /// 是否为已进入客户端管线的表追加契约行类、映射器与指纹。项目不建本资产即完全关闭，未登记的表行为不变。
    /// 资产固定放在 <see cref="ConfigContractProjection.AssetPath"/>。
    /// </para>
    /// </summary>
    [CreateAssetMenu(fileName = "ConfigContractProjection", menuName = "Framework/Config Contract Projection")]
    public sealed class ConfigContractProjectionAsset : ScriptableObject
    {
        /// <summary>单张表的投影声明。</summary>
        [Serializable]
        public sealed class TableRule
        {
            /// <summary>Excel 工作表名，例如 battle_unit_ref。</summary>
            public string TableName;

            /// <summary>契约行类输出目录（相对工程根），可在 Assets 之外，例如与服务端共享的源码目录。</summary>
            public string OutputDirectory;

            /// <summary>契约行类命名空间。</summary>
            public string Namespace;

            /// <summary>契约行类名；留空时为 "{生成数据类名}Contract"。</summary>
            public string ClassName;

            /// <summary>不进入契约的列（只给人看的列，如 Note、Name），按 Excel 字段名填写。</summary>
            public List<string> ExcludedColumns = new List<string>();

            /// <summary>是否生成按列顺序喂入 StateHasher 的指纹函数；启用后表中不得有 float/double 列。</summary>
            public bool GenerateFingerprint;

            /// <summary>可选组名，对应 <see cref="Groups"/> 中的一项；同组表聚合成一个对象。</summary>
            public string Group;
        }

        /// <summary>一组表的聚合对象声明。</summary>
        [Serializable]
        public sealed class GroupRule
        {
            /// <summary>组名，被 <see cref="TableRule.Group"/> 引用。</summary>
            public string GroupName;

            /// <summary>聚合类名；命名空间取组内表的契约命名空间（组内必须一致）。</summary>
            public string ClassName;

            /// <summary>聚合类输出目录（相对工程根）。</summary>
            public string OutputDirectory;
        }

        /// <summary>映射器输出目录：映射器引用热更配置生成类，必须与它们处于同一程序集可见范围。</summary>
        public string ProjectionOutputDirectory = "Assets/Scripts/HotUpdate/ConfigData/Projection";

        /// <summary>映射器命名空间（热更配置侧）。</summary>
        public string ProjectionNamespace = "HotUpdate.Config.Projection";

        /// <summary>登记了投影的表，生成顺序即声明顺序。</summary>
        public List<TableRule> Tables = new List<TableRule>();

        /// <summary>聚合组声明。</summary>
        public List<GroupRule> Groups = new List<GroupRule>();
    }
}
