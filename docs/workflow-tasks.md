# 任务计划、委派与主管路由

阶段 10 在现有 `WorkflowRunner` 和 Invocation 上增加任务编排。Core 仍只有原模型—工具循环；Harness 继续拥有本地策略、审批和检查点；Hosting 将本地/远端会话适配为参与者；Orchestration 只依赖 Invocation 契约。没有再建 Agent Loop、模型客户端或用量账本。

## 调用完成与任务完成

模型结束答复只表示一次 Invocation 结束。任务另外保存 completed、waiting_for_user、waiting_external、blocked、cancelled 等结果，以及关联实际 Run 的证据。缺少信息、外部工作未结束、只有“已完成”文本或无证据的完成声明，都不会通过默认任务规则。

内置结果策略有明确边界：

| 策略 | 用途与完成条件 |
| --- | --- |
| `task` / 1 | 默认；要求参与者明确声明任务状态，完成时引用本次 Run 实际提供的执行或交付证据 |
| `execution` / 1 | 宿主显式选择的执行证据规则；有本次 Run 的证据才完成步骤 |
| `response` / 1 | 只用于主管选择、分析或中间答复，不要求交付证据；单独使用不能让整个任务完成 |

整体任务要求所有选中步骤完成、其余分支合法跳过，并且至少有与这些完成步骤相关的证据。成功调用一次工具是最低校验，不能证明任意业务目标。宿主应实现、注册并版本化 `IWorkflowResultPolicy`，按自己的目标验证交付物、回执或业务条件。可信自定义策略可以检查交付物后产生证据；框架仍校验证据结构和 Run 归属。默认策略不凭空检查任意文件或 URL。

本地参与者的工具证据来自已持久化、实际开始并成功完成的 `ToolExecution`，操作引用用 SHA-256 表示，不采信模型自己编造的工具回执。明确任务声明采用如下答复协议；可通过阶段 5 的 Profile 指令资源/`model-instructions` 组件要求参与者按此报告：

```json
{
  "task": {
    "state": "completed",
    "summary": "已交付的内容和业务结论",
    "evidence": ["tools"]
  }
}
```

`tools` 引用本次 Run 的实际成功工具事实；也可引用返回证据中的完整 reference。waiting_for_user、waiting_external、blocked 可以没有完成证据。普通自然语言答复仍可在会话中阅读，但不会自动被默认规则认定任务完成。主管步骤若只返回候选 Agent ID，应显式选 `response`。

## 计划、路由与身份冻结

`IWorkflowPlanProvider` 只在创建任务时运行一次，生成计划经依赖、参与者和预算校验后持久化。内置 `manual` / 1 保持声明的 DAG；`sequential` / 1 按声明顺序增加前后依赖。重启不调用计划提供者，不重新规划已执行步骤。

每步选择 `agentId`，或者声明 `candidates`、`router` 和 `selectionFrom`。`fixed` / 1 选择显式参与者；`supervisor` / 1 将前置主管的原始答复去掉首尾空白后，与候选 Agent ID 精确匹配。未知、候选集之外或不明确的选择拒绝派发。选择结果、理由、路由器 ID/版本、参与者身份与实际映射输入在网络调用前一次性保存；恢复沿用原选择。

Server 以已有会话 GUID 为 Agent ID，目录位于 `/api/settings/workflows/agents`，显示本地/远端、版本和能力。创建会话仍使用既有 UI/API，完整远端会话不需要本地模型。SDK 可使用任何稳定业务 ID，只需实现 `IWorkflowAgentCatalog`。

本地身份使用 `AgentRuntime.GetExecutionIdentityAsync`：有效 Profile/组件、模型、提供商修订、预算、工具定义/修订、工作区和解析后的模型路由共同参与摘要。默认路由在冻结前只读解析，所以首次执行写回相同路由不会被误判为配置改变。会话改名不改变身份；执行身份或已用路由/结果策略版本变化时拒绝继续向新配置派发。不可用的旧会话不使整个参与者目录失败；已冻结任务需恢复原配置后继续。

## SDK

