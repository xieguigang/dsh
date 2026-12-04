---
name: harness-llm-agent-workbench
overview: 在 G:\dsh\src\Harness\HarnessDev.vbproj 中实现 WinForms + WebView2 的 LLM Agent 工作台：文件夹工作区、三档沙盒权限、工具调用历史查看、会话上下文管理与落盘、全局 SKILL 插件管理；前端为 VS Code 亮色主题，静态资源放在 G:\dsh\dist\apps 并由 WebView2 自定义 response 提供。
design:
  architecture:
    framework: html
  styleKeywords:
    - VS Code light theme
    - Desktop IDE layout
    - Flat
    - High density
    - Subtle hover states
  fontSystem:
    fontFamily: Noto Sans
    heading:
      size: 20px
      weight: 600
    subheading:
      size: 13px
      weight: 600
    body:
      size: 13px
      weight: 400
  colorSystem:
    primary:
      - "#005FB8"
      - "#2C2C32"
      - "#0090F1"
    background:
      - "#FFFFFF"
      - "#F8F8F8"
      - "#DDDDDD"
      - "#2C2C32"
    text:
      - "#1F1F1F"
      - "#6E6E6E"
      - "#FFFFFF"
      - "#006AB1"
    functional:
      - "#388A34"
      - "#BF8803"
      - "#E51400"
      - "#ADD6FF"
      - "#E5E5E5"
todos:
  - id: web-host-bridge
    content: 实现 AppResourceServer 与 WebBridge/BridgeProtocol，打通 dist/apps 静态资源与前端 RPC 通道
    status: completed
  - id: agent-runtime
    content: 用 [subagent:code-explorer] 核 API 后实现 WorkbenchContext、AgentSession、PermissionBroker、SkillToolHost、SystemPromptBuilder
    status: completed
    dependencies:
      - web-host-bridge
  - id: session-log-skills
    content: 实现 SessionStore、ToolCallLogReader、LlmConfigStore、SkillCatalog，完成会话落盘、工具历史读取与配置解析
    status: completed
    dependencies:
      - agent-runtime
  - id: commands-bootstrap
    content: 实现 CommandRouter 与四组命令处理器，完善 FormMain、ApplicationEvents 与启动/退出收尾
    status: completed
    dependencies:
      - agent-runtime
      - session-log-skills
  - id: ui-shell-chat
    content: 开发 VS Code 亮色主题骨架、bridge.js 与会话视图，含思考折叠、工具卡片、权限模态
    status: completed
    dependencies:
      - web-host-bridge
  - id: ui-workspace-skills-logs
    content: 开发工作区、技能、工具历史、设置四个视图与 markdown 渲染
    status: completed
    dependencies:
      - ui-shell-chat
      - session-log-skills
  - id: selftest-llm
    content: 用 [skill:skill-creator] 造演示技能，编译运行 WorkbenchSelfTest 出 DebugAudit 报告并用 AthenaDesktop 的 llm.ini 联调
    status: completed
    dependencies:
      - commands-bootstrap
      - ui-workspace-skills-logs
---

## Product Overview

在 `G:\dsh\src\Harness\HarnessDev.vbproj` 中构建一个桌面版“LLM Agent 工作台”：WinForms 承载 WebView2，VB.NET 侧运行 LLM 客户端、沙盒、技能与会话运行时，WebView2 内的 VS Code 亮色主题界面负责全部交互。工作台本身不内置任何实用工具，能力全部通过 SKILL 插件扩展。

## Core Features

