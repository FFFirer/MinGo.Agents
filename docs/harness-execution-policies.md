# Harness 执行策略与公开结果

阶段 2 实现说明，2026-12-10。实施与验收见 [能力差距计划](capability-gap-implementation-plan.md)。本页描述当前 SDK 的实际接口，不要求应用安装额外运行时依赖。

## 注册与所有权

`HarnessBuilder` 提供四类策略接口，均使用阶段 1 的 `HarnessComponent` 标识与版本：

```csharp
builder
    .AddAuthorizer(new("workspace-access", "1"), authorizer)
    .AddToolResultProjector(new("visible-result", "1"), projector)
    .AddTextFilter(new("redact-output", "1"), new RedactingTextFilter([sensitiveLiteral]))
    .AddObserver(new("audit-events", "1"), observer);
```

`authorizer`、`projector`、`observer` 和 `sensitiveLiteral` 由宿主提供。直接注册的策略实例为宿主所有；实例可在不同执行间复用，因此共享状态须支持并发。策略 ID 在整个 Builder 内唯一；这些策略按各自类别的注册顺序组合，`Before/After` 只用于 Run/Model/Tool 中间件。组件类别、类别内顺序、ID 和版本进入恢复指纹。

`ITextFilter.CreateSession()` 为每次模型调用创建独立状态，SDK 负责释放返回的 `ITextFilterSession`；同一过滤器用于多个会话时也不能共享可变过滤状态。自动压缩和手动压缩的模型调用同样经过过滤器。阶段 1 的中间件工厂及其资源所有权继续有效。

修改策略实现、捕获配置或输出规则时更新组件 Version；修改宿主回调配置时更新 `HarnessOptions.CompositionVersion`。版本是宿主声明的执行契约，SDK 不推断闭包内容。

## 最终参数授权

接口：

```csharp
public interface IToolAuthorizer
{
    ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation, CancellationToken ct);
}
```

`ToolAuthorization` 有 `Allow`、`Deny`、`RequireApproval` 三种结果。`ToolInvocation` 包含 SessionId、RunId、StageId、OperationId、最终 ToolCall 和 ArgumentsHash；不包含模型私有思考签名。

执行顺序：

1. 工具中间件在调用 next 前变换参数。
2. 受保护的终点克隆最终参数，校验参数对象及工具 Schema，计算参数摘要。
3. 执行授权器；所有授权器按序评估，Deny 优先于 RequireApproval，RequireApproval 优先于 Allow。已有 `RequireApproval` / `HarnessOptions.RequiresApproval` 在同一终点适配，不会覆盖 Deny。
4. Core 保存冻结后的工具调用、Prepared 标记和摘要；允许执行时再保存 running 意图，之后才调用实际工具。
5. 保存原始结果，再保存中间件后处理得到的投影输入，最后执行结果投影并发布。

终点之后没有可重新改参的中间件位置。中间件仍是可信的进程内代码；这套管线约束其 next 调用，并不隔离它直接访问操作系统的能力。

参数摘要采用对象键排序后的 JSON SHA-256；数组保持顺序，数字保留其 JSON 表达。重复 JSON 属性被拒绝，避免授权与执行解析出不同值。最终参数校验支持对象/数组/基本类型、required、properties、additionalProperties、items、enum/const、数值/长度/元素约束、组合及本地引用；`format` 等注释不作断言。未支持的断言关键字和外部引用明确拒绝，不按“未校验但通过”处理。校验有深度、操作预算和正则时限；工具仍负责工作区、命令及业务参数约束。

## 审批绑定与恢复

审批记录中的待处理工具保存最终参数与摘要。已有 approval ID 和 Run revision 始终绑定这份持久意图；新版调用者还可明确提交 OperationId 和 ArgumentsHash：

```json
{
  "id": "<approval ID>",
  "revision": 1,
  "approved": true,
  "executionId": "<new execution ID>",
  "operationId": "<pending tool operationId>",
  "argumentsHash": "<pending tool argumentsHash>"
}
```

HTTP 入口仍是 `POST /api/sessions/{id}/runs/{runId}/decision`。SDK 使用 `ApprovalDecision` 的同名可选属性。老客户端可继续省略新增的两个字段；提供字段时必须匹配。重复提交须保持同一决定内容，冲突或过期决定被拒绝。

