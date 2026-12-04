# 分支 · Agent架构分层调研

## user

哪些是Agent执行的核心模块，哪些是外围组件，分析Agent核心到应用的层次。并给出连接/穿透不同层次的数据流。

## assistant

# Agent 从核心执行到应用的分层架构

对于 Agent 架构，我建议首先区分三个概念：

- **Agent Core**：实现 Agent 最基本的自主执行能力，解决如何完成一次 Agent Run。
- **Agent Harness**：组织、约束和增强 Agent 的执行过程，解决 Agent 以什么方式完成目标。
- **Agent Application**：将 Agent 能力转化为面向用户和业务的产品，解决为什么执行、执行什么，以及如何使用执行成果。

结合你正在设计的多 Agent 工作台、可替换 Harness、模型协议适配、非线性对话和任务驱动体系，比较适合采用**分层架构 + 六边形架构 + 事件驱动**的组合，而不是将所有能力集中到 Agent Runtime 中。

## 一、整体架构分层

逻辑职责分层，不代表必须逐层调用，也不代表七个独立部署的服务。

| 层次 | 核心职责 | 主要处理对象 | 定位 |
|--------|--------|--------|--------|
| L6 Application | 产品交互与业务表达 | User、Project、Conversation | 应用外围 |
| L5 Orchestration | 任务分解、协调与调度 | Task、Workflow、Execution | 编排外围 |
| L4 Harness | Agent 执行策略 | Plan、Decision、Strategy | 可替换执行核心 |
| L3 Agent Core | 执行生命周期与状态推进 | Run、Step、Action、Event | 不可缺少的核心 |
| L2 Capability | 提供可调用的能力 | Model、Tool、Context | 核心依赖 |
| L1 Runtime | 提供实际运行环境 | Process、Sandbox、Workspace | 运行支撑 |
| L0 Infrastructure | 持久化与基础资源 | Database、Queue、Container | 基础设施 |

这里最重要的设计是：**Agent Core 应该保持稳定，Harness 可以替换，Capability 可以扩展，Runtime 可以迁移，Application 可以重组。**

---

## 二、Agent Core 到底包含哪些模块

判断一个模块是否属于 Agent Core，可以使用一个标准：

> 移除这个模块后，Agent 是否仍然能够接收目标、进行决策、执行动作、获取反馈，并最终结束一次执行？

### 2.1 必须存在的核心模块

| 模块 | 职责 | 核心程度 |
|--------|--------|--------|
| Run Controller | 启动、暂停、恢复、取消、结束执行 | 必须 |
| Execution Loop | 驱动执行循环与状态推进 | 必须 |
| Execution State | 保存当前执行状态及中间结果 | 必须 |
| Decision Contract | 定义下一步动作的决策契约 | 必须 |
| Action Dispatcher | 分发模型调用、工具调用等动作 | 必须 |
| Observation Processor | 接收并归一化执行反馈 | 必须 |
| Termination Controller | 完成判断、失败处理、预算与步数限制 | 必须 |
| Event Emitter | 输出执行过程及状态变化 | 工程核心 |
| Checkpoint Manager | 断点恢复、执行状态快照 | 工程核心 |

其中，Decision Contract 是 Core 的一部分，但具体 Decision Strategy 不应该固化在 Core 内。

### 2.2 不应该放进 Agent Core 的模块

| 模块 | 应归属 | 原因 |
|--------|--------|--------|
| ReAct 策略 | Harness | 可替换执行方式 |
| Planner / Critic | Harness | 并非所有 Agent 都需要 |
| Supervisor | Harness / Orchestration | 协调执行策略或多个 Agent |
| OpenAI / Anthropic Adapter | Capability | 提供商相关实现 |
| MCP Client | Capability | 工具接入协议 |
| Skill Loader | Capability / Harness | 能力发现与执行指导 |
| RAG / 长期记忆 | Capability | 可选上下文增强 |
| 上下文压缩策略 | Harness / Context | 可替换策略 |
| Conversation Tree | Application / Session | 对话组织方式 |
| Workspace Manager | Runtime | 工作环境管理 |
| Sandbox Manager | Runtime | 执行隔离 |
| Task Scheduler | Orchestration | 跨 Run 调度 |
| Agent Registry | Orchestration | Agent 发现与管理 |
| Chat UI / Terminal UI | Application | 表现与交互 |
| 用户、组织、项目管理 | Application | 业务领域 |

**Core 应依赖能力契约，而不是能力实现。** 例如 Core 可以发起 ModelCall，但不需要知道 OpenAI Responses API 与 Anthropic Messages API 的区别。

---

## 三、核心与外围的洋葱模型

除了纵向分层，还可以从依赖方向上理解 Agent 的组成。

**Runtime &amp; Infrastructure**

为各层提供横切的运行、存储、通信和隔离能力

洋葱模型表达的是核心稳定性与依赖方向，而不是严格的调用顺序。越靠近中心，模块越通用、越稳定、越不应该感知具体业务。

| 层次 | 稳定性 | 可替换性 | 业务感知 |
|--------|--------|--------|--------|
| Agent Core | 极高 | 低 | 无 |
| Harness | 较高 | 高 | 低 |
| Capability | 契约稳定 | 极高 | 低 |
| Runtime | 契约稳定 | 高 | 无 |
| Orchestration | 中等 | 高 | 中等 |
| Application | 持续演进 | 高 | 高 |

例如，一个 Coding Agent 和一个 Research Agent，可以共享完全相同的 Agent Core，只是在 Harness、Capability 和 Application 上采用不同的组合。

---

## 四、连接不同层次的核心领域对象

层与层之间不应该依靠大量零散的参数连接，而应该建立统一的领域对象体系。

### 4.1 对象关系

任务与对话是两种不同的执行入口，最终汇聚到统一的 Agent Run。

### 4.2 对象的所有权与生命周期

| 对象 | 所属层 | 生命周期 | 主要内容 |
|--------|--------|--------|--------|
| Project | Application | 长期 | 业务资源、成员、目标 |
| Conversation | Application | 长期 | 对话关系、分支 |
| Task | Orchestration | 分钟至数月 | 目标、约束、验收条件 |
| Execution | Orchestration | 一次任务执行 | 调度、重试、依赖 |
| Agent Definition | Agent Configuration | 长期、版本化 | 模型、Harness、能力配置 |
| Session | Session Service | 跨多个 Run | 上下文、历史、状态引用 |
| Run | Core | 一次执行 | 输入、状态、结果 |
| Step | Core | 一次状态推进 | 决策及执行过程 |
| Action | Core | 一次动作 | 模型调用、工具调用等 |
| Observation | Core | 一次动作反馈 | 结果、异常、状态 |
| Workspace | Runtime | 独立生命周期 | 文件、目录、资源 |
| Artifact | Artifact Service | 可长期保存 | 文件、报告、ChangeSet |

这里需要特别区分四个容易混淆的对象：

- **Task**：需要完成什么。
- **Execution**：如何组织一次任务执行。
- **Run**：Agent 实际执行了一次什么。
- **Session**：多次 Run 之间如何延续上下文。

它们不应该强制一一对应。一个 Task 可以产生多个 Execution，一个 Execution 可以协调多个 Run，一个 Session 也可以承载多个 Run。

---

# 五、穿透不同层次的六类数据流

Agent 系统并不是单向的调用链，而是由多条相互独立的数据通道组成。

## 5.1 Command Flow：指令流

负责将用户意图逐步转换为 Agent 可以执行的指令。



```mermaid
flowchart TD
    A[User Intent] --> B[Application Command]
    B --> C[Task Specification]
    C --> D[Execution Request]
    D --> E[Agent Run Request]
    E --> F[Harness Decision]
    F --> G[Action Request]
```



| 边界 | 输入 | 转换后的输出 |
|--------|--------|--------|
| Application → Orchestration | 用户意图 | TaskSpec |
| Orchestration → Core | 任务执行要求 | RunRequest |
| Core → Harness | 当前执行状态 | DecisionRequest |
| Harness → Core | 下一步决策 | ActionIntent |
| Core → Capability | 动作意图 | ActionRequest |

一个通用的 RunRequest 可以定义为：



```typescript
interface RunRequest {
    runId: string
    agentRef: AgentRef
    input: AgentInput

    sessionRef?: SessionRef
    contextRefs: ContextRef[]
    workspaceRef?: WorkspaceRef

    constraints: RunConstraints
    correlation: CorrelationContext
}
```



Core 不需要完整的 Project、Task 或 User 对象，只需要执行所需的数据、资源引用及关联标识。

这样同一个 Core 既可以服务于任务驱动的工作台，也可以直接服务于 Chat、CLI 或 API。

## 5.2 Context Flow：上下文流

上下文流是最容易产生层间耦合的一条数据流。

不建议将整个 Conversation、Task、Workspace 和 Memory 拼接成一个巨大 Prompt 后传给 Core。

应该建立独立的 Context Pipeline。



```mermaid
flowchart TD
    A[Conversation Branch] --> F[Context Resolver]
    B[Task Specification] --> F
    C[Workspace Snapshot] --> F
    D[Memory / RAG] --> F
    E[Skills / Instructions] --> F
    F --> G[Context Assembly]
    G --> H[Selection / Compression]
    H --> I[Model Request]
    I --> J[Protocol Adapter]
```



建议将上下文拆成四种状态。

| 上下文类型 | 所有者 | 内容 |
|--------|--------|--------|
| Application Context | Application | 用户、项目、对话分支 |
| Task Context | Orchestration | 目标、约束、依赖、验收条件 |
| Execution Context | Core | Run 状态、动作历史、当前反馈 |
| Model Context | Harness / Capability | 实际提交给模型的消息和工具定义 |

这四种上下文不能简单等同。

**Model Context 是根据当前执行状态动态构建的投影，而不是系统的原始状态。**

例如，压缩模型上下文时，不应该同时删除原始 Run Event、工具调用记录或 Conversation Node。

对于非线性对话，只需要在 RunRequest 中指定对应的 Session Branch 和 Context Snapshot，不必修改 Core 的执行循环。

## 5.3 Action Flow：动作执行流

动作流是 Agent Core 与外部世界交互的统一通道。

可以将 Agent 的动作统一抽象为：



```typescript
interface ActionRequest {
    actionId: string
    runId: string
    stepId: string
    type: string
    target: string
    input: unknown
    executionContext: ExecutionContextRef
}

interface ActionResult {
    actionId: string
    status: ActionStatus
    output?: unknown
    artifactRefs?: ArtifactRef[]
    error?: ActionError
    usage?: ResourceUsage
}
```



典型的 Action 类型包括 ModelCall、ToolCall、DelegateAgent、RequestApproval、WaitForEvent、Complete。

