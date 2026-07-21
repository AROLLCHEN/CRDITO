# 坐标转换

内部单位固定为 `1 unit = 1 μm`，所有转换使用 `MidpointRounding.AwayFromZero`，二维舍入误差不超过 1 μm。

EasyEDA 标准格式的 PCB 数值以 10 mil 为基本单位，因此：

```text
internalX = round((sourceX - originX) × 10 × 25.4)
internalY = round(-(sourceY - originY) × 10 × 25.4)
lengthUm  = round(sourceLength × 10 × 25.4)
```

Y 轴取反是因为 EasyEDA 画布原点位于左上角，而统一模型使用向上为正。符号引脚方向从实际 `h`/`v` 路径推导，不根据显示截图猜测。角度归一化到 `[0, 360)`；孔径字段按官方格式从半径转换为直径，槽孔长度独立保留。

基础 mm、mil、角度转换位于 `Lcsc2Ad.ModelConversion.CoordinateConverter`，EasyEDA 图元转换位于 `LocalEasyEdaExportProvider`，UI 和 DelphiScript 不包含源坐标换算逻辑。
