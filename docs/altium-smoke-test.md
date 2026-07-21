# Altium 脚本与工程验证

本机已发现 Altium Designer 22.7.1.60，路径为 `D:\Dev_Software\Altium\AD22\X2.EXE`。

1. 启动 Altium Designer。
2. 选择 **File → Open Project**，打开 `altium\HelloLCSC2AD\LCSC2AD.PrjScr`。
3. 选择 **File → Run Script**。
4. 在项目 `LCSC2AD` 下选择 `HelloLCSC2AD.pas` 的 `HelloLCSC2AD` 过程。
5. 点击 **OK**。
6. 预期出现：`Hello from LCSC2AD. The script bridge is installed correctly.`

若项目文件因 Altium 版本差异无法加载，可先通过 **File → New → Project → Script Project** 建立空项目，再将 `HelloLCSC2AD.pas` 添加到项目；也可在 **File → Run Script** 中直接浏览该 `.pas` 文件。官方文档确认 DelphiScript 单元可通过 Run Script 执行。

人工验收记录模板：

```text
Altium version:
Script project opened: Yes/No
Procedure visible: Yes/No
Message displayed: Yes/No
Elapsed time:
Error text/code:
Tester/date:
```

2026-07-19 已实际执行 GUI 验证，并进一步完成真实 SchLib/PcbLib 生成与重开、SchDoc 放置、ECO、PCB 网络映射和完整 DRC。最终 DRC 为 0 警告、0 违规，机器可读结果见 `docs/ad-validation-report.md`。
