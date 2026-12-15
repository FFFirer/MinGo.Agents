# MinGo.Agents.Harness

负责会话管理、运行控制、人工交互和检查点恢复。应用可以直接嵌入 `AgentRuntime`，也可以通过 `Hosting` 在后台运行。

直接依赖 `Harness.Abstractions`，通过它使用 `Core`。内置内存和 JSON 存储，可选接入 `Harness.Sqlite`。