不过不应该为了统一而抹平所有能力差异。Model Streaming、Tool Progress、Provider-specific Metadata 等信息，可以通过类型化扩展和事件通道保留。

## 5.4 Event Flow：事件流

指令流负责驱动执行，事件流负责让外围系统感知执行。



```mermaid
flowchart LR
    A[Agent Core] --> D[Event Stream]
    B[Runtime] --> D
    C[Capability] --> D
    D --> E[Task Projection]
    D --> F[Conversation Projection]
    D --> G[Application UI]
    D --> H[Audit / Telemetry]
    D --> I[Checkpoint Store]
```



建议采用统一的事件信封。



```typescript
interface AgentEvent {
    eventId: string
    type: string
    schemaVersion: number
    timestamp: string
    sequence: number

    correlationId: string
    causationId?: string

    executionId?: string
    sessionId?: string
    runId: string
    stepId?: string
    actionId?: string

    payload: unknown
}
```



事件可以分为：

| 事件域 | 典型事件 |
|--------|--------|
| Run | RunStarted、RunCompleted、RunFailed |
| Step | StepStarted、DecisionMade、StepCompleted |
| Model | ModelCallStarted、TextDelta、ModelCallCompleted |
| Tool | ToolCallRequested、ToolProgress、ToolCallCompleted |
| Context | ContextResolved、ContextCompacted |
| Control | ApprovalRequested、RunSuspended、RunResumed |
| Artifact | ArtifactCreated、ArtifactUpdated |
| Runtime | ProcessStarted、ResourceLimitExceeded |

这里建议区分两类事件：

- **Durable Event**：需要持久化、恢复、审计的状态事件。
- **Transient Event**：Token Delta、实时日志、进度更新等高频事件。

没有必要将每一个 Token Delta 都作为领域事件持久化。

## 5.5 Artifact Flow：成果流

Agent 的执行结果不应该只有一段文本。

尤其对于 Coding Agent，真正有价值的结果往往是文件、代码变更、测试报告、运行中的 Web 服务或 Git Commit。



```mermaid
flowchart LR
    A[Tool / Sandbox] --> B[Artifact Store]
    B --> C[ArtifactRef]
    C --> D[Run Result]
    D --> E[Task Result]
    E --> F[Application]
```



建议统一定义 Artifact Manifest：



```typescript
interface ArtifactRef {
    artifactId: string
    kind: string
    uri: string
    mediaType?: string
    version?: string
    digest?: string
    metadata?: Record<string, unknown>
}
```



不同层之间传递 ArtifactRef，而不是传递完整文件内容。

这样可以让成果流独立于模型上下文，也可以支持跨 Agent 交接。

例如 Coding Agent 产生 ChangeSet，Review Agent 直接消费 ChangeSet 引用，而不是通过前一个 Agent 的聊天记录重新推断代码变更。

## 5.6 Control Flow：控制流

控制流需要能够穿透不同层次，直接到达实际的控制目标。

控制命令通过经过授权的控制接口路由到目标层，而不是必须沿业务调用栈逐层返回。

| 控制操作 | 主要控制目标 |
|--------|--------|
| Cancel Task | Orchestration |
| Cancel Run | Core |
| Pause / Resume Run | Core |
| Approve ToolCall | Policy / Core |
| Switch Harness | Core / Harness |
| Change Model | Harness / Model Capability |
| Interrupt Tool | Capability / Runtime |
| Kill Process | Runtime |
| Revoke Permission | Policy / Runtime |
| Release Workspace | Runtime |

其中取消操作应该支持级联传播；强制终止则需要独立的 Runtime 控制通道。

---

# 六、不同 Harness 如何共享 Agent Core

ReAct、Plan &amp; Execute 和 Supervisor 不应该分别实现三套完整的 Agent Runtime。

可以将 Core 设计为一个通用的状态推进引擎，Harness 负责产生下一步决策。

**ReAct**

动态决策

**Plan &amp; Execute**

计划驱动

**Supervisor**

委派驱动

```svg
<svg viewBox="0 0 330 30" width="100%" xmlns="http://www.w3.org/2000/svg"><path d="M55 0 V13 H275 V0 M165 0 V28 m-4 -5 l4 5 4 -5" stroke="currentColor" stroke-opacity=".5" fill="none" /></svg>
```

**Shared Agent Core**

State Transition · Action Dispatch · Lifecycle · Event

```svg
<svg viewBox="0 0 330 22" width="100%" xmlns="http://www.w3.org/2000/svg"><path d="M165 0 V20 m-4 -5 l4 5 4 -5" stroke="currentColor" stroke-opacity=".5" fill="none" /></svg>
```

Harness 的最小契约可以设计为：



```typescript
interface AgentHarness {
    initialize(context: RunContext): HarnessState

    decide(
        state: ExecutionState,
        context: RunContext
    ): Promise<Decision>

    observe(
        state: ExecutionState,
        observation: Observation
    ): Promise<StateTransition>
}
```



Decision 可以表达一个动作、一组并行动作、等待条件、委派请求或终止指令。

这样 Core 负责执行机制，Harness 负责执行策略。

### 动态切换 Harness

可以实现，但切换的前提是将状态分为两部分。

| 状态 | 切换时的处理 |
|--------|--------|
| Core Execution State | 保留 |
| Action History | 保留 |
| Observation History | 保留 |
| Context Snapshot | 保留或重新构建 |
| Artifact References | 保留 |
| Harness Private State | 转换或重新初始化 |
| Pending Actions | 等待完成、取消或明确移交 |
| Plan State | 由目标 Harness 决定是否继承 |

例如一个 Agent 最初使用 ReAct，发现任务复杂度超出预期，可以在安全的 Step Boundary 切换到 Plan &amp; Execute，再将部分子任务委派给其他 Agent。

不建议在一个尚未完成的 ToolCall 中间直接切换策略。

---

# 七、完整的数据流实例：Coding Agent 任务闭环

以用户提交一个修复代码 Bug 的任务为例。

在整个执行过程中，Event Flow 持续向上推送状态，Artifact Flow 独立保存成果，Control Flow 随时可以介入。

因此，UI 并不需要等待整个调用链结束，才能获取 Agent 的执行进度。

---

# 八、原生 Agent 与外部 Agent 的统一接入

对于你的多 Agent 工作台而言，还需要处理 Codex、OpenCode、Pi、Qoder 等已经拥有自身 Core 和 Harness 的外部 Agent。

不能要求所有 Agent 都经过自研 Agent Core 执行。

```svg
<svg viewBox="0 0 340 275" width="100%" xmlns="http://www.w3.org/2000/svg"><rect x="50" y="5" width="240" height="36" rx="6" fill="#64748b" fill-opacity=".1" stroke="#64748b" /><text x="170" y="27" text-anchor="middle" font-size="12" font-weight="bold" fill="currentColor">Agent Application / Orchestration</text><path d="M170 41 V60" stroke="currentColor" /><rect x="40" y="60" width="260" height="40" rx="6" fill="#0d9488" fill-opacity=".1" stroke="#0d9488" /><text x="170" y="77" text-anchor="middle" font-size="12" font-weight="bold" fill="currentColor">Agent Execution Contract</text><text x="170" y="91" text-anchor="middle" font-size="9" fill="currentColor">Run · Event · Control · Artifact</text><path d="M170 100 V117 H83 V132 M170 117 H257 V132" stroke="currentColor" fill="none" /><rect x="5" y="132" width="156" height="39" rx="6" fill="#2563eb" fill-opacity=".1" stroke="#2563eb" /><text x="83" y="148" text-anchor="middle" font-size="11" font-weight="bold" fill="currentColor">Native Agent Host</text><text x="83" y="162" text-anchor="middle" font-size="9" fill="currentColor">内部执行</text><rect x="179" y="132" width="156" height="39" rx="6" fill="#8b5cf6" fill-opacity=".1" stroke="#8b5cf6" /><text x="257" y="148" text-anchor="middle" font-size="11" font-weight="bold" fill="currentColor">External Agent Adapter</text><text x="257" y="162" text-anchor="middle" font-size="9" fill="currentColor">外部执行</text><path d="M83 171 V186 M257 171 V186" stroke="currentColor" /><rect x="5" y="186" width="156" height="54" rx="6" stroke="#2563eb" fill="#2563eb" fill-opacity=".06" /><text x="83" y="207" text-anchor="middle" font-size="11" fill="currentColor">Agent Core</text><text x="83" y="224" text-anchor="middle" font-size="10" fill="currentColor">Harness + Capability</text><rect x="179" y="186" width="156" height="54" rx="6" stroke="#8b5cf6" fill="#8b5cf6" fill-opacity=".06" /><text x="257" y="207" text-anchor="middle" font-size="11" fill="currentColor">Codex / OpenCode</text><text x="257" y="224" text-anchor="middle" font-size="10" fill="currentColor">Pi / Qoder / Others</text><path d="M83 240 V252 H257 V240" stroke="currentColor" stroke-opacity=".5" fill="none" /><text x="170" y="270" text-anchor="middle" font-size="11" fill="currentColor">Runtime / Workspace / Sandbox</text></svg>
```

统一的是 Agent Execution Contract，而不是 Agent 内部实现。

| 能力 | 原生 Agent | 外部 Agent |
|--------|--------|--------|
| Run 生命周期 | 自研 Core | Adapter 映射 |
| Harness | 自由替换 | 外部 Agent 自身决定 |
| 模型协议 | 自研适配层 | 外部 Agent 管理 |
| Tool 调用 | 自研 Dispatcher | 外部 Agent 管理 |
| 执行事件 | 原生事件 | 协议转换 |
| 上下文管理 | 完全可控 | 取决于外部接口 |
| Workspace | Runtime 提供 | Runtime 提供或适配 |
| 暂停与恢复 | 自研实现 | 取决于外部能力 |
| Artifact | 原生输出 | 提取或转换 |

外部 Agent 无法提供的能力，应通过 Capability Descriptor 显式声明不支持，而不是伪造统一能力。

---

# 九、建议的最终模块拆分

如果使用 .NET 构建整个体系，可以先采用模块化单体和独立 Runtime Host，而不是一开始拆成大量微服务。