批准恢复只执行保存的第一个已批准调用，跳过已完成的参数变换与授权步骤；新调用继续经过完整管线。恢复还校验参数摘要、组合身份及既有模型路由版本。参数不匹配、缺少必要冻结元数据或组合变化时拒绝执行。

阶段 2 改变了工具执行契约，并把策略类别纳入组合指纹。阶段 1 的待审批/暂停检查点不会被自动升级为已授权的新意图；其历史可查，恢复需部署前的原版本处理或另开会话。新增字段的缺省值兼容旧 JSON/SQLite 快照，无数据库表结构迁移，也不会在升级时执行工具。

## 原始结果、投影与续读

```csharp
public interface IToolResultProjector
{
    ValueTask<ToolResult> ProjectAsync(ToolInvocation invocation, ToolResult result, CancellationToken ct);
}
```

`ToolResult` 包含 Content 和 IsError。多个投影器依次处理前一个的输出，最后一个结果进入模型、工具事件及公开详情。原始工具结果在进入投影前已保存；中间件返回的后处理结果作为独立的投影输入保存。

| 数据 | 用途与访问范围 |
| --- | --- |
| `ToolExecution.OriginalResult / OriginalIsError` | 实际工具返回或已知工具错误；保存在受信存储与 SDK 查询中 |
| `ToolExecution.ProjectionInput` | 中间件后处理完成、投影前的内容；仅用于受信恢复 |
| `ToolExecution.Result` | 投影后的完整内容；模型上下文、公开事件、详情及分页使用 |

`read_tool_result` 从当前上下文的可见结果读取，不读取 OriginalResult。HTTP `.../tools/{reference}/result` 同样只读取 Result。长结果先提供可见片段和引用，后续分页仍是同一份可见内容，不重新执行工具，也不退回原始结果。

SDK 的存储及 `GetAsync` 查询属于受信通道；应用响应使用 `AgentSession.ForPublicView()` / `AgentRun.ForPublicView()` / `ToolExecution.ForPublicView()`。生产 Server 的会话、单轮详情已复用这些投影，剔除原始结果、投影输入、检查点、私有工具历史、附件正文及项目规则正文。事件与观察器收到的工具记录也剥离受保护字段。

投影是各次运行输出的一部分。启用或更改策略不会追溯改写既有已完成历史，也不会把旧结果隐式重新投影。

## 文本过滤与只读观察

```csharp
public interface ITextFilter
{
    ITextFilterSession CreateSession();
}
public interface ITextFilterSession : IAsyncDisposable
{
    ValueTask<string> PushAsync(string delta, bool isFinal, CancellationToken ct);
}
public interface IHarnessObserver
{
    ValueTask ObserveAsync(AgentEvent item, CancellationToken ct);
}
```

过滤会话按顺序接收文本增量，完成时收到一次 `isFinal=true` 以输出尾部缓冲；链式过滤按注册顺序进行。内置 `RedactingTextFilter` 支持字面量跨 delta 匹配，会保留可能属于敏感词的尾部前缀，避免先发布半个敏感词。它是字面量替换，不是自动的秘密识别器。

过滤器位于模型中间件外层，同时覆盖中间件短路和最终返回的助手文本。流式累计文本和返回文本不一致时停止该调用，避免最终持久化绕过已应用的过滤。纯最终文本也经过同样处理。过滤作用于模型输出文本；用户输入、工具参数和项目文件不是该接口的处理对象。

过滤失败时停止发布受影响内容，先前已经通过过滤并发布的内容不撤回。会话历史不提交失败答复，检查点和已知用量按现有失败路径保留；不把预算超限等底层异常错误地改判为过滤错误。过滤会话在正常、失败和取消时都释放。

观察器在公开事件出口串行接收脱离内部集合的只读投影，无执行或存储提交句柄。观察器抛错不会中断执行或阻止后续观察器；宿主可通过 `HarnessOptions.PolicyDiagnostic` 接收 `observer_failed`，回调异常同样被隔离。观察事件不是事务提交钩子，权威状态仍以运行查询为准。进程内策略应遵守取消与资源契约，不能依靠接口强制终止不合作代码。

