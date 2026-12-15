# 人工交互技术设计

2026-12-15 实施说明。下文保留原设计依据，实际调用以本节和 README 为准。

- 新请求保存为 AgentRun.Interactions。请求修订沿用 Run.Revision，响应后的 InteractionRevision 是继续运行使用的新修订。Receipt.ResumeStatus 记录 accepted、started、consumed，不另建调度队列。回执的 ExecutionId 对应初次恢复尝试。后续继续返回新的执行标识。
- 本地审批通过 operationId、argumentsHash 与检查点绑定。Web 从待执行工具显示名称和参数。旧接口用审批 ID 作为提交 ID，旧快照保留原审批路径。原 SDK DecideAsync 保持兼容，统一持久回执使用 AcceptInteractionAsync 加 ContinueAsync。
- 问题字段为 id、prompt、type、required、allowCustom、options、min、max。输入上下限按选项与自定义文本合计，跳过需显式 skipped。回答与审批说明均为工具反馈。
- 事件使用 interaction_required、approval_required 和恢复启动后的 interaction_resolved。未启动成功时以会话的 paused 与 interaction_accepted 为准，前端读取快照后提示继续。查询地址通过首次响应的 Location 返回。取消接口为 POST /interactions/{iid}/cancel?revision={revision}。
- JSON 与 SQLite 使用 SnapshotVersion=2 的 Session 外层对象保护含交互的快照。旧读取器缺少顶层必填字段时会拒绝反序列化。普通旧快照仍可读取。远端协议未变。

关联提案：[结构化提问与统一人工交互](human-interaction-proposal.md)，包含范围、实施阶段和验收门槛。

## 1. 目标和范围

本轮限定为 P0～P1，具体阶段以关联提案为准。P2 及以后移入 [backlog](human-interaction-backlog.md)，不作为本轮实施或验收依赖。

在现有 Agent Loop、Harness 检查点与 ISessionStore 上增加结构化提问，并统一提问、审批的查询和提交体验。保持原 Run、原工具调用与工作流身份；不创建第二套执行器。

首期：本机单用户、阻塞式提问、单次审批、拒绝反馈、持久化恢复。一次 Run 仅暴露一个活动交互，其中提问可以包含多个问题。工具批次保持原执行顺序，遇到交互后停止后续工具派发。异步提问、批量审批、多人审批和长期授权不在首期范围。

结果核对复用现有契约，先统一展示，不改写其执行语义。工作流 input 仍表示已结束调用后的补充输入，不充当暂停 Run 的回答。

## 2. 现有实现与差距

| 当前代码 | 可复用能力 | 需要扩展 |
| --- | --- | --- |
| Core/Contracts.cs | ToolContinuation 保存上下文和待执行工具 | 增加 InputRequired 结束原因 |
| Core/AgentLoopContracts.cs | AgentLoopResume(Continuation, Approved) | 类型化人工输入恢复，不用批准布尔值携带答案 |
| Harness.Abstractions/AgentRun.cs | ApprovalId、Revision、Decisions、Continuation | 交互记录、提交回执、恢复意图 |
| Harness.Abstractions/SessionStore.cs | CommitAsync 整会话原子提交及修订检查 | 复用，无需独立交互数据库 |
| Harness/RunRecovery.cs | interrupted、unknown 和核对恢复 | 识别决定已保存但尚未消费的状态 |
| Hosting/RunHost.cs | 单会话活动执行、executionId 去重 | 持久回执与启动执行分离 |
| Invocation/Invocation.cs | Approval、Resume 等能力声明 | UserInput 能力和类型化回答操作 |

## 3. 架构与依赖

```mermaid
flowchart TB
    Web[Web：表单、审批卡片、待办] --> API[Server：交互 API 与事件]
    API --> Host[Hosting：接收响应、启动恢复]
    Host --> Harness[Harness：交互状态机与策略]
    Harness --> Core[Core：模型与工具循环]
    Harness --> Store[ISessionStore：原子会话快照]
    Workflow[Orchestration：步骤状态与转交] --> Invocation[Invocation：能力与协议]
    Invocation --> Local[本地 Hosting 适配]
    Invocation --> Remote[远端协议适配]
    Local --> Host
    Core --> Prepare[准备工具执行边界]
    Prepare --> Harness
```

箭头表示调用或数据流。Core 不依赖 Harness、HTTP 或 UI。问题 schema 与循环恢复所需的最小值类型放在 Core；交互身份、生命周期及持久化实体放在 Harness.Abstractions；Invocation 使用自己的公开 DTO，不传递 Harness 检查点。

