# 技能 Web 验收

E 批次增加了 `/settings/skills`、本地会话的本轮技能选择器和运行记录。新会话中点击「选用技能」会先创建会话，再读取服务端按会话计算的清单，已有草稿继续保留。管理预览按纯文本展示正文。技能正文中的 HTML、Markdown 链接及资源引用可供阅读，预览不会执行或加载它们。

| 检查 | 实际结果 |
| --- | --- |
| `npm ci`、`npm run typecheck`、`npm run build` | 通过。Web 构建产物复制到隔离 Server 夹具的静态目录后联调。 |
| 管理页 | Chrome 通过直接访问、刷新、清单请求失败后重试、坏文件提示、键盘打开文件选择器、导入与启用。预览关闭恢复焦点，确认框支持 Escape。含 HTML 的技能正文按文本展示。 |
| 版本冲突 | 在预览已打开时修改夹具中的技能文件。PUT 返回 409，重新读取后才能启用新摘要。移除需确认，旧运行历史仍展示原摘要。 |
| 零工具会话 | 应用技能可选，按名称和描述可搜索，方向键和 Enter 可选择。POST 只传 ID 和摘要。禁用后提交返回 404，原草稿、附件与选择保留。受理后清空选择，下一轮请求没有技能字段。 |
| 项目会话 | 项目预览显示该工作区正文。应用和项目同名时保留来源，发送实际选择的项目 ID。切换至另一项目时选择保持会话隔离，并丢弃迟到的技能清单。 |
| 失败和断线 | 首次 SSE 断开后自动恢复，重复点击仅提交一次。在运行中刷新页面后可重新连接并停止该执行。离线模型返回 500 后，同页重试使用原摘要与上传 ID。重新加载历史后缺少上传引用时，保留草稿并要求重新上传。禁用技能后，重试停在版本校验阶段。 |
| 窄屏与主题 | 目视检查 1258×622 浅色预览、390×844 深色预览和选择器。窄屏验证 Escape 焦点、附件添加与移除、发送和停止。浏览器无未处理的页面错误。 |

浏览器使用 Windows 上的 Chrome 158 和 Playwright 1.66。截图在验收机器的 `$env:TEMP/mingo-browser-test/final`。这批使用隔离的离线模型与 JSON 会话存储。SQLite、恢复与正式模型抽查在对应的后端和交付批次验收。实际 Credits 读数不可见。

## 复跑

先在仓库根目录构建，再启动浏览器夹具。可将 Release 输出复制到临时目录，避免夹具运行时锁定正在构建的程序集。

```powershell
npm ci --prefix src/Application/Web
npm run typecheck --prefix src/Application/Web
npm run build --prefix src/Application/Web
dotnet build MinGo.Agents.slnx -c Release
$server = 'src/Application/Server/bin/Release/net10.0/MinGo.Agents.Server.dll'
python tests/ServerSmoke/skills_management_smoke.py --hold --server $server
```

在另一终端用夹具输出的 `base` 和 `folder` 运行 Chrome 验收。脚本使用系统 Chrome，Playwright 安装在临时目录。

```powershell
$browserTools = Join-Path $env:TEMP 'mingo-browser-test'
npm install --prefix $browserTools --no-audit --no-fund playwright@1.66.0
$env:NODE_PATH = Join-Path $browserTools 'node_modules'
node src/Application/Web/skills-browser.mjs '<base>' (Join-Path $browserTools 'final') '<folder>'
```

完成后在夹具输出的 `stop` 路径创建空文件，夹具会停止并清理临时数据。复跑失败注入场景时可启动新夹具，或在现有夹具的 `folder` 下创建 `fail-once`。