```csharp
var services = new WorkflowExecutionServices { Agents = catalog };
var runner = new WorkflowRunner(new FileWorkflowStore("data/tasks"), legacyInvocation, services);

var task = await runner.CreateTaskAsync(new("核实并交付结果", [
    new WorkflowStep("choose", Guid.Empty, "仅返回 worker 或 reviewer")
        { AgentId = "supervisor", ResultPolicy = "response" },
    new WorkflowStep("deliver", Guid.Empty, "完成约定交付并报告任务状态与证据")
        { Candidates = ["worker", "reviewer"], Router = "supervisor", SelectionFrom = "choose" }
]) { PlanProvider = "manual", MaxCalls = 8 });

task = (await runner.AdvanceAsync(task.Id))!;
```

上例 `catalog` 和 `legacyInvocation` 由宿主提供。目录返回 `WorkflowParticipant(WorkflowAgent, IAgentInvocation)`；客户端由宿主拥有。Orchestration 不读取 Harness 检查点或远端私有状态。

`runner.DelegateAsync(new WorkflowDelegation(goal, agentId, prompt, maxCalls, resultPolicy))` 是单参与者委派门面，复用顺序计划提供者和同一工作流执行器。`WorkflowExecutionServices.Plans/Routers/Results` 可注册宿主实现，必须有稳定 ID/版本，不允许重复 ID；计划和路由实现应避免未受契约保护的副作用。

`SessionAgentInvocation` 复用原 `InvocationClient`、`LocalInvocationBackend` 与阶段 9 `RemoteAgentSessions`。任务上下文通过 InvocationRequest.TaskId 传入本地/远端 Run，便于沿原账本关联实际模型调用；不新增合成调用或重复计费。远端的 Run ID 在会话中保留，工作流面向本地代理 Run ID；交付引用保留远端原始 Run 关联。

## 本地 API

以下接口沿用已有 settings 的回环/同源保护：

| 方法和路径 | 用途 |
| --- | --- |
| `GET /api/settings/workflows/agents` | 可用参与者目录 |
| `GET /api/settings/workflows/components` | 计划、路由、结果策略 ID/版本 |
| `POST /api/settings/workflows/tasks` | 创建并冻结 WorkflowTaskRequest |
| `POST /api/settings/workflows/delegate` | 创建单参与者委派 |
| `GET /api/settings/workflows/{id}` | 读取持久快照，不派发 |
| `POST .../{id}/advance` | 显式推进/查询，已完成步骤不重跑 |
| `POST .../{id}/actions` | 带修订、稳定决定 ID 的恢复操作 |

创建请求示例：

```json
{
  "goal": "核实并交付结果",
  "planProvider": "manual",
  "maxCalls": 8,
  "steps": [
    { "id": "work", "agentId": "<existing-session-guid>", "prompt": "执行约定任务并报告任务状态与证据", "resultPolicy": "task" }
  ]
}
```

操作包含 `id`（新的 GUID）、`revision`（当前工作流修订）、`kind`、可选 stepId 和 invocationRevision。kind 为 input、resume、decision、reconcile 或 cancel；cancel 针对整个任务。input 包含用户/外部补充，decision 包含 decisionId/approved，reconcile 包含 outcome/evidence/可选 output。只有参与者声明对应能力、且状态/修订匹配时才允许恢复。同一决定和内容重复提交直接幂等返回；同一 ID 改内容或修订冲突返回 409。

input 用于已结束答复但任务等待/受阻的步骤，保存旧调用和结果，冻结新补充输入后开启一次显式后续调用；已完成的前置步骤和参与者选择不变。等待用户或外部结果时仅点“推进”不会重新发送输入。

取消先持久化取消意图，未开始的步骤不再派发；对进行中的参与者至多发出一次取消。响应丢失或不支持取消时保持 waiting_external，并只查询/核对，不能提前声称已取消。收到终止确认后整体与相关步骤均标记取消，之前完成的步骤和证据保留。取消本身不消耗派发预算，避免用完预算后无法停止任务。

