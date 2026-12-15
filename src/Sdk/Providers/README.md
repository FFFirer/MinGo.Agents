# MinGo.Agents.Providers

将不同模型供应商的协议适配为 `Core` 的模型接口，负责认证、模型发现和路由。

仅直接依赖 `Core`。宿主可将适配器注册到 `Harness`，也可以直接交给 `AgentLoop` 使用。
