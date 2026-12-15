# MinGo.Agents.Providers.ExtensionsAI

将 Microsoft.Extensions.AI 的 `IChatClient` 适配为 `Core` 的模型接口，工具执行和恢复仍由 Agent 循环负责。

直接依赖 `Core` 和 `Microsoft.Extensions.AI.Abstractions`，可独立于 `Providers` 使用。
