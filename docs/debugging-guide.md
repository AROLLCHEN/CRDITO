# 调试指南

## 本地模型

- `E_MODEL_AUTH_REQUIRED`：在导入对话框确认文件由用户主动导出或已获授权。
- `E_MODEL_PARSE`：错误会指出 JSON 行/字节或具体 `shape[index]`；先在文本编辑器确认 `head` 和 `shape`。
- `E_MODEL_FORMAT_UNSUPPORTED`：选择了错误文档类型，或模型包含当前统一模型无法无损表达的图元。
- `E_VALIDATE_PIN_PAD_MISMATCH`：比较符号引脚编号与非机械焊盘编号；机械孔应使用 HOLE 或 NPTH。
- 尺寸放大 25.4 倍：确认源文件确为 EasyEDA 标准版，而不是其他 JSON 方言。

## 冲突与任务

- `E_IMPORT_BREAKING_CHANGE`：引脚映射或编号集合变化；查看差异后才能批准覆盖。
- `E_IMPORT_METADATA_ONLY_GRAPHICS`：仅元数据策略检测到图形变化，应选择新版本或覆盖。
- `E_JOB_CHECKSUM_MISMATCH`：任务文件被修改；失败任务保留在 `jobs\failed`，不要手工移回 pending。

## Altium

- `E_AD_LIBRARY_SAVE`：检查库根目录权限和其他 AD 实例的文件占用。
- 保存后对象丢失：检查 Robot 注册、`CurrentComponent` 设置时机和 PreProcess/PostProcess；必须以重开后的计数为准。
- 脚本阶段错误：查看 `%LOCALAPPDATA%\LCSC2AD\logs\altium-script.log` 的 `CurrentPhase`。

## API

401/403 检查 UTC 时间、nonce、参数排序与签名；429 检查防抖、缓存和服务器重试时间。日志只保留脱敏错误，不输出 Key、Secret 或 Authorization Header。
