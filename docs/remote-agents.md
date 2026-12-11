# 完整远端 Agent 会话

完整远端 Agent 拥有自己的模型—工具循环、历史、审批和恢复策略。它与模型提供商、MCP 工具分别列出：本地预设继续使用 `/api/harnesses`，远端目录使用 `/api/agents`。不需要配置本地模型即可创建远端会话；本地不向远端内部工具提供拦截保证。

参与阶段 10 任务编排时，可在目录显式启用 `TaskResults: true`，报告关联实际 Run 的任务结果和执行/交付证据；协议及完成判断见[任务计划、委派与主管路由](workflow-tasks.md)。该能力默认关闭，关闭时保持原目录身份与旧绑定恢复兼容；开启属于执行能力变化。

## Server 配置

在内容目录的 `appsettings.json` 添加目录，凭据通过宿主环境变量提供，重启生效：

```json
{
  "Agent": {
    "RemoteAgents": [
      {
        "Id": "expert",
        "Name": "远端专家",
        "Version": "1",
        "Endpoint": "http://127.0.0.1:6080/agent-api",
        "TokenEnvironment": "MINGO_EXPERT_TOKEN",
        "TimeoutSeconds": 10,
        "IdempotentSubmission": false,
        "Query": true,
        "Cancel": true,
        "Resume": true,
        "Approval": true,
        "Reconciliation": true,
        "Inspection": true,
        "ModelCalls": true
      }
    ]
  }
}
```

只声明远端实际支持的能力；Server 配置中能力默认 false。`TokenEnvironment` 可省略；设置后以 Bearer 头发送该环境变量的值。端点只接受 HTTPS 或回环 HTTP，不含用户信息、查询串、fragment；保留路径前缀，禁止重定向和 cookie。超时 1～90 秒，响应体上限 2 MiB。目录和会话 API 均不返回端点、凭据或环境变量名；未声明的远端私有 JSON 字段不写入会话。

会话冻结目录 ID、版本、目标身份摘要和远端会话键。摘要包括端点、能力和凭据环境变量名；改变执行身份后旧会话拒绝向新目标发送查询或操作。显示名称变更和同一环境变量中的凭据轮换不改变身份。不自动迁移远端历史；恢复原配置后可继续查询。目录删除后仍可查看历史并为已处于未确认状态的结果保存本地核对依据。

Web 从“新会话”选择带“远端 Agent”的目录项。远端页面提供消息发送、显式状态查询，以及按能力开放的取消、继续、审批和核对；不提供本地模型、工作区、媒体上传和上下文压缩。未声明能力时明确禁用或说明需在远端处理。远端本身执行异步工作，本地用查询获取结果，不假设远端支持 SSE 或流式 token。

## Invocation 协议

复用 `InvocationClient` / `HttpInvocationBackend`，没有增加另一套网络客户端。以下路径相对于配置基址：

| 方法和路径 | 意义 |
| --- | --- |
| `POST sessions/{sessionId}/invocations/{invocationId}` | 首次派发普通输入 |
| `GET sessions/{sessionId}/invocations/{invocationId}` | 只查询原操作；404 视为尚未确认 |
| `POST .../{invocationId}/cancel` | 取消原操作，空请求体 |
| `POST .../{newInvocationId}/resume` | 在原远端 Run/修订继续 |
| `POST .../{newInvocationId}/decision` | 向原远端 Run 提交审批决定 |
| `POST .../{newInvocationId}/reconcile` | 向原远端 Run 提交核对依据 |

`sessionId` 是首次派发前生成并持久化的远端会话键。远端协议应接受客户端分配的键，并自行在首次输入时建立历史；同一会话后续轮次沿用该键。它与本地会话 ID、远端 Run ID 分开保存。远端若有其他会话创建协议，需要实现 `IAgentInvocation`/`IInvocationBackend` 适配；任意 URL 或 OpenAI 模型端点不自动满足此协议。本阶段交付消费端，不把现有 MinGo Server 的本地会话 API 自动发布为这个完整远端协议。

