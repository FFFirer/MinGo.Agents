# 核心实现重构说明

日期：2026-12-08。本文记录已实现的改动、对应原因、迁移方式及验收结果。

本次对照 AgentResearch 的 Agent.Core、Harness.Sdk、Agent.Invocation 和 Agent.Orchestration 源码，借鉴执行与宿主分工、冻结配置、存储适配和恢复契约。MinGo.Agents 保持独立实现，不引入 AgentResearch 的项目引用，也不要求接口或目录完全一致。

约束：允许破坏性 SDK 变更；保留会话 JSON、SQLite、审批及中断恢复能力；保留现有 HTTP/SSE 使用方式；不增加业务场景；不做真实模型联调。

## 最终依赖

```mermaid
flowchart TD
    Server --> Core
    Server --> Harness
    Server --> Harness.Abstractions
    Server --> Hosting
    Server --> Invocation
    Server --> Skills
    Server --> Providers
    Server --> Tools
    Server --> Orchestration
    Server --> Harness.Sqlite
    Embedded --> Hosting
    Embedded --> Providers
    Embedded --> Skills
    Hosting --> Harness
    Hosting --> Harness.Abstractions
    Hosting --> Invocation
    Hosting --> Core
    Harness --> Core
    Harness --> Harness.Abstractions
    Harness.Sqlite --> Core
    Harness.Sqlite --> Harness.Abstractions
    Harness.Abstractions --> Core
    Skills --> Harness.Abstractions
    Providers --> Core
    Providers.ExtensionsAI --> Core
    Tools --> Core
    Orchestration --> Invocation
```

Invocation 与 Core 无其他 MinGo 项目依赖。Orchestration 的执行只依赖 Invocation，不要求本地 Harness、HTTP 服务或 SQLite。Providers.ExtensionsAI 与 Tools 只依赖 Core，Skills 只依赖 Harness.Abstractions。Harness 不再携带 SQLite 包。图中列出直接项目引用；工具和模型的实现由宿主注入。这张直接引用矩阵与运行时引用一致性由 `tests/CoreContracts/DependencyGuard.cs` 守护。

## 逐项改造方向与原因

