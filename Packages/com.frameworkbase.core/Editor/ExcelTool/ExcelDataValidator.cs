using System;
using System.Collections.Generic;
using System.Linq;
using Framework;
using Framework.Data;
using UnityEngine;

namespace Editor.ExcelTool
{
    /// <summary>
    /// Excel 数据校验器
    /// 用于校验 Excel 数据的正确性
    /// </summary>
    public class ExcelDataValidator
    {
        /// <summary>
        /// 校验结果
        /// </summary>
        public class ValidationResult
        {
            /// <summary>
            /// 是否通过校验
            /// </summary>
            public bool IsValid { get; set; } = true;

            /// <summary>
            /// 错误列表
            /// </summary>
            public List<string> Errors { get; set; } = new List<string>();

            /// <summary>
            /// 警告列表
            /// </summary>
            public List<string> Warnings { get; set; } = new List<string>();
        }

        /// <summary>导出期把类型名解析为枚举类型的解析器。</summary>
        private readonly ConfigEnumTypeResolver _enumResolver;

        /// <summary>
        /// 使用默认生成命名空间（与 <see cref="CodeGenerator.GeneratorConfig.Namespace"/> 一致）的枚举解析规则创建校验器。
        /// </summary>
        public ExcelDataValidator()
            : this(new ConfigEnumTypeResolver())
        {
        }

        /// <summary>
        /// 使用指定枚举解析器创建校验器；生成命名空间非默认的项目或测试传入自定义解析器。
        /// </summary>
        /// <param name="enumResolver">枚举类型解析器。</param>
        public ExcelDataValidator(ConfigEnumTypeResolver enumResolver)
        {
            _enumResolver = enumResolver ?? throw new ArgumentNullException(nameof(enumResolver));
        }

        /// <summary>
        /// 校验 Excel 表数据
        /// </summary>
        public ValidationResult ValidateSheet(ExcelReader.ExcelSheetData sheetData)
        {
            var result = new ValidationResult();

            if (sheetData == null)
            {
                result.IsValid = false;
                result.Errors.Add("表数据为空");
                return result;
            }

            // 1. 校验表结构
            ValidateStructure(sheetData, result);

            // 2. 只有 Keyed Table 依赖首列唯一主键；General 与 List 均不做主键假设。
            if (sheetData.SheetKind == ExcelReader.ExcelSheetKind.Table)
            {
                ValidatePrimaryKey(sheetData, result);
            }

            // 3. 校验数据类型
            ValidateDataTypes(sheetData, result);

            // 4. 校验空值
            ValidateNullValues(sheetData, result);

            // 5. 枚举值按运行期同一口径逐格校验，非法即报错（ADR-015：绝不静默变成 0）
            ValidateEnumValues(sheetData, result);

            return result;
        }

        /// <summary>
        /// 校验表结构
        /// </summary>
        private void ValidateStructure(ExcelReader.ExcelSheetData sheetData, ValidationResult result)
        {
            // 检查是否有字段
            if (sheetData.FieldNames.Count == 0)
            {
                result.IsValid = false;
                result.Errors.Add("表中没有定义任何字段");
                return;
            }

            // 检查类型定义是否完整
            if (sheetData.TypeDefinitions.Count != sheetData.FieldNames.Count)
            {
                result.Warnings.Add($"类型定义数量({sheetData.TypeDefinitions.Count})与字段数量({sheetData.FieldNames.Count})不匹配");
            }

            // 检查注释是否完整
            if (sheetData.Comments.Count != sheetData.FieldNames.Count)
            {
                result.Warnings.Add($"注释数量({sheetData.Comments.Count})与字段数量({sheetData.FieldNames.Count})不匹配");
            }

            // 检查字段名是否重复
            var duplicateFields = sheetData.FieldNames
                .GroupBy(f => f)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            if (duplicateFields.Count > 0)
            {
                result.IsValid = false;
                result.Errors.Add($"存在重复的字段名: {string.Join(", ", duplicateFields)}");
            }

            // 检查字段名是否为空
            for (int i = 0; i < sheetData.FieldNames.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(sheetData.FieldNames[i]))
                {
                    result.IsValid = false;
                    result.Errors.Add($"第 {i + 1} 列的字段名为空");
                }
            }
        }

