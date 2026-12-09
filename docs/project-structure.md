# MinGo.Agents 项目结构重构设计

本文保留原设计及迁移过程。2026-12-08 的实际项目依赖、接口变更和验证结果以[核心实现重构说明](core-refactoring.md)为准。

## 当前运行路径

Web 提交消息或审批后，通过 `turn-stream.js` 订阅执行事件。Server 的 `TurnExecutions` 独立驱动 Harness，SSE 断开后继续执行，刷新时可以重新订阅。执行和事件回放依赖当前服务进程。Embedded 直接使用 `AgentRuntime`。两者共享会话准入、预设和 Core 的 `AgentLoop.RunAsync`。模型和工具产生事件，应用保存会话及运行记录。JSON 存储支持重新打开历史会话，以及从已保存的人工审批点继续。工具副作用可能已发生时保留待核对状态。

Server 引用 Harness、Providers 和 Tools。Embedded 引用 Harness 和 Providers。这三个库均引用 Core。Web 通过 HTTP 和 SSE 接入 Server。Web 单独使用 Vite 构建，Server 发布时收集其静态产物。截图中的 AgentResearch 提供目标职责划分，下面的路径以 MinGo 仓库为起点。

## Harness 如何组合执行上下文

宿主提供模型、全局工具、会话存储和工作区工具解析器。Harness 根据会话选择模型和预设，组合历史、场景指令、阶段输入、可用工具及轮数上限，再交给 Core 的 AgentLoop 执行。Core 使用同一组工具向模型声明能力并分派调用。

工具的操作语义由实现维护。例如 WorkspaceTools 负责将文件操作限制在绑定目录中，并在编辑时核对版本。HarnessDefinition 使用稳定工具名表达场景权限。Research 和 Coding 共用读取实现，Coding 还允许编辑和检查。每个阶段只能从预设允许且宿主已提供的工具中选择。Research Brief 的撰写阶段工具集为空。所有会话绑定 Harness，只能调用执行计划允许且全局可用的工具。

## 循环的数据与职责边界

`AgentLoop(provider, model)` 在构造时接收固定依赖；`RunAsync(input, options, actions, resume, ct)` 只声明执行所需的输入与控制。可选部分使用默认值，不要求调用方构造空对象。

| 类型 | 用途 |
| --- | --- |
| `AgentLoopInput` | 消息、可用工具及供应商会话关联所需的 SessionId |
| `AgentLoopOptions` | 工具轮数、预算策略与推理强度 |
| `AgentLoopActions` | 检查点保存、审批判断与读取追加指令等外部行为 |
| `AgentLoopResume` | 恢复检查点及其首个待执行工具的可选审批决定；null 决定表示恢复时重新判断审批 |
| `ToolContinuation` / `AgentLoopResult` | 可恢复进度与最终结果状态 |
| `AgentLoopEvent` | 循环产生的执行事实，不携带 RunId、StageId |
| `AgentEvent` | Harness 包装后对外发布的事件，补充运行和阶段标识 |

RunId、StageId、计价不再作为参数传入循环。Harness 在发布事件及保存模型、工具记录时补充阶段归属并计价，包括检查点、暂停和中断保存路径。SessionId 保留在输入中，因为 Providers 使用它维持上游会话关联。取消令牌仍作为显式控制参数传递。

这是 SDK 接口变更：直接使用旧 `AgentLoop.RunAsync` 的调用方需迁移到上述契约；应用侧 `AgentRuntime` 的事件接口保持原有格式。

## 目标模块与源码去向