| 项 | 改造方向及实现位置 | 原因 | 行为与验证 |
| --- | --- | --- | --- |
| 1. 隔离完整 Agent 调用 | 将调用契约、InvocationClient 和 HttpInvocationBackend 从 Hosting 迁入 `src/Sdk/Invocation`。 | 调用方和编排只需要提交、查询、取消及恢复，不应因此引用本地运行时。 | 保留原有调用认领文件、Run 关联、响应丢失后的查询与防重复提交；本地和两类 HTTP 后端契约通过。 |
| 2. 本地调用适配归宿主 | LocalInvocationBackend 留在 Hosting，命名空间改为 `MinGo.Agents.Hosting`。 | 只有该适配器需要 RunHost；依赖方向由宿主指向调用契约。 | 仍沿用同一 Invocation ID 查询和取消，审批后恢复原 Run。 |
| 3. 隔离工作流执行 | WorkflowRunner 和工作流记录迁入 `src/Sdk/Orchestration`，只引用 Invocation。 | 编排组合完整 Agent 调用，无需了解模型循环、工具或 Web 服务。 | 依赖环校验、排序、输出映射、主管路由、已提交步骤恢复和暂停继续保持原行为。 |
| 4. 注入工作流存储 | 新增 `IWorkflowStore`、InMemoryWorkflowStore、FileWorkflowStore；WorkflowRunner 不再接受目录或直接操作 JSON。 | 原来业务调度与文件持久化耦合，测试和替换存储都需要介入调度代码。两种实际适配器共用一个存储契约。 | 内存和文件存储均验证完整工作流、修订冲突、取消提交与快照隔离。 |
| 5. 工作流原子修订 | WorkflowSnapshot 增加 Revision；每次步骤变更以预期修订原子提交，替代直接改写 Steps 数组。 | 同一快照可能由多个 Runner 读取，旧写入不应静默覆盖新进度。 | 先提交 dispatching 状态及调用 ID，再执行调用；旧 JSON 缺少 Revision 时按 0 读取，下一次提交升级。 |
| 6. SQLite 成为可选适配 | SqliteSessionStore 迁入 `src/Sdk/Harness.Sqlite`，共享的 SessionCommit 移到 Harness.Abstractions。 | 使用内存或 JSON 的宿主不应加载 SQLite 托管和原生依赖；存储适配器只需要会话契约。 | 保持原命名空间、数据库表、修订算法和 JSON 导入格式；三种会话存储契约和 SQLite 重启冒烟通过。 |
| 7. 收敛 Runtime 职责 | AgentRuntime 保留会话与执行入口；`RunExecution` 处理单次运行；`SessionOperations` 处理会话互斥和纠偏；`RunRecovery` 维护中断转换；所有执行入口统一组装 HarnessRunRequest。 | 原来一次运行、会话目录、并发状态和恢复规则集中在一个类型，修改一处需要理解整条路径。 | Run 中间件可读取任务、审批决定、恢复修订及调用标识；操作锁改为幂等释放的 lease，异常、取消和提前关闭枚举仍释放会话；未知副作用保持 unknown，不自动重试。 |
| 8. 集中宿主策略 | 新增 `HarnessOptions`，Builder.Build 与 Runtime 构造入口使用同一选项记录。 | 原入口连续包含准入、工具解析、计价、审批和规则等可选委托，调用易错，新增策略会继续扩大参数列表。 | Builder 审批策略与宿主审批策略按任一要求审批组合；Server 和测试已迁移。注入对象仍由宿主管理生命周期。 |
| 9. 集中注册和工具选择 | `RuntimeRegistrations` 管理模型目录、冻结计划、工具快照及按会话解析工具；入口和热更新复用冻结逻辑。 | 全局、工作区、动态工具的拼装不应散落在运行状态转换中；模型声明与真实分派必须使用同一工具集合。 | 克隆 JSON schema，拒绝工具名冲突，保留白名单、必需工具、工作区绑定和恢复时工具可用性检查。 |
| 10. 消除预设名称特判 | HarnessDefinition 增加 `IncludeGeneralTools`，运行时依照计划能力接入动态工具。 | 原实现以 `preset.Id == general` 决定动态工具可见性，自定义预设无法复用该能力。 | 默认值保持 general 的原行为，其他预设默认关闭；测试验证自定义预设显式启用后可接入动态工具。 |
| 11. 集中上下文组合 | `HarnessContext` 负责历史工具消息回放、场景及阶段指令、工作区规则、阶段输出和纠偏输入。 | 这些规则共同决定模型实际看到的上下文，集中后更容易检查优先级和阶段隔离。 | 保持既有指令顺序；Research Brief 的末阶段禁用工具、输入映射和历史计划恢复回归通过。 |
| 12. 执行状态统一为快照 | AgentLoop 用一个 `Snapshot` 入口提供输出、调用记录、工具记录、恢复进度和终止结果；检查点回调显式接收 AgentLoopSnapshot。 | 原来调用方在多个可变属性之间拼装状态，检查点还必须闭包捕获循环对象。 | 快照复制消息、工具调用、调用关联 ID 及进度集合，后续执行不会修改已交付快照；保留异常传播和最终终止原因。 |
| 13. 隔离模型流桥接 | `ModelResponseStream` 封装 CompleteAsync 回调到异步枚举的有界队列、背压、取消和生产者收尾。 | 模型传输生命周期与工具轮次、审批、预算是不同职责，混在循环中增加分支和清理成本。 | 队列容量保持 16；提前关闭枚举时取消并等待生产者，最终完整文本不会重复作为增量发送。 |
| 14. 分层放置契约 | AgentEvent 归 Harness.Abstractions；ModelUpdate、协议类型、OpenAiCompatibleProvider 归 Providers；用量 JSON 解析迁入 Providers/UsageParser。 | Core 应理解完整模型响应、工具循环与预算，不应承载宿主运行标识或具体协议流与供应商字段。 | Core 仍保留 IModelProvider、模型请求与结果、IModelRouteResolver；序列化字段形状不依赖 CLR 命名空间。 |
| 15. 冻结提供商绑定 | ProtocolModelProvider 构造时复制模型路由及嵌套能力集合，初始化时复制协议注册字典；继续沿用原路由指纹算法。 | 原调用方可以在 Provider 建成后修改字典或数组，导致同一运行时的路由行为悄然变化。 | 已有 Provider 不受外部字典、输入模态或推理强度数组修改影响；配置热更新通过替换 Provider 生效，新版本协议恢复旧绑定仍报错。 |
| 16. 提前验证模型目录 | AgentModelCatalog 验证模型引用的提供商与默认推理强度，复制可变集合；计划编译保留原有接受规则。 | 注册错误应在装配时暴露，避免运行到首次模型调用才出现隐晦查找异常。 | 测试验证缺失提供商、无效默认推理强度和冻结目录；包含重复白名单的旧计划仍可读取。 |
| 17. 中间件支持流式观察 | ModelMiddleware 及 ModelNext 显式传递 onDelta；HarnessPipeline 从 Builder 中分离。 | 原中间件只能包装最终响应，无法观察或包装实时输出；注册与执行管道也不应放在同一实现中。 | 验证中间件可包装并继续传递增量，最终输出和事件不丢失、不重复；原 Run/Model/Tool 顺序及清理测试保持通过。 |
| 18. 迁移并固化验收 | 同步 Server、Embedded、解决方案和测试项目引用；删除旧二进制类型转发；测试项目纳入解决方案。 | 允许破坏性变更后，应直接迁移使用方，避免长期维护平行旧入口；新依赖关系需要可执行约束。 | 新增 RefactoringContracts 和可重复运行的 ServerSmoke，验证程序集依赖及真实本地 HTTP/SSE 路径。 |