request_user_input 作为宿主提供的内置工具能力，经现有 PrepareTool 边界识别。合法请求产生可持久化挂起描述，不能阻塞线程等待 UI，也不能把“正在等待”作为已完成工具结果交给模型。非法 schema 返回工具错误，不创建待办。

## 4. 数据契约

下表为拟新增字段，具体 C# 命名可随实现调整。对外使用明确的 kind 分支 DTO，拒绝同时包含 question 与 approval payload。

| 实体 | 关键字段 | 约束 |
| --- | --- | --- |
| HumanInteraction | Id、Kind、Status、Revision、RunId、ToolCallId、OperationId、CreatedAt | 归属于一个 Run；创建后请求内容不可变 |
| QuestionPayload | Questions[] | 1～3 题；每题稳定 ID、题干、类型、Required、AllowCustom |
| QuestionOption | Id、Label、Description、Recommended | ID 唯一；推荐仅是展示，不自动选定 |
| QuestionAnswer | QuestionId、SelectedOptionIds[]、Text、Skipped | 按题型验证，必填不得 skipped |
| ApprovalPayload | ToolIdentity、ArgumentsHash、Summary、Preview、PolicyReason | 摘要不能代替服务端冻结的实际参数 |
| InteractionSubmission | SubmissionId、ExpectedInteractionRevision、Kind、Answer/Decision | 内容规范化后计算摘要；严格校验联合类型 |
| InteractionReceipt | SubmissionId、PayloadHash、AcceptedAt、Actor、ResumeStatus | 提交成功即持久化，重试返回原回执 |
| ResumeIntent | InteractionId、SubmissionId、State、ExecutionId | accepted / started / consumed；与 Run 一起保存 |

首期问题限制建议：题干最多 2,000 字符，最多 6 个选项，单题自由输入最多 8,000 字符，总请求/响应最多 32 KiB UTF-8；服务端统一验证，前端限制仅用于体验。多选 min/max、选项 ID、重复答案和未知字段均需明确校验。

审批决定为 approve / reject，可带 reason；回答为 answer，不能同时批准工具。拒绝是工具结果，取消是 Run 生命周期操作。自由输入按用户数据进入上下文，不能作为系统指令或授权规则。

实体保存在 AgentRun.Interactions 和回执集合中。数据库仍以 Session 为原子提交聚合，交互列表是投影。公开 DTO 单独映射，绝不序列化 Continuation、ThoughtSignature、提供商私有上下文或凭据；审批预览通过工具类型专用投影生成。

## 5. 状态机

Run 首期继续使用 waiting_for_human，通过 interaction.kind 区分等待回答或审批；旧客户端不能把任意 waiting_for_human 当作可批准请求。旧审批视图只对 approval 返回 ApprovalId。

```mermaid
stateDiagram-v2
    [*] --> pending: 请求和检查点原子提交
    pending --> resolved: 合法回答或决定提交
    pending --> cancelled: Run 被取消
    pending --> superseded: 请求前提失效
    pending --> expired: 配置的期限到达
    resolved --> [*]
    cancelled --> [*]
    superseded --> [*]
    expired --> [*]
```

resolved 只表示人工决定已保存，不代表工具已执行或 Run 已恢复。另用 ResumeIntent 表达恢复进度。已 resolved 记录不可修改；恢复后纠偏走新输入。首期默认无自动过期，关闭页面和等待时间均不改变授权。

审批前提变化时保留原决定，记录执行前校验失败，并产生替代请求或返回工具错误；不能改写原记录使旧决定授权新参数。文件版本等条件仍须在工具执行时检查，授权检查本身不消除 TOCTOU。

## 6. 正常提交与恢复

```mermaid
sequenceDiagram
    participant M as Model / Core
    participant H as Harness
    participant S as SessionStore
    participant A as Server / Host
    participant U as Web
    M->>H: request_user_input 调用
    H->>H: 校验问题，冻结请求
    H->>S: Commit 请求 + Continuation + waiting_for_human
    S-->>H: 已持久化
    H-->>U: interaction_required 事件
    U->>A: POST response（稳定 submissionId）
    A->>H: AcceptInteractionAsync
    H->>H: 查回执；检查交互修订及响应类型
    H->>S: Commit 回答 + 回执 + ResumeIntent
    S-->>H: 已持久化
    A-->>U: 202 + 回执与查询地址
    A->>H: 启动原 Run 恢复
    H->>S: Commit 对应 toolCallId 的结果 + consumed
    H->>M: 继续下一工具或模型调用
    H-->>U: 恢复及运行状态事件
```

