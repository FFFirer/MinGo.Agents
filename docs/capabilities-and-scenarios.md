# 能力总览与典型使用场景

本文汇总能力差距计划十个阶段的交付，按基础能力和产品能力分类，并提供从配置、执行到检查结果的使用示例。适用于 SDK 集成者、独立服务管理员和 Web 使用者。具体契约与验收记录见[分阶段实现计划](capability-gap-implementation-plan.md)。

基础能力负责执行约束、恢复、扩展和可观察性；产品能力将这些保证接入预设、会话、用量和工作流。已有聊天、工作区工具、多模态及摘要能力继续复用，并非全部由这轮改动新增。

## 基础能力

| 能力 | 典型场景 | 使用方式与触发条件 |
| --- | --- | --- |
| 组合校验与生命周期约束 | 多个 Module、中间件组合，避免顺序错误、重复调用或提前释放 | Builder 注册带 ID/版本的组件；构建时校验排序与依赖，运行时限制 next 单次调用及有效生命周期，恢复时校验组合身份 |
| 最终参数授权 | 写文件、执行命令等工具需要按实际参数决定是否允许 | 注册 Authorizer；工具中间件完成改参后自动校验并授权，Deny 优先于 RequireApproval，审批绑定冻结参数 |
| 工具结果投影 | 工具返回内部数据，只向模型和用户公开允许内容 | 注册 ResultProjector；原始结果与公开结果分开保存，恢复后处理不重跑工具，续读沿用公开结果边界 |
| 文本过滤与观察接口 | 字面量脱敏、业务审计、自定义监控 | 注册 TextFilter、Observer；过滤覆盖流式文本与摘要调用，观察器接收只读事件，观察故障不接管业务结果 |
| 未知工具结果核对 | 外部操作可能已生效，但断连、取消或崩溃导致结果不确定 | 运行进入 needs_reconciliation 后阻止普通继续；人工保存依据及结论，再沿原 Run 显式恢复 |
| 独立模型调用账本 | 历史提交失败、取消或崩溃后仍要统计真实调用 | Server 默认持久化；SDK 配置文件或 SQLite 实现。推理、阶段及摘要统一记录，按稳定调用 ID/修订去重 |
| 声明式 Profile | 不改装配代码，组合不同业务 Agent | 配置引用已注册的工具、组件、参数和指令资源；编译到既有 Harness，会话冻结配置，恢复拒绝不兼容替换 |
| 工作区绑定与修订校验 | 会话跨项目使用，避免并发切换导致操作错目录 | ConfigureWorkspaceAsync 或工作区 API 显式传预期会话修订；新 Run 使用新绑定，原 Run 恢复保持旧绑定 |
| 供应商与模型适配 | 接入 DashScope、补全容量、复用 IChatClient | 选择 DashScope 适配；容量目录按供应商/完整模型 ID/协议精确补缺；宿主按需引用 Providers.ExtensionsAI |
| 可选遥测导出 | 追踪 Run、模型、工具与摘要耗时，定位执行故障 | SDK 提供 ActivitySource/Meter 等埋点；Server 显式开启 Agent:Telemetry 后导出 OTLP 三信号，采样与导出不影响账本 |
| 完整远端 Agent 会话 | 接入拥有独立循环、历史和恢复策略的专业 Agent | 配置远端目录或注册 RemoteAgentSessions；先保存意图再外联，已有意图恢复只查询，操作按实际能力开放 |
| 计划、委派与任务语义 | 多 Agent 按依赖协作，并按证据判断交付 | 扩展 WorkflowRunner，使用版本化计划、路由、结果策略；首次计划和选择冻结，任务结果与 Invocation 状态分开保存 |

授权器、投影器、过滤器和业务结果策略需要宿主注册或通过 Profile 选择；它们不会自动推断权限、秘密或任意目标的业务完成条件。进程内扩展属于可信宿主代码，这些约束不提供 OS 沙箱。

接口说明：[执行策略](harness-execution-policies.md)、[工具核对](tool-result-reconciliation.md)、[模型调用账本](model-call-ledger.md)、[Profile](harness-profiles.md)、[供应商适配](provider-expansion.md)、[任务编排](workflow-tasks.md)。

## 产品能力

