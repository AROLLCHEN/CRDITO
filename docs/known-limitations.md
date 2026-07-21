# 已知限制

- 当前机器没有获批的 LCSC 真实 API Key，因此官方接口实现已通过响应契约测试，但尚无生产凭据端到端证据。
- EasyEDA 标准版支持 P/L/PL/R 符号和 PAD/HOLE/顶层丝印 TRACK 封装子集；圆、弧、区域、自定义多边形焊盘及 EasyEDA Pro 工程包仍会明确拒绝。
- 桌面端可直接生成 SchLib/PcbLib，并严格回读自身生成的器件、引脚、焊盘和几何；但尚不支持对任意第三方库做通用对象提取、合并或修改。
- STEP 已可在桌面端解析、三角化、交互预览并随资源导出；把 STEP 写成 Altium 3D Body、IntLib 编译和当前工程自动加库路径尚未完成。
- 实验在线源只覆盖当前样本所需的 EasyEDA Pro SYMBOL 1.1 / FOOTPRINT 1.8 常用图元，不保证所有复杂图元；其网页客户端接口也可能无预告变化。
- 10 类库文件以及“放置到原理图 → ECO 更新 PCB → 网络映射 → DRC”均已在 AD22 形成真实文件和机器可读验收证据；当前限制是该 GUI 闭环仍需在安装了 Altium 的 Windows 机器上运行。
- SQLite 当前以组件 JSON 为主，尚未拆分完整价格历史、ImportHistory 和迁移压力测试表。
