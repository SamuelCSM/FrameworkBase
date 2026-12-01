using System;
using System.Globalization;
using System.Linq;

namespace Framework.Data
{
    /// <summary>
    /// 配表枚举文本的唯一解析口径（L1 框架能力，ADR-015）。运行期三条读取路径（强类型解析路径、
    /// general 表、经强类型解析路径读取的含枚举列行类型）与导出期校验、module 配置编译器都调用这里，
    /// 保证"导表能过 ⇔ 运行期能读"，并且任何非法值都报错而不是静默变成 0。
    /// <para>口径：</para>
    /// <list type="bullet">
    /// <item>成员名区分大小写（序数比较），首尾空白忽略；</item>
    /// <item>整数文本仅当等于某个已定义成员的值时接受；</item>
    /// <item><see cref="FlagsAttribute"/> 枚举用 <see cref="FlagsSeparator"/>（<c>|</c>）连接成员名表示组合，
    /// 整数须完全由已定义位组成；非 Flags 枚举不接受组合；逗号保留给数组分隔，不作组合符。</item>
    /// </list>
    /// 空文本不在本类处理范围：空单元格语义由 <see cref="ConfigCellValueParser.GetEmptyValue"/> 决定。
    /// </summary>
    public static class ConfigEnumParser
    {
        /// <summary>Flags 枚举的成员组合分隔符。</summary>
        public const char FlagsSeparator = '|';

        /// <summary>
        /// 按统一口径解析枚举文本，非法即抛出。读取配置时调用。
        /// </summary>
        /// <param name="text">非空的单元格文本。</param>
        /// <param name="enumType">目标枚举类型（不能是 Nullable 包装）。</param>
        /// <returns>装箱的枚举值。</returns>
        /// <exception cref="FormatException">文本不是该枚举的合法值；消息列出全部可选成员名。</exception>
        public static object Parse(string text, Type enumType)
        {
            if (TryParse(text, enumType, out object value, out string error))
            {
                return value;
            }

            throw new FormatException(error);
        }

        /// <summary>
        /// 按统一口径尝试解析枚举文本。导出期校验调用它拿到可读的错误信息而不抛异常。
        /// </summary>
        /// <param name="text">单元格文本。</param>
        /// <param name="enumType">目标枚举类型。</param>
        /// <param name="value">成功时为装箱的枚举值，失败时为 null。</param>
        /// <param name="error">失败时的原因（含可选值列表），成功时为 null。</param>
        /// <returns>合法时返回 true。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="enumType"/> 为 null。</exception>
        /// <exception cref="ArgumentException"><paramref name="enumType"/> 不是枚举类型。</exception>
        public static bool TryParse(string text, Type enumType, out object value, out string error)
        {
            if (enumType == null)
            {
                throw new ArgumentNullException(nameof(enumType));
            }

            if (!enumType.IsEnum)
            {
                throw new ArgumentException($"{enumType.FullName} 不是枚举类型。", nameof(enumType));
            }

            value = null;
            string trimmed = text?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                error = $"枚举 {enumType.Name} 的值为空；可选值：{DescribeAllowedValues(enumType)}";
                return false;
            }

            bool isFlags = enumType.IsDefined(typeof(FlagsAttribute), false);
            ulong[] definedBits = Enum.GetValues(enumType).Cast<object>().Select(ToBits).ToArray();

            if (TryParseInteger(trimmed, enumType, out ulong numericBits))
            {
                bool accepted = isFlags
                    ? IsComposedOfDefinedBits(numericBits, definedBits)
                    : Array.IndexOf(definedBits, numericBits) >= 0;
                if (!accepted)
                {
                    error = $"'{trimmed}' 不是枚举 {enumType.Name} 的已定义值；可选值：{DescribeAllowedValues(enumType)}";
                    return false;
                }

                value = FromBits(enumType, numericBits);
                error = null;
                return true;
            }

            if (!isFlags && trimmed.IndexOf(FlagsSeparator) >= 0)
            {
                error = $"枚举 {enumType.Name} 不是 [Flags]，不支持用 '{FlagsSeparator}' 组合：'{trimmed}'；可选值：{DescribeAllowedValues(enumType)}";
                return false;
            }

            string[] names = Enum.GetNames(enumType);
            ulong combined = 0;
            string[] parts = isFlags ? trimmed.Split(FlagsSeparator) : new[] { trimmed };
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                int index = Array.IndexOf(names, part); // Array.IndexOf 对 string 用 Equals：序数、区分大小写
                if (index < 0)
                {
                    error = $"'{part}' 不是枚举 {enumType.Name} 的成员（区分大小写）；可选值：{DescribeAllowedValues(enumType)}";
                    return false;
                }

                combined |= ToBits(Enum.Parse(enumType, names[index]));
            }

            value = FromBits(enumType, combined);
            error = null;
            return true;
        }

        /// <summary>列出枚举全部成员名，Flags 枚举附带组合写法提示，用于错误信息。</summary>
        /// <param name="enumType">枚举类型。</param>
        /// <returns>形如 "A, B, C" 的可读文本。</returns>
        public static string DescribeAllowedValues(Type enumType)
        {
            string names = string.Join(", ", Enum.GetNames(enumType));
            return enumType.IsDefined(typeof(FlagsAttribute), false)
                ? $"{names}（[Flags]，可用 '{FlagsSeparator}' 组合）"
                : names;
        }

        /// <summary>按枚举底层类型的符号性解析整数文本；不是整数时返回 false 交给名字匹配。</summary>
        private static bool TryParseInteger(string text, Type enumType, out ulong bits)
        {
            if (IsUnsigned(enumType))
            {
                return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out bits);
            }

            if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long signed))
            {
                bits = unchecked((ulong)signed);
                return true;
            }

            bits = 0;
            return false;
        }

        /// <summary>Flags 判定：值的每一位都属于某个已定义成员；0 只在定义了值为 0 的成员时合法。</summary>
        private static bool IsComposedOfDefinedBits(ulong bits, ulong[] definedBits)
        {
            if (bits == 0)
            {
                return Array.IndexOf(definedBits, 0UL) >= 0;
            }

            ulong mask = 0;
            foreach (ulong defined in definedBits)
            {
                mask |= defined;
            }

            return (bits & ~mask) == 0;
        }

        /// <summary>把枚举值统一转成 64 位位模式：有符号底层类型按符号扩展，便于比较与按位组合。</summary>
        private static ulong ToBits(object enumValue)
        {
            Type underlying = Enum.GetUnderlyingType(enumValue.GetType());
            return IsUnsignedUnderlying(underlying)
                ? Convert.ToUInt64(enumValue, CultureInfo.InvariantCulture)
                : unchecked((ulong)Convert.ToInt64(enumValue, CultureInfo.InvariantCulture));
        }

        /// <summary>把位模式转回装箱枚举值；Enum.ToObject 会截断到底层类型宽度。</summary>
        private static object FromBits(Type enumType, ulong bits)
        {
            return IsUnsigned(enumType)
                ? Enum.ToObject(enumType, bits)
                : Enum.ToObject(enumType, unchecked((long)bits));
        }

        /// <summary>判断枚举底层类型是否无符号。</summary>
        private static bool IsUnsigned(Type enumType)
        {
            return IsUnsignedUnderlying(Enum.GetUnderlyingType(enumType));
        }

        /// <summary>判断整数类型是否无符号。</summary>
        private static bool IsUnsignedUnderlying(Type underlying)
        {
            return underlying == typeof(byte) || underlying == typeof(ushort)
                || underlying == typeof(uint) || underlying == typeof(ulong);
        }
    }
}
