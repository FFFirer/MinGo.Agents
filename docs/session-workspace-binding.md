# 已有会话的工作区绑定

工作区选择保存在 `AgentSession.WorkspaceId`。空闲会话可以更换或清除工作区，修改只影响下一次新 Run。历史消息、Run、模型/协议偏好、上下文预算和摘要保留；清除工作区不会删除目录、历史文件内容或已保存的工具结果。

## SDK 与 Hosting

```csharp
var session = await runtime.GetAsync(sessionId, ct);
session = await runtime.ConfigureWorkspaceAsync(sessionId, workspaceB, session!.Revision, ct);
session = await runtime.ConfigureWorkspaceAsync(sessionId, null, session!.Revision, ct);

// 新请求绑定调用方看到的配置修订；附件和 TaskId 可通过初始化属性传入。
await foreach (var item in runtime.RunAsync(new RunTurnInput(sessionId, "继续处理", session!.Revision), ct))
{
    // 消费事件。
}

// 模型修改也可要求预期会话修订，避免覆盖并发目录修改。
session = await runtime.ConfigureModelAsync(sessionId, modelId, null, null, session!.Revision, ct);
```

`RunHost` 提供同名工作区和带修订的模型配置入口；`Submit` 新增接收 `expectedRevision` 的重载。工作区配置必须传入预期修订，不存在的会话返回 null，修订冲突抛出 `SessionRevisionConflictException`，活动/待恢复时抛出 `SessionBusyException`。相同绑定仍检查门控、修订和可用性，通过后不增加修订。

宿主继续提供 `HarnessOptions.WorkspaceTools`、`WorkspaceRules`，新增两个可选回调：

- `WorkspaceAvailable`：验证已登记选择是否启用且可访问，不执行任何工具。未提供时用 `WorkspaceTools` 返回的工具清单判断；解析工具清单本身应无副作用。
- `WorkspaceIdentity`：工作区 ID 背后资源的稳定身份。Server 使用规范目录的 SHA-256；自定义宿主应提供稳定身份，或保证同一 ID 永远不重新指向另一资源。回调未配置时，只能检查保存的工作区 ID。

此入口不会安装工具，也不会扩大保存的 Harness 工具集合。Server 仅允许支持工作区的预设选择目录，仍通过原目录管理注册新工作区。

## HTTP

```http
PATCH /api/sessions/{id}/workspace
Content-Type: application/json

{"workspaceId":"已登记的工作区 GUID","revision":12}
```

显式 `"workspaceId":null` 清除绑定。两个字段都必须出现；负修订、空 GUID、未知/禁用/不可访问的工作区或不支持工作区的预设返回 400，不存在的会话返回 404。成功返回最新公开会话；活动、审批、暂停、待核对、修订冲突或 Profile 不兼容返回 409。保存失败不返回成功，已确认绑定以存储为准。

`PATCH /api/sessions/{id}/model` 新增可选 `revision`；`POST /api/sessions/{id}/turns` 新增可选 `sessionRevision`，Web 均发送。旧调用方和原 SDK 重载仍可使用，未传时基于 SDK 实际读取的最新版本入场；需要拒绝陈旧客户端意图时必须使用带修订的入口。会话修订是 long，与审批/续跑的 Run 修订相互独立。

新 execution ID 若修订已过期，HTTP 预检返回 409；通过预检后才发生的竞争由 SDK 提交处拒绝，通过该 execution 的 SSE 返回 error。相同 execution ID 重试仍复用原执行，不因其已消耗的旧会话修订而重复运行。

## 恢复与持久化

进程内沿用 `SessionOperations` 互斥，Hosting 还覆盖已排队但尚未进入 SDK 的执行。持久状态沿用阶段 3 的 `RunRecovery.IsBlocking`：审批、预算暂停、中断待继续、未知工具结果待核对均禁止更换、清除，甚至禁止对相同绑定再次配置。JSON、SQLite 及内存存储均使用会话预期修订原子提交；配置修改不重写历史 Run。

