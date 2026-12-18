# RenPyLocalizationStudio：缩进计算重构报告

**P0 已完成。** `TextUtilities.GetIndent` 不再先做正则匹配和提取缩进子串，而是直接从行首计数。只认 ASCII 空格和 Tab，分别加 1 和 4。首个其他字符终止，`null` 的异常类型和参数名 `input` 不变。未更改同文件的其他方法、UI、配置或依赖。

- 代码提交 `66f0d40988ff4e5bf651c096c4aba57b35186203` · `refactor(text): 单遍扫描计算 RenPy 缩进`。
- 基准提交 `1218fe18d11d554ea945a583493f21c67ec77972`。仅修改 `src/RenPyLocalizationStudio.Core/TextUtilities.cs`，此路径不在审查时 PR #4 的差异内。没有将两条分支合并或做联合验收。
- Linux 上固定 .NET 10.0.100 Release，直接编译实际 `TextUtilities.cs`。改前、改后各通过 32,874 项同一套纯 C# 契约检查，包括混合缩进、边界字符、长行、区域设置和异常参数名。独立审查另跑了 171,151 项新旧差分，全部一致。
- 直接在 Linux 尝试 WPF App 构建，基线报 `NETSDK1100`，要求 Windows 目标支持。跨目标还原未取得最终结果。这次没有验证 Windows 完整方案、xUnit 或界面；亦未量化速度。没有变更 Windows 配置来绕过限制。

本轮未实施 P1 或 P2，没有合并或部署。可在含该提交的干净分支上回滚，无需强推：

```sh
git revert 66f0d40988ff4e5bf651c096c4aba57b35186203
```
