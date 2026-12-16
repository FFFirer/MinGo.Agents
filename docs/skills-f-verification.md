# Skills 批次 F 验收记录

在 Windows 使用 .NET 10.0.102、Node.js 24.13.0、npm 11.6.2 和 Python 3.13.14。模型使用回环地址上的离线夹具，技能、工作区、JSON 会话、SQLite 数据库和 SDK 包都使用合成数据与临时目录。

| 检查 | 实际结果 |
| --- | --- |
| `npm ci`、`npm run typecheck`、`npm run build` | 工作区及独立发布副本均通过。浏览器检查见[批次 E](skills-e-verification.md)。 |
| `dotnet build MinGo.Agents.slnx -c Release` | 通过，0 警告、0 错误。 |
| `dotnet run --project tests/CoreContracts -c Release --no-build` | 全套通过，包括工具与规则隔离、阶段输入预算、项目规则来源投影、审批快照、原执行恢复、策略变化和公开视图。 |
| `python tests/ServerSmoke/smoke.py` | Server 的 JSON、SQLite 和 Embedded 既有入口均通过。另用离线模型运行 Embedded 的会议纪要示例，第一轮正文出现一次，第二轮无正文，两轮均未发送工具，保存四条消息。 |
| `python tests/ServerSmoke/workspace_smoke.py --server $server` | JSON、SQLite 均通过，含切换和清除工作区、重启保留绑定和已批准的工具执行。 |
| `python tests/ServerSmoke/skills_smoke.py --server $server` | JSON、SQLite 均通过，含零工具会话、单轮正文、旧请求、公开历史、用量和 SSE、关闭开关后取消已暂停运行。 |
| `python tests/ServerSmoke/skills_management_smoke.py --server $server` | JSON、SQLite 均通过，含同名隔离、未确认版本元数据、作用域内 409、跨工作区 404、并发、重启和关闭开关后恢复既有审批。 |
| `python tests/ServerSmoke/profiles_smoke.py --server $server` 和 `python tests/ServerSmoke/remote_agents_smoke.py --server $server` | 通过。Profile 配置与原审批恢复通过，远端 Agent 的 JSON、SQLite 既有流程均通过。 |
| `python tests/ProfileCompatibility/verify.py --before $before --after $after` | 通过。使用发布基线标签 `v0.2.0-rc.3`，提交 `1d22bb649d75e60a4d6745923be4fb88af53ae03`。以 `git archive` 导出隔离源码并构建 Release。宿主通过 `HarnessBinaryRoot` 引用基线，再仅替换 SDK DLL。旧审批执行一次，变更宿主审批策略的样本在产生副作用前被拒绝。 |
| `dotnet publish src/Application/Server -c Release -o $publish` | 通过。独立源码副本从空的 Web 输出目录构建，发布的 `wwwroot` 与 `dist` 的 9 个文件逐字节一致。启动发布产物后 `/settings/skills` 深链接、静态资源、技能 API 均返回 200，未知 API 路由返回 404。 |
| `dotnet pack`、`dotnet restore` | 打包候选 `Core`、`Harness.Abstractions`、`Skills`，本地版本 `1.0.0-skills-f.2`。在空包缓存中还原仅有 `MinGo.Agents.Skills` 包引用的 .NET 10 项目，传递依赖还原到三者的相同候选版本及 `YamlDotNet` 16.3.0。`YamlDotNet` 使用已缓存的包补入临时源。消费项目编译并执行，包内包含 DLL、README、LICENSE。 |
| `git diff --check` | 通过。 |

`$server` 指向候选的 `MinGo.Agents.Server.dll`，`$before` 和 `$after` 分别指向含基线和候选 SDK DLL 的 Release 目录，`$publish` 指向临时发布目录。

## 回退演练

- 在 JSON、SQLite 各保存一次已经等待审批的项目技能运行。修改源文件后以 `Agent__SkillsEnabled=false` 重启。验证会话清单变空，内联、应用和项目技能的新选择返回 404，导入返回 403。普通对话和历史仍可访问。完成旧审批时模型收到一份已确认的原正文，工具只执行一次。另一个已因预算暂停的运行可在开关关闭时取消，重复取消返回 409。
- 开关重新打开后，已启用的应用技能和内联示例重新可选，确认记录与关闭前逐字节相同。与项目文件绑定的新版仍需经过确认。管理预览可读取未确认版本，会话清单在重新确认前不公开该版本的描述、摘要或依赖。服务对新、旧摘要均在启动运行前拒绝。
- 对 JSON 和 SQLite 各用独立 Server 数据目录先运行 `v0.2.0-rc.3` 保存旧历史并停服务备份。用候选版打开一份副本，读到旧历史并保存新技能轮次。随后在另一份升级前备份上启动基线，旧历史可读且普通对话可继续。候选产生的技能会话快照保留在其副本，旧版回退测试使用升级前备份。真实试用和切换步骤见[技能管理与回退](skills-operations.md)。

## 当前限制

未提供明确的真实模型测试配置，会议纪要和项目审查示例的模型遵循程度及额外 token 未测。离线检查覆盖正文传递、隔离及固定标记。已完成本地发布和回退演练，外部试用实例尚未部署。实际 Credits 不可见。
