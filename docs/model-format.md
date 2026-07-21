# 模型格式

LCSC2AD 的所有模型进入 Altium 前都会转换为 `Lcsc2Ad.Core.Models.ComponentRecord`。坐标、长度、孔径和线宽均使用 64 位微米整数，禁止在统一模型中保存像素、mil 或 mm。

## 当前输入

### EasyEDA 标准版 JSON

只读取用户主动选择的本地文件。符号文件必须包含文档类型 `7`，封装文件必须包含文档类型 `4`，并同时包含 `head` 字符串和 `shape` 数组。当前支持：

- 符号：`P`、`L`、`PL`、`R` 和非图形 `T`。
- 封装：`PAD`、`HOLE`、顶层丝印 `TRACK` 和非图形 `TEXT`。
- 焊盘：矩形、圆形、椭圆、SMD、镀铜通孔、NPTH 与椭圆槽孔。

当前统一模型无法无损表达的图元会返回 `E_MODEL_FORMAT_UNSUPPORTED`，错误包含文件路径、`shape[index]` 和图元类型。程序不会静默丢图元。

### Altium SchLib/PcbLib

`LocalAltiumExportProvider` 接受用户授权的 `.SchLib` 与 `.PcbLib`，检查扩展名、文件大小、重解析点、OLE Compound File 文件头并计算 SHA-256；它不把任意第三方库转换为统一模型。`AltiumLibraryExporter` 则可从已校验的统一模型直接生成二进制 SchLib/PcbLib，并使用独立读取链路回读自身生成的器件名称、引脚、图元、焊盘、孔、丝印和坐标。当前不提供任意第三方库的通用编辑能力。

## 安全边界

- EasyEDA 单文件最大 20 MiB；Altium 单库最大 256 MiB。
- 拒绝符号链接、Junction 和其他重解析点。
- JSON 最大深度 64，拒绝注释、尾随逗号、空文件和错误文档类型。
- 不解析 JSON 中的图片 URL，不发起网络请求，不执行任何输入内容。
- 模型哈希由原始符号与封装字节计算；元数据变化不会伪装成图形变化。
