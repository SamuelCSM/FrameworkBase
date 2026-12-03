using System;
using System.Collections.Generic;
using System.Globalization;

namespace Editor.ExcelTool
{
    /// <summary>
    /// 配表单元格写入 SQLite 的编码规则（L1 编辑器能力，导表管线专用）：列类型映射与单元格取值转换。
    /// <para>
    /// <see cref="ExcelExporter"/> 与测试共用这一份规则，保证"测试里造的库"与"导表产出的库"字节语义一致。
    /// 空单元格语义见 ADR-015：只有 <c>string</c> 列存空文本 <c>''</c>，其余列一律存 <c>NULL</c>，
    /// 运行期两条读取路径与 general 表据此读回同一结果。
    /// </para>
    /// </summary>
    public static class ConfigSqliteCellEncoding
    {
        /// <summary>
        /// 把配表类型名映射为 SQLite 列亲和类型。建表时调用；整数与 bool（含其可空形式）为 INTEGER，
        /// 浮点为 REAL，其余为 TEXT。
        /// </summary>
        /// <param name="typeName">Excel 类型行中的类型名（如 int、int[]、MyEnum）。</param>
        /// <returns>SQLite 列类型关键字。</returns>
        public static string GetSqlColumnType(string typeName)
        {
            switch (NormalizeScalarType(typeName))
            {
                case "int":
                case "long":
                case "short":
                case "byte":
                case "bool":
                    return "INTEGER";

                case "float":
                case "double":
                case "decimal":
                    return "REAL";

                default:
                    return "TEXT";
            }
        }

        /// <summary>判断类型名是否为 string 列；空单元格只有 string 列保留为空文本。</summary>
        /// <param name="typeName">Excel 类型行中的类型名。</param>
        /// <returns>是 string 列时返回 true。</returns>
        public static bool IsStringType(string typeName)
        {
            return string.Equals((typeName ?? "string").Trim(), "string", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>判断单元格是否为空：null、DBNull 或纯空白文本。</summary>
        /// <param name="value">ExcelDataReader 读出的原始单元格值。</param>
        /// <returns>空单元格返回 true。</returns>
        public static bool IsEmptyCell(object value)
        {
            return value == null || value == DBNull.Value || string.IsNullOrWhiteSpace(value.ToString());
        }

        /// <summary>
        /// 把普通表的单元格值转换为 SQLite 绑定参数。插入每一格时调用。
        /// 空单元格：string 列返回 <c>""</c>，其余列返回 null（绑定为 SQL NULL）；
        /// 数值列按不变文化转换，bool 写 1/0，其余按文本写入（数组写逗号分隔文本）。
        /// </summary>
        /// <param name="value">原始单元格值。</param>
        /// <param name="typeName">该列的类型名。</param>
        /// <returns>可直接交给 SQLite-net 绑定的参数值。</returns>
        /// <exception cref="FormatException">数值列的文本无法转换时由 <see cref="Convert"/> 抛出。</exception>
        public static object EncodeCell(object value, string typeName)
        {
            if (IsEmptyCell(value))
            {
                return IsStringType(typeName) ? string.Empty : null;
            }

            switch (NormalizeScalarType(typeName))
            {
                case "int":
                case "short":
                case "byte":
                    return Convert.ToInt32(value, CultureInfo.InvariantCulture);

                case "long":
                    return Convert.ToInt64(value, CultureInfo.InvariantCulture);

                case "bool":
                    return ParseBool(value) ? 1 : 0;

                case "float":
                case "double":
                case "decimal":
                    return Convert.ToDouble(value, CultureInfo.InvariantCulture);

                default:
                    return ToText(value);
            }
        }

        /// <summary>
        /// 把 general 表的 Value 单元格转换为 SQLite 绑定参数。general 的 Value 列恒为 TEXT，
        /// 空值同样按 ValueType 区分：string 写 <c>""</c>，其余写 NULL。
        /// </summary>
        /// <param name="value">原始单元格值。</param>
        /// <param name="valueType">该配置项的 ValueType。</param>
        /// <returns>文本或 null。</returns>
        public static string EncodeGeneralValue(object value, string valueType)
        {
            if (IsEmptyCell(value))
            {
                return IsStringType(valueType) ? string.Empty : null;
            }

            return ToText(value);
        }

        /// <summary>
        /// 归一化类型名用于标量分派：去空白、转小写，可空标量（如 <c>bool?</c>）按底层类型处理。
        /// 可空列若按文本写入，<c>bool?</c> 的 'true' 会被直接映射路径按整数读成 false，故必须与底层类型同编码。
        /// </summary>
        private static string NormalizeScalarType(string typeName)
        {
            string normalized = (typeName ?? "string").Trim().ToLowerInvariant();
            return normalized.EndsWith("?", StringComparison.Ordinal)
                ? normalized.Substring(0, normalized.Length - 1).TrimEnd()
                : normalized;
        }

        /// <summary>按 Excel 常见写法解析 bool：true/1/yes/y/是 为真，其余为假。</summary>
        private static bool ParseBool(object value)
        {
            if (value is bool boolValue)
            {
                return boolValue;
            }

            string text = value.ToString().Trim().ToLowerInvariant();
            return text == "true" || text == "1" || text == "yes" || text == "y" || text == "是";
        }

        /// <summary>转换为写库文本；数组按英文逗号连接。</summary>
        private static string ToText(object value)
        {
            if (value is Array array)
            {
                var items = new List<string>();
                foreach (object item in array)
                {
                    items.Add(item?.ToString() ?? string.Empty);
                }

                return string.Join(",", items);
            }

            return value.ToString();
        }
    }
}