普通请求使用既有 `InvocationRequest`：

```json
{
  "sessionId": "<remote-session-guid>",
  "invocationId": "<durable-operation-guid>",
  "prompt": "用户消息",
  "runId": null,
  "revision": null
}
```

恢复使用新的、预先保存的 `invocationId`，并传原远端 `runId`、当前 `revision`，不含 prompt。审批额外包含 `decision: { "id": "<approval-guid>", "approved": true }`；核对额外包含 `reconciliation: { "id": "<decision-guid>", "outcome": "completed", "evidence": "外部依据", "output": null }`，结论可为 `completed` 或 `not_applied`。远端应在对应修订校验并幂等处理恢复操作，同一远端 Run ID 不得改变。

响应为 `InvocationStatus`，`invocationId` 必须与本次操作一致：

```json
{
  "invocationId": "<operation-guid>",
  "runId": "<remote-run-guid>",
  "state": "completed",
  "revision": 2,
  "output": "已完成的答复",
  "approval": null,
  "inspection": "仅供用户查看的检查信息",
  "modelCalls": [
    {
      "id": "<remote-model-call-guid>",
      "revision": 1,
      "startedAt": "2026-12-10T01:00:00Z",
      "endedAt": "2026-12-10T01:00:01Z",
      "status": "completed",
      "input": 11,
      "output": 4
    }
  ]
}
```

state 支持 running、completed、failed、cancelled、paused、waiting_for_human、needs_reconciliation、pending_confirmation，以及拒绝/错误 rejected、error。后两者投影为本地 failed。运行修订不得回退；terminal 结果不因临时 404 退回未知。审批状态可带 `approval: { "id": "<approval-guid>", "summary": "批准对象的公开说明" }`。检查信息和审批说明仅在能力声明支持时保存；它们是远端主动提供的公开投影，本地不抓取其内部检查点。

## SDK 与本地 API

SDK `RemoteAgentSessions(ISessionStore, IModelCallStore, registrations)` 复用已有三种会话和账本存储。注册项为 `RemoteAgentRegistration(RemoteAgentDescriptor, identity, IAgentInvocation)`；客户端由宿主所有。`InvocationCapabilities.HarnessInterception` 必须为 false，其余能力需与客户端一致。入口：

- `CreateAsync`：不依赖本地模型创建绑定会话。
- `SubmitAsync`：持久化 Run 和操作意图后派发。
- `RefreshAsync`：查询已保存的当前 Invocation。
- `CommandAsync`：在会话与远端修订校验后取消、恢复、审批或转交核对。
- `ResolveAsync`：仅保存本地人工核对，不调用远端。

本地 HTTP 路径：

| 方法和路径 | 请求 |
| --- | --- |
| `GET /api/agents` | 公开远端目录和能力 |
| `POST /api/sessions` | `{ "backendId": "expert", "title": "问题" }`，不带本地模型/预设/工作区字段 |
| `POST /api/sessions/{id}/remote/turns` | `{ "operationId": "<guid>", "prompt": "问题", "revision": 1 }` |
| `POST .../remote/runs/{localRunId}/refresh` | 空请求体 |
| `POST .../remote/runs/{localRunId}/commands` | `{ "operation": { "id": "<guid>", "kind": "resume", "revision": 2 }, "revision": 4 }` |
| `POST .../remote/runs/{localRunId}/resolution` | `RemoteRunResolution`：id、invocationId、会话 revision、outcome、evidence、可选 output |

操作成功返回会话公开快照；冲突返回 409，非法/不适用请求返回 400，保存或通信不可用返回 503。刷新本地历史沿用 `GET /api/sessions/{id}`，不隐式外联。远端接口不接受工具原始结果或本地检查点，现有本地执行和配置入口拒绝远端会话。