接受响应与执行恢复必须是两个可独立重试的步骤。HTTP 成功取决于决定已保存，不依赖随后模型请求成功。SSE 断线不撤销已经接受的决定。

提问恢复时将答案序列化为原 toolCallId 的唯一工具结果，原问题工具不重新执行；从 Continuation.Pending 移除对应项，与结果写入同一快照。预算沿用原轮次；答案须经过上下文预算预检，超限返回可诊断暂停状态，不丢弃已保存的答案。

审批恢复沿用冻结操作和现有 ToolPolicyInvocation 校验。拒绝生成对应工具错误/拒绝结果后继续循环；禁止将拒绝映射为执行成功。

## 7. 并发、崩溃与副作用

提交在现有会话执行互斥边界内处理，并使用 ISessionStore.CommitAsync 的 expectedRevision 防止丢失更新。读取最新 Session 后先查 submissionId，再验证 pending 状态与 interactionRevision，以保证已成功请求的重试不会因修订变化被拒绝。

| 故障位置 | 恢复规则 |
| --- | --- |
| 创建待办前崩溃 | 无可见请求；按既有 RunRecovery 处理，不凭空生成答案 |
| 请求已提交、事件未发出 | GET 快照重新显示相同 interactionId |
| 决定提交成功、HTTP 响应丢失 | 原 submissionId 重试返回原回执，不重新决定 |
| 决定保存、尚未启动恢复 | 显示“已记录，待继续”；用户显式继续或重试提交触发同一意图 |
| 答案工具结果已保存、模型未调用 | 从已保存结果继续，不重复插入答案 |
| 副作用开始、结果尚未保存 | 标记 unknown，进入现有 needs_reconciliation |
| 回答与取消同时提交 | 以 CAS 提交顺序线性化；取消可以阻止尚未执行操作，不能撤回已发生副作用 |
| 两个页面提交不同回答 | 首个合法决定生效，后者 409 并返回最新状态 |

首期不在服务重启时自动执行已获批准的副作用；启动后将未消费 ResumeIntent 投影为“决定已记录，可继续”。继续按钮复用原意图，不要求重新回答/批准。当前进程接受决定后正常立即恢复。将来若增加自动调度，须独立设计持久执行租约与启动策略，不能把内存 RunHost 字典当作持久队列。

相同 submissionId 不同内容返回 409；不同 submissionId 对已解决请求也返回 409。executionId 标识一次执行连接/尝试，不能代替业务 submissionId。规范化摘要需固定版本，不能依赖 JSON 属性顺序。

## 8. HTTP 与事件协议

| 接口（均在 /api/sessions/{sid}/runs/{rid} 下） | 行为 |
| --- | --- |
| GET /interactions | 查询公开交互及回执摘要；无执行副作用 |
| GET /interactions/{iid} | 单项详情和当前 revision |
| POST /interactions/{iid}/responses | 接受回答/审批；新提交 202，幂等重放 200 |
| POST /interactions/{iid}/continue | 对已接受但未消费的恢复意图请求继续，不创建新决定 |

提问提交示例：

```json
{
  "submissionId": "<uuid>",
  "expectedInteractionRevision": 1,
  "kind": "answer",
  "answers": [
    { "questionId": "scope", "selectedOptionIds": ["current_project"], "skipped": false }
  ]
}
```

新接口不接受客户端传来的可信工具参数。服务端从 interactionId 找冻结操作，验证 sid/rid/iid 归属。400 表示 schema 无效，404 表示不存在，409 表示修订/状态/幂等冲突，413 表示大小超限；策略失效以稳定错误码表示，不静默扩大授权。

回执包含 submissionId、interactionId、runId、interactionRevision、resumeStatus 和状态查询地址。已记录但恢复失败时返回并保存恢复失败状态，保留原决定；不得用普通“提交失败”诱导用户生成新的 submissionId。

新增事件 interaction_required、interaction_resolved、interaction_resume_pending，均只含公开 DTO/标识与修订。SSE 是通知，不承诺首期持久事件重放；重连先获取快照，再以修订过滤迟到事件。

旧 /decision 和 approval_required 保留。旧请求映射为同一 approval 交互，采用确定性的 legacy submissionId；如旧入口已经保存决定，新入口不得产生第二次执行。新增 question 不发 approval_required。旧版 UI 不能呈现问题时显示升级/使用支持客户端提示，而非错误地呈现批准按钮。

## 9. SDK、远端与工作流