## SDK 迁移

### 项目引用与命名空间

- SQLite 宿主显式引用 `MinGo.Agents.Harness.Sqlite`；SqliteSessionStore 仍位于 `MinGo.Agents.Harness` 命名空间。
- 工作流宿主显式引用 `MinGo.Agents.Orchestration`；仅需要完整 Agent 调用的程序集可单独引用 `MinGo.Agents.Invocation`。
- LocalInvocationBackend 使用 `MinGo.Agents.Hosting` 命名空间。
- AgentEvent 使用 `MinGo.Agents.Harness` 命名空间，程序集为 Harness.Abstractions。
- ModelProtocol、ModelRoute、ProtocolModelProvider、OpenAiCompatibleProvider、ModelUpdate 使用 `MinGo.Agents.Providers` 命名空间。
- 旧的 Harness 类型转发已移除，本次不承诺旧 SDK 二进制兼容。

### 宿主配置

```csharp
var runtime = new HarnessBuilder()
    .AddModels(registrations, models)
    .AddTools(tools)
    .AddPreset(definition)
    .Build(store, new HarnessOptions
    {
        Admission = admission,
        WorkspaceTools = resolveWorkspaceTools,
        WorkspaceRules = resolveWorkspaceRules,
        Price = estimatePrice
    });
```

AgentRuntime 的直接构造方式为 `(store, providers, models, tools, harnesses, options)`。优先通过 Builder 组合模块和中间件。RequireApproval 和 AddGeneralTools 仍可在 Builder 上注册，Build 时与宿主选项合并。

### 循环快照与检查点

```csharp
await foreach (var fact in loop.RunAsync(input, actions: new()
{
    Checkpoint = (snapshot, ct) => SaveCheckpointAsync(snapshot, ct)
}, ct: cancellationToken))
{
    Observe(fact);
}
var final = loop.Snapshot;
var reason = final.Result?.Reason;
```

原来的 `loop.Output`、`loop.Progress`、`loop.Tools`、`loop.Result` 等读取迁移到 `loop.Snapshot`。需要多个字段时只捕获一次快照。ReplayedToolIds 的声明收窄为 IReadOnlyList，序列化仍为数组。快照包含内部恢复和协议字段，宿主应继续投影 AgentEvent，不能直接将快照作为公开事件发送。Snapshot 供检查点和执行枚举的调用方在串行执行点读取，不是任意线程并发读取的同步机制。

### 模型中间件

```csharp
builder.UseModel(async (request, onDelta, next, ct) =>
{
    return await next(request, async text =>
    {
        RecordDelta(text);
        if (onDelta is not null) await onDelta(text);
    }, ct);
});
```

