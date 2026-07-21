# API 调查记录

状态：官方商品 Provider 已实现但缺少获批凭据实测；实验在线 EDA Provider 已完成单器件验证。

## LCSC 官方开放 API

| 调查项 | 已验证结论 |
| --- | --- |
| 官方接口名称 | LCSC API Instruction |
| 官方文档 | <https://www.lcsc.com/docs/> 与 <https://www.lcsc.com/docs/openapi/index.html> |
| 申请条件 | 需要 LCSC 账号，并向 `support@lcsc.com` 提交企业/合作资料后申请 API Key |
| 鉴权字段 | `key`、16 位 `nonce`、`timestamp`、`signature`；Secret 不放入请求参数 |
| 签名方法 | 官方示例为 `sha1(key=...&nonce=...&secret=...&timestamp=...)` |
| 时间窗口 | 时间戳超过 60 秒会被拒绝 |
| 频率限制 | 文档定义 429（每分钟过多）与 430（超过每日额度），但没有公开具体数值 |
| 产品端点 | 分类、厂商、分类商品列表、商品详情、关键词搜索 |
| 搜索能力 | 关键词可匹配 LCSC 编号、MPN、分类和厂商；文档描述与分页默认值存在版本差异，正式实现必须以获批账号的实际响应为准 |
| 价格货币 | 开放 API 页面列出 USD、CNY、EUR、HKD |
| 响应外壳 | `success`、`code`、`message`、`result` |
| 原理图符号 | 产品 API 文档未声明提供 |
| PCB 封装图形 | 产品 API 文档未声明提供 |
| 3D 模型 | 产品 API 文档未声明提供 |
| 缓存要求 | 官方公开页面未给出明确缓存时长；正式实现前需书面确认 |
| 保存限制 | 条款禁止批量抓取、向第三方托管/提供获取材料、转售或聚合为公开 API；本地缓存与保留期限需在账号合同中确认 |

### 本轮不确定项

- 官方页面给出的 canonical 示例字符串经 .NET 与 Python 两套标准 SHA-1 实现均得到 `2de80a3a...`，而页面标注结果为 `5960caf5...`。当前实现遵循页面声明的算法和 canonical 顺序，但必须用获批账号完成一次签名实测后才能宣布真实 API 可用。
- OpenAPI 页面内嵌 schema 已确认商品字段包括 `number`、`mpn`、`manufacturer`、`category`、`description`、`attributes`、`package`、`quantity`、`prices` 和 `datasheet.pdf`；仍需用获批账号的脱敏响应验证实际可空性。
- 2026-07-18 对分类端点进行一次无凭据最小请求，HTTP 200 响应为 `code=424, message=Key Is Required`，说明生产端点仍可能返回旧版 424–438 错误码；入口文档同时列出新版 4001–5003 错误码。实现需要兼容两套码表。
- 具体每分钟与每日额度没有公开数字。

### 正式实现准入条件

1. 获得 API Key/Secret 与允许使用范围。
2. 使用单个测试器件发起最小请求，保存脱敏响应夹具。
3. 逐字段映射并编写契约测试。
4. 明确缓存、数据保留和最终用户展示许可。
5. 对 429/430 实施限流和指数退避，禁止压力测试。

## EasyEDA/JLCEDA 模型来源

官方标准版文档确认：完整原理图和 PCB 可由登录用户主动导出为 Altium 文档；单个 Symbol 或 Footprint 不能直接导出为独立 Altium 库，需要在 Altium 中进一步提取。文档未提供可供本项目匿名下载单器件模型的稳定公开 API。

应用户明确要求，应用增加了一个默认不启用的实验源，复现网页客户端的单器件按需链路：产品搜索 → Device 资源引用 → Symbol/Footprint/3D Component → STEP 文件。实测 `C8734` 可得到 48 引脚、48 焊盘和有效 STEP。该链路不读取 Cookie、不绕过登录或验证码、不做后台遍历；请求间隔至少 250 ms，结果落本地缓存，并限制 JSON/STEP 大小。它不是官方稳定 API，不能作为无人值守或批量采集能力，接口或条款变化时应停用。

商城元数据 Provider 与 EDA 模型 Provider 仍保持分离；模型不可用时返回明确状态，不猜测封装。生产环境优先使用明确授权接口或用户主动导出文件。

官方来源：<https://docs.easyeda.com/en/Export/Export-Altium/>

## Altium 脚本能力

Altium 官方文档确认可使用 DelphiScript，脚本通常组织为 `.PrjScr`，可通过 **File → Run Script** 运行，亦可安装为 Global Project。第一轮仅验证最小消息框，不使用未验证的 SchLib/PcbLib 对象 API。

官方来源：<https://www.altium.com/documentation/altium-designer/scripting>