| 产品能力 | 适用场景 | 使用入口 / 触发条件 |
| --- | --- | --- |
| 专用 Agent 预设 | 分诊、研究、代码处理等不同工作模式 | 管理员配置 Agent:HarnessProfilesPath 并重启；用户在新会话菜单选择，沿用模型与预算约束 |
| 工具审批 | 执行敏感操作前确认实际参数 | 工具命中审批策略时聊天页显示审批；批准后继续原 Run，拒绝不会执行该操作 |
| 人工核对与恢复 | 操作结果不确定，需要检查文件或外部记录 | 聊天页出现待核对入口；保存已生效/未生效和依据，全部核对后显式继续 |
| 更换或清除工作区 | 保留对话，转到另一项目，或解除目录绑定 | 会话工作区选择器；仅支持工作区的预设可用，运行/审批/暂停/待核对期间拒绝变更 |
| 用量与调用详情 | 查询推理、摘要、取消或中断调用及已知费用 | 设置 → 用量分析；调用详情展示账本事实，缺失 token 保持未知，删除会话不删除账本 |
| DashScope 与模型容量 | 使用已配置的 DashScope 模型，减少手填容量 | 设置 → 提供商；配置连接、刷新并启用模型，精确命中的目录仅补缺，旧会话预算不自动扩大 |
| 完整远端 Agent | 使用独立部署的专业 Agent，无需本地模型 | 管理员配置 Agent:RemoteAgents；新会话选择远端目录项，按声明显示查询、取消、审批、恢复及核对 |
| 单 Agent 委派 | 将明确目标交给一个已有本地或远端会话 | 工作流 → 委派与任务计划；选择参与者、目标和预算，创建后推进执行 |
| 多 Agent 计划与主管路由 | 本地准备资料，主管选择执行者，再交付结果 | 工作流中填写步骤 JSON、依赖及候选参与者；主管精确返回候选 ID，实际选择和理由保存后执行 |
| 任务状态与证据检查 | 区分回答结束、等待信息、受阻和实际交付 | 任务详情分别显示调用状态与任务判断；按状态补充输入、审批、核对或继续查询 |
| 运维链路导出 | 在外部 Collector/观测平台分析延迟和故障 | 管理员在启动配置中启用遥测，无 Web 开关；用量页面仍直接读取独立账本 |

## 使用前准备

