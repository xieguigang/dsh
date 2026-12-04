---
name: harness-llm-agent-workbench
overview: 在 G:\dsh\src\Harness\HarnessDev.vbproj 中构建一个 WinForms + WebView2 的 LLM Agent 工作台：文件夹工作区、可切换档位的沙盒权限、工具调用历史查看、会话上下文管理与持久化、全局 SKILL 插件管理；前端为 VS Code 亮色主题，资源放在 G:\dsh\dist\apps 并由 WebView2 自定义响应提供。
---

<plan_result>
<req>

## Product Overview

在 `G:\dsh\src\Harness\HarnessDev.vbproj` 中构建一个“LLM Agent 工作台”桌面程序：WinForms 承载 WebView2，VB.NET 侧负责 LLM 客户端、沙盒、技能与会话运行时，WebView2 内的 VS Code 亮色主题界面负责全部交互。工作台本身不内置任何实用工具，全部能力通过 SKILL 插件提供。

## Core Features

- **文件夹工作区**：选择/切换本地文件夹作为工作区，界面展示工作区路径、`.harness` 产物与最近使用列表；切换工作区即切换会话、日志与沙盒边界。
- **沙盒与安全权限管理**：三档策略（只读 / 询问 / 完全控制，默认“询问”）。工作区内读取直接放行；写文件、执行技能脚本、访问工作区外路径都在界面内弹窗请求授权，可选择拒绝、单次允许或提档；所有权限决策留痕。
- **纯 SKILL 驱动的 Agent**：仅向模型暴露技能相关工具（技能清单、加载技能、读取技能文件、执行技能脚本）。技能目录为全局共享的 `%LOCALAPPDATA%\HarnessDev\skills`，工作台不包含任何内置的工具链。
- **SKILL 管理模块**：扫描刷新、技能列表（名称/描述/版本/标签/资源数量）、技能详情（正文摘要、资源清单、脚本列表）、从文件夹导入、启用/禁用、删除、在资源管理器中打开。
- **工具函数调用历史**：按会话列出每次工具调用（工具名、参数、耗时、结果摘要、状态、线程/权限策略），支持筛选、分页、查看完整参数与完整结果（超长结果走附件查看）、与对应 LLM 对话轮次互跳。
- **上下文会话管理**：新建/切换/重命名/删除会话，查看上下文消息条数与估算 Token、累计 prompt/completion/cache 命中、清空上下文、停止正在进行的生成。
- **会话记录持久化**：消息、轮次、工具调用、权限事件全部落盘到工作区 `.harness` 下（`sessions`、`toolcalls`、`llm-sessions`），重启后可恢复并继续对话。
- **LLM 配置**：默认读取 `C:\Users\Administrator\AppData\Local\AthenaDesktop\llm.ini`，界面可查看/修改 provider / model / key（密钥掩码显示）并另存；配置变更后新建运行时生效。

## Visual Effect

桌面三栏工作台布局：顶部伪标题栏 + 左侧图标活动栏 + 可切换内容侧边栏 + 中部主编辑区（对话/日志/技能详情）+ 底部状态栏，整体为 VS Code 亮色配色，扁平、紧凑、细边框、无圆角堆砌，交互带悬停高亮与轻微过渡；思考过程可折叠、工具调用以卡片形式内联展开、权限请求以页内模态对话框呈现。
</req>

<tech>

## Tech Stack

- 宿主：VB.NET / WinForms，`net10.0-windows`，`Microsoft.Web.WebView2 1.0.4370.26`（工程已引用）
- 复用（不新增 NuGet）：`LLMs\src\Ollama`（`LLMClient`/`LLMConfig`/`LLMUrl`/`ChatSessionLogger`/`MemoryPersistsStorage`）、`LLMs\src\Harness`（`Sandbox`/`SecurityPolicy`/`SandboxOperation`/`Logging.ToolCallLogger`/`SkillSystem.SkillManager`/`SkillScriptExecutor`/`SkillMetadata`/`SkillDefinition`）、`galaxy\src\WebViewHelper`（`WebViewLoader.Init`、`HostMessage.Success/Failure`）
- 前端：原生 HTML + CSS + ES2020 JavaScript（无打包工具、无 CDN），资源置于 `G:\dsh\dist\apps`
- 通信：`PostWebMessageAsJson` / `WebMessageReceived` + `System.Text.Json`（复用 `HostMessage.JsonOptions`）

