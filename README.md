# CRDITO

CRDITO 是一个 Windows 桌面工具，用于搜索嘉立创/LCSC 器件，预览原理图、PCB 封装和 3D 模型，并导出可供 Altium Designer 使用的库文件。

## 功能

- 在线搜索并缓存器件数据
- 预览原理图、焊盘封装和 STEP 3D 模型
- 导出 `.SchLib`、`.PcbLib` 和 STEP 文件
- 严格校验引脚、焊盘、模型和库文件
- 通过 AD 扩展直接放置器件并更新统一库
- 支持本地 EasyEDA 数据导入
- 支持从 GitHub Release 在线检查、校验并安装新版本

## 下载

当前版本：[CRDITO 1.0.8](https://github.com/AROLLCHEN/CRDITO-Releases/releases/tag/v1.0.8)

安装包：[CRDITO-Setup-1.0.8-win-x64.exe](https://github.com/AROLLCHEN/CRDITO-Releases/releases/download/v1.0.8/CRDITO-Setup-1.0.8-win-x64.exe)

安装包适用于 Windows 10/11 x64，已包含 .NET、NPNP、OCC、VC++ 运行库和 AD 扩展。安装时可自由选择目录，需要管理员权限。Altium Designer 本体不包含在安装包中。

## 使用

1. 搜索并选择器件。
2. 在原理图、封装或 3D 页面检查数据。
3. 导出库文件，或点击“放置到 AD”发送到 Altium Designer。

没有安装 AD 时，搜索、预览和独立导出仍可使用；直接放置功能需要 AD 和已安装的扩展。

## 开发

环境：.NET SDK 10.0.201，Windows x64。

```powershell
dotnet restore LCSC2AD.slnx
dotnet build LCSC2AD.slnx --no-restore
dotnet test LCSC2AD.slnx --no-build
dotnet run --project src/Lcsc2Ad.App/Lcsc2Ad.App.csproj
```

构建完整安装包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-installer.ps1
```

发布到公开更新仓库：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-public-release.ps1
```

## 说明

在线器件数据来自嘉立创 EDA 页面接口，仅用于用户主动查询，不进行后台批量抓取，也不绕过登录或验证码。请遵守嘉立创、Altium Designer 及相关数据的许可条款。

## 许可证与版权

CRDITO 为专有软件，版权所有 (c) 2026 AROLLCHEN。完整使用条款见 [LICENSE](LICENSE)，第三方开源组件及其许可证见 [docs/THIRD-PARTY-NOTICES.md](docs/THIRD-PARTY-NOTICES.md)。源码仓库保持私有，安装包和更新元数据仅通过公开的 [CRDITO-Releases](https://github.com/AROLLCHEN/CRDITO-Releases) 分发。CRDITO 与嘉立创、EasyEDA、Altium Designer 及其权利人没有隶属、赞助或背书关系。
