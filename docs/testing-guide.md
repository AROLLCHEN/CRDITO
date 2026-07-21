# 测试指南

```powershell
dotnet format LCSC2AD.slnx --verify-no-changes --no-restore
dotnet build LCSC2AD.slnx -c Release --no-restore
dotnet test LCSC2AD.slnx -c Release --no-build --no-restore
dotnet list LCSC2AD.slnx package --vulnerable --include-transitive
```

重点测试组：

- Conversion：mm、mil、Y 轴和角度转换。
- Provider：官方响应契约、签名/退避以及本地 EasyEDA/Altium 文件安全边界。
- Core：模型校验、脱敏、差异分类和冲突策略。
- IPC：原子任务、校验和、幂等发布、跳过、历史保留和桥接协议。
- Golden：10 类器件 Manifest 与 SVG 回归。
- AD22：10 类真实 SchLib/PcbLib 保存、关闭、重开和对象计数。

本地导入测试使用运行时临时目录，覆盖中文和空格路径，不读取用户真实库。