SDK 建议增加 AcceptInteractionAsync（返回持久回执）和 ContinueInteractionAsync（恢复事件流）。现有 DecideAsync 可作为兼容门面内部调用两者。Core 的 AgentLoopResume 保留旧构造方式，新增类型化 InputResolution；与 Approved 同时设置时拒绝，且必须绑定 toolCallId。

P1 仅增加本地工作流等待类型投影、参与会话定位与跳转。用户回到原会话回答，工作流查询传播状态，不额外扣减派发预算。待回答不能投影为待审批；已结束调用的 input 仍创建后续调用。

远端 UserInput、PendingInteraction、Respond 协议和远端恢复预算规则移入 backlog P2，不在本轮新增。

## 10. Web 设计与边界

在 ChatPage.tsx 增加 HumanInteractionPanel，拆为 QuestionForm、ApprovalCard、InteractionReceipt；复用现有 Button 与全局样式。app.ts 的 pendingApproval 仅选择 approval 类型，并逐步改由共享选择器提供待办。

| UI 状态 | 文案/行为 |
| --- | --- |
| pending | 显示问题或审批预览，允许填写 |
| submitting | 禁止重复点击，保留草稿与 submissionId |
| accepted | 显示“回答/决定已记录”，等待恢复 |
| resume_pending | 显示“继续执行”，不要求重复决定 |
| resolved + consumed | 折叠为只读问题与回答摘要 |
| conflict | 更新服务器状态；草稿保留但不得继续提交旧请求 |

刷新后以服务器状态为准。自由输入草稿可仅保留组件内存，首期不自动写入 localStorage。普通聊天输入不隐式转换为答案。所有展示内容进行文本转义，Markdown 禁止原始 HTML；预览不得包含凭据、私有推理或工具内部恢复数据。

按钮默认透明无边框，主操作可填充；图标按钮有可访问名称，表单使用 fieldset/legend、关联错误提示和清晰键盘焦点。提交不得由默认推荐选项或单纯 Enter 意外触发审批。

## 11. 迁移与实施顺序

1. 契约与存储：新增可选字段，旧快照默认为空。读取旧 waiting_for_human 时按 ApprovalId 与首个 pending 工具确定性构造兼容交互；首次变更时原子写回，不生成不稳定 ID。
2. Core 与 Harness：InputRequired、准备边界、提问响应注入、持久回执和恢复意图。检查上下文预算、循环轮次、阶段输出及 RunRecovery 的影响。
3. Hosting 与 Server：两阶段接受/恢复、新 API、旧审批适配、取消竞争处理。
4. Web：表单、审批理由、恢复待办和快照重连；旧客户端能力提示。
5. P1 本地工作流：等待类型投影、参与会话定位和状态查询；远端协议扩展移入 backlog P2。

新增 schemaVersion；新程序可读旧快照，旧程序不能安全处理新交互快照。升级先备份并禁止降级写入，避免旧序列化器丢弃新字段；存储格式保护应在加载/写入入口执行。

## 12. 验收与观测

| 测试层 | 必须验证 |
| --- | --- |
| Core 契约 | 同轮多工具遇到提问后停止派发；答案注入一次；原 round 不重置 |
| Harness + 各 Store | JSON/SQLite/内存均验证原子请求、幂等提交、冲突、重启恢复 |
| 故障注入 | 上述每个提交边界崩溃；副作用未知进入核对；不声称通用 exactly-once |
| HTTP | 参数归属、错误码、旧接口与新接口混用、回答与取消竞争 |
| Web | 单选/多选/自定义/跳过；断线、刷新、冲突与键盘操作 |
| 本地工作流 | 原 Run 保持；参与会话回答后查询更新；input 创建后续调用；不增加派发预算 |

指标：交互等待时长、接受到恢复延迟、冲突次数、恢复失败率、相同问题重复率。日志记录 interactionId、submissionId、runId、状态与错误码，默认不记录答案正文和完整审批参数。事件只承载产品可见说明，不包含模型私有推理。

## 13. 参考依据

以下文档在前一轮调研中查阅；本设计的字段、接口和阶段划分是本项目提案，不代表参考项目的实际 API。

- [Claude Agent SDK：用户输入](https://code.claude.com/docs/en/agent-sdk/user-input)：结构化问题、选择和自由输入。
- [OpenAI Agents SDK：人工审批](https://openai.github.io/openai-agents-python/human_in_the_loop/)：审批中断、保存状态与恢复。
- [LangGraph：Interrupts](https://docs.langchain.com/oss/python/langgraph/interrupts)：持久中断及恢复期间的副作用边界。
- [当前工作流契约](workflow-tasks.md)、[工具结果核对](tool-result-reconciliation.md)。