```text
AgentPlatform
│
├── Agent.Execution
│   ├── Contracts
│   ├── Core
│   ├── State
│   ├── Actions
│   └── Events
│
├── Agent.Harness
│   ├── Abstractions
│   ├── ReAct
│   ├── PlanExecute
│   └── Supervisor
│
├── Agent.Capabilities
│   ├── Models
│   ├── Tools
│   ├── MCP
│   ├── Skills
│   ├── Context
│   ├── Memory
│   └── Policy
│
├── Agent.Hosting
│   ├── Native
│   ├── External.Codex
│   ├── External.OpenCode
│   ├── External.Pi
│   └── External.Qoder
│
├── Agent.Runtime
│   ├── Workspace
│   ├── Process
│   ├── Sandbox
│   ├── Resource
│   └── Artifact
│
├── Agent.Orchestration
│   ├── Tasks
│   ├── Executions
│   ├── Scheduler
│   ├── Workflow
│   └── MultiAgent
│
├── Agent.Session
│   ├── Conversation
│   ├── Branch
│   └── Checkpoint
│
├── Agent.Infrastructure
│   ├── Persistence
│   ├── EventBus
│   └── Telemetry
│
└── Agent.Application
    ├── API
    ├── Workbench
    ├── Chat
    └── CLI
```



这些是逻辑模块域，不意味着每个模块都需要创建一个独立的 .NET Project 或 NuGet Package。

## 十、按核心程度进行 MVP 演进

**架构演进检查表**

可展开各阶段并标记已经实现的模块

## /24

---

# 十一、最终需要稳定下来的架构契约

整个体系最有价值的不是某个 Harness 或某个 Agent 实现，而是以下八个长期稳定的连接契约。

| 契约 | 连接的层次 | 作用 |
|--------|--------|--------|
| Agent Execution Contract | Orchestration ↔ Agent Host | 统一原生与外部 Agent |
| Run Contract | Host ↔ Core | 执行生命周期 |
| Harness Contract | Core ↔ Harness | 可替换执行策略 |
| Capability Contract | Core ↔ Capability | 可扩展动作能力 |
| Context Contract | Session / Memory ↔ Harness | 上下文组装与传递 |
| Runtime Contract | Host / Capability ↔ Runtime | 运行环境与资源 |
| Event Contract | 所有执行层 → 消费者 | 状态传播与可观测性 |
| Artifact Contract | Runtime / Capability ↔ 应用 | 成果保存与交接 |

这套划分是面向你当前工作台目标提出的参考架构，并不是某个现有开源 Agent 的原样复刻。层次数量、对象命名和模块边界都是设计选择，尚未针对你的实际代码进行验证。

**最终建议是形成三个相互独立的闭环：**

### 内环：Agent 执行闭环

解决如何执行

---

### 中环：Agent 任务闭环

解决如何完成目标

---

### 外环：应用价值闭环

解决为什么执行以及如何利用成果

三个闭环分别拥有自己的状态、生命周期和控制权，通过 Command、Context、Action、Event、Artifact、Control 六类数据流连接。

这样既能够从最小的 Agent Core 开始实现，也能够向上扩展到非线性对话、多 Harness、Multi-Agent、任务驱动工作台，甚至通用的 Agent 应用平台，而不需要反复重构最底层的执行机制。

## user

使用dotnet进行项目架构设计，明确各部分的依赖和抽象设计架构，IoC

## assistant

# \.NET Agent Platform 项目架构设计

延续前面 Agent Core、Harness、Capability、Runtime、Orchestration、Application 的分层设计，使用 .NET 实现时，我建议采用：

**模块化架构（Modular Architecture）+ 六边形架构（Ports &amp; Adapters）+ 依赖倒置（DIP）+ 分层 IoC 组装。**

目标不是单纯实现一个 Agent Framework，而是形成一套可以独立使用、组合、替换和扩展的 Agent 基础设施，最终支撑多 Agent 工作台。

核心设计原则：

- Agent Core 不依赖任何具体模型、工具、Harness、数据库和运行环境。
- 各模块域拥有独立的抽象契约、实现和依赖边界。
- 原生 Agent 与外部 Agent 在执行入口层统一，而不是在内部实现层统一。
- IoC 负责静态依赖组装，Resolver/Factory 负责运行时动态选择。
- 支持进程内执行、独立 Worker 执行以及远程 Agent Host 执行。
- 不强制使用 ASP.NET Core，核心能力可以独立运行在 Console、Worker、Web API 中。

以下以 .NET 10、Microsoft.Extensions.DependencyInjection 为基础设计，暂时不引入额外的 IoC 容器。

---

# 一、整体项目依赖架构

逻辑组装视图。具体的编译期 ProjectReference 依赖以下文依赖矩阵为准，不能简单地理解为上层引用下一层全部实现。

需要区分三种不同的依赖关系：

| 依赖类型 | 实现方式 | 示例 |
|--------|--------|--------|
| 编译期依赖 | ProjectReference / NuGet | Core 引用 Harness 契约 |
| 运行时依赖 | DI / Factory / Resolver | Core 使用 ReActHarness |
| 跨进程依赖 | HTTP / gRPC / Message | Orchestration 调用远程 Agent Host |

这三种依赖不能混为一谈。特别是运行时调用方向，不等于编译期项目引用方向。

# 二、Solution 项目组织

建议使用按模块域组织的 Solution，而不是传统的全局 Domain、Application、Infrastructure 三层目录。



```text
AgentPlatform/
├── AgentPlatform.slnx
├── Directory.Build.props
├── Directory.Packages.props
│
├── src/
│   ├── BuildingBlocks/
│   │   └── Agent.Primitives
│   │
│   ├── Execution/
│   │   ├── Agent.Execution.Abstractions
│   │   ├── Agent.Execution.Core
│   │   └── Agent.Execution.Hosting
│   │
│   ├── Harness/
│   │   ├── Agent.Harness.Abstractions
│   │   ├── Agent.Harness.ReAct
│   │   ├── Agent.Harness.PlanExecute
│   │   └── Agent.Harness.Supervisor
│   │
│   ├── Models/
│   │   ├── Agent.Models.Abstractions
│   │   ├── Agent.Models.Core
│   │   ├── Agent.Models.OpenAI
│   │   ├── Agent.Models.Anthropic
│   │   └── Agent.Models.Google
│   │
│   ├── Tools/
│   │   ├── Agent.Tools.Abstractions
│   │   ├── Agent.Tools.Core
│   │   ├── Agent.Tools.Mcp
│   │   └── Agent.Tools.BuiltIn
│   │
│   ├── Context/
│   │   ├── Agent.Context.Abstractions
│   │   └── Agent.Context.Core
│   │
│   ├── Runtime/
│   │   ├── Agent.Runtime.Abstractions
│   │   ├── Agent.Runtime.Local
│   │   ├── Agent.Runtime.Container
│   │   └── Agent.Runtime.Remote
│   │
│   ├── Policy/
│   │   ├── Agent.Policy.Abstractions
│   │   └── Agent.Policy.Core
│   │
│   ├── Sessions/
│   │   ├── Agent.Sessions.Abstractions
│   │   └── Agent.Sessions.Core
│   │
│   ├── Artifacts/
│   │   ├── Agent.Artifacts.Abstractions
│   │   └── Agent.Artifacts.Core
│   │
│   ├── Providers/
│   │   ├── Agent.Providers.Native
│   │   ├── Agent.Providers.Codex
│   │   ├── Agent.Providers.OpenCode
│   │   └── Agent.Providers.Pi
│   │
│   ├── Orchestration/
│   │   ├── Agent.Orchestration.Abstractions
│   │   └── Agent.Orchestration.Core
│   │
│   ├── Infrastructure/
│   │   ├── Agent.Persistence.InMemory
│   │   ├── Agent.Persistence.PostgreSql
│   │   └── Agent.Observability
│   │
│   ├── Application/
│   │   └── Agent.Workbench.Application
│   │
│   └── Hosts/
│       ├── Agent.Host.Api
│       ├── Agent.Host.Worker
│       ├── Agent.Host.Runtime
│       └── Agent.Host.Cli
│
└── tests/
    ├── Agent.Architecture.Tests
    ├── Agent.Execution.Tests
    ├── Agent.Harness.Tests
    ├── Agent.Contracts.Tests
    └── Agent.Integration.Tests
```



这是目标架构的完整项目地图，不建议 MVP 阶段直接创建全部 csproj。可以先保持逻辑模块边界，在存在独立发布、独立替换或强制依赖隔离需求时再拆分程序集。

## 2.1 模块域的标准结构

每一个独立模块域原则上采用以下结构：

虚线表示 Host 负责选择和组装实现；实线表示实现项目依赖抽象项目。

| 项目类型 | 包含内容 | 不应该包含 |
|--------|--------|--------|
| Abstractions | 接口、契约、值对象、公开事件 | 具体实现、数据库 SDK |
| Core | 默认业务逻辑、状态管理 | 特定第三方协议实现 |
| Adapter | 外部协议、第三方 SDK 适配 | 上层业务逻辑 |
| Hosting | 生命周期管理、Scope、DI 注册 | 具体业务决策 |
| Host | 配置、进程入口、模块组装 | 核心领域逻辑 |

---

# 三、编译期依赖矩阵

这是整个架构中最需要通过自动化测试强制约束的部分。

先约定：

- `P` \= Agent.Primitives
- `E` \= Agent.Execution.Abstractions
- `H` \= Agent.Harness.Abstractions
- `M` \= Agent.Models.Abstractions
- `T` \= Agent.Tools.Abstractions
- `C` \= Agent.Context.Abstractions
- `R` \= Agent.Runtime.Abstractions
- `A` \= Agent.Artifacts.Abstractions
- `S` \= Agent.Sessions.Abstractions
- `G` \= Agent.Policy.Abstractions

● 表示推荐允许的直接 ProjectReference，空白表示默认不允许。

| Project |
|--------|

省略模块自身的契约引用、Orchestration 自身契约，以及 Hosting/Host 必要的实现组装引用。该矩阵表达跨域依赖白名单。

最重要的依赖约束是：



```text
Execution.Core
    ├── Execution.Abstractions
    ├── Harness.Abstractions
    └── Policy.Abstractions
```



Execution.Core 不直接依赖：



```text
× Models.OpenAI
× Models.Anthropic
× Tools.Mcp
× Harness.ReAct
× Runtime.Container
× Sessions.Core
× Persistence.PostgreSql
× ASP.NET Core
× Orchestration.Core
```



甚至可以不直接依赖 Models.Abstractions 和 Tools.Abstractions。

Core 只理解通用 Action，由具体 ActionHandler 理解 ModelCall、ToolCall 等能力。这是进一步缩小核心依赖面的关键。

---

# 四、Agent Core 核心抽象设计

## 4.1 核心对象与接口关系

Core 内部建议分成以下职责：

