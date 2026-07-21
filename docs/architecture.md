# 当前架构

## 目标边界

桌面端负责数据获取、统一建模、校验、预览和直接库导出。它可以在未安装或未启动 Altium Designer 时生成二进制 SchLib/PcbLib，并通过独立读取链路严格回读后再发布。原有的文件任务队列与 Altium DelphiScript 作为可选兼容和真实 AD 工程闭环链路保留，不直接依赖第三方 API 响应。

```text
WPF / MVVM
  ↓
Provider contracts ── Mock / LCSC metadata / opt-in online EDA / local export
  ↓
Core unified model (integer micrometers)
  ↓
Conversion → Validation → Preview
  ↓
Direct binary SchLib / PcbLib writer → independent strict readback
  ├── validated library files (default independent path)
  └── Atomic local job queue → optional Altium DelphiScript bridge
```

## 项目职责

| 项目 | 职责 |
| --- | --- |
| `Lcsc2Ad.App` | WPF、MVVM、搜索/详情/预览/任务交互 |
| `Lcsc2Ad.Core` | 不依赖 UI 的统一模型、Provider 契约、状态机、错误载体 |
| `Lcsc2Ad.Providers.Lcsc` | 官方商品 API 签名、请求、缓存、节流、重试、错误映射与商品 DTO 适配 |
| `Lcsc2Ad.Providers.Models` | Mock、本地 EasyEDA、显式启用的按需在线 EDA Provider，以及直接 Altium 库写入和严格回读 |
| `Lcsc2Ad.ModelConversion` | 单位、坐标、角度与图元的纯函数转换 |
| `Lcsc2Ad.Persistence` | `%LOCALAPPDATA%\LCSC2AD` 路径、后续 SQLite 与缓存 |
| `Lcsc2Ad.Ipc` | 原子任务写入、校验和、状态目录 |
| `Lcsc2Ad.Preview` | 从统一模型生成 SVG，不使用服务器截图 |

## 统一模型

内部坐标一律使用整数微米（`1 unit = 1 μm`），角度使用度。`ComponentRecord` 同时容纳商品元数据与可选 EDA 模型，但两者来源必须分别记录。第一轮支持单单元符号、引脚、线、矩形、SMD 焊盘与丝印线，后续在不破坏序列化契约的前提下扩展。

## 文件任务协议

根目录为 `%LOCALAPPDATA%\LCSC2AD`。桌面端先将完整任务写入 `temp/<job-id>`，生成 SHA-256 `checksum.json` 后，通过同卷 `Directory.Move` 原子发布到 `jobs/pending/<job-id>`。Altium 端后续只能领取 `pending` 中的完整目录。

状态路径：`Created → Validated → Pending → Processing → Completed`；任意允许阶段可按状态图进入 `Failed` 或 `Cancelled`。终态不可再次转换。

任务包含：`manifest.json`、`component.json`、`symbol.json`、`footprint.json`、`parameters.json`、`validation.json`、`preview-symbol.svg`、`preview-footprint.svg`、可选 `model.step`、`checksum.json`。预览和 STEP 都纳入校验和；存在 Error/Fatal 时不会发布任务。

## 安全与合规

- API Secret 不进入请求参数、源码、Git 与日志。
- 不使用 DOM 抓取、Cookie 复用或验证码绕过；实验在线 EDA 源必须由用户显式选择，只按当前器件请求、限速并缓存，不作为默认生产数据源。
- 下载模型只作为数据处理，不执行其中代码。
- 外部路径必须规范化并限制到配置根目录。
- 真实响应先脱敏录制，再用于契约测试。

## 后续演进

已完成 Mock/Golden、响应契约、转换校验、直接 SchLib/PcbLib 导出、DelphiScript 桥接、真实 AD 工程闭环和安装器基线。后续重点是扩展复杂 EasyEDA Pro 图元、可选 STEP 3D Body、已有库合并与 IntLib；每一步仍需自动化测试和真实 Altium 验收记录。