从仓库根目录启动 Web 和 Server，步骤见 [README](../README.md#独立运行)。本地参与者需要已启用的模型；使用工具的示例还需要模型支持工具调用。远端参与者只依赖远端目录及服务，不需要本地模型。

以下 API 路径均相对本机 Server，例如 `http://127.0.0.1:5080`。设置 API 沿用回环与同源保护；可在 Web 页面使用，或由本机客户端调用。示例中的 `<...>` 必须替换为实际 ID，JSON 字符串中的 ID 应保持一致。配置示例需合并到 Server 内容目录的 appsettings.json，不能覆盖其他已有配置。

## 场景一：发布“需要审批的时间核验”预设并完成一次委派

目标：只改配置，发布一个使用 utc_time 的专用 Agent；批准工具后，任务以真实工具证据完成。这是可观察的最小样本，不依赖工作区或写入工具。

### 1. 准备预设

在仓库根目录新建 `examples/profiles/time-check.json`：

```json
{
  "schemaVersion": 1,
  "profiles": [{
    "id": "time-check",
    "name": "时间核验",
    "instructions": "核验时间必须调用 utc_time。完成后只返回 JSON：{\"task\":{\"state\":\"completed\",\"summary\":\"核验结论\",\"evidence\":[\"tools\"]}}。需要补充信息时将 state 设为 waiting_for_user 并说明缺失内容。",
    "tools": [{ "id": "utc_time", "version": "1" }],
    "maxToolRounds": 3,
    "components": [{
      "id": "approval",
      "version": "1",
      "parameters": { "tools": ["utc_time"] }
    }]
  }]
}
```

在启动 Server 的终端中设置路径后启动：

```powershell
$env:Agent__HarnessProfilesPath = (Resolve-Path examples/profiles/time-check.json).Path
dotnet run --project src/Application/Server
```

配置在启动时编译；未知组件、重复 ID、非法参数等会使启动失败并给出定位信息。新增预设不会替换已有四种预设。完整参数与资源文件配置见 [Profile 说明](harness-profiles.md)。

### 2. 创建参与会话和任务

可先通过 API 创建一个尚未运行的参与会话：调用 `GET /api/models` 取得已启用模型 ID，再提交下列请求。返回的会话 ID 即后续参与者 ID；此操作本身不会调用模型或工具。

```http
POST /api/sessions
Content-Type: application/json

{"modelId":"<enabled-model-id>","harnessId":"time-check","title":"时间核验参与者"}
```

1. 打开 Web 中已创建的“时间核验参与者”会话，确认预设和模型。已有使用该预设的空闲会话也可直接参与；仅选择尚未保存的新会话草稿不足以进入参与者目录。
2. 进入“工作流”，在“委派与任务计划”选择刚创建的参与会话。
3. 目标填写“调用 utc_time 核验当前 UTC 时间，按预设协议返回结论”，总预算设为 4。
4. 创建委派任务，检查冻结计划与参与者；此时尚未派发。点击推进，等待审批状态出现。

### 3. 审批并检查证据

1. 从任务步骤打开“参与会话与人工恢复”，检查待执行 utc_time 的参数并批准。
2. 等待原会话执行完成，再返回任务页面推进查询。
3. 检查调用状态和任务判断均为 completed，证据含实际 Run 的工具引用，步骤仍关联原 Run。

本地审批通过原会话完成，不额外消耗工作流恢复调用预算。若模型没有调用工具或没有按协议声明结果，调用可以结束，任务仍会 blocked；这时应检查参与会话、指令与工具支持情况，不能仅凭答复文本判定通过。

## 场景二：工具可能已生效，核对后继续原运行

目标：处理写文件、创建外部对象等操作已发生，但响应未能可靠保存的情况。

前置条件：实际发生工具结果未知，或工具通过 ToolOutcomeUnknownException 报告不确定。普通业务错误不必然进入待核对。开发环境可用 [reconciliation_smoke.py](../tests/ServerSmoke/reconciliation_smoke.py) 的 `--hold` 夹具演练；不要为演练在生产系统主动制造未知写入。

1. 看到待核对状态后，打开当前 Run 的核对表单。记录冻结操作、参数摘要以及 Run 修订；不要另开普通请求重复相同写入。
2. 去实际文件或外部业务系统核实。例如查到记录 A123 已创建，并确认关联的是这一次操作。
3. 选择“已生效”，填写可公开的依据和核实结果，例如“业务记录 A123，已确认创建一次”。保存后检查审计记录。若确认未生效，选择“未生效”，不填写已生效结果。
4. 若还有其他未知操作，逐一核对；全部保存后 Run 转为 paused，再点击“继续运行”。
5. 检查仍为同一 Run、原未知工具没有重放，后续输出使用核实后的公开结果。

保存核对和继续运行是两个独立动作。保存响应不确定时应复用原决定 ID 和内容；发生修订冲突则刷新后重新确认。选择“未生效”不会重放旧操作，但模型收到未生效观察后可能提出新操作，新操作仍需重新授权。无法确认时保持待核对。

SDK/HTTP 的决定字段、幂等规则与公开结果边界见[工具核对说明](tool-result-reconciliation.md)。

## 场景三：保留会话，从项目 A 切换到项目 B

目标：沿用聊天历史与模型偏好，让下一次新运行操作不同目录。

1. 在现有工作区管理中登记可用的项目 A、B；创建支持工作区的会话并绑定 A。
2. 在 A 中完成一轮目录读取或编辑。若有审批、暂停或待核对，先处理完原运行。
3. 会话空闲后打开工作区选择器，选择 B 并保存。确认页面显示已保存绑定，再发送新的读取请求。
4. 检查新运行读取 B，历史消息、摘要、模型和预算仍保留。清除为“无工作区”后，下一次新运行不再绑定 A 或 B；目录及历史文件不会被删除。

程序接入使用下面的请求，revision 来自最新会话快照：

```http
PATCH /api/sessions/<session-id>/workspace
Content-Type: application/json

{"workspaceId":"<workspace-b-guid>","revision":12}
```

清除时显式发送 `"workspaceId": null`。运行、审批、暂停、待核对或修订过期返回 409；保存失败保留已确认绑定。恢复原 Run 使用原冻结工作区，不会因为下一次运行的配置变化转向其他目录。详见[工作区绑定](session-workspace-binding.md)。

## 场景四：本地准备资料，主管选择本地或远端执行者

目标：形成“准备 → 选择 → 交付”的混合流程，并在远端响应丢失或本地重启后避免重复派发。

### 1. 准备参与者

- 建立一个支持读取所需工作区的本地准备会话，以及一个本地主管会话。
- 建立本地执行者会话。若使用默认 task 规则，其最终答复需声明任务状态，完成时引用实际成功工具证据，格式参考场景一。
- 按[远端配置说明](remote-agents.md)配置真实支持 Invocation 协议的远端服务，声明实际支持的查询、恢复等能力。若远端要按默认规则报告任务完成，配置 `TaskResults: true`，并由远端返回关联当前 Run 的 typed evidence/taskResult；只返回自然语言 JSON 文本不足以形成远端任务事实。配置后重启并新建远端会话。
- 调用 `GET /api/settings/workflows/agents`，取得准备、主管、本地执行者、远端执行者的实际 ID。Server 的 Agent ID 是已有会话 GUID，不是远端目录 ID。

### 2. 冻结计划

向 `POST /api/settings/workflows/tasks` 提交以下内容；也可在 Web 填写同一目标、预算、manual 提供者及 steps 数组：

```json
{
  "goal": "整理项目问题，并由合适的执行者完成可核验交付",
  "planProvider": "manual",
  "maxCalls": 8,
  "steps": [
    {
      "id": "prepare",
      "agentId": "<prepare-session-guid>",
      "prompt": "读取已绑定工作区中的项目说明，整理问题、依据与待交付内容。",
      "resultPolicy": "response"
    },
    {
      "id": "choose",
      "agentId": "<supervisor-session-guid>",
      "inputFrom": "prepare",
      "prompt": "根据以下资料选择执行者：{output}\n本地执行者 ID 为 <local-worker-session-guid>，远端专业执行者 ID 为 <remote-worker-session-guid>。最终只返回其中一个完整 ID，不加解释、引号或代码围栏。",
      "resultPolicy": "response"
    },
    {
      "id": "deliver",
      "candidates": ["<local-worker-session-guid>", "<remote-worker-session-guid>"],
      "router": "supervisor",
      "selectionFrom": "choose",
      "inputFrom": "prepare",
      "prompt": "依据以下资料完成交付，并报告任务状态及实际证据：{output}",
      "resultPolicy": "task"
    }
  ]
}
```

InputFrom 和 SelectionFrom 会参与依赖排序。response 适用于准备、选择等中间回答，不提供最终交付证明；最后一步仍需任务结果及实际证据。主管输出去除首尾空白后必须精确匹配候选 ID。

### 3. 推进和处理等待

1. 保存返回的任务 ID。读取 `GET /api/settings/workflows/<task-id>` 检查冻结计划；创建本身不会执行。
2. 点击推进，或 `POST /api/settings/workflows/<task-id>/advance`。根据实际状态再次推进查询，直到完成或需要人工处理；系统没有新增后台自主调度。
3. 检查 prepare 的输出、主管实际选择和理由、deliver 的参与者及 Run、最终证据。只有相关步骤完成并有交付证据，整体才 completed。
4. 如果本地回答声明 waiting_for_user、waiting_external 或 blocked，在任务详情填写用户/外部补充并提交。旧尝试保留，新调用使用冻结参与者，完成前缀不重跑。
5. 若参与者处于审批、暂停或核对状态，使用页面开放的对应动作。本地审批/核对仍回参与会话处理；远端只提供其声明的动作。

程序提交补充输入的形状如下，使用最新任务 revision；先保存决定 ID 和完整请求，结果不确定时复用，不换 ID 重试：

```json
{
  "id": "<new-stable-action-guid>",
  "revision": 7,
  "kind": "input",
  "stepId": "deliver",
  "input": "补充已确认的验收范围与交付位置。"
}
```

该请求发送到 `POST /api/settings/workflows/<task-id>/actions`，适用于 Invocation 已结束、任务仍等待/受阻的步骤；远端仍在执行时应查询，不能用补充输入冒充原 Run 恢复。

### 4. 重启、取消与检查

- 远端已受理但响应丢失时，保留未确认状态。重启 Server 后打开同一任务并推进，只查询原操作，不重新规划、路由或执行完成前缀；即使意图保存后尚未确认真正派发，也不自动重发。
- 点击“取消整个任务”后，未开始步骤不再执行；进行中的参与者按能力请求取消。确认丢失时保持 waiting_external，收到终止确认才结案，完成前缀和证据保留。
- MaxCalls 限制工作流发起的派发及恢复调用；查询、重复决定和取消不重复扣减。参与者内部模型、工具、token 预算仍由其宿主/Profile 管理。
- 若需要检查“交付文件确实存在、业务单已关闭”等条件，宿主应注册版本化 IWorkflowResultPolicy；默认工具证据不能替代所有业务验收。

接口和状态细节见[任务编排](workflow-tasks.md)。真实服务需实现 Invocation 协议或适配，不能直接把模型端点或 MCP URL 当成完整远端 Agent。

## 场景五：从用量页定位一次慢调用，再用遥测追踪

目标：把“调用了多少、哪些用量已知”与“时间消耗在哪里”分别查清。

1. 管理员准备支持 OTLP HTTP/protobuf 的本机 Collector，在 Server 内容配置中合并：

   ```json
   {
     "Agent": {
       "Telemetry": {
         "Enabled": true,
         "Endpoint": "http://127.0.0.1:4318",
         "Traces": true,
         "Metrics": true,
         "Logs": true,
         "SampleRatio": 1.0
       }
     }
   }
   ```

2. 重启 Server，执行一轮含工具调用的对话；需要观察摘要时，在允许压缩的空闲会话手动压缩或等待自动压缩条件满足。摘要调用可能产生费用。
3. 打开“设置 → 用量分析”，查看该会话调用详情、推理/摘要用途、已知 token、耗时及已配置价目下的费用；未知字段保持未知，不补零。
4. 在 Collector 后端查找对应会话/Run/模型调用 ID，查看 invoke_agent、chat、execute_tool、compress_context 的关联，区分模型、工具和摘要耗时。
5. 将采样率降低或暂时关闭导出后，账本仍照常记录；遥测丢样、队列溢出或导出失败不应被当成“没有调用”。默认导出不包含提示词、回答、工具参数及结果正文。

Telemetry 默认关闭，仅设置 OTEL_* 不会启用 Server 这条导出管线。没有 Collector 也能使用本地用量页；SDK 自定义宿主需显式配置持久账本才能获得跨重启保证。完整配置见[遥测导出](telemetry.md)和[模型调用账本](model-call-ledger.md)。

## 状态、触发条件与边界速查

| 看到的状态或现象 | 应采取的动作 |
| --- | --- |
| 任务刚创建、步骤未开始 | 检查冻结计划后显式推进 |
| Invocation 已完成，任务 blocked | 检查是否缺少明确任务声明、实际证据或业务条件；不要仅凭“已完成”文本验收 |
| 等待用户或外部补充，Invocation 已结束 | 提交明确补充，保留旧尝试后开启后续调用；反复推进不重发输入 |
| 工具结果未知 | 先核对实际副作用，保存依据；全部核对后继续原 Run |
| 远端未确认、暂时 404 或断连 | 查询原操作，无法确认时人工核对；不要重新派发相同业务请求 |
| 取消请求已保存但仍等待 | 查询确认或到参与会话核对；不能提前判为已停止 |
| 修订冲突 | 刷新最新状态，保留输入并重新确认，不用新 ID 盲目重试未确认操作 |
| Profile、参与者或组件身份不兼容 | 保留历史，恢复原执行配置后继续；改显示名称通常兼容，执行配置变化不自动迁移 |
| 用量未知或未计价 | 检查上游是否报告用量、是否配置匹配价目；不能据此推断零消耗或零费用 |

当前内置计划提供者为 manual/sequential，主管路由消费候选 ID；支持宿主扩展，但不等于已提供长期自主规划和后台任务调度。工作流沿用内存/文件存储与单宿主写入约定，参与会话及账本支持内存/JSON/SQLite。远端全链路已用独立 HTTP 夹具验收，真实远端产品仍需联调；系统不承诺任意外部服务的 exactly-once，也不自动验证人工依据真实性。