| 抽象 | 默认实现 | 职责 |
|--------|--------|--------|
| `IAgentExecutor` | NativeAgentExecutor | 对外执行入口 |
| `IExecutionEngine` | AgentExecutionEngine | 执行循环 |
| `IHarness` | ReActHarness 等 | 产生执行决策 |
| `IHarnessResolver` | HarnessResolver | 动态选择 Harness |
| `IActionDispatcher` | ActionDispatcher | 分发动作 |
| `IActionHandler` | 多种 Handler | 执行具体动作 |
| `IRunStateStore` | InMemory / PostgreSQL | 执行状态持久化 |
| `IRunEventSink` | CompositeEventSink | 发布执行事件 |
| `IExecutionPolicy` | CompositeExecutionPolicy | 执行约束与安全控制 |

## 4.2 Execution.Abstractions

这个项目是整个 Agent 执行体系的公共语言。



```csharp
public sealed record AgentRunRequest(
    string RunId,
    string AgentId,
    AgentInput Input,
    ExecutionProfile Profile,
    ExecutionReferences References,
    ExecutionConstraints Constraints
);

public sealed record ExecutionReferences(
    string? SessionId,
    string? BranchId,
    string? WorkspaceId,
    string? ExecutionId,
    string? ParentRunId
);

public sealed record ExecutionProfile(
    string HarnessId,
    string ModelBindingId,
    string RuntimeId,
    IReadOnlyList<string> CapabilityIds
);
```



这里的 `ExecutionProfile` 是一次执行的配置快照，而不是全局 Agent 配置对象。

例如用户修改了 Agent Definition，正在运行的 Run 不应该无条件受到影响。

### 对外执行接口



```csharp
public interface IAgentExecutor
{
    Task<RunHandle> StartAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default);

    Task<RunSnapshot> GetAsync(
        string runId,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentEvent> SubscribeAsync(
        string runId,
        long? afterSequence = null,
        CancellationToken cancellationToken = default);

    Task ControlAsync(
        RunControlCommand command,
        CancellationToken cancellationToken = default);
}
```



不建议仅仅提供：



```csharp
Task<string> RunAsync(string prompt);
```



因为后续需要支持长时间执行、客户端断开重连、暂停恢复、审批以及远程 Agent Host。

可以在完整契约之上提供一个简单的 `RunAsync` 便捷扩展方法，但不能反过来以简单接口作为整个执行体系的基础。

## 4.3 Execution State



```csharp
public sealed record RunState(
    string RunId,
    RunStatus Status,
    long Version,
    int StepIndex,
    string HarnessId,
    HarnessStateSnapshot HarnessState,
    IReadOnlyList<ActionRecord> Actions,
    IReadOnlyList<ArtifactReference> Artifacts
);

public enum RunStatus
{
    Created,
    Running,
    Waiting,
    Suspended,
    Completed,
    Failed,
    Cancelled
}
```



需要明确区分：

| 状态 | 所有者 | 存储方式 |
|--------|--------|--------|
| RunState | Execution Core | Checkpoint |
| HarnessState | Harness | 版本化状态快照 |
| ConversationState | Session Service | 消息树或 DAG |
| WorkspaceState | Runtime | 文件系统及资源引用 |
| ModelContext | Context Pipeline | 动态构建或缓存 |
| TaskState | Orchestration | 独立任务聚合 |

不应该把所有状态塞入一个 `AgentContext` 大对象中，并让所有模块任意修改。

---

# 五、Harness 的依赖倒置设计

Harness 是执行策略的实现，但不是 Run 生命周期的所有者。

## 5.1 Harness 抽象



```csharp
public interface IAgentHarness
{
    ValueTask<HarnessStateSnapshot> InitializeAsync(
        HarnessContext context,
        CancellationToken cancellationToken);

    ValueTask<HarnessDecision> DecideAsync(
        HarnessContext context,
        HarnessStateSnapshot state,
        CancellationToken cancellationToken);

    ValueTask<HarnessStateSnapshot> ObserveAsync(
        HarnessContext context,
        HarnessStateSnapshot state,
        Observation observation,
        CancellationToken cancellationToken);
}
```



Decision 使用可区分的类型表达不同的决策。



```csharp
public abstract record HarnessDecision;

public sealed record ExecuteActions(
    IReadOnlyList<AgentAction> Actions
) : HarnessDecision;

public sealed record CompleteRun(
    AgentOutput Output
) : HarnessDecision;

public sealed record WaitForSignal(
    string SignalId
) : HarnessDecision;

public sealed record SwitchHarness(
    string TargetHarnessId
) : HarnessDecision;

public sealed record FailRun(
    string Reason
) : HarnessDecision;
```



### Harness 和 Core 的控制权划分

### Core 拥有

---

Run 生命周期

状态提交与版本控制

Action 调度

取消、预算、超时

Checkpoint

事件发布

### Harness 拥有

---

下一步执行决策

计划与重新规划

Prompt 构建策略

上下文选择策略

Agent 委派策略

目标完成判断

Harness 可以建议完成、暂停、切换策略，但最终状态变更必须由 Core 执行。

## 5.2 Harness 与模型调用的关系

这里存在两个不同的设计方案。

| 维度 | Harness 直接调用模型 | 模型调用作为 Core Action |
|--------|--------|--------|
| 实现复杂度 | 低 | 中高 |
| Harness 自由度 | 高 | 较高 |
| 统一模型调用审计 | 需要额外机制 | 天然支持 |
| 预算控制 | 分散 | 集中 |
| Checkpoint 恢复 | 较复杂 | 较容易 |
| 动态切换 Harness | 较复杂 | 较容易 |
| 适合轻量 Agent | 很适合 | 适合 |
| 适合平台级 Agent | 一般 | 推荐 |

对于你的目标，我倾向于第二种。



```mermaid
flowchart TD
    A[Execution Engine] --> B[Harness Decide]
    B --> C[ModelCall Action]
    C --> D[Action Dispatcher]
    D --> E[Model Action Handler]
    E --> F[Model Client]
    F --> G[Observation]
    G --> A
```



这样模型调用本身也是可追踪、可计费、可取消的执行步骤。

在这种模式下，Harness 可以依赖模型请求的契约，但不应该绕过 Core 直接发起实际模型请求。

---

# 六、Capability 的统一扩展架构

不建议设计一个包含所有功能的 `IAgentCapability` 接口。

Model、Tool、Context、Memory、Skill 等能力的语义差异很大，应该拥有各自独立的接口体系。

真正需要统一的是它们与 Agent Core 的连接方式。

## 6.1 ActionHandler 作为统一连接点



```csharp
public abstract record AgentAction(
    string ActionId
);

public sealed record ModelCallAction(
    string ActionId,
    ModelRequest Request
) : AgentAction(ActionId);

public sealed record ToolCallAction(
    string ActionId,
    string ToolId,
    JsonElement Arguments
) : AgentAction(ActionId);
```



其中 `AgentAction` 属于 Execution.Abstractions，`ModelCallAction` 和 `ToolCallAction` 应分别定义在相应的执行桥接模块中，避免 Execution.Abstractions 反向依赖 Models 和 Tools。



```csharp
public interface IActionHandler
{
    Type ActionType { get; }

    ValueTask<Observation> ExecuteAsync(
        AgentAction action,
        ActionExecutionContext context,
        CancellationToken cancellationToken);
}

public interface IActionHandler<TAction> : IActionHandler
    where TAction : AgentAction
{
    ValueTask<Observation> ExecuteAsync(
        TAction action,
        ActionExecutionContext context,
        CancellationToken cancellationToken);
}
```



可以提供一个泛型基类完成类型检查和接口转换。

## 6.2 Capability Bridge 项目

进一步细化前面的 Solution，可以增加以下连接模块：



```text
Capabilities/
├── Agent.Capabilities.Models
├── Agent.Capabilities.Tools
├── Agent.Capabilities.Delegation
├── Agent.Capabilities.HumanInteraction
└── Agent.Capabilities.Events
```



这种 Bridge 设计可以保证：

- Models 模块可以脱离 Agent Core 独立使用。
- Tools 模块可以作为通用工具执行平台独立使用。
- Core 不需要理解 ModelRequest 或 MCP ToolCall。
- 新增能力不需要修改 ExecutionEngine。

对于 MVP，Bridge 可以先作为独立 Namespace 存放，后续再拆成独立程序集。

---

# 七、Model、Tool、Runtime 模块内部抽象

## 7.1 Model 模块

结合之前多模型、多提供商、多协议的设计需求，Model 模块内部不应该只有一个 `IModelProvider`。



```mermaid
flowchart TD
    A[ModelBinding] --> B[IModelResolver]
    B --> C[ResolvedModelEndpoint]
    C --> D[IModelClientFactory]
    D --> E[IModelClient]
    E --> F[IModelProtocolAdapter]
    F --> G[Provider API]
```



| 接口 | 职责 |
|--------|--------|
| `IModelCatalog` | 模型定义、能力、元数据 |
| `IProviderCatalog` | 提供商及 Endpoint 配置 |
| `IModelResolver` | 根据 Binding 选择模型、协议、Endpoint |
| `IModelClientFactory` | 创建或获取具体模型客户端 |
| `IModelClient` | 统一推理调用入口 |
| `IModelProtocolAdapter` | Responses、Chat Completions、Messages 等协议 |
| `ICredentialResolver` | 获取实际认证凭据 |



```csharp
public interface IModelClient
{
    IAsyncEnumerable<ModelEvent> GenerateAsync(
        ModelRequest request,
        CancellationToken cancellationToken);
}
```



需要特别注意，模型定义、提供商定义、协议实现、凭据配置是四种不同的对象。

例如 OpenCode Zen 可以是 Provider，而 OpenAI Responses 可以是 Protocol，某个 GPT 模型是 Model。三者不能简单地绑定成一个固定的 Provider 类。

## 7.2 Tool 模块



```mermaid
flowchart TD
    A[ToolCallHandler] --> B[IToolResolver]
    B --> C[ToolDescriptor]
    C --> D[IToolPolicy]
    D --> E[IToolInvoker]
    E --> F[MCP Tool]
    E --> G[Local Tool]
    E --> H[Remote API]
    E --> I[Sandbox Tool]
```



| 接口 | 职责 |
|--------|--------|
| `IToolCatalog` | 工具注册与发现 |
| `IToolResolver` | 根据 Run 上下文选择工具 |
| `IToolInvoker` | 执行具体工具 |
| `IToolProvider` | 从外部来源提供工具 |
| `IToolPolicy` | 工具级权限检查 |
| `IToolSchemaProvider` | 提供模型可见的工具 Schema |

MCP Client 是 Tool Provider 和 Tool Invoker 的一种实现，而不是整个 Tool 模块的基础抽象。

## 7.3 Runtime 模块



