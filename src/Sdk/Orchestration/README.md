# MinGo.Agents.Orchestration

负责多步骤工作流的依赖排序、结果传递和路由。

仅直接依赖 `Invocation`。宿主注入调用后端和工作流存储，编排层无需直接依赖 `Harness` 或 `Hosting`。