## Implementation Approach

1. **启动链路**：`FormMain.Load` → `WebViewLoader.Init` → 新建 `AppResourceServer` 绑定到 `CoreWebView2`（`dist\apps` 为根，虚拟域名 `https://harness.local/`，`AddWebResourceRequestedFilter` 覆盖 `All` 上下文）→ 导航 `index.html` → 前端发 `app.init` 拉取全量状态。这样 html/css/js 都以独立请求返回，前端可直接 F5 热更。
2. **资源服务**：按请求 URI 的相对路径映射到 `dist\apps`，`Path.GetFullPath` + 前缀校验防目录穿越，白名单扩展名（html/css/js/json/svg/png/woff2/map），按扩展名给 MIME，响应头 `Cache-Control: no-store`（开发迭代友好），未命中返回 404 空响应；`Content-Type` 与 UTF-8 显式声明。
3. **统一 RPC 协议**（三条消息：`request`/`reply`/`event`）：前端发 `{type:"request", id, command, payload}`，宿主回 `{type:"reply", id, payload:<HostMessage JSON 字符串>}`；宿主主动推 `{type:"event", event:"llm.delta"|"tool.call"|"permission.request"|"session.stats", payload}`。`payload` 以字符串承载 JSON，避免二次转义（沿用 athena/WebView2UI 的既有做法）。所有命令处理函数 `try/catch` 后返回 `Failure(message)`，绝不抛过 COM 边界。
4. **Agent 运行时（关键决策）**：**不调用 `Sandbox.RegisterTo`**（它会注册 18 个内置工具，违反“不内置工具”）。改为自行实现 `SkillToolHost`，仅注册 4 个工具：`list_skills`、`load_skill`、`read_skill_file`、`execute_skill_script`；每个工具都用 `sandbox.ToolLog.Wrap(meta, ToolLogText.SourceSkill, backend, ...)` 包装，从而参数、结果、耗时、状态自动进入 `tool-calls.json`。`read_skill_file` 走 `Readonly` 授权，`execute_skill_script` 走 `Execute` 授权（AskPermission 下弹窗），授权通过才调用 `SkillManager`。
5. **会话与运行分层**：会话 id 由工作台生成（`s-{时间戳}-{rand}`），消息落盘到 `&lt;ws&gt;\.harness\sessions\&lt;id&gt;\messages.json`（复用 `MemoryPersistsStorage`，archive 存 `archive.jsonl`），元数据存 `meta.json`（标题、模型、策略、创建/更新时间、runs 数组）。每次“重建运行时”（切换策略/模型/恢复会话）都会产生新的 `Sandbox`，其 `ToolLog.SessionId` 作为本次 run 的工具日志 id 记入 meta；`client.EnableSessionLog(&lt;ws&gt;\.harness\llm-sessions, sessionId:=toolLogId)` 让 LLM 日志与工具日志同 id，并互写 `HarnessLogFolder` / `LlmLogFolder`，实现三方对账。
6. **权限桥接**：`Sandbox.RequestPermission` 在工具执行线程触发，`PermissionBroker` 用 `TaskCompletionSource(Of Boolean)` 等待前端回复（默认 60s 超时→拒绝），通过 `WebBridge` 推 `permission.request` 事件。**约束**：`Chat` 必须在后台线程（`Task.Run` + `Await`）执行，宿主与命令处理器禁止 `.Result`/`.Wait()`，避免阻塞 UI 线程造成死锁。
7. **技能管理**：`SkillCatalog` 包装 `SkillManager`，全局目录 `%LOCALAPPDATA%\HarnessDev\skills`；`disabled.json` 维护禁用名单，禁用技能不进入模型提示词与路由；导入=复制目录 + 校验 `SKILL.md` front matter 可解析 + 名称不冲突；删除=移入 `.trash`（可恢复）并二次确认；`ExecuteScript` 的工作目录仍是技能目录（`SkillScriptExecutor` 既有行为），因此系统提示词显式告知模型“工作区绝对路径，脚本需写入工作区时把路径作为参数传入”。
8. **性能**：日志读取一律分页（默认 200 条/页，`offset`+`limit`），超大 payload 走文件切片；`HarnessLogIndex` 等价的文件 JSON 解析带 mtime+size 失效缓存；会话列表扫描结果 2s TTL；流式 `llm.delta` 事件在前端按 50ms 合并刷新，避免逐 token 触发 DOM 重排；前端只渲染可视消息（超过 300 条折叠为“加载更多”）。
9. **安全与可靠性**：前端只能访问白名单根（当前工作区、其 `.harness`、全局技能目录）内的文件，API key 出站一律掩码；技能脚本执行受策略约束；`Application.ThreadException` + `AppDomain.UnhandledException` 统一记入 `%LOCALAPPDATA%\HarnessDev\logs\`；宿主退出时 `session.Close()` 收尾（工具日志、LLM 日志、MemoryPersistsStorage、Sandbox MCP 关闭）。
10. **LLM 配置解析顺序**：`C:\Users\Administrator\AppData\Local\AthenaDesktop\llm.ini`（存在即优先）→ `LLMConfig.LoadDefault()`（`%LOCALAPPDATA%\HarnessDev\llm.ini`）；界面保存时写回“当前生效文件”，并给出“另存为工作台默认配置”选项。

## Architecture Design

```mermaid
graph TD
  A[FormMain / WebView2] --> B[AppResourceServer: dist/apps 静态资源]
  A --> C[WebBridge: request/reply/event]
  C --> D[CommandRouter]
  D --> E[WorkbenchContext: 设置/工作区/配置]
  D --> F[AgentSession: LLMClient + Sandbox + SkillManager]
  D --> G[SkillCatalog: 全局技能管理]
  D --> H[ToolCallLogReader: .harness 日志读取]
  F --> I[PermissionBroker: 权限弹窗桥]
  F --> J[SkillToolHost: 4 个技能工具 + ToolCallLogger.Wrap]
  F --> K[SessionStore + MemoryPersistsStorage]
  I --> C
  F --> C