新 Run 保存 `Workspace = { Id, Identity, SessionRevision }`，并沿用已有 `ProjectRuleSource/ProjectRuleText` 快照。审批或续跑时工作区 ID 或资源身份变化会在模型/工具派发前拒绝；恢复不重新读取根规则。旧 Run 缺少 Workspace 字段时仍按旧会话绑定恢复，合法配置入口依然禁止在恢复期间改变它。Server 对已有目录 ID 的路径继续实行不可变约束。

新 Run 在自动摘要或推理调用之前先用 CAS 持久化入场记录，所以摘要也不能在已过期配置上先行调用。摘要正常失败会保留上下文操作和独立模型账本证据，撤回尚未开始的普通 Run；若进程在摘要期间崩溃，可能留下中断的入场记录，仍按既有恢复语义处理。

None 不解析工作区工具和项目规则。禁用或失效的已有目录不会回退工作目录、进程目录或其他工作区；未声明为必需的文件工具移除后可继续纯模型运行，Profile 若要求这些工具，则按既有组合校验拒绝。旧历史中的文件内容不会因清除绑定自动移除。

以上沿用单一 owning host 的运行寿命与互斥约定，不提供多进程执行同一会话的分布式锁。目录内容与 AGENTS.md 的外部更改不是会话修订；新 Run 读取当前内容，恢复使用保存规则，文件编辑继续要求读取哈希。

## Web 与验收

已有会话的工作区选择器支持更换、清除和原有新增目录流程。保存中与待恢复时禁用；成功提示下一次运行生效。保存失败保留已确认绑定，409 后尝试读取该会话的新状态并提示用户重新确认，不自动重试。请求捕获发起会话 ID 和修订；迟到结果只更新对应会话缓存，并用非递减修订保护缓存。按钮复用全局无边框控件和原选择器键盘操作。

行为测试：`tests/CoreContracts/WorkspaceContracts.cs` 对三种存储覆盖选择、重建 Runtime、全部真实恢复状态、失败提交、陈旧修订、入场竞争、原目录规则和副作用一次性；`tests/ServerSmoke/workspace_smoke.py` 对 JSON/SQLite 启动真实 Server，覆盖 HTTP/SSE、进程重启、真实文件读取与审批编辑。

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage6-final/
dotnet .artifacts-agent/stage6-final/CoreContracts.dll --workspace-only
python tests/ServerSmoke/workspace_smoke.py --server .artifacts-agent/stage6-final/MinGo.Agents.Server.dll
npm --prefix src/Application/Web run build
# 隔离测试页面与传输故障按钮：
python tests/ServerSmoke/workspace_smoke.py --server .artifacts-agent/stage6-final/MinGo.Agents.Server.dll --hold
```

`--hold` 输出测试页面、两会话和目录 ID；打开同源 `/fixture-control`，其内嵌真实应用，控制按钮在独立结果区域显示响应，不会重载应用。可令下一次工作区 PATCH 返回 503、延迟 8 秒或挂起至点击释放（最多 120 秒）；真实冲突按钮先提交竞争的清除/选择，再转发原旧修订请求。冲突测试请在已绑定目录时改选另一目录，观察竞争清除后的 409。请求记录包含目标会话、发送修订和实际状态码。

使用该页面验证保存失败保留绑定、挂起期间通过应用侧栏导航另一会话后不串页、重新进入显示已保存值，以及筛选/方向键/Enter/Escape、焦点轮廓和透明无边框样式。异步保存后只在同一视图、当前文档仍拥有焦点且焦点落在 body 时恢复触发器，用户转移操作后不抢回焦点。结束时在输出目录创建 `stop` 文件停止测试服务。

2026-12-10：SDK、HTTP/SSE、构建及浏览器验收全部通过。初次连接受阻后已恢复；真实页面验证了更换/清除、503 保留绑定及草稿、真实 409 刷新且不覆盖、迟到成功响应不串会话、应用重新加载及键盘/按钮样式。修复了异步保存后丢失焦点的问题，最终构建复验正常恢复焦点和用户切换操作后不抢焦点均通过。详细证据见 [阶段 6 验收记录](capability-gap-implementation-plan.md#阶段-6-浏览器补充验收2026-12-10)。