- **文件夹工作区**：选择/切换本地文件夹作为工作区，展示路径、`.harness` 产物与最近使用列表；切换工作区即切换会话、日志与沙盒边界。
- **沙盒与安全权限**：三档策略（只读 / 询问 / 完全控制，默认“询问”）。工作区内读取直接放行；写文件、执行技能脚本、访问工作区外路径都在界面内弹窗请求授权，可拒绝、单次允许或提档；所有决策留痕。
- **纯 SKILL 驱动的 Agent**：只向模型暴露技能清单、加载技能、读取技能文件、执行技能脚本四类工具；技能目录为全局共享的 `%LOCALAPPDATA%\HarnessDev\skills`。
- **SKILL 管理模块**：扫描刷新、技能列表（名称/描述/版本/标签/资源数）、详情（正文摘要、资源清单、脚本列表）、从文件夹导入、启用/禁用、删除（进回收目录）、打开目录。
- **工具调用历史**：按会话列出每次调用（工具名、参数、耗时、结果摘要、状态、权限策略），支持按工具/状态/关键字筛选与分页，可查看完整参数与完整结果（超长结果走附件切片）、查看原始 JSON，并与对应 LLM 轮次互跳。
- **上下文会话管理**：新建/切换/重命名/删除会话，查看消息条数与估算 Token、累计 prompt/completion 与缓存命中率、清空上下文、停止生成。
- **会话记录持久化**：消息、轮次、工具调用、权限事件全部落盘到工作区 `.harness`（`sessions`、`toolcalls`、`llm-sessions`），重启后可恢复并继续对话。
- **LLM 配置**：默认读取 `C:\Users\Administrator\AppData\Local\AthenaDesktop\llm.ini`，界面可查看/修改 provider、model、key（密钥掩码）并另存；改动后新建运行时生效。

## Visual Effect

桌面三栏工效学布局：伪标题栏 + 深色图标活动栏 + 可切换内容侧边栏 + 中部主编辑区 + 底部状态栏。整体 VS Code 亮色配色，扁平紧凑、1px 细边框、无大圆角；列表项悬停浅灰高亮、选中项蓝色左侧条；对话中思考过程折叠为小条、工具调用以可展开卡片内联；权限请求为页内模态对话框并显示倒计时。

## Tech Stack

