---
name: CRDITO
description: Windows WPF 经典桌面选料工作台
colors:
  accent: "#165EB7"
  accent-hover: "#0D519F"
  accent-pressed: "#0B4588"
  accent-foreground: "#FFFFFF"
  window: "#EDF1F6"
  surface: "#FFFFFF"
  surface-alt: "#F5F7FA"
  input: "#FFFFFF"
  text: "#182535"
  muted: "#526479"
  border: "#CDD6E1"
  control-border: "#BAC7D7"
  grid-header: "#F2F5F9"
  hover: "#EAF0F7"
  selection: "#D9EAFF"
  disabled-text: "#738196"
  disabled-surface: "#EDF1F5"
  success: "#17734E"
  warning: "#995900"
  error: "#B4232F"
typography:
  model:
    fontFamily: "Segoe UI, Microsoft YaHei UI"
    fontSize: "20px"
    fontWeight: 600
  window-heading:
    fontFamily: "Segoe UI, Microsoft YaHei UI"
    fontSize: "18px"
    fontWeight: 600
  compact-model:
    fontFamily: "Segoe UI, Microsoft YaHei UI"
    fontSize: "15px"
    fontWeight: 600
  section:
    fontFamily: "Segoe UI, Microsoft YaHei UI"
    fontSize: "14px"
    fontWeight: 600
  body:
    fontFamily: "Segoe UI, Microsoft YaHei UI"
    fontSize: "13px"
    fontWeight: 400
  label:
    fontFamily: "Segoe UI, Microsoft YaHei UI"
    fontSize: "12px"
    fontWeight: 400
rounded:
  control: "4px"
  panel: "7px"
  notice: "10px"
spacing:
  workspace-inset: "12px"
  command-x: "14px"
  command-y: "10px"
components:
  button-primary:
    backgroundColor: "{colors.accent}"
    textColor: "{colors.accent-foreground}"
    rounded: "{rounded.control}"
    padding: "4px 12px"
  button-primary-hover:
    backgroundColor: "{colors.accent-hover}"
  button-primary-pressed:
    backgroundColor: "{colors.accent-pressed}"
  button:
    backgroundColor: "{colors.input}"
    textColor: "{colors.text}"
    rounded: "{rounded.control}"
    padding: "4px 12px"
  button-quiet:
    textColor: "{colors.text}"
    rounded: "{rounded.control}"
    padding: "4px 9px"
  button-disabled:
    backgroundColor: "{colors.disabled-surface}"
    textColor: "{colors.disabled-text}"
  text-box:
    backgroundColor: "{colors.input}"
    textColor: "{colors.text}"
    rounded: "{rounded.control}"
    padding: "4px 8px"
  view-selector:
    textColor: "{colors.muted}"
    height: "38px"
    padding: "0 13px"
  view-selector-selected:
    textColor: "{colors.accent}"
  result-row-selected:
    backgroundColor: "{colors.selection}"
    textColor: "{colors.text}"
    height: "36px"
  placement-names:
    textColor: "{colors.muted}"
    height: "32px"
  compact-switch:
    backgroundColor: "{colors.surface}"
    width: "24px"
    height: "14px"
  compact-switch-on:
    backgroundColor: "{colors.accent}"
---

# Design System: CRDITO

## Overview

**Creative North Star: "经典桌面选料台"**

沿用 Altium Designer、OrCAD Capture 和 Visual Studio 的桌面操作习惯。搜索框在结果表上方，当前型号在预览上方。选中一行后，工程师可以对照四幅图，再从底栏确认符号、封装和操作目标。

轻量窗口靠近 CAD 时，列表和预览改为上下排列。空间不足先收起重复信息，保留当前型号、预览切换、封装名和主操作。

**Key Characteristics:**

- 冷灰底衬托工作面，细线分隔固定区域。
- 型号用半粗体，库存和单价右对齐。
- 所选 CAD、连接状态和当前操作都有文字说明。

## Colors

浅色主题用工程蓝标记操作与选择，深色主题提高蓝色明度并反转主按钮文字。前置色值取自 `Themes/Light.xaml`，运行时通过 `BaseStyles.xaml` 的动态画刷切换至 `Dark.xaml` 或用户配色。

| 用途 | 浅色 | 深色 |
| --- | --- | --- |
| 主操作 / 按钮文字 | #165EB7 / #FFFFFF | #85BEFF / #0A1D39 |
| 窗口 / 面板 | #EDF1F6 / #FFFFFF | #121820 / #1C2430 |
| 正文 / 辅助信息 | #182535 / #526479 | #F0F4FA / #B0BDCC |
| 悬停 / 选中 | #EAF0F7 / #D9EAFF | #29384C / #1C4168 |
| 成功 / 警告 / 错误 | #17734E / #995900 / #B4232F | #58D5AE / #F1B75C / #FF8999 |

