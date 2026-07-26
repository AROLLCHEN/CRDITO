# Altium 原子桥接

`altium/LCSC2ADBridge/LCSC2ADBridge.PrjScr` 是正式导入脚本入口。桌面程序将统一模型写入 UTF-16LE `altium-bridge.tsv`，同时生成 SHA-256 `checksum.json`；脚本不直接领取目录，而是调用安装在 `%LOCALAPPDATA%\LCSC2AD\bridge` 的 `Lcsc2Ad.BridgeHost.exe`。

处理顺序：

1. BridgeHost 以目录重命名方式把最早的 `pending` 任务领取到 `processing`。
2. BridgeHost 核对文件集合和每个 SHA-256；损坏任务直接写入失败回执并移到 `failed`。
3. DelphiScript 读取桥接记录，在任务内 `library-output` 暂存目录创建同名 SchLib/PcbLib，并建立 PCB implementation 链接。
4. BridgeHost 使用捆绑的 npnp 读取暂存库，把器件追加或替换到 `%LOCALAPPDATA%\LCSC2AD\libraries\LCSC2AD.SchLib/PcbLib`，重新解析校验后再替换固定库对。
5. DelphiScript 把固定 SchLib/PcbLib 各加入当前本地工程一次；后续器件继续写入同一库，不增加工程库条目。
6. 任一步失败时，任务进入 `failed`；合并失败会回滚原有固定库对。

桥接 schema 2.0 支持多单元符号、引脚方向/电气类型、线/矩形、SMT/THT/NPTH、圆孔/长槽、焊盘旋转、顶层丝印和参数。直接放置会登记固定库对并更新当前工程；普通预览和独立导出不修改工程。