- 宿主：VB.NET / WinForms，`net10.0-windows`，`Microsoft.Web.WebView2 1.0.4370.26`（工程已引用），输出仍为 `G:\dsh\dist\bin\`
- 复用（不新增 NuGet）：`LLMs\src\Ollama`（`LLMClient`/`LLMConfig`/`LLMUrl`/`ChatSessionLogger`/`MemoryPersistsStorage`）、`LLMs\src\Harness`（`Sandbox`/`SecurityPolicy`/`SandboxOperation`/`Logging.ToolCallLogger`/`SkillSystem.SkillManager`/`SkillScriptExecutor`）、`galaxy\src\WebViewHelper`（`WebViewLoader.Init`、`HostMessage.Success/Failure/JsonOptions`）
- 前端：原生 HTML + CSS + ES2020（无打包、无 CDN），资源位于 `G:\dsh\dist\apps`
- 通信：`PostWebMessageAsJson` / `WebMessageReceived` + `System.Text.Json`

## Implementation Approach

1. **启动链路**：`FormMain.Load` → `WebViewLoader.Init` → 创建 `WorkbenchContext`/`AppResourceServer`/`WebBridge`/`CommandRouter` → 绑定 `dist\apps` 到虚拟域名 `https://harness.local/` → 导航 `index.html` → 前端调 `app.init` 拉全量快照。css/js 作为独立请求返回，改前端无需重启（F5 生效）。
2. **静态资源服务**：`AddWebResourceRequestedFilter("*://harness.local/*", CoreWebView2WebResourceContext.All)`（**不能**沿用 `WebViewLoader.NavigateToLargeString`，它只服务主文档且 Content-Type 硬编码）。URI 相对路径映射到 apps 根，`Path.GetFullPath` + 前缀校验防目录穿越，扩展名白名单（html/css/js/json/svg/png/woff2/map/txt），按扩展名给 MIME 并对文本类型加 `charset=utf-8`，`Cache-Control: no-store`，未命中返回 404 提示页而非白屏。apps 根按 `App.StartupDirectory\apps` → `..\apps` → `..\..\dist\apps` 顺序探测含 `index.html` 的目录。
3. **RPC 协议**（三条报文，payload 一律为 JSON 字符串以避开二次转义）：前端 `{type:"request",id,command,payload}`；宿主 `{type:"reply",id,payload:"<HostMessage JSON>"}`；宿主推送 `{type:"event",event,payload}`。命令处理器全部 try/catch 后返回 `Success/Failure`，异常绝不穿越 COM 边界。
4. **Agent 运行时（关键决策）**：**严禁调用 `Sandbox.RegisterTo`**（会注册 18 个内置工具）。自建 `SkillToolHost` 只注册 4 个技能工具：`list_skills`、`load_skill`、`read_skill_file`、`execute_skill_script`；每个后端先经 `sandbox.ToolLog.Wrap(meta, ToolLogText.SourceSkill, backend, originalName:=name)` 再 `client.AddFunction(model, wrapped)`，参数/结果/耗时/状态自动落入 `tool-calls.json`。`read_skill_file` 走 `Read` 授权、`execute_skill_script` 走 `Execute` 授权（AskPermission 下弹窗），授权通过才调用 `SkillManager`；脚本额外提供可选 `working_dir` 参数（限制在工作区内，写入前做 `Write` 授权），弥补 `SkillScriptExecutor` 固定 CWD 为技能目录的缺陷。
5. **日志三方对账**：`ToolCallLogger` 的 session id 由 `New Sandbox` 时生成且不可指定。做法：建 `Sandbox` → 取 `sandbox.ToolLog.SessionId` 作为本次 run 的日志 id（写回会话 meta 的 `runs`）→ `client.EnableSessionLog(<ws>\.harness\llm-sessions, sessionId:=thatId)` → 互设 `ToolLog.LlmLogFolder` 与 `SessionLog.HarnessLogFolder`。切换策略/模型/工作区必须新建运行时并 `CloseToolLog()` 旧实例。
6. **权限桥接**：`Sandbox.RequestPermission` 在工具线程触发，`PermissionBroker` 用 `TaskCompletionSource(Of Boolean)`（60s 超时视为拒绝）阻塞**工具线程**并推 `permission.request` 事件，前端回复 `permission.resolve`。因此 `Chat` 必须在 `Task.Run` 中执行，命令处理器与 `PermissionBroker` 禁止 `.Result`/`.Wait()` 阻塞 UI 线程。
7. **技能管理**：`SkillCatalog` 包装 `SkillManager`，全局根 `%LOCALAPPDATA%\HarnessDev\skills`（自动创建）。`disabled.json` 维护禁用名单（禁用项不进系统提示词与 `list_skills`）；导入=校验 `SKILL.md` front matter 可解析 + 名称不冲突后复制目录；删除=移入 `<root>\.trash`；`Refresh()` 重扫。前端不引入打包链，直接静态文件。
8. **性能**：日志一律分页（默认 200 条）并按 `mtime+size` 缓存解析结果；payload 仅在详情请求时按字节切片读取；会话列表 2s TTL；`llm.delta` 推送在前端按 requestAnimationFrame 合并（≤50ms 一次 DOM 更新）；历史消息超过 300 条折叠为“加载更多”；`JsonDocument` 读取用 `using` 及时释放。
9. **安全与可靠性**：前端只能通过命令访问白名单根（当前工作区、其 `.harness`、全局技能目录），路径一律 `GetFullPath` + 前缀校验；key 出站只返回掩码；`Application.ThreadException` 与 `AppDomain.UnhandledException` 统一写 `%LOCALAPPDATA%\HarnessDev\logs\`；退出时取消生成、`sandbox.CloseToolLog()`、`client.Dispose()`、`MemoryPersistsStorage.Save()`、写 `meta.json`。
10. **LLM 配置解析**：`%LOCALAPPDATA%\AthenaDesktop\llm.ini`（存在即优先，注意本项目 `App.ProductProgramData` 是 `HarnessDev` 而非 `AthenaDesktop`，不能用 `LoadDefault()`）→ 回退 `LLMConfig.LoadDefault()`；界面保存写回当前生效文件，并提供“另存为工作台默认配置”。

## Implementation Notes

- 命名空间冲突：`Sandbox`/`SecurityPolicy` 在全局命名空间，`Logging` 与 `Microsoft.VisualBasic.Logging` 同名 → 一律使用 `Global.Sandbox`、`Global.SecurityPolicy`、`Global.Logging.ToolCallLogger` 全限定；`SkillSystem` 用 `Imports SkillSystem`。
- `Sandbox` 构造即创建 `ToolCallLogger`，但目录在首次写入时才创建 → 空会话扫描不到日志，UI 必须容忍“暂无记录”。
- `ToolCallLogger.SessionId` 只读且自动生成，跨会话对齐只能靠回填到会话 `meta.json`，不要尝试改上游库。
- `LLMClient.Chat` 内部吞掉单轮网络异常并重试，共 15 轮；必须捕获 `MaxTryRunException` 提示用户，避免界面卡在 loading。
- 复用非重写：不实例化 `SkillAgent`（它会重复注册工具并额外发一次路由请求），路由改为把技能目录清单写进系统提示词，由模型自行 `list_skills`/`load_skill`。
- 不引入无关重构：`LLMs\src\*`、`galaxy\src\WebViewHelper` 保持只读引用；能力缺口一律在 dsh 侧包装解决。

## Architecture Design

```mermaid
graph TD
  A[FormMain + WebView2] --> B[AppResourceServer: dist/apps 静态资源/MIME/防穿越]
  A --> C[WebBridge: request/reply/event]
  C --> D[CommandRouter]
  D --> E[WorkbenchContext: 工作区/最近列表/快照]
  D --> F[AgentSession: LLMClient + Sandbox + SkillManager + Memory]
  D --> G[SkillCatalog: 全局技能]
  D --> H[ToolCallLogReader: .harness 日志]
  D --> I[LlmConfigStore: llm.ini]
  F --> J[PermissionBroker: 弹窗授权]
  F --> K[SkillToolHost: 4 个技能工具 + ToolLog.Wrap]
  F --> L[SessionStore: sessions/id/meta+messages]
  J --> C
  F --> C
