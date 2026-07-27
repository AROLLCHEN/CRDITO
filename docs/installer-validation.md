# Windows 安装器验收报告

## 2026-07-21 完整离线安装包

- 安装包：`artifacts\installer\LCSC2AD-Setup-1.0.1-win-x64.exe`
- 大小与 SHA-256：以同目录 `LCSC2AD-Setup-1.0.1-win-x64.exe.sha256` 和最终文件属性为准
- 目标平台：Windows 10/11 x64
- 默认程序目录：`%ProgramFiles%\LCSC2AD`，安装目录页始终显示并可修改
- 公共桥接目录：`%ProgramData%\LCSC2AD\bridge`
- 运行时：桌面程序与 BridgeHost 均为 .NET 10 self-contained
- 随包依赖：NPNP、OCCSharp 原生库、微软 VC++ 2015-2022 x64 运行库、AD 常驻扩展
- 权限：安装时请求管理员权限，用于写入 Program Files、ProgramData 和 AD 扩展注册文件
- Altium Designer 本体：不随包分发，目标电脑需自行拥有兼容的商业授权版本

本次构建使用 Inno Setup 6.7.3，编译成功且无安装脚本警告。发布目录检查确认应用 669 个文件、BridgeHost 205 个文件，自包含 `hostfxr.dll`/`coreclr.dll`、`npnp.exe`、OCC `runtimes\win-x64\native\OCCSTKXSBase.dll` 和 4 个 AD 扩展文件全部存在。内置 `vc_redist.x64.exe` 的 Authenticode 状态为 `Valid`，签名主体为 Microsoft Corporation。LCSC2AD 安装器没有商业代码签名证书，状态为 `NotSigned`，换机时应使用同目录 SHA-256 文件核对完整性。

发布版应用从 `artifacts\publish\app` 启动成功，主窗口、搜索结果、原理图/PCB/3D/参数页签和“放置到 AD”按钮均正常加载。发布版 BridgeHost 在 `%LOCALAPPDATA%\LCSC2AD\validation` 的隔离 AD 注册表副本中完成安装、重复条目控制、原子备份、卸载和扩展文件清理；其他 17 个扩展条目保持不变。当前终端不是管理员，因此没有自动确认 UAC，也没有对本机执行最终安装包的系统级静默安装。

质量门禁：解决方案 Release 构建 0 警告、0 错误；`dotnet format` 通过；IPC 27/27 通过。全解决方案测试共 118 项，其中 117 项通过，唯一失败是既有 Golden SVG 文字坐标基准差异（期望 `x=59,y=183`，当前 `x=128,y=176`），与安装器改动无关，未在打包任务中重写基准文件。

## 2026-07-19 历史验收基线

验证日期：2026-07-19（Asia/Shanghai）

## 交付物

- 安装包：`artifacts\installer\LCSC2AD-Setup-1.0.1-win-x64.exe`
- 大小与 SHA-256：见同目录交付文件 `artifacts\installer\SHA256SUMS.txt`
- 目标平台：Windows x64
- 运行时：.NET 10 self-contained，目标机器无需预装 .NET Runtime
- 安装范围：当前用户，无管理员权限

## 验收结果

| 场景 | 结果 | 证据 |
|---|---|---|
| 安装包编译 | PASS | Inno Setup 6.7.3 编译成功 |
| 首次静默安装 | PASS | 桌面程序、BridgeHost、`.PrjScr` 和 `.pas` 均存在 |
| 安装版启动 | PASS | 主窗口标题与完整内容正常显示 |
| 搜索初始化 | PASS | Mock 数据返回 `RC0603FR-0710KL` |
| 原理图预览 | PASS | 2 引脚电阻符号完整显示 |
| PCB 预览切换 | PASS | 2 焊盘 0603 封装完整显示 |
| 在线模型查询 | PASS | 实验源搜索 C8734，得到 STM32F103C8T6、48 引脚、48 焊盘和 STEP |
| 安装版 3D 预览 | PASS | 冷启动完成 104,201 顶点、132,282 三角面；拖动旋转和滚轮缩放正常 |
| 当前器件下载 | PASS | C8734 导出原始符号、原始封装、STEP、组件 JSON 和两张 SVG，共 6 个文件 |
| OCCT 原生运行库 | PASS | 发布脚本恢复 `runtimes\win-x64\native`，重装后 STEP 三角化成功 |
| 同版本覆盖升级 | PASS | 安装器退出码 0，程序文件更新 |
| 静默卸载 | PASS | 安装目录和 `bridge` 目录被移除 |
| 用户数据保留 | PASS | 411 个非桥接文件逐文件长度及 SHA-256 完全一致 |
| 真实 AD 报告保留 | PASS | 10 份 `ad-validation.tsv` 全部保留 |
| 最终干净重装 | PASS | 安装器退出码 0，非桥接数据仍完全一致 |
| 最终覆盖安装 | PASS | 最终安装包退出码 0；安装版界面、搜索结果和预览均正常 |
| 桥接脚本一致性 | PASS | 源码与安装副本 SHA-256 均为 `046F9A2FB383647D23DA85098267CDE182FBEDE5D7010CAC8C3648EF716F7F4B` |

卸载后仍保留 407 个任务文件、SQLite 数据库、设置、缓存、导出和日志。最终验收结束时已重新安装正式版本，位置为 `%LOCALAPPDATA%\Programs\LCSC2AD\Lcsc2Ad.App.exe`。

本次在线模型增量安装包大小为 136,204,558 字节，SHA-256 为 `759B1C535375F2A5F0BCDDE3B52B18EFB825EA8CE5C0E34491D6F413EC18AAA7`。联网验收只对用户明确选择的单个器件执行，不包含批量遍历。

## 可重复命令

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-installer.ps1

Start-Process .\artifacts\installer\LCSC2AD-Setup-1.0.1-win-x64.exe `
  -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-' `
  -Wait
```

安装、升级和卸载日志分别保存在 `artifacts\installer-upgrade.log`、`artifacts\uninstaller.log` 与 `artifacts\installer-clean-reinstall.log`。

## 最终质量门禁

- `dotnet format LCSC2AD.slnx --verify-no-changes --no-restore`：PASS
- `dotnet build LCSC2AD.slnx -c Release --no-restore`：PASS，0 警告、0 错误
- `dotnet test LCSC2AD.slnx --no-build`：PASS，77/77
- `LCSC2AD_RUN_ONLINE_TESTS=1` 的 C8734 单器件测试：PASS，校验三类资源与四个原始导出文件
- `dotnet list LCSC2AD.slnx package --vulnerable --include-transitive`：16 个项目均未发现已知易受攻击包
- 凭据扫描：仅发现 README 占位值、脱敏实现和测试夹具，未发现真实 API Key、Secret、Token 或 Cookie
- AD 库机器报告：10/10 包含 `RESULT PASS`，0 条 `FAIL`
- AD 工程机器报告：原理图放置、ECO、网络映射、DRC 和总结果全部 PASS；DRC 为 0 警告、0 违规
