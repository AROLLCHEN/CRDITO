# 安装与升级

## 安装

运行 `artifacts\installer\LCSC2AD-Setup-1.0.0-win-x64.exe`。支持 Windows 10/11 x64，安装程序会请求管理员权限并始终显示安装目录选择页：

- 桌面程序：默认位于 `%ProgramFiles%\LCSC2AD`，可以选择其他目录
- AD 公共桥接源：`%ProgramData%\LCSC2AD\bridge`
- AD 当前用户运行副本：`%LOCALAPPDATA%\LCSC2AD\bridge`
- 运行数据：`%LOCALAPPDATA%\LCSC2AD`

安装包已经包含 self-contained .NET 运行时、NPNP、OCC 原生库、微软 VC++ 2015-2022 x64 运行库和 LCSC2AD AD 常驻扩展，目标电脑不需要另装 .NET。Altium Designer 本体不包含在安装包内；未安装 AD 时仍可预览和独立导出 `.SchLib`/`.PcbLib`，安装 AD 后再次运行安装包即可注册直接放置扩展。

## 构建安装器

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-installer.ps1
```

脚本发布 self-contained win-x64 桌面端与 BridgeHost，构建 AD 扩展，校验 NPNP/OCC/.NET 原生运行时，下载并验证微软签名的 VC++ x64 运行库，然后调用 Inno Setup 6。最终同时生成安装程序及同名 `.sha256` 文件。

## 升级与卸载

同版本或新版本安装器可直接覆盖安装。卸载会注销并删除 LCSC2AD 自己的 AD 扩展、程序目录和 `bridge`，不会改动其他 AD 扩展，并保留配置、SQLite 数据库、任务、缓存、导出和日志。