```

## Directory Structure

```
g:/dsh/
├── dist/apps/
│   ├── index.html                        # [MODIFY] 单页骨架：标题栏/活动栏/侧边栏/主区/状态栏/模态宿主，按序加载 css 与 js
│   ├── css/vscode-light.css              # [NEW] --vscode-* 设计令牌、滚动条、字体与基础排版
│   ├── css/app.css                       # [NEW] 三栏栅格布局与组件：活动栏、列表、消息、思考条、工具卡片、表格、抽屉、模态、状态栏
│   ├── js/bridge.js                      # [NEW] RPC 客户端：request(id 关联 Promise)、on(event)、超时与错误兜底
│   ├── js/app.js                         # [NEW] 启动引导、视图路由、状态缓存、事件分发、快捷键
│   ├── js/util/markdown.js               # [NEW] 轻量 markdown 渲染（转义、代码块、行内代码、标题、列表、链接）
│   ├── js/views/chat.js                  # [NEW] 会话视图：消息流、思考折叠、工具卡片、输入区、停止、Token/缓存统计、权限模态
│   ├── js/views/workspace.js             # [NEW] 工作区视图：路径、最近列表、策略三档分段控件、.harness 统计
│   ├── js/views/skills.js                # [NEW] 技能视图：搜索、列表、详情、资源表格、导入/启停/删除/打开目录
│   ├── js/views/logs.js                  # [NEW] 工具历史视图：会话选择、筛选 chips、分页表格、详情抽屉（参数/结果/权限/原始 JSON）
│   └── js/views/settings.js              # [NEW] 设置视图：ini 路径、provider/model/key 掩码编辑与保存
└── src/Harness/
    ├── HarnessDev.vbproj                 # [MODIFY] 保持输出与引用；补充调试符号、文档注释与必要 None 项
    ├── FormMain.vb                       # [MODIFY] Init→资源服务→命令路由→导航；退出时取消生成并收尾日志/记忆
    ├── FormMain.Designer.vb              # [MODIFY] 标题“Harness · LLM Agent 工作台”、1360x860、最小 1024x680、浅灰背景
    ├── ApplicationEvents.vb              # [MODIFY] --devtools/--selftest 参数解析；ThreadException 与 UnhandledException 落盘
    ├── Web/AppResourceServer.vb          # [NEW] 虚拟域名注册、apps 根探测、路径校验、MIME 表、CreateWebResourceResponse、404 页、释放过滤器
    ├── Web/WebBridge.vb                  # [NEW] WebMessageReceived 解析、Reply/Push（InvokeRequired 封送）、状态与流式推送封装
    ├── Web/BridgeProtocol.vb             # [NEW] 报文信封类型、命令名与事件名常量、JsonElement 取值辅助
    ├── Agent/WorkbenchContext.vb         # [NEW] 工作区打开/切换、.harness 目录初始化、策略与最近列表持久化（state.json）、app.init 快照
    ├── Agent/LlmConfigStore.vb           # [NEW] AthenaDesktop llm.ini 优先解析、保存、key 掩码、路径信息
    ├── Agent/AgentSession.vb             # [NEW] 会话运行时：Build/Replay、SendAsync(Task.Run+取消)、SwitchPolicy、Stats、Transcript、Close
    ├── Agent/PermissionBroker.vb         # [NEW] RequestPermission 订阅、pending 表、超时拒绝、Resolve 回调、决策落日志
    ├── Agent/SkillToolHost.vb            # [NEW] 注册 4 个技能工具并接入 Sandbox 授权与 ToolLog.Wrap；含 working_dir 处理与参数校验
    ├── Agent/SystemPromptBuilder.vb      # [NEW] 系统提示词：角色、工作区绝对路径、策略说明、工具契约、技能目录表、输出约束
    ├── Agent/SessionStore.vb             # [NEW] sessions 创建/枚举/加载/重命名/删除（进 .trash）、meta.json 原子写
    ├── Skills/SkillCatalog.vb            # [NEW] 全局技能扫描、摘要/详情/资源枚举、disabled.json、导入、删除、打开目录
    ├── Logs/ToolCallLogReader.vb         # [NEW] toolcalls 与 llm-sessions 扫描、会话摘要、记录分页筛选、完整记录、payload 切片、原始 JSON、mtime 缓存
    ├── Commands/CommandRouter.vb         # [NEW] 命令注册表、payload 解析、统一 try/catch、UI 线程封送辅助
    ├── Commands/AppCommands.vb           # [NEW] app.init/app.state/workspace.*/settings.*（含 FolderBrowserDialog 与打开 ini）
    ├── Commands/SessionCommands.vb       # [NEW] session.list/create/switch/rename/delete/transcript/send/cancel/stats/clear/permission.resolve
    ├── Commands/SkillCommands.vb         # [NEW] skill.list/detail/refresh/import/enable/delete/open-folder
    ├── Commands/LogCommands.vb           # [NEW] log.sessions/open/records/record/payload/raw
    └── Diagnostics/WorkbenchSelfTest.vb  # [NEW] --selftest：资源映射、MIME、会话存取、技能扫描、日志解析、可选真实 LLM 用例，用 DebugAudit 生成报告