中间件需要替换响应时应协调增量与完整消息，保证两者语义一致。传入的模型、工具、中间件和 HttpClient 仍由宿主拥有；模型流桥接只释放自己创建的取消源并等待自己启动的请求。

### 工作流存储

```csharp
var workflows = new WorkflowRunner(new FileWorkflowStore(directory), invocation);
// 测试或临时执行也可注入 new InMemoryWorkflowStore()。
```

IWorkflowStore.CommitAsync 的 null 预期修订表示创建，否则必须匹配已保存修订。自定义存储应原子检查并提交，返回已提交且与外部集合隔离的快照。FileWorkflowStore 使用原文件名和同目录临时文件替换，多个实例在同一进程内共享目录锁。

## 历史数据与功能保持

会话 JSON 与 SQLite 的表结构、会话/运行/模型调用/工具调用标识及路由指纹算法沿用。没有新建替代数据库，也没有触碰用户运行数据。旧审批继续按原 Run ID、审批 ID 和修订校验；unknown 工具结果不自动重试。IncludeGeneralTools 在缺失时按预设 ID 恢复旧 general 行为。

工作流 JSON 只新增 Revision；旧文件按 0 读取，原有 Plan、Steps 和已提交调用 ID 继续使用。步骤进度提交后才调用后端，响应丢失后仍先查询原调用。历史兼容验证使用仓库内旧格式夹具和缺少新字段的序列化快照，没有使用用户生产数据。

计划编译保留原有校验规则，包括旧快照中的重复工具白名单，不额外收紧历史配置的可读范围。工具运行逻辑、工作区路径与编辑修订约束、命令允许列表、MCP 连接会话释放以及凭据解析语义沿用，由既有回归保护。

## 验证记录

环境：Windows、.NET SDK 10.0.403、Python 3.14；所有命令在 MinGo.Agents 根目录执行。

| 命令或检查 | 结果 | 覆盖范围 |
| --- | --- | --- |
| 重构前 `dotnet run --project tests/CoreContracts -c Release --no-restore` | 通过 | 记录现有离线行为基线。首次需要还原已声明的依赖。 |
| `dotnet build MinGo.Agents.slnx -c Release --no-restore` | 通过，0 警告、0 错误 | 全部 SDK、Server、Embedded 与契约测试编译。 |
| `dotnet run --project tests/CoreContracts -c Release --no-restore` | 通过 | 原有协议、认证、工具、MCP、审批、上下文预算、存储修订、取消、断流回放、Invocation 和工作流；另含新增重构契约。 |
| `python tests/ServerSmoke/smoke.py` | 通过 | 临时目录启动实际 Server；JSON 与 SQLite 各验证 HTTP、SSE、两次模型请求中的工具闭环、同标识重复提交、游标 410 和进程重启读取历史；运行真实 Embedded 示例并比较结果与持久化消息。 |
| `git diff --check` | 通过 | 修改文件的空白错误检查。 |

新增测试位置：`tests/CoreContracts/RefactoringContracts.cs`、`tests/ServerSmoke/smoke.py`。冒烟使用 Python 标准库提供的本地协议替身，不访问真实模型或外部 MCP。所有会话、数据库及宿主临时文件均在独立临时目录，退出后清理。

一次沙箱内契约运行在临时文件原子替换时遭遇 UnauthorizedAccessException；相同测试在正常文件权限下完整通过。HTTP 冒烟关闭测试进程的 Windows EventLog 输出，避免测试账号无事件日志写权限干扰宿主启动。

## 实际限制

- 未执行真实模型、真实外部 MCP 或浏览器交互联调。Web 源码和 HTTP/SSE 端点未修改；离线 HTTP/SSE 与 Embedded 已覆盖共享后端路径。
- JSON 会话、FileWorkflowStore 的锁协调范围为单进程；自定义跨进程存储需要自行提供原子修订语义。SQLite 会话提交继续使用数据库事务。
- 准入、纠偏和公开事件回放仍由当前进程管理，不新增分布式调度或持久化事件总线。
- Provider 冻结的是注册集合和配置，不复制自定义供应商/协议对象的内部状态；扩展实现仍应按自身版本契约管理状态，协议版本升级通过替换 Provider 发布。
- 本次按实际职责提取实现，未引入通用插件容器、额外业务预设或新的工作流策略。