```csharp
public interface IRuntimeProvider
{
    ValueTask<RuntimeLease> AcquireAsync(
        RuntimeRequest request,
        CancellationToken cancellationToken);

    ValueTask ReleaseAsync(
        RuntimeLease lease,
        CancellationToken cancellationToken);
}

public interface IProcessExecutor
{
    Task<ProcessHandle> StartAsync(
        ProcessRequest request,
        CancellationToken cancellationToken);
}

public interface IWorkspaceManager
{
    Task<WorkspaceHandle> PrepareAsync(
        WorkspaceRequest request,
        CancellationToken cancellationToken);

    Task ReleaseAsync(
        string workspaceId,
        CancellationToken cancellationToken);
}
```



Runtime 内部可以进一步拆成：

| 抽象 | Local | Container | Remote |
|--------|--------|--------|--------|
| Workspace | 本地目录 | Volume / Mount | 远程文件系统 |
| Process | System.Diagnostics.Process | Podman Exec | RPC Process Host |
| Sandbox | 本机隔离机制 | 容器隔离 | 远程隔离环境 |
| Resource | 本机资源管理 | CPU/Memory Limit | 远程配额 |
| Network | 本机网络 | 容器网络 | 远程访问代理 |
| Service Hosting | 本地端口 | 容器端口映射 | 远程 Web Proxy |

对于 Coding Agent 的 Node.js/.NET 混合执行环境，SDK 版本、依赖缓存、容器镜像、Git Worktree 都应该由 Runtime 管理，而不是由 Agent Core 管理。

---

# 八、IoC 整体设计

这是整个模块化体系能否真正实现可替换性的关键。

建议把 IoC 分为三个阶段。

### 1\. Composition Time

应用启动

注册 Core、Harness、Adapter、Store、Provider

IServiceCollection / IServiceProvider

### 2\. Resolution Time

Run 创建

根据 Agent Definition 解析执行配置与能力组合

Registry / Resolver / Factory

### 3\. Execution Time

Run 执行中

动态选择模型、工具、Harness 和运行资源

Execution Scope / Policy / Runtime Lease

**DI 解决对象如何创建，Resolver 解决应该选择哪个对象，Runtime 解决对象在哪里执行。**

这三个职责不应该全部交给 IServiceProvider。

## 8.1 模块注册规范

每个模块实现项目对外提供自己的 `AddXxx()` 扩展方法。

例如：



```csharp
public static class ExecutionServiceCollectionExtensions
{
    public static IServiceCollection AddAgentExecution(
        this IServiceCollection services)
    {
        services.TryAddScoped<
            IExecutionEngine,
            AgentExecutionEngine>();

        services.TryAddScoped<
            IActionDispatcher,
            ActionDispatcher>();

        services.TryAddScoped<
            IHarnessResolver,
            HarnessResolver>();

        return services;
    }
}
```



使用 `TryAdd` 注册可以被 Host 替换的默认实现，使用 `TryAddEnumerable` 注册需要共同参与执行的多个实现。



```csharp
services.TryAddEnumerable(
    ServiceDescriptor.Scoped<
        IActionHandler,
        ModelCallActionHandler>());

services.TryAddEnumerable(
    ServiceDescriptor.Scoped<
        IActionHandler,
        ToolCallActionHandler>());
```



这样 Core 不需要维护一个固定的 ActionType switch。

## 8.2 Keyed Services 与动态 Resolver

\.NET 原生 DI 已经支持 Keyed Services，非常适合注册多个 Harness 实现。



```csharp
services.AddKeyedScoped<IAgentHarness, ReActHarness>(
    "react");

services.AddKeyedScoped<IAgentHarness, PlanExecuteHarness>(
    "plan-execute");

services.AddKeyedScoped<IAgentHarness, SupervisorHarness>(
    "supervisor");
```



对 Core 暴露 Resolver 接口。



```csharp
public interface IHarnessResolver
{
    IAgentHarness Resolve(string harnessId);
}
```



实现层负责使用 IoC：



```csharp
internal sealed class HarnessResolver(
    IServiceProvider services
) : IHarnessResolver
{
    public IAgentHarness Resolve(string harnessId)
    {
        return services
            .GetRequiredKeyedService<IAgentHarness>(
                harnessId);
    }
}
```



这里允许 Resolver 内部使用 IServiceProvider，但不能让 Core、Harness、Tool 等业务模块直接通过 IServiceProvider 获取任意依赖。

否则整个架构最终会退化为 Service Locator。

## 8.3 Registry 和 IoC 的区别

这是设计动态 Agent 平台时容易忽略的一点。

| 组件 | 管理对象 | 是否动态变化 |
|--------|--------|--------|
| DI Container | 实现类型、对象生命周期 | 启动后基本固定 |
| Harness Registry | Harness 描述与版本 | 可以动态变化 |
| Model Catalog | 模型定义与能力 | 可以动态变化 |
| Provider Registry | Provider 配置与凭据引用 | 可以动态变化 |
| Tool Registry | 工具定义、MCP Server | 可以动态变化 |
| Agent Registry | Agent Definition | 可以动态变化 |
| Resolver | 根据当前上下文选择实现 | 每次执行均可变化 |

例如，用户在 UI 中添加一个 OpenAI Compatible Provider，不应该要求重启应用或重新构建 IServiceProvider。

正确流程是：



```mermaid
flowchart LR
    A[Provider Configuration] --> B[Provider Registry]
    B --> C[Model Resolver]
    D[DI Protocol Adapter] --> C
    C --> E[Model Client Factory]
    E --> F[Model Client]
```



IoC 注册的是 OpenAI Compatible 协议实现；Registry 保存的是用户创建的具体 Provider 实例配置。

这同样适用于 MCP Server、远程 Agent Host 和 Agent Definition。

---

# 九、IoC Scope 与生命周期设计

不建议直接使用 ASP.NET Core 的 Request Scope 作为 Agent 执行生命周期。

Agent Run 可能持续数分钟、数小时，甚至等待人工审批后第二天继续执行。

## 9.1 Scope 层次

这是逻辑生命周期模型。Microsoft DI 的 Scope 实际上是平级的，不会自动继承父 Scope 的 Scoped 实例。

| 组件 | 推荐生命周期 | 原因 |
|--------|--------|--------|
| ModelCatalog | Singleton | 全局模型目录 |
| ToolRegistry | Singleton | 全局工具定义 |
| AgentRegistry | Singleton | Agent 定义管理 |
| RuntimeProvider | Singleton | 运行资源统一管理 |
| HttpClientFactory | Singleton 管理 | 连接复用 |
| ExecutionEngine | Scoped | 当前执行片段 |
| Harness | Scoped | 当前执行策略实例 |
| ActionDispatcher | Scoped | 当前执行上下文 |
| ActionHandler | Scoped / Transient | 根据动作需求 |
| DbContext | 短生命周期 | 避免长时间跟踪实体 |
| ContextBuilder | Scoped / Transient | 上下文构建 |
| RunState | 显式领域对象 | 不依赖 DI 生命周期 |
| Workspace | Runtime Lease | 独立资源生命周期 |

## 9.2 Run Scope 的创建

由 Execution.Hosting 负责创建和释放执行 Scope。



```csharp
public sealed class RunWorker(
    IServiceScopeFactory scopeFactory)
{
    public async Task ExecuteAsync(
        RunWorkItem workItem,
        CancellationToken cancellationToken)
    {
        await using var scope =
            scopeFactory.CreateAsyncScope();

        var engine = scope.ServiceProvider
            .GetRequiredService<IExecutionEngine>();

        await engine.ExecuteAsync(
            workItem,
            cancellationToken);
    }
}
```



推荐 Scope 的生命周期对应一次连续执行片段（Run Activation），而不是一个可能无限期等待的逻辑 Run。

例如：



```mermaid
flowchart TD
    A[Run Created] --> B[Create Scope A]
    B --> C[Execute Steps]
    C --> D[Waiting for Approval]
    D --> E[Save Checkpoint]
    E --> F[Dispose Scope A]
    F --> G[Approval Received]
    G --> H[Create Scope B]
    H --> I[Restore Checkpoint]
    I --> J[Continue Execution]
    J --> K[Complete and Dispose]
```



这意味着 Harness 的可恢复状态必须保存在 `HarnessStateSnapshot` 中，而不能仅仅保存在 Scoped 对象的私有字段里。

并行动作如果需要独立 Scope，应显式传递 ActionExecutionContext，不能假设新 Scope 可以继承当前 Run Scope 的对象。

---

# 十、Execution Middleware 与横切能力

除了 DI，还需要一套类似 ASP.NET Core Middleware 的执行管道。

建议至少区分三个 Pipeline。

Action Middleware 示例：



```csharp
public delegate ValueTask<Observation> ActionDelegate(
    ActionInvocation invocation,
    CancellationToken cancellationToken);

public interface IActionMiddleware
{
    ValueTask<Observation> InvokeAsync(
        ActionInvocation invocation,
        ActionDelegate next,
        CancellationToken cancellationToken);
}
```



IoC 注册：



```csharp
services.AddScoped<IActionMiddleware, AuditMiddleware>();

services.AddScoped<IActionMiddleware, PolicyMiddleware>();

services.AddScoped<IActionMiddleware, TimeoutMiddleware>();

services.AddScoped<IActionMiddleware, RetryMiddleware>();
```



Middleware 适合处理与执行过程有关的横切能力，例如：

| 能力 | 适合的扩展机制 |
|--------|--------|
| 日志、Tracing | Middleware / Decorator |
| 权限检查 | Policy Middleware |
| 人工审批 | 持久化等待状态 |
| 超时、限流 | Middleware |
| Retry | 按 Action 语义决定 |
| Model Adapter | Strategy / Factory |
| Harness | Strategy / Resolver |
| Tool | Registry / Handler |
| 执行事件 | Observer / Event Sink |
| 数据持久化 | Repository / Store |
| 上下文构建 | Pipeline / Contributor |

需要特别注意，人工审批不能通过一个 Middleware 无限期等待 TaskCompletionSource 实现。应该返回需要等待的状态，由 Core 持久化并释放 Scope。

同样，具有外部副作用的 ToolCall 不能默认自动重试，必须考虑幂等性和动作执行结果的不确定性。

---

# 十一、完整 IoC Composition Root

最终的 Host 可以采用类似下面的 Fluent Builder 形式。

以下 API 是建议实现的自定义注册 API，并不是 .NET 已经内置的 Agent API。



```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddAgentPlatform(platform =>
    {
        platform
            .AddExecutionCore()
            .AddNativeAgent()
            .AddSessionManagement()
            .AddContextPipeline()
            .AddArtifactManagement();

        platform.Harnesses
            .AddReAct("react")
            .AddPlanExecute("plan-execute")
            .AddSupervisor("supervisor");

        platform.Models
            .AddOpenAIProtocol()
            .AddAnthropicProtocol()
            .AddGoogleProtocol();

        platform.Tools
            .AddMcp()
            .AddBuiltInTools();

        platform.Runtimes
            .AddLocal("local")
            .AddContainer("container")
            .AddRemote("remote");

        platform.Providers
            .AddCodex()
            .AddOpenCode()
            .AddPi();

        platform.Persistence
            .UsePostgreSql(
                builder.Configuration
                    .GetConnectionString("AgentDb")!);

        platform
            .AddPolicyEngine()
            .AddOrchestration()
            .AddObservability();
    });

builder.Services.AddHostedService<AgentRunWorker>();

await builder.Build().RunAsync();
```



