# 独立模型调用账本

账本保存已观察到的调用与用量，提交不依赖会话历史成功。它不恢复模型执行、不重放请求，也不维护第二套 Run 状态机。普通推理、阶段调用、工具循环中的模型调用、手动与自动摘要均使用同一存储端口。

## 身份与记录边界

`ModelCall.Id` 是每次模型尝试的唯一身份。`ModelCallEntry` 补充会话、Run 或 ContextOperation 的归属、Harness ID、修订和最后观察时间；格式为 `SchemaVersion=1`。每个逻辑推理轮次有独立 ID；工具循环后再次调用模型是新的逻辑调用。摘要因输出截断而重试时，共享 `LogicalCallId`，各尝试使用不同 `Id` 和递增 `Attempt`，费用逐次统计，压缩次数按 `ContextOperationId` 去重。现有供应商实现没有隐藏的自动推理重试；自定义供应商内部的 HTTP 重试不由该端口虚构为已知尝试。

执行在供应商调用之前保存 running 记录。供应商流式解析出用量、响应模型、上游 ID 等元数据时，串行等待 `ModelRequest.ObserveResponse` 保存；回调不写入 HTTP 请求体。最终返回的元数据也会合并，覆盖仅支持原有返回值的自定义供应商。已知字段合并，缺失 token 保持 null；错误、取消和提前关闭仍尝试保存终态。阶段调用保留 `StageId`。

普通 Core 用户可通过 `AgentLoopActions.RecordModelCall` 接收边界快照；Harness 负责添加归属、修订、计价与存储。流式元数据回调是受信执行边界，自定义供应商应按顺序 await，不应并发调用或吞掉保存失败。仅在最终返回中提供 usage 的供应商，无法保存其尚未返回的部分用量。

账本不保存提示词、助手文本或工具结果。写入与旧快照导入均移除 `ContextProjection` 的消息/系统文本预览，保留预算诊断数值。原会话的单轮 Inspect 可继续展示会话中已有的诊断预览；删除会话后的账本不保留这些文本。

## 配置与存储

```csharp
IModelCallStore calls = new FileModelCallStore("data/model-calls");
// SQLite 可与 sessions 共用数据库文件，但使用独立的 model_calls 表和事务：
// IModelCallStore calls = new SqliteModelCallStore("data/sessions.db");
var runtime = builder.Build(sessionStore, new HarnessOptions { ModelCalls = calls });
await runtime.InitializeModelCallsAsync(); // 接受新工作之前执行；执行入口也会惰性初始化
var records = await runtime.ReadModelCallsAsync(sessionId);
```

| 实现 | 保证与使用方式 |
| --- | --- |
| `InMemoryModelCallStore` | 进程内原子修订更新；SDK 未显式配置时的默认值，不承诺跨进程持久化 |
| `FileModelCallStore` | 每调用一个 JSON 文件，临时文件 flush 后原子替换；同目录单宿主进程，进程内实例共享互斥；忽略未完成 `.tmp` 文件 |
| `SqliteModelCallStore` | `model_calls` 独立表；立即事务原子校验/更新，FULL 同步；SQLite 依赖仅在对应程序集 |

`IModelCallStore.UpsertAsync` 原子保留更高修订。重复或较旧修订不改变已有记录；调用的会话、Run、压缩操作和开始时间不可更换。修订来自执行记录器，和会话/Run 修订互相独立。调用 ID 不能复用于新的执行。格式不兼容或存储损坏必须报错，不能静默当成空账本。

Server 默认启用持久账本：JSON 会话目录旁的 `<SessionDirectory>-model-calls`；配置 `Agent:SessionDatabase` 时使用同数据库独立表。Embedded 示例显式配置输出目录下的 `model-calls`。自定义 SDK 宿主需选择持久实现并保持账本目录/数据库的稳定位置。

## 失败、启动恢复和迁移