        /// <summary>
        /// 校验主键
        /// </summary>
        private void ValidatePrimaryKey(ExcelReader.ExcelSheetData sheetData, ValidationResult result)
        {
            if (sheetData.FieldNames.Count == 0 || sheetData.DataRows.Count == 0)
            {
                return;
            }

            // 假设第一个字段是主键
            var primaryKeyField = sheetData.FieldNames[0];
            var primaryKeys = new HashSet<string>();

            for (int i = 0; i < sheetData.DataRows.Count; i++)
            {
                var row = sheetData.DataRows[i];
                var keyValue = row.ContainsKey(primaryKeyField) ? row[primaryKeyField]?.ToString() : null;

                // 纯空白也算空：导出器把它写成 NULL，而 NULL 进 INTEGER PRIMARY KEY 会被自动分配 rowid（ADR-015）
                if (string.IsNullOrWhiteSpace(keyValue))
                {
                    result.IsValid = false;
                    result.Errors.Add($"第 {i + 4} 行: 主键 '{primaryKeyField}' 为空");
                    continue;
                }

                // 检查主键是否重复
                if (primaryKeys.Contains(keyValue))
                {
                    result.IsValid = false;
                    result.Errors.Add($"第 {i + 4} 行: 主键重复 ({primaryKeyField}={keyValue})");
                }
                else
                {
                    primaryKeys.Add(keyValue);
                }
            }
        }

        /// <summary>
        /// 校验数据类型
        /// </summary>
        private void ValidateDataTypes(ExcelReader.ExcelSheetData sheetData, ValidationResult result)
        {
            if (sheetData.TypeDefinitions.Count == 0 || sheetData.DataRows.Count == 0)
            {
                return;
            }

            for (int rowIndex = 0; rowIndex < sheetData.DataRows.Count; rowIndex++)
            {
                var row = sheetData.DataRows[rowIndex];

                for (int colIndex = 0; colIndex < sheetData.FieldNames.Count; colIndex++)
                {
                    var fieldName = sheetData.FieldNames[colIndex];
                    var typeName = colIndex < sheetData.TypeDefinitions.Count 
                        ? sheetData.TypeDefinitions[colIndex] 
                        : "string";

                    if (!row.ContainsKey(fieldName))
                    {
                        continue;
                    }

                    var value = row[fieldName];
                    if (value == null || value == DBNull.Value)
                    {
                        continue;
                    }

                    // 校验类型
                    if (!ValidateValueType(value, typeName, out string error))
                    {
                        result.Warnings.Add($"第 {GetExcelRowNumber(sheetData, rowIndex, colIndex)} 行, 列 '{fieldName}': {error}");
                    }
                }
            }
        }

