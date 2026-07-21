# 第一轮开发记录

> 本文件保留最初各阶段的历史门禁，文中的“未实现”只描述当时状态；当前能力以 README、`direct-library-export.md` 和最新验收报告为准。

## 开始条件

- 空工作区。
- .NET 10 SDK 和 Altium Designer 22 已安装。
- 无真实 API 凭据。
- 回滚范围限于本工作区新增文件。

## 已实现

- 解决方案和 13 个项目。
- 开启 nullable、最新分析级别与警告即错误。
- 一个 0603 电阻 Mock 搜索/详情/统一模型。
- WPF 矢量符号与封装预览。
- 微米坐标与角度转换。
- `%LOCALAPPDATA%\LCSC2AD` 目录规划。
- 原子任务发布、SHA-256 校验和与任务状态机。
- SVG 预览器和 Golden 统计文件。
- Altium Hello DelphiScript。

## 预编译调试记录

第一次 `dotnet build --no-restore` 发现：WPF 目标框架变更后未还原、校验和字典键可空、xUnit 2 不支持 `TestContext`。修复后构建为 0 警告、0 错误。最终格式、构建和测试结果在本轮交付前更新。

第一次完整测试发现两个序列化契约问题：Golden JSON 的 Unicode 转义不一致，任务状态枚举被写成数字。修复为可读 UTF-8 Golden 输出和 camelCase 枚举字符串后，全部测试通过。

## 最终验证结果

实际执行：

```powershell
dotnet restore LCSC2AD.slnx
dotnet format LCSC2AD.slnx --no-restore
dotnet format LCSC2AD.slnx --verify-no-changes --no-restore
dotnet build LCSC2AD.slnx --no-restore
dotnet test LCSC2AD.slnx --no-build
```

- 格式验证：通过。
- 构建：通过，0 警告，0 错误。
- 测试：13/13 通过，0 跳过。
- WPF 启动冒烟：进程持续运行 3 秒且未提前退出，随后正常终止。
- 安全扫描：源码中未发现 `HttpClient`、真实接口地址、Bearer Header、TODO、`NotImplementedException` 或空实现异常。
- 人工待验：Altium 22 内运行 `HelloLCSC2AD`；操作步骤见 `docs/altium-smoke-test.md`。

本轮按需求停止于第一轮边界，未实现真实 API、未创建 SchLib/PcbLib，也未修改任何 Altium 工程。

## 阶段 2：Mock 数据链路

- 新增 0402、SOT-23、SOIC-8、QFN-32 EP、DIP-8、USB-C、四单元运放、有极性二极管和长槽孔连接器，总数达到 10。
- 模型支持多单元、机械焊盘、通孔、NPTH、槽孔和 90° 焊盘。
- 校验器阻止重复引脚/焊盘、映射不一致、无效孔径和非法单元编号。
- SVG 与 WPF 预览修复旋转、居中和孔洞显示，并完成实际视觉检查。
- 阶段门禁：25/25 测试通过，0 警告、0 错误，WPF 启动通过。

## 阶段 3：官方商品 API 基础设施

- 从官方 Redoc 页面内嵌 OpenAPI 3.0 schema 核验请求位置和商品字段，未凭经验猜测字段。
- 实现 SHA-1 canonical 签名、16 字符加密随机 nonce、环境变量凭据、URL 编码、20 秒超时、单飞节流、1/2/4/8 秒退避、60 秒供应缓存和强制刷新。
- 兼容文档新版 4001–5003 与实际无凭据响应旧版 424–438 错误码。
- WPF 增加 Mock/官方数据源切换、400 ms 防抖和强制刷新。
- 官方签名示例的标注散列与两套标准 SHA-1 实现不一致，已记录为真实上线门禁。

## 阶段 4：持久化与可观测性

- 新增 SQLite 组件缓存，启用 WAL、5 秒 busy timeout、参数化查询、事务 Upsert、内容哈希与过期时间。
- `Microsoft.Data.Sqlite 10.0.10` 默认传递依赖触发高危漏洞告警后，未压制告警；改用 `Microsoft.Data.Sqlite.Core 10.0.10 + SQLitePCLRaw.bundle_e_sqlite3 3.0.3`，依赖审计无已知漏洞。
- 新增持久 Provider 装饰器：正常请求落库、详情命中有效缓存、普通搜索在网络失败时回退本地数据，强制刷新不隐藏失败。
- 新增原子 JSON 设置存储和按日 JSONL 日志；日志携带版本、操作、关联 ID、耗时、结果与错误码，并递归脱敏敏感键及 URL/JSON/Bearer 中的凭据。
- WPF 启动时初始化数据库、恢复筛选设置，搜索与任务创建写入结构化日志。
- 解决方案扩展为 15 个项目，并新增独立持久化测试项目。
- 阶段门禁：格式验证通过，42/42 测试通过，构建 0 警告/0 错误，全部 NuGet 项目无已知漏洞；WPF 隐藏启动保持运行 4 秒，并实际生成数据库、设置和当日日志。
