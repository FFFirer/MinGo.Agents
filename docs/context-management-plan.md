# 会话上下文：分阶段提案与验收

日期：2026-12-09。范围：进程内 SDK 与本地单用户应用。实施顺序由 Core 向应用扩展；每阶段完成后记录实际验收。

## 调研依据

- [Codex 窗口状态](https://github.com/openai/codex/blob/main/codex-rs/core/src/session/context_window.rs)：硬限制与压缩阈值分开。
- [Pi 压缩](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/compaction.md)：摘要与近期消息重建请求，工具调用配对，持久历史保留。
- [Pi SDK](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/sdk.md)：会话拥有持久化及压缩状态。
- [OpenCode 压缩](https://github.com/anomalyco/opencode/blob/dev/packages/core/src/session/compaction.ts)：最终请求计量、输入限制、安全余量和压缩用量。
- [OpenCode 配置](https://opencode.ai/docs/config)：自动管理及高级配置分开。

上述链接为调研时 main/dev 分支，不代表固定发布版。参考备份只提供设计依据，不增加运行时依赖。

## 边界

| 层 | 责任 | 不承担 |
| --- | --- | --- |
| Providers | 模型容量、输出参数映射 | 会话摘要和存储 |
| Core | 无副作用计量、投影、发送前检查 | 持久化、自动发起摘要 |
| Harness | 摘要、会话策略、互斥、运行快照、压缩记录 | UI 文案和 HTTP |
| Hosting | 执行生命周期与查询转发 | 第二套预算算法 |
| Server/Web | API 与状态展示、用户设置 | 决定摘要边界、重写历史 |

## 阶段 1 提案：容量与请求预算

保留现有 ModelContextLimits 的构造兼容性；以可选属性补充最大输入、安全余量和最大输出能力。模型能力与默认输出额度分开。Provider 解析额度，Core 计量结果记录有效输入上限。摘要通过内部标记保护，普通用户轮次仍按完整轮次裁剪。已知输入上限贯穿模型协议、发现、运行预算。未知值采用明确标注的应用默认，不推测模型能力。

验收：小窗口、大输出能力、独立输入上限、摘要保护、当前轮次保护、middleware 最终检查；现有契约保持兼容。

## 阶段 2 提案：SDK 会话压缩

新运行前检查基础请求加当前输入，达到有效输入空间的 90% 时自动压缩；SDK 默认开启、可按会话关闭。仅压缩完整历史轮次，首版保留最后一轮。新运行内工具循环和恢复不压缩，不重放副作用。低层 AgentLoop 保留原有完整轮次裁剪，不自行摘要。自动压缩失败保留原历史与运行入口，向调用方报告，停止本次提交；手动操作同样可取消。

复用现有摘要存储；材料包含工具名称/参数/结果及附件可追溯信息。摘要请求无工具，通过 middleware 后再次预算校验。每次压缩保存独立记录，包括原因、状态、调用、用量、前后估算；失败/取消也记录已发生调用。历史消息及旧摘要只在成功且确实减少占用时更新。

验收：持久化重开、下一轮摘要回放、失败原子性、取消、互斥、自动开关、工具与附件材料、middleware 超额、摘要用量。

## 阶段 3 提案：应用与交互

沿用会话上下文面板；默认自动管理。显示“基础上下文估算”，说明不含草稿和运行临时内容。将输入占用与有效输入额度比较；详细系统/工具/消息拆分保持折叠。展示自动管理开关、手动压缩及最近压缩结果。预算选择使用适合小窗口的档位，预算配置留在模型面板。基础快照不伪装精确发送预检。按钮复用全局组件，默认透明无边框。

验收：类型检查和生产构建；HTTP 上下文开关及压缩；会话切换迟到响应隔离、忙时禁用、失败保留草稿；页面与 API 不自行估算。

## 验收记录

各阶段完成后填写，未执行的检查不得标记通过。

- 阶段 1：`dotnet run --project tests/CoreContracts --no-restore` 通过（2026-12-09）；新增 `Budget_RespectsInputCapAndProtectsSummary`，同时通过现有最终 middleware 检查、媒体、持久化与恢复回归。无新增依赖。

- 阶段 2：`dotnet run --project tests/CoreContracts --no-restore` 通过。新增 `AutoCompression_RespectsSessionPolicyAndPersistsUsage`、`Compression_CancellationPreservesHistory`、`Compression_ChecksMiddlewareAndSerializesEvidence`。手动压缩失败仍保留原消息及摘要，但会增加操作记录及 revision；应用不能把失败理解为“完全没有发生调用”。会话层停止静默裁剪，Core 的低层裁剪通过 AllowHistoryTrimming 保留兼容。

## 配置与兼容决策

不增加五套预算对象；ModelContextLimits 保持两个位置参数，额外能力使用可选属性。模型的 MaxOutputTokens 只限制能力，默认请求额度单独解析。普通用户只使用自动开关和手动压缩，容量覆盖放在模型选择面板。会话预算 null 继续表示继承提供商默认，接受运行时冻结；不在本次引入默认值迁移。PreserveInContext 写入检查点，避免恢复后摘要保护丢失。

低层 Core 的 AllowHistoryTrimming 默认 true 保留兼容；Harness 设置 false，压缩失败或仍放不下则明确返回，不静默删除近期消息。媒体采用独立固定估值（图片 1500、PDF 2000），不按 Base64 长度换算；不是 token 上界。

## 阶段提案索引（已于 2026-12-10 归档）

- [01 Core/Providers](proposals/archive/2026-12-10/context-01-core.md)
- [02 Harness/SDK](proposals/archive/2026-12-10/context-02-sdk.md)
- [03 应用层](proposals/archive/2026-12-10/context-03-application.md)

## 最终验收（2026-12-09）

| 阶段 | 结果 | 证据 |
| --- | --- | --- |
| 01 Core/Providers | 通过 | Budget_RespectsInputCapAndProtectsSummary；现有 ContextContracts 最终 middleware、当前轮次保护、媒体预算回归 |
| 02 Harness/SDK | 通过 | AutoCompression_RespectsSessionPolicyAndPersistsUsage、Compression_CancellationPreservesHistory、Compression_ChecksMiddlewareAndSerializesEvidence、AutoCompression_StopsOnFailureAndSkipsOversizedCurrentInput；原摘要持久化/互斥回归 |
| 03 API | 通过 | ContextHttpSmoke.ps1：策略保存/重启/缺字段 400、有效输入上限、空压缩 400、上游失败 502 且保留历史和账本、待恢复配置 409、工具结果分页及隔离 |
| 03 Web | 通过 | npm --prefix src/Application/Web run build：tsc 与 Vite 生产构建；浏览器自动开关实际保存、压缩忙时禁用、失败保留草稿；1258px/390px 无横向溢出；操作按钮 computed border 0px |
| 补丁 | 通过 | git diff --check |

最终 CoreContracts 命令退出 0，输出包括内存/JSON/SQLite 存储、Hosting、Invocation、Workflow 通过。生产 Server 发布通过。测试使用脚本模型和离线失败端点，未调用真实付费模型；不据此宣称摘要语义质量或供应商真实 token 估算精度已验收。所有工具循环内部压缩和上游重试均仍属于 backlog。

本地浏览器截图位于 `.artifacts-agent/context-desktop.png`、`.artifacts-agent/context-mobile.png`，不提交生成产物。验收服务和浏览器已关闭。

SDK 使用方式：低层使用 AgentLoopOptions.AllowHistoryTrimming 决定是否裁剪；会话层调用 ConfigureAutoContextAsync、CompressContextAsync、GetContextAsync。自动开关为会话级，与模型偏好分开。ContextOperations 单独保存摘要调用，不计作普通 run；UsageQueries 将其纳入 tokens、cost 和 requests 汇总，单独计数 compactions。
