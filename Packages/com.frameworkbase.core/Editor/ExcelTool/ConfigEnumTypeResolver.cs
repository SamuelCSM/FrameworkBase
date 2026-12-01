using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Editor.ExcelTool
{
    /// <summary>枚举列的容器形态，决定校验时如何拆分单元格文本与如何对待空单元格。</summary>
    public enum ConfigEnumColumnShape
    {
        /// <summary>单个枚举值（<c>MyEnum</c>）。</summary>
        Scalar,

        /// <summary>可空枚举（<c>MyEnum?</c>）：空单元格读回 null。</summary>
        Nullable,

        /// <summary>枚举数组或列表（<c>MyEnum[]</c> / <c>List&lt;MyEnum&gt;</c>）。</summary>
        Collection,
    }

    /// <summary>
    /// 把 Excel 类型行里的类型名解析为枚举类型（L1 编辑器能力，导出期枚举校验用，ADR-015）。
    /// <para>
    /// 解析规则模拟生成数据类的 C# 名字查找：先找 <c>{生成命名空间}.Data</c> 及其各级父命名空间与全局命名空间
    /// （内层优先），再找生成文件的 using 集合 <see cref="CodeGenerator.DataClassUsings"/>（同层多个命中即歧义）。
    /// 含点号的类型名按全名匹配。解析不到枚举（值对象、尚未编译的新类型）时视为非枚举列，不做枚举校验——
    /// 运行期 <c>ConfigEnumParser</c> 仍会对非法值抛出明确异常。
    /// </para>
    /// </summary>
    public sealed class ConfigEnumTypeResolver
    {
        /// <summary>当前域内全部枚举按简单名建的索引；域重载后静态字段自然失效重建。</summary>
        private static Dictionary<string, List<Type>> s_enumsByName;

        /// <summary>按名字查找的命名空间分层，内层在前；最后一层是 using 集合。</summary>
        private readonly List<string[]> _namespaceTiers;

        /// <summary>
        /// 创建解析器。
        /// </summary>
        /// <param name="generatedNamespace">生成代码根命名空间（数据类位于其 <c>.Data</c> 子命名空间），
        /// 与 <see cref="CodeGenerator.GeneratorConfig.Namespace"/> 一致。</param>
        public ConfigEnumTypeResolver(string generatedNamespace = null)
        {
            string root = string.IsNullOrWhiteSpace(generatedNamespace)
                ? new CodeGenerator.GeneratorConfig().Namespace
                : generatedNamespace.Trim();

            _namespaceTiers = new List<string[]>();
            string current = root + ".Data";
            while (!string.IsNullOrEmpty(current))
            {
                _namespaceTiers.Add(new[] { current });
                int dot = current.LastIndexOf('.');
                current = dot < 0 ? null : current.Substring(0, dot);
            }

            _namespaceTiers.Add(new[] { string.Empty });
            _namespaceTiers.Add(CodeGenerator.DataClassUsings.ToArray());
        }

        /// <summary>
        /// 尝试把一列的类型名解析为枚举列。导出期逐列调用一次。
        /// </summary>
        /// <param name="typeName">类型行文本，如 <c>UILayer</c>、<c>UILayer?</c>、<c>UILayer[]</c>、<c>List&lt;UILayer&gt;</c>。</param>
        /// <param name="enumType">解析出的枚举类型。</param>
        /// <param name="shape">容器形态。</param>
        /// <param name="error">类型名有歧义时的错误信息；正常解析或不是枚举时为 null。</param>
        /// <returns>是枚举列时返回 true；不是枚举或有歧义时返回 false（歧义时 <paramref name="error"/> 非空）。</returns>
        public bool TryResolveColumn(string typeName, out Type enumType, out ConfigEnumColumnShape shape, out string error)
        {
            enumType = null;
            shape = ConfigEnumColumnShape.Scalar;
            error = null;

            string text = (typeName ?? string.Empty).Replace(" ", string.Empty);
            if (text.Length == 0)
            {
                return false;
            }

            if (text.EndsWith("?", StringComparison.Ordinal))
            {
                shape = ConfigEnumColumnShape.Nullable;
                text = text.Substring(0, text.Length - 1);
            }
            else if (text.EndsWith("[]", StringComparison.Ordinal))
            {
                shape = ConfigEnumColumnShape.Collection;
                text = text.Substring(0, text.Length - 2);
            }
            else if (text.StartsWith("List<", StringComparison.Ordinal) && text.EndsWith(">", StringComparison.Ordinal))
            {
                shape = ConfigEnumColumnShape.Collection;
                text = text.Substring(5, text.Length - 6);
            }

            enumType = Resolve(text, out error);
            return enumType != null;
        }

        /// <summary>按全名或分层命名空间查找枚举；同层多个命中返回 null 并给出歧义说明。</summary>
        private Type Resolve(string name, out string error)
        {
            error = null;
            Dictionary<string, List<Type>> index = GetIndex();

            if (name.IndexOf('.') >= 0)
            {
                string simple = name.Substring(name.LastIndexOf('.') + 1);
                if (!index.TryGetValue(simple, out List<Type> byFullName))
                {
                    return null;
                }

                return byFullName.FirstOrDefault(t => DisplayFullName(t) == name);
            }

            if (!index.TryGetValue(name, out List<Type> candidates))
            {
                return null;
            }

            foreach (string[] tier in _namespaceTiers)
            {
                List<Type> hits = candidates
                    .Where(t => t.DeclaringType == null && tier.Contains(t.Namespace ?? string.Empty))
                    .ToList();
                if (hits.Count == 1)
                {
                    return hits[0];
                }

                if (hits.Count > 1)
                {
                    error = $"类型名 {name} 有歧义：{string.Join("、", hits.Select(DisplayFullName))}，请在类型行写全名。";
                    return null;
                }
            }

            return null;
        }

        /// <summary>C# 源码形式的全名（嵌套类型用点号而非反射的加号）。</summary>
        private static string DisplayFullName(Type type)
        {
            return (type.FullName ?? type.Name).Replace('+', '.');
        }

        /// <summary>首次使用时扫描当前域全部程序集的枚举类型建索引。</summary>
        private static Dictionary<string, List<Type>> GetIndex()
        {
            if (s_enumsByName != null)
            {
                return s_enumsByName;
            }

            var index = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic)
                {
                    continue;
                }

                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    // 部分类型加载失败不影响其余类型参与解析。
                    types = ex.Types.Where(t => t != null).ToArray();
                }

                foreach (Type type in types)
                {
                    if (!type.IsEnum)
                    {
                        continue;
                    }

                    if (!index.TryGetValue(type.Name, out List<Type> list))
                    {
                        list = new List<Type>();
                        index[type.Name] = list;
                    }

                    list.Add(type);
                }
            }

            s_enumsByName = index;
            return index;
        }
    }
}