```

## Key Code Structures

```
// 线上契约（payload 为 JSON 字符串）
{ "type":"request", "id":"r17", "command":"session.send", "payload":"{\"text\":\"你好\"}" }
{ "type":"reply",   "id":"r17", "payload":"{\"ok\":true,\"data\":{\"accepted\":true}}" }
{ "type":"event",   "event":"llm.delta", "payload":"{\"kind\":\"output\",\"text\":\"...\"}" }
{ "type":"event",   "event":"permission.request",
  "payload":"{\"id\":\"p3\",\"operation\":\"Execute\",\"target\":\"...\",\"requestedPermission\":null,\"justification\":null,\"insideWorkspace\":false,\"timeoutMs\":60000}" }
```

```
' Agent/AgentSession.vb 对外表面（实现细节私有）
Public Class AgentSession
    Public ReadOnly Property SessionId As String
    Public ReadOnly Property WorkspacePath As String
    Public ReadOnly Property Security As Global.SecurityPolicy
    Public ReadOnly Property IsBusy As Boolean
    Public Function SendAsync(text As String) As Task
    Public Sub Cancel()
    Public Function SwitchPolicy(policy As Global.SecurityPolicy) As Boolean
    Public Function Stats() As String          ' JSON: contextTokens/model/prompt/completion/cache/runIds
    Public Function Transcript() As String      ' JSON: 消息 + 工具调用摘要，供前端渲染
    Public Sub Close()
