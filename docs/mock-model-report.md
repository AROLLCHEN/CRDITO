# Mock 模型与 Golden 验收报告

阶段 2 完成日期：2026-07-18。

| Golden 夹具 | 类型 | 单元 | 引脚 | 总焊盘 | 电气焊盘 | 专项覆盖 |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| `0603-resistor` | 0603 电阻 | 1 | 2 | 2 | 2 | 锯齿电阻符号、圆角 SMD |
| `0402-capacitor` | 0402 电容 | 1 | 2 | 2 | 2 | 平行极板符号、小型 SMD |
| `sot23-transistor` | SOT-23 三极管 | 1 | 3 | 3 | 3 | 非对称三焊盘布局 |
| `soic8-ic` | SOIC-8 IC | 1 | 8 | 8 | 8 | 双列编号、1 脚标记 |
| `qfn32-exposed-pad` | QFN-32 + EP | 1 | 33 | 33 | 33 | 四边旋转焊盘、散热焊盘 |
| `dip8-ic` | DIP-8 IC | 1 | 8 | 8 | 8 | 通孔、2.54 mm 网格 |
| `usb-type-c` | USB Type-C | 1 | 24 | 28 | 24 | 24 信号焊盘、4 机械孔 |
| `quad-opamp` | 四单元运放 | 5 | 14 | 14 | 14 | 4 功能单元 + 1 电源单元 |
| `polarized-diode` | 有极性二极管 | 1 | 2 | 2 | 2 | 极性参数与两端映射 |
| `slotted-connector` | 长槽孔连接器 | 1 | 2 | 2 | 2 | 椭圆镀铜槽孔 |

每组包含 `component.json`、`manifest.json`、`preview-symbol.svg`、`preview-footprint.svg`。Golden 测试逐字比较清单与 SVG；模型变动若未显式重新生成基准会导致测试失败。

实际执行 `dotnet run --project tools/Lcsc2Ad.GoldenGenerator` 生成全部夹具，并通过 QFN、槽孔连接器和多单元运放的浏览器实际渲染检查。
