# Excel工具 - 使用指南

## 概述

Excel工具用于将Excel配置表导出为SQLite数据库，并自动生成对应的C#配置类代码。

## Excel格式规范

### 标准格式

Excel文件应遵循以下格式：

```
第0行（注释行）：字段说明
第1行（字段名行）：字段名称（对应C#属性名）
第2行及以后（数据行）：实际配置数据
```

### 示例

| ID（主键） | 名称 | 类型 | 品质 | 图标路径 | 描述 |
|-----------|------|------|------|----------|------|
| Id | Name | Type | Quality | Icon | Description |
| 1001 | 铁剑 | 1 | 1 | icon_sword_001 | 一把普通的铁剑 |
| 1002 | 钢剑 | 1 | 2 | icon_sword_002 | 一把锋利的钢剑 |

## 支持的数据类型

### 基础类型

- **int**: 整数类型
- **long**: 长整数类型
- **float**: 单精度浮点数
- **double**: 双精度浮点数
- **string**: 字符串类型
- **bool**: 布尔类型（支持：true/false, 1/0, yes/no, 是/否）

### 枚举类型

枚举可以使用名称或数值：

```csharp
public enum ItemType
{
    Weapon = 1,
    Armor = 2,
    Consumable = 3
}
```

Excel中可以填写（口径由 `ConfigEnumParser` 唯一实现，导表期与运行期一致，见 ADR-015）：
- 名称：`Weapon`（**区分大小写**，`weapon` 导表即报错）
- 数值：`1`（必须是已定义成员的值，`7` 导表即报错）
- `[Flags]` 枚举的组合：`Read|Write`（只能用 `|`，逗号留给数组分隔）

非法值在导表期由 `ExcelDataValidator` 报错，信息含表/行/列与全部可选值；非可空枚举列留空读回
值为 0 的成员，枚举没有 0 值成员时留空同样报错。类型行写简单名时按生成代码的命名空间可见性解析
（`HotUpdate.Config.Data` 及父级、全局、`CodeGenerator.DataClassUsings`），重名歧义时写全名。

### 空单元格

