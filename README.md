# LCSC2AD

在线器件下载现在会直接生成可由 Altium Designer 使用的 `.SchLib` 和 `.PcbLib`，不需要安装或启动 AD。生成后程序会重新解析二进制库，逐项核对原理图引脚与封装焊盘，只有严格验证通过才发布文件；详见 `docs/direct-library-export.md`。

LCSC2AD 是一个可独立运行的 Windows 桌面应用，Altium DelphiScript 桥接作为可选兼容链路保留。当前版本包含 10 类离线 Mock 器件、统一模型、原理图/封装/STEP 预览、模型校验、按需资源下载、独立 SchLib/PcbLib 导出、原子任务队列、SQLite 离线缓存、原子设置与脱敏 JSONL 日志，以及按 LCSC 官方 OpenAPI schema 实现的商品元数据 Provider。只有执行“放置到 AD”时，程序才会把固定的 `LCSC2AD.SchLib/PcbLib` 库对加入当前本地工程。

## 环境

- Windows 10/11 x64
- .NET SDK 10.0.201 或与 `global.json` 兼容的补丁版本
- 可选：Altium Designer 22，用于手工运行最小脚本

## 构建与测试

```powershell
dotnet restore LCSC2AD.slnx
dotnet format LCSC2AD.slnx --verify-no-changes
dotnet build LCSC2AD.slnx --no-restore
dotnet test LCSC2AD.slnx --no-build
```

运行桌面原型：

```powershell
dotnet run --project src/Lcsc2Ad.App/Lcsc2Ad.App.csproj
```

界面截图统一放在 `docs/images/`。安装版已在真实 Windows 桌面会话中完成启动、搜索结果、原理图预览和 PCB 封装切换验收，详见 `docs/installer-validation.md`；在线模型与 STEP 预览另有显式联网测试门禁。

输入 `0603`、`RC0603FR-0710KL` 或 `C-MOCK-0603-R` 可搜索离线样例；清空搜索框可查看 10 类 Golden 器件。点击“生成 AD 导入任务”后，任务被写入 `%LOCALAPPDATA%\LCSC2AD\jobs\pending\<job-id>`。

用户主动导出的 EasyEDA 标准版符号库与封装库 JSON 可通过“导入本地 EasyEDA…”读取。程序要求显式授权确认，按官方 10 mil 单位和左上角画布坐标转换为微米整数模型；不支持的图元会指出 `shape[index]` 并拒绝导入。可运行样例位于 `samples/local-import/easyeda-standard`。

如需在线模型，手动选择“嘉立创EDA在线模型（实验）”，搜索并选中准确的立创编号。程序只对当前选择按需查询，解析 EasyEDA Pro 符号/封装并缓存 STEP；三个页签可分别预览，点击“下载当前器件”会导出原始符号、原始封装、原始 STEP、统一组件 JSON、`.SchLib`、`.PcbLib` 和严格验证报告。此数据源使用嘉立创 EDA 当前网页客户端接口，不是稳定公开 API，默认不启用，不读取 Cookie、不绕过登录/验证码、不做后台或批量爬取；接口变化或使用条款变化时可能失效。

运行时数据保存在 `%LOCALAPPDATA%\LCSC2AD`：组件缓存位于 `database/lcsc2ad.db`，设置位于 `config/settings.json`，按日结构化日志位于 `logs/lcsc2ad-yyyyMMdd.jsonl`。官方请求失败时，普通搜索可回退到已有本地结果；“强制刷新”始终暴露真实请求错误，不会被缓存掩盖。

## 安装包

生成 self-contained 的 Windows x64 安装包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-installer.ps1
```

脚本会发布桌面程序、BridgeHost、NPNP、OCC 原生库和 AD 常驻扩展，并下载、验证和内置微软 VC++ 2015-2022 x64 运行库，最后使用 Inno Setup 6 生成 `artifacts\installer\LCSC2AD-Setup-1.0.1-win-x64.exe` 及同名 `.sha256` 校验文件。桌面程序与 BridgeHost 均为 self-contained，不要求目标电脑另装 .NET。安装时需要管理员权限以注册 AD 扩展，安装目录页面始终显示，用户可以自由选择程序目录；公共桥接源安装到 `%ProgramData%\LCSC2AD\bridge`，实际运行副本位于 `%LOCALAPPDATA%\LCSC2AD\bridge`，常驻扩展会在 AD 启动用户变化时自动同步。卸载会移除程序、桥接和 LCSC2AD 的 AD 扩展，但保留任务、缓存、数据库、设置、导出和日志。

安装包支持 Windows 10/11 x64。Altium Designer 属于商业授权软件，不包含在安装包中；目标电脑未安装 AD 时，预览、在线搜索和独立导出 `.SchLib`/`.PcbLib` 仍可使用，只有“直接放置到 AD”不可用。安装 AD 后重新运行一次安装包即可自动注册常驻扩展。

## API 配置

先向 LCSC 申请 API 权限，然后只在当前进程环境中配置：

```powershell
$env:LCSC_API_KEY='your-key'
$env:LCSC_API_SECRET='your-secret'
dotnet run --project src/Lcsc2Ad.App/Lcsc2Ad.App.csproj
```

在界面数据源中选择“LCSC 官方 API”。Provider 已覆盖官方签名、字段映射、60 秒供应数据缓存、强制刷新、节流、指数退避和新版/旧版错误码；由于当前机器没有获批凭据，真实签名和实际字段可空性仍处于待验证门禁。禁止将 Key 或 Secret 写入源码、提交到 Git 或输出到日志，详见 `docs/api-investigation.md`。

## Altium 脚本安装与首次验证

打开 `altium/HelloLCSC2AD/LCSC2AD.PrjScr`，在 Altium Designer 中选择 **File → Run Script**，运行 `HelloLCSC2AD.pas > HelloLCSC2AD`。期望显示 “Hello from LCSC2AD…” 对话框。完整步骤与排查见 `docs/altium-smoke-test.md`。

正式桥接的开发安装可执行：

```powershell
.\scripts\install-dev-bridge.ps1
```

随后在 Altium 中打开 `%LOCALAPPDATA%\LCSC2AD\bridge\LCSC2ADBridge.PrjScr`，运行 `LCSC2ADBridge.pas > ProcessPendingJobs`。BridgeHost 会先校验 SHA-256 并原子领取任务，脚本在任务内暂存 SchLib/PcbLib，成功后再原子发布整个版本目录；协议与失败语义见 `docs/altium-bridge.md`。

## 当前不支持

- 未经获批凭据验证的真实 API 运行保证
- 在线模型接口的长期兼容性或批量下载
- EasyEDA Pro 全量图元、圆弧/区域/自定义多边形焊盘的完整转换
- 任意第三方 SchLib/PcbLib 的通用对象提取或修改；桌面端仅严格回读自身刚生成的库
- 已有 SchLib/PcbLib 的合并更新与 IntLib 编译（当前桥接按内容哈希创建独立版本目录）
- 自动修改当前 Altium 工程

以上均刻意留在后续阶段，避免把未验证的 API 字段或 Altium 对象接口当作正式能力。