```

## Directory Structure

```
g:/dsh/
├── dist/apps/
│   ├── index.html                     # [MODIFY] 工作台单页骨架：标题栏/活动栏/侧边栏/主区/状态栏，按顺序加载 css 与 js
│   ├── css/vscode-light.css           # [NEW] VS Code 亮色设计令牌（--vscode-* 变量）与基础排版
│   ├── css/app.css                    # [NEW] 布局与组件样式：活动栏、侧边栏、消息气泡、工具卡片、模态框、表格、状态栏
│   ├── js/bridge.js                   # [NEW] RPC 客户端：request(id 关联 Promise)、on(event)、超时与错误兜底
│   ├── js/app.js                      # [NEW] 启动引导、视图路由、全局状态、事件分发、快捷键
│   ├── js/views/chat.js               # [NEW] 对话视图：消息流、思考折叠、工具卡片、输入框、停止、Token/缓存统计
│   ├── js/views/workspace.js          # [NEW] 工作区视图：选择/最近列表/沙盒策略切换/统计
│   ├── js/views/skills.js             # [NEW] 技能视图：列表、详情、资源清单、导入/启用禁用/删除/打开目录
│   ├── js/views/logs.js               # [NEW] 工具历史视图：会话列表、调用记录表、筛选分页、参数/结果/权限详情抽屉
│   ├── js/views/settings.js           # [NEW] 设置视图：llm.ini 路径与 provider/model/key（掩码）、保存
│   └── js/util/markdown.js            # [NEW] 轻量 markdown 渲染（代码块/列表/行内代码），纯前端无依赖
└── src/Harness/
    ├── HarnessDev.vbproj              # [MODIFY] 输出仍为 ../../dist/bin；补充 Content/None 与自检相关配置
    ├── FormMain.vb                    # [MODIFY] Init → 资源服务绑定 → 导航 → 生命周期收尾（退出时关闭会话与日志）
    ├── FormMain.Designer.vb           # [MODIFY] 标题“Harness LLM Agent 工作台”、初始尺寸 1280x800、最小尺寸
    ├── ApplicationEvents.vb           # [MODIFY] 启动参数解析（--devtools / --selftest）、全局未处理异常落盘
    ├── Web/AppResourceServer.vb       # [NEW] 虚拟域名 + WebResourceRequested：dist/apps 映射、MIME、目录穿越防护、no-store、404
    ├── Web/WebBridge.vb               # [NEW] WebMessageReceived 分发、Reply/Push 封装、序列化选项、UI 线程封送
    ├── Web/BridgeProtocol.vb          # [NEW] 信封类型（request/reply/event）与命令名常量
    ├── Agent/WorkbenchContext.vb      # [NEW] 应用级状态：目录、llm.ini 解析、最近工作区、当前会话、当前策略、初始化快照
    ├── Agent/LlmConfigStore.vb        # [NEW] AthenaDesktop llm.ini 优先解析、保存、密钥掩码
    ├── Agent/AgentSession.vb          # [NEW] 会话运行时：客户端/沙盒/技能/记忆/日志的创建与重建、SendAsync、取消、统计
    ├── Agent/PermissionBroker.vb      # [NEW] RequestPermission → 前端弹窗 → TaskCompletionSource 授权结果（含超时）
    ├── Agent/SkillToolHost.vb         # [NEW] 注册 list_skills/load_skill/read_skill_file/execute_skill_script，接入沙盒授权与 ToolCallLogger
    ├── Agent/SystemPromptBuilder.vb   # [NEW] 系统提示词：角色、工作区、策略、技能目录、可用工具说明与约束
    ├── Agent/SessionStore.vb          # [NEW] .harness\sessions 的创建/枚举/加载/重命名/删除，meta.json 读写
    ├── Skills/SkillCatalog.vb         # [NEW] 全局技能目录扫描、详情、资源枚举、导入、启用禁用、删除到 .trash
    ├── Logs/ToolCallLogReader.vb      # [NEW] .harness\toolcalls / llm-sessions 扫描、会话摘要、记录分页筛选、payload 切片、原始 JSON
    ├── Commands/CommandRouter.vb      # [NEW] 命令表注册与分发（app/workspace/session/skill/log/permission）
    ├── Commands/AppCommands.vb        # [NEW] app.init/settings、workspace 选择与切换、llm 配置读写
    ├── Commands/SessionCommands.vb    # [NEW] 会话 CRUD、send/cancel、策略切换、权限回复、统计
    ├── Commands/SkillCommands.vb      # [NEW] 技能列表/详情/扫描/导入/开关/删除/打开目录
    ├── Commands/LogCommands.vb        # [NEW] 日志会话列表、记录分页、payload 与原始文件读取
    └── Diagnostics/WorkbenchSelfTest.vb # [NEW] --selftest 无头自检（资源映射、日志读取、技能扫描、会话存取），用 DebugAudit 生成报告