| 目标目录 | 从哪里迁入或扩展 | 职责与直接依赖 |
| --- | --- | --- |
| src/Sdk/Core | 保留 AgentLoop、Contracts、AgentTool、Usage | 定义模型与工具接口，驱动单轮循环 |
| src/Sdk/Providers | Core/Providers.cs、ProtocolModelProvider.cs 和 Server 中的协议发现逻辑 | 引用 Core。供应商配置选择端点、认证与模型，协议适配器负责请求编码、流式解码和工具调用。凭据保管留在 Server |
| src/Sdk/Harness.Abstractions | 从 HarnessDefinition 和运行记录提炼执行契约 | 引用 Core。定义执行配置、版本化快照、审批与存储接口 |
| src/Sdk/Harness | 演进现有 Harness 为可嵌入 SDK | 引用 Harness.Abstractions。模块向 Builder 注册能力，配置编译为计划，会话绑定计划，每次执行产生可取消、可观察的 Run |
| src/Hosting | 从 Harness 分出应用会话目录、运行查询和准入协调 | 引用 Harness 与 Invocation。管理应用标识及公开事件，把本地执行委托给 SDK |
| src/Sdk/Tools | WorkspaceTools、WebTools | 仅引用 Core。实现工作区操作、网页检索和内容读取，分别接收工作区根目录或网络访问配置 |
| src/Invocation、src/Orchestration | 新增完整 Agent 调用契约及跨 Agent 工作流 | Invocation 使用共享契约。Orchestration 仅依赖 Invocation，通过注入的后端提交或查找调用 |
| src/Sdk/Harness.Sqlite | 新增可选 SDK 存储 | 引用 Harness.Abstractions，通过修订号原子更新执行快照。Hosting 单独拥有应用目录和远端调用记录 |
| src/Application/Server、src/Application/Web | 保留现有进程入口和前端构建路径 | Server 装配 Hosting、Providers 和能力模块，提供 HTTP/SSE。Web 使用 SolidJS、TypeScript 和 daisyUI，按 Layout、独立页面、共享组件、请求与事件观察组织代码 |

## 提案：提供商连接认证

每次模型发现、探测或推理先解析连接端点，再校验其来源、解析凭据并应用认证。SDK 的 `ConnectionAuthentication` 统一执行这些步骤，`ICredentialResolver` 由宿主实现。解析请求使用连接 ID、账号作用域和凭据槽位。SDK 调用方可以通过 `ProviderDirectory.CreateAuthenticated` 和 `DiscoverAuthenticatedAsync` 使用该机制。

Server 继续使用现有加密凭据文件及作用域映射。已保存连接在每次推理请求前解析凭据，轮换同一作用域内的密钥会在下一次请求生效。刷新任务使用本次获取的密钥，发布快照前核对连接配置及凭据。表单临时密钥只供探测使用，清除凭据选项也会作用于该次测试。

内置连接使用 Bearer API Key。自定义兼容连接可以选择自动、匿名、必需 Bearer 或 `x-api-key`。自动模式保留现有地址作用域，有密钥时发送 Bearer。显式模式使用单独的凭据作用域，切换模式后可为新作用域保存密钥。SDK 在解析密钥前检查目标与连接同源。认证请求需要 HTTPS，本地 HTTP 回环可用于开发。Server 禁用自动重定向。Embedded 宿主应为认证客户端采用相同的传输设置。原有 SDK 入口继续服务既有调用方。

后续引入版本化会话路由时，将账号作用域和凭据槽位纳入路由绑定。切换账号或认证目标生成新的绑定版本，恢复时解析原版本。额外认证类型可通过连接层扩展，协议编码和工具恢复接口继续沿用。

## 供应商、协议和会话路由

`ISupplierAdapter` 实现供应商的发现、连接认证、模型能力推断和端点解析。OpenAI、DeepSeek、自定义兼容和两类 OpenCode 连接分别注册。可以覆盖整个发现流程，标准模型清单处理作为可复用的默认实现。

`IModelProtocol` 实现请求校验、编码与流式响应处理。Chat Completions、Responses、Messages 和 Generate Content 分别注册。Server 注入供应商注册表和协议实现字典，Embedded 宿主也可以将自己的实现传给 SDK 工厂。扩展实现改变执行语义时应提高其版本。