## 失败与继续

| 中断点 | 保存的状态与后续行为 |
| --- | --- |
| 参数校验/授权失败 | 无工具副作用；停止本次执行，保存安全 FailureCode，异常不携带策略原文 |
| 待审批 | 保存冻结参数；批准后使用原意图，新调用重新授权 |
| 工具执行中断，结果尚未确认 | 进入 needs_reconciliation，不自动重放；保存人工依据后显式继续原 Run，见[核对说明](tool-result-reconciliation.md) |
| 原始结果已保存，但中间件后处理未可靠保存 | 保留原文，`result_postprocessing_incomplete` 拒绝自动继续；不重执行工具或默默跳过后处理 |
| 投影输入已保存，投影失败或取消 | 保持 projecting 检查点、Result 为空；同组合恢复只重做投影，不执行工具/中间件 |
| 文本过滤失败 | 停止发布相关内容，记录 `text_filter` 等安全代码；不提交未过滤答复 |
| 观察器失败 | 仅报告诊断代码，继续执行 |

`AgentRun.FailureCode` 用于区分 `tool_policy`、`tool_projection`、`approval_arguments_changed`、`result_postprocessing_incomplete`、`text_filter` 等情况。取消沿用取消状态与恢复路径。投影器若调用外部服务，应自行采用可重复执行的查询/变换语义；投影恢复可能再次调用它，但不会再次调用实际工具。

### 中断恢复读投影

`RunRecovery.RecoverInterrupted` 是持久运行记录上的纯派生函数。`AgentRuntime.GetAsync` / `ListAsync`（经 `AgentSessionDirectory`）只对空闲本地会话的内存副本应用它，不写回存储：读取不会提交会话、不推进会话语义修订，也不会把存储中的 `running` 改成 `paused` / `interrupted` / `needs_reconciliation`。这些状态属于**派生状态、不持久**，只有后续变更操作（批准/继续、核对、取消或执行收尾清理）重新加载原始会话、应用同一投影并以会话修订 CAS 提交时才落盘。存储接口（`ISessionStore`）始终只返回原始持久快照。

- 有 `Continuation` 的 `running` 运行投影为 `paused`（`PauseReason = "interrupted"`，运行中的待办与工具转为 `unknown`，阶段 `running` 转为 `paused`），随后若存在 `unknown` 工具则进一步投影为 `needs_reconciliation`（`PauseReason = "unknown_tool_result"`）并递增派生修订。
- 无 `Continuation` 的 `running` 运行投影为 `interrupted`，`running` 工具标为 `unknown`、`pending` 工具标为 `skipped`，阶段 `running` 标为 `interrupted` 并记录观察时刻的 `EndedAt`；若存在 `unknown` 工具同样进一步投影为 `needs_reconciliation`。无 `Continuation` 时投影的 `EndedAt` 是读取时刻的观察值，不是持久崩溃时间，持久值以变更提交或执行中断清理写入的值为准。
- 对已处于非 `running` 状态的运行，仅当存在 `unknown` 工具时统一投影为 `needs_reconciliation`；`completed` / `failed` / `cancelled` 与远端运行（`Remote` 非空）保持原样，当前进程内仍在执行的会话原样返回（远程运行由远端 Agent 拥有，本地进程丢失不能推断其结果）。
- 投影对其自身输出幂等。派生修订由持久运行确定性计算，`ContinueAsync` / `DecideAsync` / `ReconcileAsync` / `CancelPausedSkillAsync` 在校验前对原始会话应用同一投影，因此可直接使用读取返回的修订；读取本身不产生提交，写入冲突仍由会话修订 CAS 判定。

`tests/CoreContracts/Program.cs` 的三存储契约（`InterruptedAndUnknownRecovery`）断言：读取与列表后存储仍保留原始 `running` 状态、原始修订与空 `EndedAt`，派生修订幂等，且基于派生修订的核对与继续可正常提交。

本阶段的离线契约覆盖最终参数授权、拒绝优先、冻结审批、三存储恢复、原始/公开结果隔离、分页续读、跨 delta 过滤、取消与观察器失败。生产 HTTP 验证见 `tests/ServerSmoke/policy_smoke.py`；未据离线测试宣称真实模型或外部策略服务已验收。