```

## Key Code Structures

```
// Web/BridgeProtocol 约定的线上契约
{ "type": "request",  "id": "r17", "command": "session.send", "payload": "{\"sessionId\":\"s-...\",\"text\":\"...\"}" }
{ "type": "reply",    "id": "r17", "payload": "{\"ok\":true,\"data\":{...}}" }
{ "type": "event",    "event": "llm.delta", "payload": "{\"sessionId\":\"s-...\",\"kind\":\"output\",\"text\":\"...\"}" }
{ "type": "event",    "event": "permission.request", "payload": "{\"id\":\"p3\",\"operation\":\"Execute\",\"target\":\"...\",\"requestedPermission\":null,\"justification\":null}" }
```

```
' Agent/AgentSession.vb 对外表面（其余成员为私有实现）
Public Class AgentSession
    Public ReadOnly Property SessionId As String
    Public ReadOnly Property WorkspacePath As String
    Public ReadOnly Property Security As SecurityPolicy
    Public ReadOnly Property IsBusy As Boolean
    Public Async Function SendAsync(text As String) As Task
    Public Sub Cancel()
    Public Function SwitchPolicy(policy As SecurityPolicy) As Boolean
    Public Function RebindModel(config As LLMConfig) As Boolean
    Public Function Stats() As SessionStats
    Public Sub Close()
