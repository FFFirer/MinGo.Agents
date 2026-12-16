# MinGo.Agents SDK

MinGo.Agents 是面向 .NET 10 的 Agent SDK。应用通过 `Hosting` 托管运行，或直接使用 `Harness` 管理会话。`Harness` 通过 `Harness.Abstractions` 依赖 `Core`，可选用 `Harness.Sqlite` 持久化会话。

`Providers`、`Providers.ExtensionsAI` 和 `Tools` 基于 `Core` 接入模型和工具。`Orchestration` 通过 `Invocation` 编排 Agent 调用，`Hosting` 提供本地调用后端。

[Skills](Skills/README.md) 提供可选的内联技能来源，宿主通过 `HarnessOptions` 注册。