只有 `string` 列的空单元格存空文本，其余列存 SQL `NULL`，读回语义见 [ConfigData/README.md](../../ConfigData/README.md#配表读取语义契约adr-015)。
Keyed 表首列（主键）不能为空，纯空白也算空。

### 数组类型

数组使用逗号或分号分隔，可选方括号：

```
[1,2,3]
1,2,3
1;2;3
```

### 自定义类型（JSON）

复杂对象使用JSON格式：

```json
{"x":100,"y":200}
```

## ExcelReader类

### 基本用法

```csharp
using Editor.ExcelTool;

// 创建读取器
var reader = new ExcelReader();

// 读取Excel文件
var sheets = reader.ReadExcel("path/to/config.xlsx");

// 遍历所有工作表
foreach (var sheet in sheets)
{
    Debug.Log($"表名: {sheet.SheetName}");
    Debug.Log($"字段数: {sheet.FieldNames.Count}");
    Debug.Log($"数据行数: {sheet.DataRows.Count}");
    
    // 遍历数据行
    foreach (var row in sheet.DataRows)
    {
        foreach (var field in sheet.FieldNames)
        {
            var value = row[field];
            Debug.Log($"{field}: {value}");
        }
    }
}
```

### 自定义格式

如果Excel格式不同，可以自定义：

```csharp
var format = new ExcelReader.ExcelFormat
{
    CommentRowIndex = 0,      // 注释行索引
    FieldNameRowIndex = 1,    // 字段名行索引
    DataStartRowIndex = 2     // 数据起始行索引
};

var reader = new ExcelReader(format);
```

### 类型解析

使用`ParseCellValue`方法解析单元格值：

```csharp
// 解析为int
int id = (int)ExcelReader.ParseCellValue(cellValue, typeof(int));

// 解析为枚举
ItemType type = (ItemType)ExcelReader.ParseCellValue(cellValue, typeof(ItemType));

// 解析为数组
int[] values = (int[])ExcelReader.ParseCellValue("[1,2,3]", typeof(int[]));

// 解析为自定义类型
Vector2 pos = (Vector2)ExcelReader.ParseCellValue("{\"x\":100,\"y\":200}", typeof(Vector2));
```

## 数据结构

### ExcelSheetData

表示一个Excel工作表的数据：

```csharp
public class ExcelSheetData
{
    public string SheetName { get; set; }              // 表名
    public List<string> FieldNames { get; set; }       // 字段名列表
    public List<string> Comments { get; set; }         // 注释列表
    public List<Dictionary<string, object>> DataRows { get; set; }  // 数据行
}
```

### ExcelFormat

定义Excel文件的格式：

```csharp
public class ExcelFormat
{
    public int CommentRowIndex { get; set; } = 0;      // 注释行索引
    public int FieldNameRowIndex { get; set; } = 1;    // 字段名行索引
    public int DataStartRowIndex { get; set; } = 2;    // 数据起始行索引
}
```

## 契约投影（可选，ADR-016）

需要把配表喂给"纯 C# 逻辑层 / 服务端"（只引用 `Framework.Determinism`、不依赖 SQLite/Unity）的项目，
可按表登记契约投影，由导表管线机械生成三样代码，避免手写、漏列：

1. **契约行类**：`sealed class`，只 `using System`（启用指纹时加 `Framework.Determinism`）。
   列类型映射 `int`/`long`/`bool`/`string`/`float`/`double`，`int[]` → `IReadOnlyList<int>`；
   其它类型（枚举、可空、值对象等）导表即报错，需排除或改类型。类上带 `SourceTable`/`SourceShape`/`PrimaryKey` 常量。
2. **映射器**（热更配置侧，默认 `HotUpdate.Config.Projection`）：`Map` 单行；`MapAll`/`FromTable` 整表——
   Keyed 表按主键升序（整数按数值、字符串按序数），List 表保持表序；General 表只有 `Map`。
   数组复制后交出，契约对象不与配置缓存共享可变状态。
3. **指纹**（可选）：`AppendFingerprint(StateHasher)` 按声明列顺序喂入，数组先喂长度；排除列不参与。
   启用指纹的表不得含 `float`/`double` 列。

### 登记

建 `Assets/Editor/ExcelTool/ConfigContractProjection.asset`（菜单 Create → Framework → Config Contract Projection）。
不建资产即关闭，未登记的表行为完全不变。

| 字段 | 说明 |
|---|---|
| `ProjectionOutputDirectory` / `ProjectionNamespace` | 映射器输出目录与命名空间，须与热更配置生成类同程序集可见 |
| `Tables[].TableName` | 工作表名；须进入客户端代码生成（导出目标 Both/ClientOnly，非框架 Bootstrap 表） |
| `Tables[].OutputDirectory` / `Namespace` / `ClassName` | 契约行类位置；类名留空为 `{生成类名}Contract` |
| `Tables[].ExcludedColumns` | 只给人看的列（如 Note、Name）；Keyed 表主键不可排除 |
| `Tables[].GenerateFingerprint` | 是否生成指纹函数 |
| `Tables[].Group` + `Groups[]` | 同组表聚合成一个对象（组内契约命名空间须一致），带每张表的表名/形态/主键元数据、组指纹 `ComputeFingerprint()`；组映射器 `FromTables(...)` / `FromConfigManager(...)` |

### 生成与门禁

- `Framework/Config/Export All`（`ConfigPipeline`）在模块配置编译器之后自动生成；也可单独执行
  `Framework/Config/Generate Contract Projections`。内容未变的文件不改写，带生成标记但已无规则的残留文件会被清理。
- 输出确定：无时间戳、换行 `\n`、UTF-8 无 BOM、顺序取声明顺序；首行是生成标记。
- CI 资源门禁（`IBuildValidator`）从 Excel 重新生成并与磁盘逐字比对（忽略 `\r`），缺文件、内容不同、
  残留文件都判失败——"改了表没重新导出"会在 CI 红。
- 只做机械投影：数值换算、跨表校验、默认值约定由业务在契约之上自行完成。
- 契约行类所在程序集需要引用 `Framework.Determinism`（启用指纹时）；映射器所在的热更程序集需要引用契约程序集。

## 依赖包

ExcelReader依赖以下NuGet包：

- **ExcelDataReader** (3.7.0): 核心Excel读取库
- **ExcelDataReader.DataSet** (3.7.0): DataSet扩展
- **System.Text.Encoding.CodePages** (7.0.0): 编码支持

这些包已在`Assets/packages.config`中配置。

## 注意事项

1. **文件格式**：仅支持`.xlsx`格式（Excel 2007及以上）
2. **空行处理**：自动跳过完全为空的数据行
3. **空字段**：空字段名的列会被跳过
4. **类型转换**：类型转换失败时返回默认值并记录警告
5. **编码**：自动注册编码提供程序以支持中文等字符

## 错误处理

ExcelReader会记录详细的错误日志：

- 文件不存在：抛出`FileNotFoundException`
- 读取失败：抛出异常并记录错误日志
- 类型解析失败：返回默认值并记录警告日志

## 下一步

ExcelReader是Excel工具的第一部分，后续还需要实现：

1. **数据校验器**：校验主键、类型、外键、范围等
2. **代码生成器**：根据Excel生成C#配置类
3. **导出器**：将Excel数据导出为SQLite数据库

详见任务列表中的其他子任务。
