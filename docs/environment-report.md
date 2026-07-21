# 环境调查报告

调查日期：2026-07-18（Asia/Shanghai）

## 已确认环境

| 项目 | 实际结果 | 本轮结论 |
| --- | --- | --- |
| 操作系统 | Windows NT 10.0.26200.0，AMD64 | 支持 WPF |
| PowerShell | 5.1.26100.8737 | 可执行构建脚本 |
| .NET SDK | 10.0.201，MSBuild 18.3 | 采用 .NET 10 |
| .NET Desktop Runtime | 8.0.28、10.0.5 | 运行 WPF 条件满足 |
| Git | 2.53.0.windows.1 | 可用 |
| Altium Designer | 22.7.1.60 | 已安装 |
| Altium 可执行文件 | `D:\Dev_Software\Altium\AD22\X2.EXE` | 可做人工脚本验证 |
| SQLite CLI | 未发现 | 本轮不依赖 CLI；Persistence 仅建边界 |

本机只有 .NET 10 SDK；.NET 8 仅安装了运行时。项目需求允许使用当前可用的长期支持版本，因此所有项目统一目标为 `net10.0`，WPF 项目为 `net10.0-windows`。没有为此安装多余的旧 SDK。

## 环境风险

- Altium 22 的 DelphiScript API 只能在 Altium 进程内做最终验证；普通 `dotnet test` 无法验证脚本语法和对象 API。
- 本轮没有真实 LCSC API 凭据，也不会尝试调用受保护接口。
- SQLite 持久化属于后续阶段，本轮只创建了路径边界和任务目录。

## 实际检查方式

```powershell
dotnet --info
git --version
Get-ItemProperty HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*
Get-ItemProperty HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*
Get-ChildItem D:\Dev_Software\Altium\AD22 -Filter X2.EXE -Recurse
```