| 边界 | 行为 |
| --- | --- |
| 开始记录写入失败 | 不调用供应商，执行失败 |
| 观察或终态写入失败 | 执行失败并发出 `model_call_ledger_write` 诊断；保留之前成功的记录，不报告可靠保存成功 |
| 历史提交失败 | 账本中已成功提交的用量继续可查，摘要调用同样保留 |
| 用户取消 | 使用独立、有界的保存令牌尝试记录 cancelled；保存失败仍可观察 |
| 进程崩溃 | 启动将遗留 running 调用标为 interrupted；不重放模型，不猜测最终 token |
| 账本提交成功但调用方未得到确认 | 重试同一 ID/修订不产生第二条记录，原记录保持可查 |

`InitializeModelCallsAsync` 在该运行时第一次执行前导入历史，再恢复旧 running 调用，之后查询不反复中断活动调用。Server 在监听前主动完成初始化；同一账本应由一个执行宿主拥有，不能在另一个宿主仍活动时调用启动恢复。

`DurationMs` 使用本次尝试的单调计时，观察时保存。崩溃恢复的 `EndedAt` 截止最后成功保存的 `ObservedAt`，保留原 DurationMs，不计停机时间。没有后续观察时它只是已知下界；旧数据缺少可靠耗时的中断调用不进入耗时分位统计。

`ModelCallLedger.ImportAsync` 逐调用、以修订 0 导入旧 `Runs.ModelCalls` 和 `ContextOperations.Calls`。每条提交可独立重跑；重复或中途失败重跑不会覆盖账本新修订，也不重新计价。已有 ID 不变；缺少 ID（空 GUID）的旧项用会话/Run 或压缩操作/原索引的稳定摘要生成替代 ID，不能由此补回未知用量。原记录的币种、价格版本、成本和 null 字段原样保留。无需改变 sessions 表或会话快照格式。

默认删除策略是**保留账本**：删除会话不会删除模型调用证据。用量页将其显示为“已删除的会话”，仍计入用量与费用；工具明细和会话正文随会话消失。当前没有自动清理或级联删除账本的 API，文件宿主做备份时应同时包含账本目录，SQLite 备份应包含完整数据库。

## 查询口径和验收

`AgentRuntime.ReadModelCallsAsync` 合并账本与旧快照，按 `Call.Id` 去重且账本优先。Hosting 用量汇总、趋势、模型/会话分组、调用明细均使用该结果；单轮详情也从相同来源补齐调用用量。`GET /api/usage/calls/{callId}` 可独立查询调用，原 Run/会话缺失时仍可用。用量页增加内联调用详情，展示逻辑调用、尝试、阶段、耗时和价格版本。

请求数按尝试计数，压缩次数按压缩操作计数，Run 数按非空 Run ID 计数。token 汇总是已知字段之和，同时给出 `incomplete`；单条未知字段显示“—”，不是 0。费用按币种求和，只累计已保存的估算，不用当前价格重新估算历史。旧的 `SessionQueries(store)` 构造方式继续提供快照查询；需要独立账本保证的自定义 Hosting 宿主应传入同一 `AgentRuntime`。

离线验收入口：

```powershell
dotnet .artifacts-agent/stage4-final/CoreContracts.dll
# 单独复核本阶段：
dotnet .artifacts-agent/stage4-final/CoreContracts.dll --ledger-only
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage4-final/MinGo.Agents.Server.dll
# 可加 --hold 保留本地生产 Web/API 夹具；向输出目录创建 stop 文件结束。
```

契约覆盖内存/JSON/SQLite、历史提交失败、摘要截断重试、失败/取消的部分用量、开始/观察/终态写入失败及提交后失联、并发乱序修订、迁移重跑和删除保留。JSON/SQLite 另有真实子进程强制终止与重开测试；生产 HTTP/SSE 验证真实流式 usage 在最终响应之前持久化、取消、服务强制退出恢复、压缩次数/成本及详情一致性。浏览器验证过用量汇总、未知输出、压缩/中断调用内联详情、删除后的记录和单轮 Inspect。全部使用本地离线模型，不代表供应商账单已对账；进程退出前未观察或未成功保存的用量仍然未知。