建议 Fluent Builder 本身不持有任何运行时对象。



```csharp
public sealed class AgentPlatformBuilder(
    IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;
}
```



每个模块通过扩展方法增强 Builder。



```csharp
public static class ReActRegistrationExtensions
{
    public static AgentPlatformBuilder AddReActHarness(
        this AgentPlatformBuilder builder,
        string key = "react")
    {
        builder.Services
            .AddKeyedScoped<IAgentHarness, ReActHarness>(
                key);

        return builder;
    }
}
```



这样不需要引入全局的 `IModuleManager`，也不需要在所有模块中实现统一的 Module 生命周期接口。

除非后续确实需要动态插件加载，否则普通模块化 DI 注册已经足够。

---

# 十二、运行时动态组装 Agent

IoC 注册完成之后，真正运行的 Agent 应该由配置驱动，而不是每个 Agent 都实现一个新的 C\# 类。

## 12.1 Agent Definition



```json
{
  "id": "coding-agent",
  "version": 3,
  "executor": "native",
  "harness": "plan-execute",
  "modelBinding": "primary-coding-model",
  "runtime": "container",
  "capabilities": [
    "model",
    "filesystem",
    "terminal",
    "git",
    "mcp",
    "delegate-agent"
  ],
  "context": {
    "pipeline": "coding-context",
    "memory": "project-memory"
  },
  "policy": {
    "profile": "coding-restricted",
    "maxSteps": 100,
    "requireApproval": [
      "git.push",
      "network.external"
    ]
  }
}
```



## 12.2 动态 Agent 组装模拟

下面的交互示例展示同一套 IoC 容器如何根据不同 Agent 配置，生成不同的执行依赖组合。

## Agent Composition Simulator

Agent Executor

- Native
- Codex
- OpenCode
当前所选项不可用。

Runtime

- Local
- Container
- Remote
当前所选项不可用。

- [ ] MCP \(当前所选项不可用。)

- [ ] 人工审批策略 \(当前所选项不可用。)

---

RunEventSink

ArtifactStore

[复制执行配置]

## 12.3 Agent 解析过程



```csharp
public interface IAgentDefinitionResolver
{
    ValueTask<ResolvedAgentDefinition> ResolveAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken);
}

public interface IAgentExecutorResolver
{
    IAgentExecutor Resolve(string executorId);
}
```



整个动态解析过程：



```mermaid
flowchart TD
    A[AgentRunRequest] --> B[Agent Definition Resolver]
    B --> C[Resolved Execution Profile]
    C --> D[Executor Resolver]
    D --> E[Native Executor]
    D --> F[External Executor]
    E --> G[Harness Resolver]
    E --> H[Capability Resolver]
    E --> I[Runtime Resolver]
    F --> I
    G --> J[Run Activation]
    H --> J
    I --> J
```



Registry 负责定义，Resolver 负责解析，IoC 负责实例化。

---

# 十三、跨层数据流与 DI 的完整结合

下面以一次 Coding Agent Run 为例，将前面的六类数据流落实到 .NET 接口上。

指令 / 动作

反馈 / 事件

上下文

控制

| 数据流 | 对应接口 | 传输方式 |
|--------|--------|--------|
| Command | `IAgentExecutor` | 方法调用 / RPC / Queue |
| Context | `IContextResolver` | Snapshot / Reference |
| Action | `IActionDispatcher` | 类型化请求 |
| Event | `IRunEventSink` | Channel / Event Store / Bus |
| Artifact | `IArtifactStore` | 文件流 / ArtifactRef |
| Control | `IRunController` | Command / Signal / RPC |

这里有一个重要的设计原则：

**跨层传递数据，不跨层传递服务实例。**

例如不应该把 IServiceProvider、DbContext、HttpClient、RuntimeProvider 放进 RunContext 中，随后传递给各个模块。

RunContext 应该是明确的执行数据：



```csharp
public sealed record ActionExecutionContext(
    string RunId,
    string StepId,
    string ActionId,
    string? WorkspaceId,
    string? RuntimeLeaseId,
    SecurityContext Security,
    CorrelationContext Correlation
);
```



服务通过构造函数注入，执行数据通过方法参数传递。

---

# 十四、插件架构与 IoC 的边界

考虑到后续需要支持服务端插件、客户端插件以及第三方 Agent 扩展，可以分三个等级实现。

**Level 1**

编译期模块

---

ProjectReference / NuGet

AddXxx 注册

启动时组装

共享 IoC

(MVP 推荐)

**Level 2**

进程内插件

---

AssemblyLoadContext

动态程序集

独立依赖解析

插件容器

**Level 3**

进程外插件

---

MCP / RPC / HTTP

语言无关

独立生命周期

安全隔离

| 扩展点 | 优先采用 |
|--------|--------|
| Harness 实现 | 编译期模块 |
| Model Protocol Adapter | 编译期模块 |
| Persistence Adapter | 编译期模块 |
| 第三方 Tool | MCP / 进程外插件 |
| 外部 Coding Agent | 独立进程 / RPC |
| 自定义业务能力 | 编译期模块或进程外插件 |
| UI 插件 | 独立客户端插件体系 |
| 不可信插件 | 独立进程或 Sandbox |

\.NET 的 AssemblyLoadContext 可以解决程序集加载、部分依赖隔离和卸载问题，但不是安全沙箱。

如果需要运行时热加载插件，也不建议修改已经构建好的 Root ServiceProvider。可以为插件建立独立容器，通过稳定的 Plugin Contract 与宿主交互。

---

# 十五、部署架构与 IoC Composition Root

项目架构与部署架构应该分开设计。

同一个 Solution 可以根据 Host 的不同组装方式形成不同的部署形态。

- 单体 MVP
- 独立 Worker
- 分布式平台
当前所选项不可用。

| Host | 应注册的模块 | 不需要注册 |
|--------|--------|--------|
| Host.Api | Application、Orchestration、远程 Executor | 远程执行模式下的具体 Harness |
| Host.Worker | Core、Harness、Capability、Provider | UI、项目管理 |
| Host.Runtime | Workspace、Process、Sandbox | Model、Harness |
| Host.Cli | Core、Harness、Model、Tool | Task Scheduler、Workbench |
| Host.Desktop | Application Client、Local Agent Host | 云端调度实现 |

这使得整个 Agent Framework 可以独立于多 Agent 工作台使用。

---

# 十六、架构约束与自动化测试

仅仅通过文档约定依赖边界是不够的，建议建立专门的 Architecture Tests 项目。

可以使用 NetArchTest、ArchUnitNET，或者直接分析 csproj 的 ProjectReference。

例如：



```csharp
[Fact]
public void ExecutionCore_Should_Not_Depend_On_Adapters()
{
    var result = Types
        .InAssembly(typeof(AgentExecutionEngine).Assembly)
        .ShouldNot()
        .HaveDependencyOnAny(
            "Agent.Models.OpenAI",
            "Agent.Tools.Mcp",
            "Agent.Runtime.Container",
            "Agent.Persistence.PostgreSql",
            "Microsoft.AspNetCore",
            "Agent.Orchestration")
        .GetResult();

    Assert.True(result.IsSuccessful);
}
```



建议强制执行以下规则：

| 规则 | 目的 |
|--------|--------|
| Abstractions 不引用实现项目 | 防止循环依赖 |
| Core 不引用 Adapter | 保证可替换性 |
| Capability 不引用 Orchestration | 保证独立使用 |
| 业务模块不引用 Host | 防止反向依赖 |
| 禁止业务类直接注入 IServiceProvider | 防止 Service Locator |
| 禁止模块内部 BuildServiceProvider | 防止重复容器 |
| 禁止 Singleton 捕获 Scoped | 防止生命周期错误 |
| 禁止 ExecutionContext 包含服务实例 | 保证跨进程传输 |
| 公共事件和快照必须可序列化 | 支持恢复和远程执行 |
| 外部 Agent 必须声明能力差异 | 避免虚假的统一抽象 |

Host 构建时应开启 `ValidateScopes` 和 `ValidateOnBuild`，同时为 Keyed Services 和动态 Resolver 建立独立的组装测试。

---

# 十七、MVP 项目裁剪建议

虽然前面列出了完整架构，但第一阶段不需要几十个项目。

我建议先实现下面这组项目。

Phase 1 可以先使用 InMemory StateStore、本地 Tool 和简单的模型适配器。重点验证 Core、Harness、ActionHandler 之间的边界，而不是提前实现所有基础设施。

后续再把 Models、Tools 等模块内部的 Abstractions 和 Adapter 拆成独立程序集。

---

# 十八、最终架构决策汇总

| 设计维度 | 推荐方案 |
|--------|--------|
| 基础框架 | \.NET 10 |
| 整体架构 | Modular Architecture + Ports &amp; Adapters |
| IoC 容器 | Microsoft.Extensions.DependencyInjection |
| 模块注册 | IServiceCollection Extensions |
| 多实现选择 | Keyed Services + Resolver |
| 动态配置 | Registry + Catalog + Factory |
| 执行核心 | 通用状态推进引擎 |
| 执行策略 | 可替换 Harness |
| 能力接入 | ActionHandler + Capability Bridge |
| 横切能力 | Middleware + Policy |
| 执行生命周期 | Run Activation Scope |
| 持久化 | Store 接口 + Checkpoint |
| 多 Agent 接入 | Agent Execution Contract |
| 插件扩展 | NuGet 模块优先，进程外插件其次 |
| 跨层通信 | Command / Event / Reference |
| 部署方式 | 模块化单体逐步演进到控制面与执行面分离 |

最终可以将整个架构归纳为以下模型。

IoC 负责组装，Resolver 负责选择，Core 负责执行，Harness 负责决策，Capability 负责能力，Runtime 负责资源。

这套方案中，我认为最值得优先稳定的不是具体的 .NET Project 数量，而是四个架构边界：

1. **Execution Contract**：隔离应用、编排与具体 Agent 实现。
2. **Harness Contract**：隔离执行机制与执行策略。
3. **Action Contract**：隔离 Agent Core 与外部能力。
4. **Runtime Contract**：隔离 Agent 执行逻辑与实际运行环境。

