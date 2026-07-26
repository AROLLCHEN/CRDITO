# Altium 能力报告

验证环境：Altium Designer 22.7.1，DelphiScript Script Project 可打开和运行。

已实测能力：

- 通过 BridgeHost 原子领取、完成和失败任务。
- 校验任务 SHA-256。
- 创建真实 SchLib/PcbLib、符号引脚/线/矩形、PCB 焊盘/槽孔/丝印。
- 写入参数和 Footprint 实现链接。
- 暂存库与发布库分别关闭并按绝对路径重开。
- 通过 AD API 迭代引脚、焊盘、实现链接和所有原语，10 类器件全部 PASS。
- 所有器件追加到固定的 `LCSC2AD.SchLib/PcbLib`；同一器件按身份和封装名在库内替换，不再生成每器件独立库。
- 固定库对只向当前本地工程登记一次，并保持显式 PcbLib 数据文件链接供 ECO 解析。
- 从生成的 SchLib 向真实 SchDoc 放置组件并保存、关闭、重开。
- 执行真实 SchDoc → PCB ECO，组件、网络、组件类与 Room 变更全部验证并执行成功。
- 验证 PCB 网络映射、铜线连接与机器可读工程报告。
- 运行 Altium 完整 DRC，正式结果为 0 警告、0 规则违规。

尚待实测：可选 IntLib 编译和 STEP 3D Body；两者不影响 SchLib/PcbLib 主交付链路。
