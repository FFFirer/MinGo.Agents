# 输出预留、压缩阈值与图标刷新调研

调研日期：2026-12-10。以下为当日公开 main/dev 源码，默认值可能随版本变化。本文将已核实机制与本项目决策分开。

## 概念与时序

模型最大输出是能力上限；请求输出额度是本次发送的 max_tokens/max_completion_tokens/max_output_tokens；压缩余量是提前整理历史的触发空间；已用上下文是当前实际要发送的历史与指令。预留不代表实际生成，更不能作为已用量累加。

典型时序：准备请求（system、tools、历史、当前输入）→检查压缩阈值→必要时摘要重建→确定实际输出额度→发送→记录实际 usage 和输出→下一次准备时重新计算。工具结果也会增加下一次输入。只有实际输出进入历史，并不意味着可以忽略这次请求的输入加允许输出限制；若网关按二者之和预检，等输出完成才处理已经来不及。

## Codex：提前阈值与可用窗口

[模型元数据](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/openai_models.rs)中 resolved_context_window、usable_context_window 和 auto_compact_token_limit 含义独立。可用窗口按配置比例计算，为系统、工具和输出留空间；自动阈值在已知窗口时不超过 90%。[窗口状态](https://github.com/openai/codex/blob/main/codex-rs/core/src/session/context_window.rs)另外保留全窗口保护。

借鉴：压缩阈值是提前触发点；不能由此推断 Codex 为每次请求固定扣除模型最大输出，也不能把 90% 当成实际输出额度。

## Pi：压缩 reserve 与请求 maxTokens 分开

[压缩文档](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/compaction.md)明确 reserveTokens 仅决定何时开始压缩，默认 16384；不是每次一定输出这么多。

[请求参数计算](https://github.com/earendil-works/pi/blob/main/packages/ai/src/api/simple-options.ts)将调用者额度或模型输出能力按当前输入、窗口和计量余量缩小。代码对兼容网关预检差异留有余量。[Chat 适配器](https://github.com/earendil-works/pi/blob/main/packages/ai/src/api/openai-completions.ts)再按兼容性选择 max_tokens 或 max_completion_tokens。

借鉴：保留适量输入空间，也可以缩减输出额度；模型最大输出只是初始上限，不能无条件从小会话窗口里全部扣掉。

## OpenCode：buffer 与动态 outputLimit

[压缩服务](https://github.com/anomalyco/opencode/blob/dev/packages/core/src/session/compaction.ts)的 buffer 控制压缩提前量，默认保留窗口约 15%，较大窗口至少 16K；小窗口会自适应，不接受把空间全部占完的 buffer。[请求组装](https://github.com/anomalyco/opencode/blob/dev/packages/core/src/session/model-request.ts)的 outputLimit 根据模型输出能力和输入后剩余空间确定。输入估算有额外误差裕量，普通请求还有窗口余量。

借鉴：压缩触发和请求输出限制不是同一个参数。缩输出不是万能兜底，最低输出需求、推理预算和不可压缩的当前输入仍可能要求明确拒绝。

## 对 MinGo 的具体修正

原问题在前端：创建会话和更改档位时，把模型 maxOutputTokens=64000 当默认请求输出。选择 64000 会得到 min(64000,63999)=63999，扣除安全余量后 InputLimit=0。该问题发生在发请求前，与实际回答长度无关。

应用现在只传 contextTokens，由 SDK ConfigureContextWindowAsync 在会话互斥范围内选择输出额度：不高于提供商默认额度，且不超过所选窗口四分之一。当前默认提供商通常上限 4096；能力较小的模型继续受其限制。高级调用者仍能显式指定输出，校验会拒绝没有可用输入空间的配置。新建和已有会话使用相同路径。这里是保守的最小修复，没有声称完整照搬任一开源实现。

示例（十进制 K）：64K 会话、4,096 输出额度、2,048 安全余量，输入额度 57,856；压缩触发仍为该输入额度约 90%。如果希望“64K”专指输入上限，须另行更改配置语义和 UI 名称，让输出受物理模型窗口约束；本次不静默更改既有“输入输出总预算”语义。

既有错误会话不会被后台擅自改写。重新选择一次 64K 会保存修正额度；旧预算输入额度为 0 时界面显示“预算无效”，不再通过除以 1 产生 8900%。

## 上下文图标闪烁

renderComponent 在每个流式更新时替换 props 对象。组件 effect 直接读取 props，导致即使会话 ID/版本/忙碌状态没变，也可能清空快照并请求。忙碌状态和版本变化也会先清空，图标在数值、读取中与进度条消失之间切换。

修正：用带字段比较的 memo 只订阅会话 ID、revision、busy；请求在 untrack 中启动；同会话刷新保留旧快照直到新结果到达。只有切换会话清空，并继续用 generation 隔离迟到响应。轮询仍只在面板展开时执行。

## 验收

- WindowSelection_DoesNotReserveModelMaximumOutput：输出能力 64K 的模型选择 8K/16K/64K/1M，短消息实际完成，发送额度与 SDK 选择一致；近乎占满窗口的显式输出配置被拒绝。
- ContextHttpSmoke.ps1：相同窗口组合通过 API 保存并获得正数输入额度；64K/63999 被拒绝。
- 图标刷新浏览器夹具：使用可控慢请求和连续 props 更新，验证同会话刷新不移除图标、文本增量不额外请求、会话切换不显示旧快照。已通过：20 次流式 props 更新后 calls=1；busy 刷新挂起时图标保持 2%；完成刷新挂起时保持 3%；切换会话后丢弃旧响应并更新到 11%。

最终命令结果：`dotnet run --project tests/CoreContracts --no-restore`、Server publish、`pwsh -NoProfile -File tests/ContextHttpSmoke.ps1`、`npm --prefix src/Application/Web run build` 均通过。浏览器使用隔离组件与可控响应，不调用真实付费模型。

后续候选：按最终请求输入动态缩放输出额度（同时满足推理预算和最低输出需求），以及用同路由有效 usage 校准估算；这些不属于本次最小修复。当前实现仍使用已解析的固定单次输出额度和提前压缩阈值。

## 摘要截断修正（2026-12-10）

真实会话记录显示摘要输出达到 1024 且 finish_reason=length，输入预算并未超额。已取消固定1024上限；摘要额度独立解析，受模型输出能力和会话窗口一半约束。首次额度最多4096，截断时提高额度，最多重试一次；仍放不下输入或达到能力限制时停止。首轮按实际预算缩小材料分块，重试保持相同材料和上一份完整摘要，绝不携带被截断的摘要。

每次尝试独立记录用量、结束原因及状态 truncated。连续截断使用 summary_output_truncated，手动接口返回具体错误，自动失败及最近操作界面展示“摘要被输出上限截断”。失败继续保留原消息及摘要。

验收：Compression_TruncationRetriesOnceAndPreservesHistory 覆盖2048→4000额度增加、同材料重试、成功提交、连续失败停止、两次用量、历史保留。CoreContracts、前端类型检查与构建通过；未重新调用用户真实模型。
