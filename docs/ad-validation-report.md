# Altium Designer 22 实库验证报告

验证日期：2026-07-19（Asia/Shanghai）

验证环境：Altium Designer 22.7.1；脚本内 `CLIENT` 服务记录版本为 `1.0.0.30000`。后者是 DXP 客户端服务版本，不是产品显示版本。

## 验证方法

每个黄金器件均执行以下闭环：

1. 在任务暂存目录生成 `.SchLib` 与 `.PcbLib`。
2. 关闭生成时的文档，由 AD22 按绝对路径重新打开两个库。
3. 通过 Schematic/PCB API 迭代实际对象，校验引脚、焊盘、封装链接与原语数量。
4. 仅在暂存校验通过后，合并发布到 `%LOCALAPPDATA%\LCSC2AD\libraries\LCSC2AD.SchLib/PcbLib`。
5. 再次关闭并重新打开发布后的库，重复计数，并校验暂存与发布后的计数完全一致。

## 结果

| 器件 | 引脚 | 焊盘 | 符号原语 | 封装原语 | 封装链接 | 保存 | 重开 |
|---|---:|---:|---:|---:|---:|---|---|
| RC0603FR-0710KL | 2 | 2 | 19 | 7 | 1 | PASS | PASS |
| GRM155R71C104KA88D | 2 | 2 | 15 | 7 | 1 | PASS | PASS |
| MMBT3904 | 3 | 3 | 13 | 8 | 1 | PASS | PASS |
| NE555DR | 8 | 8 | 18 | 13 | 1 | PASS | PASS |
| STM32G031K8U6 | 33 | 33 | 43 | 38 | 1 | PASS | PASS |
| LM358P | 8 | 8 | 18 | 13 | 1 | PASS | PASS |
| USB4105-GF-A | 24 | 28 | 34 | 33 | 1 | PASS | PASS |
| LM324DR | 14 | 14 | 28 | 19 | 1 | PASS | PASS |
| SS14 | 2 | 2 | 15 | 7 | 1 | PASS | PASS |
| XT30UPB-M | 2 | 2 | 15 | 7 | 1 | PASS | PASS |

结论：10/10 器件通过暂存库与发布库的双重重新打开验证；发布前后对象计数一致。每个已完成任务均保留机器可读的 `ad-validation.tsv`，位于 `%LOCALAPPDATA%\LCSC2AD\jobs\completed\<job-id>`。

## 原理图到 PCB 工程闭环

2026-07-19 在同一台 Altium Designer 22.7.1 上完成了真实工程闭环：

1. 从最新生成的 SchLib 放置 1 个双引脚器件到 SchDoc，并创建 2 个端口。
2. 通过 **Design → Update PCB** 执行 ECO；组件、网络、组件类和 Room 四组变更均先验证再执行成功。
3. PCB 中得到 1 个组件、2 个焊盘和 1 个网络，2 个焊盘均映射到该网络。
4. 在顶层完成实际铜线连接，并对一次性验证板清理阻焊上方丝印副本。
5. 运行 Altium 完整 Design Rule Check；正式报告为 `Warnings: 0`、`Rule Violations: 0`。

机器可读报告位于 `%LOCALAPPDATA%\LCSC2AD\validation\20260719-033020-RES-AD-VERIFY-001_LCSC2AD Verification\project-validation.tsv`，最终记录为：

- `SCHEMATIC_PLACEMENT_RESULT=PASS`
- `ECO_RESULT=PASS`
- `NET_MAPPING_RESULT=PASS`
- `DRC_RESULT=PASS`
- `PCB_COMPONENT_COUNT=1`、`PCB_PAD_COUNT=2`、`PCB_MAPPED_PAD_COUNT=2`
- `PCB_ROUTED_TRACK_COUNT=6`、`DRC_VIOLATION_COUNT=0`
- `RESULT=PASS`

## .NET 验收门禁

- `dotnet format LCSC2AD.slnx --verify-no-changes --no-restore`：PASS
- `dotnet build LCSC2AD.slnx -c Release --no-restore`：PASS，0 警告、0 错误
- `dotnet test LCSC2AD.slnx -c Release --no-build --no-restore`：PASS，73/73