只要这四个边界稳定，后续新增模型协议、非线性对话、动态 Harness、多 Agent 协作、远程 Runtime，都可以作为外围模块持续演进。

以上为架构设计及接口示意，尚未创建实际 Solution 或进行编译验证。其中项目粒度、Action 序列化方式、持久化一致性协议、插件热加载机制仍属于需要在实现阶段进一步确定的设计决策。

## user

考虑当前Microsoft已提供的相关的能力/包/项目，如AutoGen/Microsoft.Agent.Framework/Microsoft.Extensions.AI等（不局限于提出的这些项目），能覆盖以上多少功能？分别在什么程度？开箱即用？不可用？需修改？

## assistant

This response couldn’t load.

## user

当前还是自研为主，官方项目作为参考

## assistant

那么需要调整上一版的选型结论：**以自研 Agent Framework 为主线，Microsoft 官方项目作为架构参考、基础能力来源及兼容对象，而不是作为默认执行引擎。**

这意味着 Agent Core、Harness、Context、Session、Action Pipeline 等核心模块的设计权和执行控制权都由自己的框架持有。

Microsoft Agent Framework（以下简称 MAF）可以作为一个可选的 Agent Provider，但不应该成为整个框架的基础依赖。

# 一、重新确定自主研发边界

自主研发并不意味着所有代码都要自己写，而是要区分三种所有权：

| 所有权 | 含义 | 策略 |
|--------|--------|--------|
| Contract Ownership | 谁定义接口及数据模型 | 核心契约自研 |
| Execution Ownership | 谁控制执行循环和状态 | 自研 |
| Implementation Ownership | 谁提供具体功能实现 | 可以复用第三方 |

例如，可以使用 Microsoft.Extensions.AI 完成模型调用，但模型选择、协议选择、调用时机、调用状态及结果处理仍然由自研框架决定。

# 二、修订后的官方项目使用策略

| 官方项目 | 使用方式 | 是否作为核心依赖 |
|--------|--------|--------|
| Microsoft Agent Framework | 源码参考 + 可选 Adapter | 否 |
| AutoGen | 架构与执行模式参考 | 否 |
| Semantic Kernel | Plugin、Function、Filter 设计参考 | 否 |
| Microsoft.Extensions.AI.Abstractions | 模型和工具互操作 | 可选 |
| Microsoft.Extensions.AI | 模型调用实现及 Middleware | Adapter 层 |
| ModelContextProtocol | MCP 协议实现 | Adapter 层 |
| Microsoft.Extensions.VectorData | 向量数据库适配 | Adapter 层 |
| Microsoft.Extensions.DataIngestion | 数据处理实现参考或复用 | Adapter 层 |
| Microsoft.Extensions.AI.Evaluation | 评估能力 | 可选模块 |
| Copilot SDK | 外部 Agent 接入 | Provider 层 |
| Durable Task | 持久执行机制参考或后端 | 可选 |
| Orleans | 分布式状态管理参考或后端 | 可选 |
| Aspire | 开发及集成测试 | Host 层 |
| Microsoft.Extensions.DependencyInjection | IoC | 是 |
| Microsoft.Extensions.Hosting | Host 生命周期 | 是 |
| OpenTelemetry | 可观测性 | 基础设施层 |

其中需要重新考虑的是 MEAI：上一版建议直接替换自研 Model 抽象，现在建议**保留自研 Model Contract，同时提供 MEAI Bridge**。

原因是你的目标不仅是统一调用模型，还要保留不同模型协议各自的特性。

---

# 三、各模块应当参考哪些官方实现

## 3.1 核心模块参考矩阵

| 自研模块 | 主要参考对象 | 值得借鉴的设计 | 不直接采用的部分 |
|--------|--------|--------|--------|
| Execution Core | MAF、MEAI | 执行循环、Streaming、Middleware | Run 生命周期 |
| Harness | MAF Harness、AutoGen | Agent Modes、协作策略 | Harness 接口及状态模型 |
| Model | MEAI | Content 类型、Client Pipeline | 模型管理与协议选择 |
| Tool | MEAI、Semantic Kernel | Function Schema、Filter | 工具注册及执行控制 |
| Context | MAF | Context Provider、History Provider | Context 所有权 |
| Memory | MAF、VectorData | 记忆注入及检索 | 记忆生命周期 |
| Session | MAF | Session 序列化 | Conversation DAG |
| Workflow | MAF Workflows | Executor、Edge、Checkpoint | 任务领域模型 |
| Multi-Agent | AutoGen | 消息路由、Agent Runtime | 平台执行契约 |
| Durable Execution | Durable Task | Checkpoint、Replay、Signal | 执行状态机 |
| Distributed Runtime | Orleans | Activation、Lease、状态隔离 | Sandbox 管理 |
| Plugin | Semantic Kernel | Plugin 注册、函数发现 | 平台插件协议 |
| Policy | MAF、MEAI | 审批、Invocation Filter | 权限体系 |
| Evaluation | MEAI Evaluation | Evaluator、指标组合 | Task 验收流程 |

## 3.2 源码研究优先级

# 01

****

重点研究模型调用、内容类型系统、Function Invocation、Streaming、DelegatingChatClient、DI Builder。

对应自研 Model、Tool、Action Pipeline。

---

# 02

****

重点研究 AIAgent、ChatClientAgent、Harness、AgentSession、Context Provider、Workflow、Checkpoint。

对应自研 Agent Core、Harness、Context、Session、Orchestration。

---

# 03

****

重点研究 Agent Runtime、消息路由、Agent Identity、Group Chat、Supervisor、事件驱动执行。

对应自研 Multi-Agent Runtime 与协作机制。

---

# 04

****

重点研究 Plugin、Function Metadata、Invocation Filter、服务选择和能力组合。

对应自研 Capability、Plugin、Tool Registry。

---

# 05

** / **

重点研究持久执行、状态恢复、Activation、消息调度、并发控制及生命周期管理。

对应自研 Execution Hosting、Scheduler、Distributed Runtime。

---

# 四、调整后的整体架构

核心架构不再围绕 Microsoft Agent Framework 组织，而是围绕自主定义的执行体系组织。

自研 Native Engine 是主线；Microsoft Agent Framework 与其他完整 Agent 处于同一个可选 Provider 层级。

## 核心变化

| 上一版建议 | 当前修订 |
|--------|--------|
| MAF 作为默认 Engine | Native Engine 作为默认 Engine |
| MAF Harness 优先 | 自研 IHarness |
| MEAI 替代 Model Contract | 自研 Contract + MEAI Bridge |
| MEAI 替代 Tool Contract | 自研 Contract + AIFunction Bridge |
| MAF Session 作为执行状态载体 | 自研 Session / Checkpoint |
| MAF Workflow 优先 | 自研编排抽象，按需适配 |
| 后期实现 Native Core | 第一阶段实现 Native Core |
| 官方框架能力驱动架构 | 自研架构需求驱动官方能力复用 |

---

# 五、核心抽象与官方抽象的关系

建议采用**原生契约 + 双向互操作 Bridge**，而不是简单地在官方接口外面包一层同名接口。

## 5.1 Model Bridge



```mermaid
flowchart LR
    A[Native IModelClient] --> B[MEAI Adapter]
    B --> C[IChatClient]
    A --> D[Native Protocol Adapter]
    D --> E[Provider API]
    C --> E
```



自研 Model Contract 负责定义平台真正需要的能力：



```csharp
public interface IModelClient
{
    ModelCapabilities Capabilities { get; }

    IAsyncEnumerable<ModelEvent> GenerateAsync(
        ModelRequest request,
        CancellationToken cancellationToken);
}
```



MEAI Bridge 则实现互操作：



```csharp
public sealed class MeaiModelClient(
    IChatClient chatClient) : IModelClient
{
    // Native ModelRequest → ChatMessage / ChatOptions
    // ChatResponseUpdate → Native ModelEvent
    // Provider metadata mapping
}
```



同时可以提供反向适配器，使自研模型客户端能够被 Microsoft 生态使用。



```text
Native IModelClient
    ↔ MEAI IChatClient
```



需要避免为了统一接口而丢失 Responses API 的状态化调用、Provider-specific Content、Reasoning、Cache Control 等特性。

如果某个协议特性无法通过 MEAI 完整表达，则直接实现 Native Protocol Adapter。

## 5.2 Tool Bridge



```mermaid
flowchart TD
    A[Native Tool Contract] --> B[Native Function Tool]
    A --> C[AIFunction Adapter]
    A --> D[MCP Tool Adapter]
    A --> E[Sandbox Tool]
    A --> F[Remote Tool]
```



自研 Tool Contract 不应该仅仅描述一个函数，还应包含平台所需要的执行语义。

| 元数据 | 用途 |
|--------|--------|
| Input / Output Schema | 模型交互 |
| Side Effect | 副作用判断 |
| Idempotency | 重试策略 |
| Permission | 授权 |
| Runtime Requirement | 执行环境选择 |
| Resource Requirement | 资源调度 |
| Approval Requirement | 人工审批 |
| Timeout | 执行控制 |
| Concurrency Policy | 并发控制 |
| Artifact Output | 产物管理 |

这些是自研 Tool 模块相对于通用 AI Function 抽象的实际价值。

## 5.3 Agent Bridge



```text
IAgentExecutor
    ├── NativeAgentExecutor
    ├── MafAgentExecutor
    ├── CodexAgentExecutor
    ├── OpenCodeAgentExecutor
    └── CopilotAgentExecutor
```



MAF Adapter 的作用除了提供一种可选 Agent，还可以作为自研 Agent Core 的行为对照组。

使用相同模型、工具、任务和上下文，比较执行结果、Token 消耗、工具调用次数、异常恢复能力。

---

# 六、修订后的项目结构



