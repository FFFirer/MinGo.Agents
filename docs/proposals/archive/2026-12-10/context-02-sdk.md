# 提案 02：Harness 会话上下文

状态：已归档（2026-12-10）；已实施；契约回归通过。设计基线见 [总提案](../../../context-management-plan.md)。

问题：手动摘要遗漏工具/附件材料、无法计费追踪，普通会话无自动管理。

实施：SessionContextManager 共用于手动/新运行前自动压缩。90% 有效输入阈值，先排除当前输入自身无法容纳的情况。首版保留最近一轮；摘要无工具、包含证据引用和文本附件、通过 middleware 后最终校验。成功且减少占用才替换摘要；失败及取消只追加操作账本。每次模型调用保存 purpose、usage、cost。查询、操作及 SSE 属于 SDK，不依赖 HTTP。SessionOperations 保证互斥，存储 revision 保证提交。

边界：不压缩活动工具循环、不变更待审批/待恢复上下文、不自动重试供应商超限、不重复执行工具。自动开关作用于会话；Core 独立运行仍不摘要。跨阶段临时产物超额由 Core 明确拒绝。

验收：Compress_PersistsSummaryAndUsesItOnNextTurn、Compress_FailurePreservesOriginalContext、Compress_BlocksConcurrentChanges、AutoCompression_RespectsSessionPolicyAndPersistsUsage、Compression_CancellationPreservesHistory、Compression_ChecksMiddlewareAndSerializesEvidence。