End Class
```

## Implementation Notes

- 复用非重写：`Sandbox` 只用作“工作区边界 + 授权 + 工具日志”三个服务，绝不调用 `RegisterTo`；`SkillManager` 只用作扫描/加载/执行/读取，不实例化 `SkillAgent`（避免重复注册工具与额外路由调用）。
- 线程模型：所有 `LLMClient.Chat` 调用在 `Task.Run` 内执行；`PermissionBroker` 阻塞的是工具执行线程而非 UI 线程；`WebBridge.Push` 内部 `If InvokeRequired Then BeginInvoke`。
- 日志一致性：工具调用记录字段来自 `ToolCallRecord`（PascalCase），`ToolCallLogReader` 统一映射为 camelCase DTO 再交给前端，避免前端兼容两种命名。
- 前端不引入构建链：`dist/apps` 内纯静态文件，`AppResourceServer` 不缓存，按 F5 即生效；`index.html` 只使用相对路径 `./css/...`、`./js/...`。
- 不做无关重构：`LLMs\src\Harness`、`LLMs\src\Ollama`、`galaxy\src\WebViewHelper` 保持只读引用；若需 API 缺口（如 `ToolCallLogger` 无自定义 session id），在 dsh 侧以包装层解决而非改上游。
</tech>

<design framework="HTML" component="">
<description>

## Design Style

VS Code 亮色主题的桌面工效学布局：高信息密度、极细边框、扁平控件、强状态反馈。整体不使用大圆角与重阴影，靠 1px 分隔线、悬停高亮和蓝色焦点框建立层次；采用伪标题栏 + 图标活动栏 + 内容侧边栏 + 主编辑区 + 状态栏的五段式结构，切换视图只重绘侧边栏与主区，保证操作连续感与“编辑器/IDE”气质。

## Layout Blocks

- **标题栏（32px）**：左侧应用名“Harness Agent 工作台”与当前工作区路径（可截断，hover 显示全路径）；中部显示当前会话标题；右侧设备用/模型徽章与窗口级动作（打开工作区、设置）。
- **活动栏（48px，深色）**：会话、工作区、技能、工具历史、设置五个图标按钮，选中项左侧 2px 蓝条 + 图标高亮；底部为技能目录与策略档位的迷你状态点。
- **侧边栏（280–320px，可拖宽）**：随活动栏切换内容；会话视图为“新建会话 + 会话列表（标题/时间/消息数）”；工作区视图为路径、策略三档分段控件、`.harness` 统计；技能视图为搜索框 + 技能卡片列表 + 导入按钮。
- **主编辑区（白色）**：会话视图为主消息流（用户右对齐浅蓝气泡、助手左对齐白底、思考块折叠为灰色小条、工具调用为可展开卡片显示工具名/耗时/状态/参数摘要/结果预览）+ 底部输入区（多行输入、策略徽章、停止按钮、Token/缓存命中统计）。
- **工具历史视图**：上方会话选择与状态筛选 chips，中部为虚拟滚动记录表（序号/时间/工具/来源/耗时/状态/结果长度），点击行右侧滑出详情抽屉（完整参数表格、完整结果、附件文件、权限事件、关联 LLM 轮次）。
- **技能详情视图**：左为技能清单，右为详情（front matter 键值表、资源清单表格、脚本列表、启用开关、打开目录/删除按钮）。
- **状态栏（24px）**：左为连接状态与模型名，中为沙盒策略与工作区，右为上下文 Token 占用与生成中的流式指示。

## Interaction

所有列表项 hover 有 `#E8E8E8` 背景过渡（120ms），点击有 1px 焦点框；权限请求以页内模态对话框呈现（操作类型、目标路径、请求理由、拒绝/允许一次/提档三按钮，倒计时显示剩余时间）；流式输出时消息区底部跟随滚动，用户上滑后停止跟随并显示“回到底部”；长任务在状态栏显示脉冲进度条；所有异步按钮有 loading 态与禁用态；键盘支持 Ctrl+Enter 发送、Esc 取消生成。

