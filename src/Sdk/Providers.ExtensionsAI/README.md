# MinGo.Agents.Providers.ExtensionsAI

将 Microsoft.Extensions.AI 与 MinGo Core 双向适配，工具执行和恢复仍由调用方循环负责：

- `ChatClientModelProvider`（`IChatClient` → `IModelProvider`）：把外部 `IChatClient` 借入 MinGo 循环；工具只以不可执行 `AIFunctionDeclaration` 暴露，由 Core 执行并经相同 CallId 的 `FunctionResultContent` 回传。默认借用客户端，`ownsClient: true` 时 Dispose 释放一次。
- `ModelProviderChatClient`（`IModelProvider` → `IChatClient`）：把 MinGo 模型提供器包装为无状态 `IChatClient`，供 MAF `ChatClientAgent` 等使用；映射指令/系统消息、消息、工具声明、附件、输出预算与推理档位，输出文本增量、函数调用、usage、响应模型/ID 和结束原因。适配器不执行工具，不回放私有推理或会话续传；提供者生命周期归宿主。
- `AgentToolExtensions`：`ToAIFunction` 把 `AgentTool` 转为可调用 `AIFunction`（JSON 对象参数 → `AIFunctionArguments`，取消透传，文本/JSON 结果归一）；`ToAIFunctionDeclaration` 只生成不可执行声明；`AIFunction.ToAgentTool` 把 `AIFunction` 包装为 MinGo `AgentTool`（标准语义、修订 `"1"`），由 MinGo 循环执行。

工具执行权约束：MinGo 循环拥有工具执行权时，对外只暴露 `AIFunctionDeclaration`（`ToAIFunctionDeclaration` / `AIFunction.AsDeclarationOnly()`），或禁用宿主的 `FunctionInvokingChatClient`；不要把可调用 `AIFunction` 接到会重复执行工具的外部循环。

直接依赖 `Core` 和 `Microsoft.Extensions.AI.Abstractions`，可独立于 `Providers` 使用。
