# Altium 原子桥接

`altium/LCSC2ADBridge/LCSC2ADBridge.PrjScr` 是正式导入脚本入口。桌面程序将统一模型写入 UTF-16LE `altium-bridge.tsv`，同时生成 SHA-256 `checksum.json`；脚本不直接领取目录，而是调用安装在 `%LOCALAPPDATA%\LCSC2AD\bridge` 的 `Lcsc2Ad.BridgeHost.exe`。

处理顺序：

1. BridgeHost 以目录重命名方式把最早的 `pending` 任务领取到 `processing`。
2. BridgeHost 核对文件集合和每个 SHA-256；损坏任务直接写入失败回执并移到 `failed`。
3. DelphiScript 读取桥接记录，在任务内 `library-output` 暂存目录创建同名 SchLib/PcbLib，并建立 PCB implementation 链接。
4. BridgeHost 从已校验载荷读取目标根目录、设计项 ID 和内容哈希，将整个暂存目录一次性发布为 `<DesignItemId>_<hash8>`，再写 `result.json` 并移动到 `completed`。
5. 任一步失败时，任务进入 `failed`；不会发布半套库，也不会静默覆盖已有版本。

桥接 schema 2.0 支持多单元符号、引脚方向/电气类型、线/矩形、SMT/THT/NPTH、圆孔/长槽、焊盘旋转、顶层丝印和参数。脚本只创建或更新库文件，不修改当前工程。