```text
src/
├── Core/
│   ├── Agent.Primitives
│   ├── Agent.Execution.Abstractions
│   ├── Agent.Execution.Core
│   └── Agent.Execution.Hosting
│
├── Harness/
│   ├── Agent.Harness.Abstractions
│   ├── Agent.Harness.ReAct
│   ├── Agent.Harness.PlanExecute
│   └── Agent.Harness.Supervisor
│
├── Capabilities/
│   ├── Agent.Models.Abstractions
│   ├── Agent.Models.Core
│   ├── Agent.Tools.Abstractions
│   ├── Agent.Tools.Core
│   ├── Agent.Context.Abstractions
│   ├── Agent.Context.Core
│   ├── Agent.Memory
│   └── Agent.Capabilities.Bridges
│
├── Sessions/
│   ├── Agent.Sessions.Abstractions
│   └── Agent.Sessions.Core
│
├── Runtime/
│   ├── Agent.Runtime.Abstractions
│   ├── Agent.Runtime.Local
│   ├── Agent.Runtime.Container
│   └── Agent.Runtime.Remote
│
├── Orchestration/
│   ├── Agent.Orchestration.Abstractions
│   ├── Agent.Orchestration.Core
│   ├── Agent.Workflows
│   └── Agent.Scheduler
│
├── Integrations/
│   ├── Agent.Integrations.MEAI
│   ├── Agent.Integrations.MAF
│   ├── Agent.Integrations.Mcp
│   ├── Agent.Integrations.VectorData
│   ├── Agent.Integrations.Evaluation
│   ├── Agent.Integrations.OpenAI
│   └── Agent.Integrations.Anthropic
│
├── Providers/
│   ├── Agent.Providers.Native
│   ├── Agent.Providers.Codex
│   ├── Agent.Providers.OpenCode
│   └── Agent.Providers.Copilot
│
├── Infrastructure/
│   ├── Agent.Persistence
│   ├── Agent.Security
│   └── Agent.Observability
│
├── Application/
│   └── Agent.Workbench.Application
│
└── Hosts/
    ├── Agent.Host.Cli
    ├── Agent.Host.Api
    ├── Agent.Host.Worker
    └── Agent.Host.Runtime
```



相比之前的项目结构，新增了明确的 `Integrations` 模块域。

它负责隔离所有 AI 框架及第三方 SDK 依赖，避免这些依赖逐渐渗透到 Core。

# 七、IoC 与依赖隔离

建议所有 AI 生态依赖都通过 Host 选择性注册。



```csharp
services.AddAgentPlatform(platform =>
{
    // 自研核心
    platform.AddExecutionCore();
    platform.AddNativeAgent();

    platform.AddReActHarness();
    platform.AddPlanExecuteHarness();
    platform.AddSupervisorHarness();

    platform.AddModelManagement();
    platform.AddToolManagement();
    platform.AddContextManagement();
    platform.AddSessionManagement();

    // 可选官方能力
    platform.AddMeaiIntegration();
    platform.AddMcpIntegration();

    // 可选外部 Agent
    platform.AddMafProvider();
    platform.AddCodexProvider();
    platform.AddOpenCodeProvider();

    // 自研 Runtime
    platform.AddLocalRuntime();
    platform.AddContainerRuntime();
});
```



以上为自定义 Builder API 的设计示意。

## 编译期依赖白名单

| 项目 | \.NET 基础库 | MEAI | MAF | MCP SDK |
|--------|--------|--------|--------|--------|
| Execution.Abstractions | ✓ | — | — | — |
| Execution.Core | ✓ | — | — | — |
| Harness.Abstractions | ✓ | — | — | — |
| Harness.ReAct | ✓ | — | — | — |
| Models.Abstractions | ✓ | — | — | — |
| Tools.Abstractions | ✓ | — | — | — |
| Integrations.MEAI | ✓ | ✓ | — | — |
| Integrations.MAF | ✓ | 按需 | ✓ | 按需 |
| Integrations.Mcp | ✓ | 按需 | — | ✓ |
| Host | ✓ | 按需 | 按需 | 按需 |

这里的 .NET 基础库包括 BCL 及按模块需要使用的 Microsoft.Extensions 基础设施包。

**验收标准：移除所有 Microsoft AI 相关 NuGet 包之后，Native Core、Harness、Session、Runtime 仍然可以编译，并通过使用 Fake Model 和 Fake Tool 的核心测试。**

---

# 八、自研范围与研发优先级

## 建议的自主实现投入比例

自主实现

复用现有实现

比例表达建议的研发边界，不是实际代码量或工时估算。

# 九、重新确定 MVP 演进路线

# 十、最终确定的架构原则

后续围绕这套 Agent Platform 进行设计时，建议遵循以下原则：

1. **自研核心契约**：不让第三方 Agent Framework 决定平台的数据模型。
2. **自研执行机制**：Core、Harness、Action、State 的控制权始终由平台持有。
3. **参考成熟设计**：优先研究 Microsoft 官方项目源码，避免重复探索已经解决的问题。
4. **复用底层实现**：协议 SDK、IoC、HTTP、存储、遥测等不重复造轮子。
5. **通过 Adapter 互操作**：兼容 MEAI、MAF、MCP 以及外部 Agent 生态。
6. **第三方依赖可移除**：任意 AI Framework 的移除不应导致 Native Core 无法运行。

需要保留一个设计上的取舍：自研 Model 和 Tool 契约会增加互操作映射与长期维护成本，因此只应该为真实的语义差异建立自己的抽象，而不是机械地复制官方接口。

**最终定位是构建一套自主的 .NET Agent Framework，在其之上构建多 Agent Runtime，再在 Runtime 之上构建任务驱动的多 Agent 工作台。**

Microsoft 的项目是设计参考和生态兼容对象，而不是整个架构的地基。

## user

根据这篇研究，重新划分当前项目的模块和项目边界，是对当前项目重新组织，不要完全照搬方案。

## assistant

这次应该以**当前项目的实际代码、已有模块、依赖关系和实现进度为基础进行重构**，而不是重新设计一个理想化的 Agent Framework，再将现有代码强行迁移进去。

前面对 Microsoft Agent Framework、AutoGen、Microsoft.Extensions.AI 的研究，主要作为判断模块职责、抽象粒度、依赖方向和扩展机制的依据。

我建议采用以下重组原则：

- **保留**：当前已经合理的模块、接口和实现。
- **合并**：职责相近、没有独立演进价值、过度拆分的项目。
- **拆分**：存在明显职责混合、依赖污染或独立替换需求的模块。
- **迁移**：将放置在错误层级的类型和实现移动到正确的模块。
- **新增**：仅补充当前确实缺失且有实际需求的抽象。
- **延后**：暂时没有实现需求的模块，不提前创建空项目。

## 一、先确认当前项目基线

结合之前的研究记录，当前项目应该是以 .NET 10 实现的自研 Coding Agent（此前暂定名 `MinGo.Agent`），而不是直接构建完整的多 Agent 工作台。

但目前我没有获取到该项目实际的 Solution、`.csproj`、源码目录及项目引用关系。因此，还不能准确判断哪些现有项目应该合并、拆分或迁移。

**请提供当前项目的 GitHub 仓库地址，或者上传当前项目源码。** 如果项目尚未推送到 GitHub，也可以先提供项目结构。

## 二、本次重组重点审查的模块边界

以下不是新的目标项目清单，而是对现有项目进行审查时使用的职责划分依据。

| 模块域 | 重点审查内容 | 参考项目 |
|--------|--------|--------|
| Agent Core | 执行机制与决策策略是否耦合 | MEAI、MAF |
| Harness | 是否能够独立替换执行策略 | MAF、AutoGen、Pi |
| Models | 模型定义、Provider、协议、调用是否分离 | MEAI、Pi |
| Tools | 工具定义、发现、执行、权限是否混合 | MEAI、SK |
| Context | 上下文构建、压缩、注入的所有权 | MAF |
| Session | 对话历史与执行状态是否混合 | MAF、Pi |
| Runtime | Agent 执行循环与进程运行环境是否混合 | AutoGen、Orleans |
| Extensions | 扩展点与具体扩展实现是否分离 | SK、MEAI |
| Hosting | DI 注册、生命周期、配置是否侵入核心 | \.NET Generic Host |
| Integrations | 第三方 SDK 是否污染公共契约 | Ports &amp; Adapters |

尤其需要检查以下几个容易出现边界问题的地方：

**Core 与 Harness**

Core 保留通用执行机制，Harness 决定执行策略。不一定需要立即拆成两个程序集。

---

**Model 与 Provider**

区分模型调用抽象、提供商管理、协议适配。不能仅因为存在多个 Provider 就创建大量项目。

---

**Session 与 Context**

Session 保存事实与状态，Context 负责为当前执行构建输入，两者不应该重复保存对话数据。

---

**Execution 与 Runtime**

Agent 如何执行与 Agent 在哪里执行是不同职责，需要避免 Runtime 概念泛化。

---

**Abstractions 与 Core**

只有存在独立消费方、独立实现方或依赖倒置需求时，才拆出 Abstractions 项目。

## 三、项目拆分标准

这次不再采用“一种能力对应一个 `.csproj`”的设计方式。

| 判断条件 | 组织方式 |
|--------|--------|
| 职责不同，但始终共同演进 | Namespace / Folder |
| 存在独立实现和替换需求 | 独立 Project |
| 需要隔离第三方 SDK 依赖 | 独立 Project |
| 存在多个独立契约消费方 | Abstractions Project |
| 需要独立部署 | Host Project |
| 尚未实现，仅有未来规划 | 不创建项目 |
| 仅为减少单个项目的文件数量 | 不拆分 |

## 四、最终重组应当交付的结果

获取当前项目源码后，重组方案应该包含以下内容，而不是只给出一份新的目录树。

| 交付内容 | 具体要求 |
|--------|--------|
| AS-IS 架构 | 当前实际项目结构及职责 |
| AS-IS 依赖图 | ProjectReference、NuGet 依赖 |
| 问题清单 | 职责混合、循环依赖、重复抽象 |
| TO-BE 架构 | 基于现有代码调整后的结构 |
| 项目变更矩阵 | 保留、合并、拆分、重命名、新增 |
| 类型迁移矩阵 | 具体 Interface、Class、Record 的归属 |
| 公共契约 | 明确哪些类型允许跨模块使用 |
| IoC 设计 | 注册入口、Resolver、Factory、生命周期 |
| 数据流 | 实际执行路径及跨模块调用关系 |
| 迁移步骤 | 尽量保证每个阶段都可编译 |
| 架构验收 | 依赖约束及测试要求 |

## 五、如果项目在本地

可以在项目根目录通过 PowerShell 获取第一阶段需要的结构信息：



```powershell
# 当前受 Git 管理的项目文件及 C# 源码
git ls-files -- '*.sln' '*.slnx' '*.csproj' '*.cs' '*.props' '*.targets'

# 项目定义及依赖关系
Get-ChildItem -Recurse -Filter *.csproj |
    Where-Object {
        $_.FullName -notmatch '[\\/](bin|obj)[\\/]'
    } |
    ForEach-Object {
        Write-Output "`n===== $($_.FullName) ====="
        Get-Content $_.FullName
    }
```



不过，直接提供仓库或源码更合适，因为仅通过目录结构无法准确判断接口职责和实际调用关系。

**本次重构的目标不是让当前项目更像 Microsoft Agent Framework，而是利用这些成熟项目的设计经验，让当前项目自身的模块边界更加合理、依赖更加清晰、扩展更加自然，同时避免过度设计。**

---

If you want, I can:

- 继续展开自研核心细节
- 详细说明MEAI桥接设计
- 描述自研与官方模块集成流程

