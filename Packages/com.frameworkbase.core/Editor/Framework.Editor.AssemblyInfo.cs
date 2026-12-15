using System.Runtime.CompilerServices;

// 让 EditMode 测试程序集能直接单测编辑器工具的 internal 实现（如 Addressables 分组建组与路径修正）。
// 仅对本仓库测试程序集开放，不影响对外 API 表面。
[assembly: InternalsVisibleTo("Framework.Tests.EditMode")]