## 只查询、不重派的恢复保证

先保存会话中的 Run/操作意图，再由既有 InvocationClient 保存派发认领，最后进行网络调用。任何已存在的操作都不会再次调用 Submit/Resume/Decision/Reconcile；重复请求只读取已确认结果或查询同一 Invocation。审批、暂停和远端核对的继续保持原本地 Run ID 和原远端 Run ID，新建的只是本次恢复操作的 Invocation ID。

响应丢失、超时、取消请求、临时 404 或重启，均不证明远端没有执行。缺少确定结果时进入 `pending_confirmation`，阻止下一轮普通消息。即使进程恰好在保存意图后、真正派发前退出，重启也只查询，必要时人工核对；这是避免重复副作用所选择的保守行为。没有查询能力时不发送查询请求。

人工核对分两类：

1. **本地未知结果**：依据外部回执确认完成或未生效，保存到原 Invocation/Run；完成时可记录已核实答复，未生效则结束本次跟进。不会伪造远端运行状态、发送恢复命令或重新派发。后续查询保留此本地决定。
2. **远端主动报告 needs_reconciliation**：仅当其声明核对接口时，把证据作为新的受修订保护的恢复操作转交，由远端处理自己的内部工具和恢复策略。本地不能承诺约束远端内部副作用。

决定 ID 和内容绑定；完全重复幂等，修改相同 ID 的依据/决定冲突。普通输入、审批、暂停和核对都受会话 CAS 保护。未变化的查询不增加修订，重复已确认决定不触发再次查询或派发。关闭页面/本地连接不等于远端取消；只有远端确认取消才显示 cancelled。删除本地会话也不替代远端取消。

## 用量事实与兼容

仅导入远端明确报告的逐模型调用，不根据字符数、Run 或 Invocation 数量编造用量。调用 ID 按本地远端会话命名空间映射为稳定 GUID，原调用修订驱动独立账本 Upsert；恢复、重复查询、快照写入失败和进程重启不产生第二份用量。相同调用 ID 的起始时间及所有者不可变，相同修订的冲突事实拒绝，旧修订不覆盖新证据。

账本 provider 为 `remote:<backendId>`、模型显示为 `remote`、purpose 为 remote，不冒充已知供应商或套用本地价目。远端调用的 running 状态不会因本地重启被标为 interrupted，后续事实由远端报告。用量缺失保持 null，未报告逐调用时账本不增加调用，并通过 `remoteUsageUnknownRuns` 及会话中的“用量未知”提示。空数组表示远端明确报告没有模型调用。

会话/Run 增加可选 Remote 字段，旧 JSON/SQLite 会话默认 null，无数据库迁移。原有本地 Profile、审批、核对和账本行为不变。远端目录缺省为空；旧的 Invocation 两个布尔构造参数仍有效，新方法在未实现时拒绝。此协议不提供跨服务强一致事务，也不把本地“至多派发一次”描述成任意远端的 exactly-once 保证。

## 验收

```powershell
dotnet build MinGo.Agents.slnx -c Release -p:OutputPath="$PWD/.artifacts-agent/stage9/"
dotnet .artifacts-agent/stage9/CoreContracts.dll --remote-only
python tests/ServerSmoke/remote_agents_smoke.py --server .artifacts-agent/stage9/MinGo.Agents.Server.dll
npm --prefix src/Application/Web run build
# 提供零本地模型、具备多种恢复状态的实际浏览器夹具，停止时 Ctrl+C：
python tests/ServerSmoke/remote_agents_smoke.py --server .artifacts-agent/stage9/MinGo.Agents.Server.dll --hold
```

测试使用独立 HTTP 远端夹具和计数副作用，不需要真实供应商。浏览器覆盖目录新建、键盘发送、未知门控、人工核对、远端审批/暂停/继续/核对/取消、能力限制及迟到响应不串会话。真实远端产品若采用其他协议，仍需其适配和联调。