本地审批和未知工具结果核对继续使用原会话的 SDK/API/Web 入口，保留冻结参数、原工具操作 ID/摘要、证据和投影保证；工作流提供“参与会话与人工恢复”链接，之后查询同一 Invocation 获取变化。远端声明 approval/reconciliation 时，任务详情可将决定转交到原远端 Run，不重派普通输入，也不承诺本地拦截远端内部工具。

## 远端任务报告

阶段 9 目录可选设置 `TaskResults: true`。未启用时保持原目录身份摘要和旧会话恢复兼容，服务不会采信额外任务字段。启用是执行能力变化，已有会话需按版本规则处理。

远端 `InvocationStatus` 可提供 evidence 以及 taskResult；每条证据包含 id、kind（tool/artifact）、runId、reference、description，完成声明引用其中匹配的证据。证据必须属于当前远端 Run，数量、文本和响应大小有界；不复制远端私有续传或内部检查点。远端是其执行事实的报告者，真实后端仍需按协议验证自己的交付和内部恢复。

## 预算、恢复与兼容边界

MaxCalls 是**工作流发起的 Agent 派发与恢复调用**总预算：1～256，计划步骤 1～64；循环、未知参与者、最低调用数超预算在派发前拒绝。每次派发、补充输入、恢复、审批和核对先扣减并保存，重复决定与查询不重复扣减。它不限制计划/路由插件自身执行、参与者内部模型/工具轮次、token，或管理员直接在会话中执行的操作；这些仍由对应宿主、Profile 和预算控制。

先保存操作意图，再调用既有持久 Invocation 客户端。已有意图在重启时只查询，即使进程恰好在保存意图后、派发前退出也不擅自重发。未确认操作进入等待，需要查询或人工核对；恢复不会重新规划、选择已冻结参与者或执行完成步骤。工作流按依赖顺序显式推进，不新增后台长期自主调度。

工作流继续使用现有内存/FileWorkflowStore（原子文件、修订 CAS、单宿主写入约定）；参与会话与独立账本沿用内存/JSON/SQLite。没有新增数据库迁移。旧 WorkflowSnapshot 缺少 Task 时走原执行路径，原 JSON 数组创建和 resume 入口保留；UI 明确旧流程仅报告调用状态，不冒充新任务验收。

真实阶段 9 Release 数据升级检查同时覆盖远端绑定和本地 Profile 待审批运行。原始 IL 中的元数据 token 会因无关编译变化而改变，Server 因而为四个既有回调提供精确兼容映射：MCP 工具来源、工作区工具来源、宿主审批和 SDK 通用工具包装。只有方法签名及解析元数据后的方法体指纹都匹配已审核值时才映射到旧身份；未知或改变的方法仍沿用原身份并保守拒绝不兼容恢复。SDK 的 `CallbackIdentityAliases` 只供可信宿主显式设置，构造后复制冻结，不从 Profile 或用户请求读取；默认关闭。组件版本、参数、资源、工具修订及其他组合字段仍逐项校验，捕获配置变化仍需宿主更新 CompositionVersion。

## 验收命令

```powershell
dotnet build MinGo.Agents.slnx -c Release -p:OutputPath="$PWD/.artifacts-agent/stage10/"
dotnet .artifacts-agent/stage10/CoreContracts.dll
dotnet .artifacts-agent/stage10/CoreContracts.dll --tasks-only
python tests/ServerSmoke/workflow_tasks_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll
npm --prefix src/Application/Web run build
# 可选：用上一阶段构建验证真实旧绑定兼容
python tests/ServerSmoke/workflow_tasks_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll --previous-server .artifacts-agent/stage9/MinGo.Agents.Server.dll
# 浏览器夹具（输出地址及任务 ID，Ctrl+C 停止）
python tests/ServerSmoke/workflow_tasks_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll --hold
```

本地协议夹具覆盖实际模型 HTTP、工具、本地/远端参与者、远端响应丢失/临时查不到、强杀/重启、混合取消与核对、任务状态和逐调用去重基础；不代表已联调真实远端产品或任意业务的完成策略。
