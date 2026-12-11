# 提案 01：Core 与 Providers

状态：已归档（2026-12-10）；已实施；契约回归通过。设计基线见 [总提案](../../../context-management-plan.md)。

问题：模型最大输出被当作默认预留；输入能力未传播；摘要可被裁剪。

实施：保留公开构造兼容，添加可选输入/输出能力及余量。Providers 将能力解析为运行默认，Core Resolve 保留硬限制。工具定义、消息、调用和媒体统一计量；最终 middleware 检查保持。保护标记保存在检查点。PreparedModelProvider 作为可复用的最终发送准备适配器公开。

边界：Core 无存储、无摘要模型调用、不加载目录或网络计数。未知窗口使用应用默认并标明来源。低层宿主自行选择轮次裁剪。

验收：Budget_RespectsInputCapAndProtectsSummary；现有 ContextContracts 和 MultimodalContracts。命令：dotnet run --project tests/CoreContracts --no-restore。