`Harness` 在首次推理前持久化选中的协议和路由版本。会话的每一轮及审批恢复使用该绑定。版本包含端点、认证作用域和供应商及协议实现版本。更改默认协议只影响新绑定。原路由不可用或版本不匹配时，运行返回错误。旧的待审批运行仅在原模型能解析出唯一可用协议时自动绑定。更高级的原生续传和跨路由迁移由后续阶段实现。

## 提案：单次模型调用契约

`IModelProvider` 只公开 `CompleteAsync(ModelRequest, onDelta, CancellationToken)`。调用接收系统提示、消息、工具定义和会话 ID，返回完整助手消息。回调按顺序交付文本增量。只有完成的响应才向工具循环交付完整工具调用。

目录通过显式注册键索引模型执行对象或路由解析器。Server 在执行前解析并保存会话绑定，Embedded 可以直接注册已绑定模型的客户端。供应商和协议继续独立注册，协议内部沿用流式解码，执行对象负责汇总完整回复。调用元数据留在内存中供工具循环写入 `ModelCall`，会话历史使用现有消息格式。

工具循环通过有界队列将文本回调桥接到现有 SSE。枚举提前结束时取消并等待模型请求。用量、上游 ID、结束原因和完整工具批次由调用完成后处理。原生工具 ID 及现有协议字段继续随结构化消息保留。

无实时展示需求的调用可以传入空回调。结果中的完整文本用于历史，回调已经展示的文本不会重复发送。达到输出上限时可以返回已有文本并标注 `length`。工具批次只有在协议确认完成后才进入执行。

SDK 调用方迁移时，通过 `ModelProviderRegistration` 指定宿主注册键与固定模型执行对象，或指定路由解析器。自定义模型执行对象实现上述单一方法。原先依赖 `IModelProvider.Id` 或 `GenerateAsync` 的调用方需要更新。已保存的会话、模型 ID、路由指纹和工具调用 ID 继续沿用。

验收覆盖同一次调用的实时增量和完整消息、并行工具批次与结果回传、用量与结束原因记录、截断批次不执行，以及断开流连接之后上游请求退出。

## 迁移进度与验收目标

按依赖顺序交付，每一步都能用现有 Embedded 示例或 Web 入口验证。

1. **迁移已有实现（已拆分项目）。** 从 Core 抽离协议实现，将工作区与网页工具实现移入 Tools，在 Harness 中维护场景约束。同步更新解决方案、示例和依赖注入。验收时用同一模型分别从 Embedded 和 Web 完成一次带工具的对话，检查事件次序、工具白名单、工作区限制及用量记录。
2. **绑定执行计划（已实现预设快照）。** 复用预设注册和线性阶段，保存版本化定义，运行前校验必需工具。Research Brief 的撰写阶段禁用工具，老会话在下一轮解析并保存原预设 ID 对应的定义。
3. **实现运行级恢复与审批（已实现单进程文件版）。** 会话 JSON 原子保存运行、审批修订号、阶段输出、循环上下文和待执行调用。首次决定由会话互斥保护，后续重复提交可读取同一运行状态。SQLite 和跨进程并发控制可作为独立存储扩展。
4. **拆出应用宿主和完整 Agent 后端。** 定义调用与按标识查询契约，分别实现本地 Harness 和远端 HTTP 后端。为独立运行资源增加启动返回 202、按游标订阅、取消和状态查询，兼容现有直接流式提交。验收时浏览器断开后能接回同一运行，远端执行只提交一次，本地可按相同标识查询。
5. **增加跨 Agent 工作流。** 在现有单会话阶段编排之上增加步骤依赖校验、排序、调用标识与步骤快照，再接入委派、计划执行和主管路由策略。验收时环依赖在执行前报错，重启后先查询已提交步骤，已完成步骤不会重复执行。
6. **补齐适配与观察。** 按实际协议补充模型能力矩阵和流式回归样例，再评估新增供应商及 IChatClient 适配。Web 将独立运行的重连、游标和终态查询集中到观察模块。验收时文本增量、工具参数分片和用量能分别还原，公开事件不包含凭据或私有协议续传数据。
