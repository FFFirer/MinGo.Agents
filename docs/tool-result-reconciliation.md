# 未知工具结果的人工核对

工具可能已经产生外部影响，但进程退出、取消或响应丢失导致 SDK 无法确认结果。此时 Run 进入 `needs_reconciliation`，保留冻结操作及恢复位置，阻止新输入、直接继续、模型/上下文配置修改及摘要压缩。核对保存与继续运行是两个独立操作。

## 状态与结果边界

运行中检查点恢复时，`running` 工具转为 `unknown`。工具也可抛出 `ToolOutcomeUnknownException` 明确报告结果无法确认；普通工具业务错误仍沿用原有错误语义。正常执行流以 `reconciliation_required` 结束，进程崩溃后的查询则规范化恢复状态，不调用模型或写入工具。已结束的历史运行不因旧 unknown 记录被重新打开。

`GetRecoveryAsync` 返回 Run 修订、待核对操作、冻结参数、`OperationId`、`ArgumentsHash`、是否支持核对及继续。读取不持久化状态转换，重复读取的修订保持稳定；保存核对时在会话 CAS 事务中写入规范化状态和决定。Run 修订与会话存储修订是两个不同的并发控制层。

| 人工结论 | 保存后的行为 |
| --- | --- |
| 已生效 | 要求填写经人工核对的结果，保存为受信投影输入；继续时经过阶段 2 的结果投影器，跳过原工具和工具中间件 |
| 未生效 | 保留原 unknown 和核对依据，旧操作以 `not_applied` 结束；模型收到明确的未生效观察，若请求再次执行，必须创建新操作并重新授权 |
| 尚有其他未知操作 | Run 保持 `needs_reconciliation`，必须逐一核对 |
| 所有未知操作已核对 | Run 转为 `paused`，保留原 Run ID 和恢复位置，由用户显式继续 |

核对依据是人工声明；SDK 不验证外部系统的真实性，也不承诺外部服务的通用 exactly-once。验收保证是：原未知操作不被自动重放，已核对的已生效样本在故障恢复中只产生一次外部写入。

## SDK

```csharp
var recovery = await runtime.GetRecoveryAsync(sessionId, runId, ct)
    ?? throw new InvalidOperationException("Run not found");
var operation = recovery.UnknownOperations.Single(item => item.CanReconcile);
var decision = new ReconciliationDecision(
    Guid.NewGuid(), recovery.Revision, operation.Tool.OperationId,
    operation.Tool.ArgumentsHash!, Applied: true,
    Evidence: "外部记录编号 A123，确认只创建一次。", Result: "已确认创建对象 A123。");
// 请求 ID 和完整决定应保留至调用结果确定；网络不确定时重用它们。
var saved = await runtime.ReconcileAsync(sessionId, runId, decision, ct);
var revision = saved.Runs.Single(run => run.Id == runId).Revision;
await foreach (var item in runtime.ContinueAsync(sessionId, runId, revision, ct))
    Console.WriteLine(item.Type);
```

`Applied=false` 时 `Result` 必须为 null。依据非空、最长 16000 字符；已生效结果非空、最长 128000 字符。依据去除首尾空白，结果原样保留。

相同决定 ID 和内容重复保存不增加修订或记录，即使原 Run 后来已完成也保持幂等。同 ID 不同内容、相同操作的新冲突决定、错误操作/摘要或旧 Run 修订抛出 `ReconciliationConflictException`；无效字段抛出 `ArgumentException`，活动会话抛出 `SessionBusyException`。每个成功决定使 Run 修订递增；批量未知操作应在每次成功后读取新修订。

`AgentRun.Reconciliations` 保存决定、原始 unknown 快照和记录时间，和 `Tools`、`Continuation.Pending` 在一次提交内更新。受信 SDK/存储包含人工提交的原始结果；对外使用 `ForPublicView()`，移除核对结果原文、原始工具结果及私有恢复字段。公开审计仍显示人工依据，因此依据只应填写适合当前会话读者查看的信息。

## HTTP 与 Web

| 接口 | 行为 |
| --- | --- |
| `GET /api/sessions/{id}/runs/{runId}/recovery` | 返回恢复信息，跨会话或不存在返回 404 |
| `POST /api/sessions/{id}/runs/{runId}/reconcile` | 原子保存，200 返回公开会话；400 无效内容，409 忙碌/修订或决定冲突，404 不存在 |
| `POST /api/sessions/{id}/runs/{runId}/continue` | 提交 `{ "revision": <最新修订>, "executionId": "<新的执行 GUID>" }`；202 后沿用 execution SSE，Run ID 不变；仍待核对或修订错误返回 409 |

核对 POST 请求体：

```json
{
  "id": "<稳定的决定 GUID>",
  "revision": 2,
  "operationId": "<recovery 中的操作标识>",
  "argumentsHash": "<recovery 中的参数摘要>",
  "applied": true,
  "evidence": "外部记录编号 A123，确认只创建一次。",
  "result": "已确认创建对象 A123。"
}
```

聊天页提供核对表单与审计记录。保存不自动继续；全部核对后显示“继续运行”。保存时禁用重复提交，网络失败保留输入和决定 ID 供安全重试；409 后刷新状态、保留输入，需重新确认。切换会话时只把成功响应应用到匹配会话且不倒退会话修订。草稿仅保存在当前页面内存中，刷新浏览器后不保证保留；已保存的依据从存储恢复。

## 存储兼容与验收

新增快照字段默认空集合/空值，内存、JSON、SQLite 无需表结构迁移，旧历史仍可查询。缺失冻结参数、摘要、组合身份或恢复游标的旧 unknown 记录只读，恢复信息解释限制；不伪造旧授权或游标。继续时仍检查阶段 1 的组合/路由身份，不能用部署后的新组件替换原冻结组合。

文件存储仍要求单实例写入。Windows 临时读取锁会阻止原子替换，JSON 会话与工作流存储对同一已序列化快照的替换做有界、可取消的重试；不重跑工具或模型，不把提交失败当成功。

验收入口：`tests/CoreContracts/ReconciliationContracts.cs` 覆盖三存储的门控、依据、公开投影、幂等/冲突、多未知操作及提交前后故障。JSON/SQLite 使用真实子进程，分别在外部写入后及核对保存前后强制终止，再重启继续原 Run，外部文件始终一行。`tests/ServerSmoke/reconciliation_smoke.py` 覆盖生产 HTTP/SSE，并可用 `--hold` 启动离线浏览器夹具。HTTP 夹具使用真实运行生成的冻结元数据构造 unknown；实际工具副作用与进程退出保证由 SDK 子进程测试验证。

2026-12-10 浏览器验收覆盖已生效/未生效、键盘继续、双击、503、提交成功但响应丢失、409、切换会话后的延迟响应与 390px 窄屏。所有模型和外部效果均为本地离线夹具，未调用真实模型或生产外部系统。