## Responsiveness

面向桌面 1280×800 及以上；窗口宽度 &lt; 1100px 时侧边栏自动折叠为浮层、工具历史表格隐藏次要列；&lt; 900px 时活动栏图标压缩间距；高度不足时输入区固定底部、消息区独立滚动。
</description>
<style_keywords>
<keyword>VS Code light theme</keyword>
<keyword>Desktop IDE layout</keyword>
<keyword>Flat</keyword>
<keyword>High density</keyword>
<keyword>Subtle hover states</keyword>
</style_keywords>
<font_system fontFamily="Noto Sans">
<heading size="20px" weight="600"></heading>
<subheading size="13px" weight="600"></subheading>
<body size="13px" weight="400"></body>
</font_system>
<color_system>
<primary_colors>
<color>#005FB8</color>
<color>#2C2C32</color>
<color>#0090F1</color>
</primary_colors>
<background_colors>
<color>#FFFFFF</color>
<color>#F8F8F8</color>
<color>#DDDDDD</color>
<color>#2C2C32</color>
</background_colors>
<text_colors>
<color>#1F1F1F</color>
<color>#6E6E6E</color>
<color>#FFFFFF</color>
<color>#006AB1</color>
</text_colors>
<functional_colors>
<color>#388A34</color>
<color>#BF8803</color>
<color>#E51400</color>
<color>#ADD6FF</color>
<color>#E5E5E5</color>
</functional_colors>
</color_system>
</design>

<extensions>

## SubAgent

- **code-explorer**
- Purpose: 在实现宿主运行时前，快速核实 `LLMs\src\Harness`（Sandbox / ToolCallLogger / SkillManager / SkillScriptExecutor）与 `LLMs\src\Ollama`（LLMClient / ChatSessionLogger / MemoryPersistsStorage）的确切公开成员与调用约束，避免臆造 API。
- Expected outcome: 输出带绝对路径与签名的事实清单（含事件、超时、日志目录规则），据此实现 `AgentSession`、`SkillToolHost`、`PermissionBroker` 与 `Logs\ToolCallLogReader`，并在编译期无 API 误用。
</extensions>

<todolist>
<item id="web-host-bridge" deps="">实现 AppResourceServer 与 WebBridge/BridgeProtocol，打通 dist/apps 自定义响应与前端 RPC 通道</item>
<item id="agent-runtime" deps="web-host-bridge">使用 [subagent:code-explorer] 核实 API 后实现 WorkbenchContext、AgentSession、PermissionBroker、SkillToolHost、SystemPromptBuilder</item>
<item id="session-log-persistence" deps="agent-runtime">实现 SessionStore、ToolCallLogReader、LlmConfigStore，完成会话持久化、工具历史读取与 llm.ini 解析</item>
<item id="skill-catalog-commands" deps="agent-runtime">实现 SkillCatalog 全局技能管理（扫描/详情/导入/启停/删除）与 CommandRouter 及四组命令处理器</item>
<item id="vscode-ui" deps="web-host-bridge">开发 VS Code 亮色主题前端：布局骨架、bridge.js、会话/工作区/技能/历史/设置五个视图与权限模态框</item>
<item id="host-form-bootstrap" deps="web-host-bridge",[object Object]">完善 FormMain、ApplicationEvents、vbproj 与启动参数，加入全局异常落盘与运行时收尾</item>
<item id="selftest-llm" deps="session-log-persistence,skill-catalog-commands,vscode-ui,host-form-bootstrap">编译后运行 WorkbenchSelfTest 并用 DebugAudit 生成报告，再用 AthenaDesktop\llm.ini 完成真实 LLM 联调</item>
</todolist>
</plan_result>