        /// <summary>
        /// 校验单个值的类型
        /// </summary>
        private bool ValidateValueType(object value, string typeName, out string error)
        {
            error = null;
            var strValue = value.ToString().Trim();

            if (string.IsNullOrEmpty(strValue))
            {
                return true; // 空值跳过
            }

            try
            {
                switch (typeName.ToLower())
                {
                    case "int":
                        if (!int.TryParse(strValue, out _))
                        {
                            // 尝试从 double 转换（Excel 数字默认是 double）
                            if (value is double d)
                            {
                                return true;
                            }
                            error = $"无法转换为 int 类型，值: '{strValue}'";
                            return false;
                        }
                        break;

                    case "long":
                        if (!long.TryParse(strValue, out _))
                        {
                            if (value is double d)
                            {
                                return true;
                            }
                            error = $"无法转换为 long 类型，值: '{strValue}'";
                            return false;
                        }
                        break;

                    case "float":
                        if (!float.TryParse(strValue, out _))
                        {
                            error = $"无法转换为 float 类型，值: '{strValue}'";
                            return false;
                        }
                        break;

                    case "double":
                        if (!double.TryParse(strValue, out _))
                        {
                            error = $"无法转换为 double 类型，值: '{strValue}'";
                            return false;
                        }
                        break;

                    case "bool":
                        var lowerValue = strValue.ToLower();
                        if (lowerValue != "true" && lowerValue != "false" && 
                            lowerValue != "1" && lowerValue != "0" &&
                            lowerValue != "yes" && lowerValue != "no" &&
                            lowerValue != "是" && lowerValue != "否")
                        {
                            error = $"无法转换为 bool 类型，值: '{strValue}'";
                            return false;
                        }
                        break;

                    case "int[]":
                    case "float[]":
                    case "string[]":
                    case "List<int>":
                    case "List<float>":
                    case "List<string>":
                        // 数组/列表类型，检查是否可以分割
                        if (!strValue.Contains(",") && !strValue.Contains(";"))
                        {
                            // 单个元素也是有效的数组/列表
                        }
                        break;

                    case "string":
                        // 字符串类型总是有效的
                        break;

                    default:
                        // 自定义类型，暂时跳过校验
                        break;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"类型校验异常: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 校验空值
        /// </summary>
        private void ValidateNullValues(ExcelReader.ExcelSheetData sheetData, ValidationResult result)
        {
            if (sheetData.DataRows.Count == 0)
            {
                return;
            }

            for (int rowIndex = 0; rowIndex < sheetData.DataRows.Count; rowIndex++)
            {
                var row = sheetData.DataRows[rowIndex];
                var emptyFields = new List<string>();

                foreach (var fieldName in sheetData.FieldNames)
                {
                    if (!row.ContainsKey(fieldName))
                    {
                        emptyFields.Add(fieldName);
                        continue;
                    }

                    var value = row[fieldName];
                    if (value == null || value == DBNull.Value || string.IsNullOrWhiteSpace(value.ToString()))
                    {
                        emptyFields.Add(fieldName);
                    }
                }

                // 如果整行都是空的，警告
                if (emptyFields.Count == sheetData.FieldNames.Count)
                {
                    result.Warnings.Add($"第 {GetExcelRowNumber(sheetData, rowIndex, 0)} 行: 整行数据为空");
                }
                // 如果有部分字段为空，记录警告（除了主键）
                else if (emptyFields.Count > 0)
                {
                    if (sheetData.SheetKind == ExcelReader.ExcelSheetKind.General)
                    {
                        foreach (var fieldName in emptyFields)
                        {
                            int fieldIndex = sheetData.FieldNames.IndexOf(fieldName);
                            result.Warnings.Add($"第 {GetExcelRowNumber(sheetData, rowIndex, fieldIndex)} 行: general 配置 '{fieldName}' 的值为空");
                        }

                        continue;
                    }

                    var nonPrimaryKeyEmpty = emptyFields.Where(f => f != sheetData.FieldNames[0]).ToList();
                    if (nonPrimaryKeyEmpty.Count > 0)
                    {
                        result.Warnings.Add($"第 {rowIndex + 4} 行: 以下字段为空: {string.Join(", ", nonPrimaryKeyEmpty)}");
                    }
                }
            }
        }

        /// <summary>
        /// 枚举列逐格校验：类型名解析为枚举后，用运行期同一解析口径 <see cref="ConfigEnumParser"/> 校验每个非空值
        /// （集合列按运行期同一规则拆分后逐元素校验）；非可空标量枚举留空而枚举没有值为 0 的成员时报错，
        /// 因为空单元格读回 default，会得到一个未定义的枚举值。general 表按每个键的 ValueType 校验。
        /// </summary>
        private void ValidateEnumValues(ExcelReader.ExcelSheetData sheetData, ValidationResult result)
        {
            if (sheetData.SheetKind == ExcelReader.ExcelSheetKind.General)
            {
                foreach (ExcelReader.GeneralConfigRow row in sheetData.GeneralRows)
                {
                    int fieldIndex = sheetData.FieldNames.IndexOf(row.Key);
                    string location = $"表 {sheetData.SheetName} 第 {GetExcelRowNumber(sheetData, 0, fieldIndex)} 行, 键 '{row.Key}'";
                    ValidateEnumCell(row.ValueType, row.Value, location, isGeneral: true, result);
                }

                return;
            }

            for (int colIndex = 0; colIndex < sheetData.FieldNames.Count && colIndex < sheetData.TypeDefinitions.Count; colIndex++)
            {
                string fieldName = sheetData.FieldNames[colIndex];
                string typeName = sheetData.TypeDefinitions[colIndex];
                if (!_enumResolver.TryResolveColumn(typeName, out _, out _, out string resolveError))
                {
                    if (resolveError != null)
                    {
                        result.IsValid = false;
                        result.Errors.Add($"表 {sheetData.SheetName} 列 '{fieldName}': {resolveError}");
                    }

                    continue;
                }

                for (int rowIndex = 0; rowIndex < sheetData.DataRows.Count; rowIndex++)
                {
                    Dictionary<string, object> row = sheetData.DataRows[rowIndex];
                    object value = row.TryGetValue(fieldName, out object cell) ? cell : null;
                    string location = $"表 {sheetData.SheetName} 第 {GetExcelRowNumber(sheetData, rowIndex, colIndex)} 行, 列 '{fieldName}'";
                    ValidateEnumCell(typeName, value, location, isGeneral: false, result);
                }
            }
        }

        /// <summary>校验单个枚举单元格；类型名不是枚举时直接返回。</summary>
        /// <param name="typeName">列类型或 general 的 ValueType。</param>
        /// <param name="value">原始单元格值。</param>
        /// <param name="location">错误信息里的表/行/列定位。</param>
        /// <param name="isGeneral">general 表的集合拆分规则与普通表不同，需按各自运行期解析器拆分。</param>
        /// <param name="result">校验结果。</param>
        private void ValidateEnumCell(string typeName, object value, string location, bool isGeneral, ValidationResult result)
        {
            if (!_enumResolver.TryResolveColumn(typeName, out Type enumType, out ConfigEnumColumnShape shape, out string resolveError))
            {
                if (resolveError != null)
                {
                    result.IsValid = false;
                    result.Errors.Add($"{location}: {resolveError}");
                }

                return;
            }

            if (ConfigSqliteCellEncoding.IsEmptyCell(value))
            {
                if (shape == ConfigEnumColumnShape.Scalar && !Enum.IsDefined(enumType, Enum.ToObject(enumType, 0)))
                {
                    result.IsValid = false;
                    result.Errors.Add(
                        $"{location}: 非可空枚举 {enumType.Name} 不能留空（空单元格读回 0，但该枚举没有值为 0 的成员）；" +
                        $"可选值：{ConfigEnumParser.DescribeAllowedValues(enumType)}");
                }

                return;
            }

            string text = value.ToString();
            string[] items = shape == ConfigEnumColumnShape.Collection
                ? (isGeneral ? GeneralConfigValueParser.SplitCollection(text) : ConfigCellValueParser.SplitCollection(text, enumType))
                : new[] { text };
            foreach (string item in items)
            {
                if (!ConfigEnumParser.TryParse(item, enumType, out _, out string enumError))
                {
                    result.IsValid = false;
                    result.Errors.Add($"{location}: {enumError}");
                }
            }
        }

        /// <summary>
        /// 返回源 Excel 行号；general 表折叠为单行后，需要按字段索引还原到原始键值行。
        /// </summary>
        private int GetExcelRowNumber(ExcelReader.ExcelSheetData sheetData, int rowIndex, int colIndex)
        {
            if (sheetData != null && sheetData.SheetKind == ExcelReader.ExcelSheetKind.General)
            {
                return colIndex + 4;
            }

            return rowIndex + 4;
        }

        /// <summary>
        /// 校验数据范围（如果有 Range 定义）
        /// </summary>
        public void ValidateRanges(ExcelReader.ExcelSheetData sheetData, Dictionary<string, (double min, double max)> ranges, ValidationResult result)
        {
            if (ranges == null || ranges.Count == 0)
            {
                return;
            }

            for (int rowIndex = 0; rowIndex < sheetData.DataRows.Count; rowIndex++)
            {
                var row = sheetData.DataRows[rowIndex];

                foreach (var range in ranges)
                {
                    var fieldName = range.Key;
                    var (min, max) = range.Value;

                    if (!row.ContainsKey(fieldName))
                    {
                        continue;
                    }

                    var value = row[fieldName];
                    if (value == null || value == DBNull.Value)
                    {
                        continue;
                    }

                    if (double.TryParse(value.ToString(), out double numValue))
                    {
                        if (numValue < min || numValue > max)
                        {
                            result.Warnings.Add($"第 {rowIndex + 4} 行, 列 '{fieldName}': 值 {numValue} 超出范围 [{min}, {max}]");
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 校验外键引用（如果有 ForeignKey 定义）
        /// </summary>
        public void ValidateForeignKeys(
            ExcelReader.ExcelSheetData sheetData, 
            Dictionary<string, HashSet<string>> foreignKeyReferences, 
            ValidationResult result)
        {
            if (foreignKeyReferences == null || foreignKeyReferences.Count == 0)
            {
                return;
            }

            for (int rowIndex = 0; rowIndex < sheetData.DataRows.Count; rowIndex++)
            {
                var row = sheetData.DataRows[rowIndex];

                foreach (var fk in foreignKeyReferences)
                {
                    var fieldName = fk.Key;
                    var validKeys = fk.Value;

                    if (!row.ContainsKey(fieldName))
                    {
                        continue;
                    }

                    var value = row[fieldName];
                    if (value == null || value == DBNull.Value)
                    {
                        continue;
                    }

                    var keyValue = value.ToString();
                    if (!string.IsNullOrEmpty(keyValue) && !validKeys.Contains(keyValue))
                    {
                        result.Warnings.Add($"第 {rowIndex + 4} 行, 列 '{fieldName}': 外键 '{keyValue}' 不存在");
                    }
                }
            }
        }
    }
}