**The Selection Rule.** 整行底色标记当前器件，蓝色底线标记当前视图。键盘焦点独立显示，不能替代选中状态。

## Typography

Segoe UI，中文回退到 Microsoft YaHei UI。文档中的 px 对应 WPF 逻辑单位 DIP，按系统 DPI 缩放。尺寸按字级固定，行高由控件布局决定。

- 当前型号：标准 20、轻量 15，均为 SemiBold。窗口标题 18、分节标题 14，同用 SemiBold。
- 菜单、表格和参数正文 13，来源与状态辅助信息 12。标准搜索输入为 14。
- 库存与单价使用等宽数字，列头与数值对齐。名称优先保留开头，末尾用省略号。

## Layout

- **标准窗口**：最小 840 × 520，客户区不足 1000 × 576 时等比缩放。顶栏高 48，来源栏宽 64。工作区外边距 10，列表和预览之间留 8 可拖动。列表默认取可分配宽度的 41%，自动宽度限制在 352–660，并为预览留出 560。
- **预览**：实物、原理图、PCB 封装、3D 模型按阅读顺序等分两行两列。预览区宽度达到 824 时可并排打开 264 宽的参数栏；窄窗用完整的参数视图。
- **轻量窗口**：最小 380 × 500，客户区不足 374 × 458 时等比缩放。列表和预览之间的 6 高分隔条可拖动。预览最小高度在 156–174 间调整。工作区高度不足 536 时收起列表标题和重复信息，视角按钮改为菜单，列表最少留 56。
- **辅助窗口**：库管理按导航、表格、详情分栏。筛选、导出和设置使用固定操作栏，长内容在栏内滚动。共享工作区内边距为 12，操作栏左右 14、上下 10。

## Elevation & Depth

面板和表格以底色、1 DIP 分隔线区分层次，不投影。加载遮罩只覆盖相关内容。浮动通知单独使用向下 3 DIP、模糊半径 16、透明度 18% 的黑色投影，避免与背后的工作面混在一起。

## Shapes

共享控件圆角 4，工作面板 7，通知 10。预览内部用直线分格。按钮与视图项采用 2 DIP 键盘焦点框，向外延伸，不改变控件尺寸；文本框用 2 DIP 蓝色底线。

## Components

- **搜索与结果**：Ctrl+F 聚焦搜索，向下键进入结果。标准搜索框左右预留 36、32 给查找与清除。普通输入框内边距左右 8、上下 4，悬停时加深边框。表头至少高 34，标准结果行高 36，单选整行。未选中时右侧提示如何进入预览。
- **窄列表**：显示制造商型号时，表格按 140 DIP 估算型号所需宽度。空间不足时先隐藏单价，再隐藏库存；拉宽后按用户原有列设置恢复。
- **视图选择**：标准视图栏高 38，依次为四视图、实物、原理图、PCB 封装、3D 模型、参数。项左右留 13，悬停变底色，选中出现 3 DIP 蓝线。系统允许动画时蓝线用 150 ms 淡入。放大复用原画布，Esc 先收起并排参数，再恢复四视图。轻量窗口直接切换四个单图页。
- **放置栏**：两种窗口共用 `PlacementNames`，显示 `PlacementSymbol` 和 `PlacementPattern.Name`。封装框输入只筛选，单击或 Enter 确认，Esc 取消。标准窗口顶部显示 AD / Cadence 和连接信息，轻量窗口合并为带状态点的文字按钮。
- **轻量 AD 显示选项**：位号、注释、引脚可分别开关，也可同时开启。轨道 24 × 14，圆形滑块直径 8；关闭时滑块靠左，开启时靠右、轨道变蓝。含文字的点击区最小高度 26。
- **按钮**：常规最小高度 32，左右内边距 12、上下 4，弱化按钮左右 9、底色透明。普通按钮悬停和按下分别用悬停色和选中色，主按钮用两级加深的工程蓝。禁用时文字变灰。主操作靠右，标准最小宽度 138、轻量 108；加载符号、生成封装和放置时就地更新按钮文字。
- **状态与通知**：加载中、缺少模型和校验失败分别说明。局部状态随对应预览显示；浮动通知可复制或关闭，长消息在正文区滚动。

## Do's and Don'ts

### Do:

- **Do** 在 36 DIP 的结果行中保留整行选中效果，长型号截断时提供完整提示。
- **Do** 让放置栏显示实际采用的符号与封装名，未连接时把主操作改为导出当前器件。
- **Do** 在轻量工作区高度不足 536 DIP 时优先保留预览与固定底栏。

### Don't:

- **Don't** 用结果表的封装描述替代放置栏中的封装名。
- **Don't** 将工程图层改成界面主题色，也不要用连接绿代替“已连接”文字。
- **Don't** 让单件导出改动批量清单，或让切换视图触发放置。
