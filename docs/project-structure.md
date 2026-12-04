# MinGo.Agents 项目结构重构设计

## 当前运行路径

Web 的 `turn-stream.js` 通过 `POST /api/sessions/{id}/turns` 读取本次请求的 SSE。Server 的 `AgentApi.StreamAsync` 接入 Harness，Embedded 则直接使用 `AgentRuntime`。两者共享会话准入、预设和 Core 的 `AgentLoop.RunAsync`。模型和工具产生事件，应用保存会话及运行记录。JSON 存储支持重新打开历史会话，以及从已保存的人工审批点继续。工具副作用可能已发生时保留待核对状态。

Server 引用 Harness、Providers 和 Tools。Embedded 引用 Harness 和 Providers。这三个库均引用 Core。Web 通过 HTTP 和 SSE 接入 Server。Web 单独使用 Vite 构建，Server 发布时收集其静态产物。截图中的 AgentResearch 提供目标职责划分，下面的路径以 MinGo 仓库为起点。

## Harness 如何组合执行上下文

宿主提供模型、全局工具、会话存储和工作区工具解析器。Harness 根据会话选择模型和预设，组合历史、场景指令、阶段输入、可用工具及轮数上限，再交给 Core 的 AgentLoop 执行。Core 使用同一组工具向模型声明能力并分派调用。

工具的操作语义由实现维护。例如 WorkspaceTools 负责将文件操作限制在绑定目录中，并在编辑时核对版本。HarnessPreset 使用稳定工具名表达场景权限。Research 和 Coding 共用读取实现，Coding 还允许编辑和检查。每个阶段只能从预设允许且宿主已提供的工具中选择。Research Brief 的撰写阶段工具集为空。没有预设的会话沿用宿主全局工具集。

## 目标模块与源码去向

| 目标目录 | 从哪里迁入或扩展 | 职责与直接依赖 |
| --- | --- | --- |
| src/Sdk/Core | 保留 AgentLoop、Contracts、AgentTool、Usage | 定义模型与工具接口，驱动单轮循环 |
| src/Sdk/Providers | Core/Providers.cs、ProtocolModelProvider.cs 和 Server 中的协议发现逻辑 | 引用 Core。供应商配置选择端点、认证与模型，协议适配器负责请求编码、流式解码和工具调用。凭据保管留在 Server |
| src/Sdk/Harness.Abstractions | 从 HarnessPreset 和运行记录提炼执行契约 | 引用 Core。定义执行配置、版本化快照、审批与存储接口 |
| src/Sdk/Harness | 演进现有 Harness 为可嵌入 SDK | 引用 Harness.Abstractions。模块向 Builder 注册能力，配置编译为计划，会话绑定计划，每次执行产生可取消、可观察的 Run |
| src/Hosting | 从 Harness 分出应用会话目录、运行查询和准入协调 | 引用 Harness 与 Invocation。管理应用标识及公开事件，把本地执行委托给 SDK |
| src/Sdk/Tools | WorkspaceTools、WebTools | 仅引用 Core。实现工作区操作、网页检索和内容读取，分别接收工作区根目录或网络访问配置 |
| src/Invocation、src/Orchestration | 新增完整 Agent 调用契约及跨 Agent 工作流 | Invocation 使用共享契约。Orchestration 仅依赖 Invocation，通过注入的后端提交或查找调用 |
| src/Sdk/Harness.Sqlite | 新增可选 SDK 存储 | 引用 Harness.Abstractions，通过修订号原子更新执行快照。Hosting 单独拥有应用目录和远端调用记录 |
| src/Application/Server、src/Application/Web | 保留现有进程入口和前端构建路径 | Server 装配 Hosting、Providers 和能力模块，提供 HTTP/SSE。Web 按会话交互、请求、事件观察组织现有组件与 JS |

## 迁移进度与验收目标

按依赖顺序交付，每一步都能用现有 Embedded 示例或 Web 入口验证。

1. **迁移已有实现（已拆分项目）。** 从 Core 抽离协议实现，将工作区与网页工具实现移入 Tools，在 Harness 中维护场景约束。同步更新解决方案、示例和依赖注入。验收时用同一模型分别从 Embedded 和 Web 完成一次带工具的对话，检查事件次序、工具白名单、工作区限制及用量记录。
2. **绑定执行计划（已实现预设快照）。** 复用预设注册和线性阶段，保存版本化定义，运行前校验必需工具。Research Brief 的撰写阶段禁用工具，老会话在下一轮解析并保存原预设 ID 对应的定义。
3. **实现运行级恢复与审批（已实现单进程文件版）。** 会话 JSON 原子保存运行、审批修订号、阶段输出、循环上下文和待执行调用。首次决定由会话互斥保护，后续重复提交可读取同一运行状态。SQLite 和跨进程并发控制可作为独立存储扩展。
4. **拆出应用宿主和完整 Agent 后端。** 定义调用与按标识查询契约，分别实现本地 Harness 和远端 HTTP 后端。为独立运行资源增加启动返回 202、按游标订阅、取消和状态查询，兼容现有直接流式提交。验收时浏览器断开后能接回同一运行，远端执行只提交一次，本地可按相同标识查询。
5. **增加跨 Agent 工作流。** 在现有单会话阶段编排之上增加步骤依赖校验、排序、调用标识与步骤快照，再接入委派、计划执行和主管路由策略。验收时环依赖在执行前报错，重启后先查询已提交步骤，已完成步骤不会重复执行。
6. **补齐适配与观察。** 按实际协议补充模型能力矩阵和流式回归样例，再评估新增供应商及 IChatClient 适配。Web 将独立运行的重连、游标和终态查询集中到观察模块。验收时文本增量、工具参数分片和用量能分别还原，公开事件不包含凭据或私有协议续传数据。