End Class
```

## Design Style

VS Code 亮色主题的桌面工效学界面：高信息密度、1px 细边框、扁平控件、强状态反馈。不使用大圆角与重阴影，靠分隔线、悬停高亮、蓝色焦点框建立层次。五段式结构（伪标题栏 32px / 图标活动栏 48px / 内容侧边栏 300px / 主编辑区 / 状态栏 22px），切换视图只重绘侧边栏与主区。

## Layout Blocks

- **标题栏**：左为应用名与当前工作区路径（超长截断，hover 显示全路径）；中为当前会话标题；右为模型徽章与“打开工作区”“设置”动作。
- **活动栏（深色）**：会话、工作区、技能、工具历史、设置五个图标按钮，选中项左侧 2px 蓝条 + 图标高亮；底部为技能数与策略档位迷你状态点。
- **侧边栏**：随活动栏切换；会话视图为“新建会话”+ 会话列表（标题/时间/消息数）；工作区视图为路径、策略三档分段控件、`.harness` 统计与最近工作区；技能视图为搜索框 + 技能卡片 + 导入按钮。
- **主编辑区**：会话视图顶部为消息流（用户右侧浅蓝气泡、助手左对齐、思考块折叠灰条、工具调用为可展开卡片显示名称/耗时/状态/参数摘要/结果预览），底部为多行输入区（策略徽章、停止按钮、Token 与缓存命中统计）。
- **工具历史视图**：上方会话选择与状态/工具筛选 chips，中部为记录表（序号/时间/工具/来源/耗时/状态/结果长度），点击行右侧滑出抽屉（参数表格、完整结果、附件切片、权限事件、原始 JSON 标签页）。
- **技能详情视图**：左侧清单，右侧 front matter 键值表、资源表格、脚本列表、启用开关与打开目录/删除按钮。
- **状态栏**：左为连接状态与模型名，中为沙盒策略与工作区，右为上下文 Token 占用与生成中的脉冲指示。

## Interaction

列表项 120ms 背景过渡至 `#E8E8E8`，点击显示 1px 焦点框；权限请求以页内模态呈现（操作类型、目标路径、理由、拒绝/允许/提档三按钮、剩余秒数倒计时）；流式输出时消息区自动跟随，用户上滑后停止跟随并出现“回到底部”按钮；长任务在状态栏显示脉冲进度条；异步按钮具备 loading 与禁用态；Ctrl+Enter 发送、Esc 取消生成。

## Responsiveness

面向 1280×800 及以上桌面；窗口宽度 < 1100px 时侧边栏收窄并隐藏次要列；< 900px 时侧边栏折叠为浮层、活动栏图标压缩间距；高度不足时输入区固定底部、消息区独立滚动。

## SubAgent

- **code-explorer**
- Purpose: 在实现运行时前核实 `Sandbox`（授权/事件/日志）、`ToolCallLogger`（Wrap/LogPermission/记录字段）、`SkillManager`/`SkillScriptExecutor`（路径校验与 CWD）、`LLMClient`/`ChatSessionLogger`/`MemoryPersistsStorage`（流式回调与落盘）的确切公开成员与线程约束。
- Expected outcome: 输出带绝对路径与签名的核对清单，确保 `AgentSession`、`SkillToolHost`、`PermissionBroker`、`ToolCallLogReader` 无 API 误用。

## Skill

- **skill-creator**
- Purpose: 生成一个符合 `SKILL.md`（YAML front matter：name/description/version/tags）规范的演示技能包（含 `scripts/` 与 `references/`），放入 `%LOCALAPPDATA%\HarnessDev\skills` 用于工作台联调。
- Expected outcome: 得到一个可被 `SkillManager.ScanSkills()` 扫描到、可被 `list_skills`/`load_skill`/`read_skill_file`/`execute_skill_script` 完整走通的技能目录。