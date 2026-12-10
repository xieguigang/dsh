Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports System.Threading.Tasks
Imports Microsoft.Web.WebView2.WinForms
Imports Microsoft.VisualBasic.ApplicationServices.Debugging
Imports Harness

''' <summary>
''' <c>--smoke</c> 界面冒烟测试：真实加载 WebView2 页面，用 <c>ExecuteScriptAsync</c>
''' 驱动前端，验证「页面 ↔ 命令通道 ↔ Agent 运行时」整条链路。
''' 
''' 与 <see cref="WorkbenchSelfTest"/> 的分工：那个测 VB 侧逻辑（无窗口），
''' 这个测页面：骨架是否渲染、输入框与发送按钮是否可用、发一条消息后
''' 是否出现流式输出与工具卡片、会话是否落盘。结果写成 markdown 报告，
''' 便于在无人值守的情况下留档。
''' </summary>
Public Module UiSmokeTest

    ''' <summary>等待页面首屏渲染完成的时间。</summary>
    Private Const BootDelayMs As Integer = 1500

    ''' <summary>等待一次 Agent 回合完成的最长时间。</summary>
    Private Const TurnTimeoutMs As Integer = 180000

    Private ReadOnly Prompt As String =
        "Use the workspace-inventory skill to count the files in this workspace, then answer in one short sentence."

    ''' <summary>
    ''' 按需加载三套渲染库，并用内存里造的一个 xlsx 真的渲染一次：
    ''' 只要有 canvas 就说明 excel-preview / x-spreadsheet 通了；docx 与 pptx
    ''' 在这里只验证库已就绪（真实文件由 Office 小节逐个点开验证）。
    ''' </summary>
    Private ReadOnly VendorProbe As String =
        "(function () {
            const V = window.HarnessPreviewVendor;

            const run = async function () {
                await V.loadStyle(V.excelStyle);
                await V.loadScript(V.jszip);
                await V.loadScript(V.docx);
                await V.loadScript(V.excelPreview);
                await V.loadScript(V.pptx);
                await V.loadScript(V.xlsx);

                const book = XLSX.utils.book_new();
                XLSX.utils.book_append_sheet(book, XLSX.utils.aoa_to_sheet([['a', 'b'], [1, 2]]), 'S1');
                const buffer = XLSX.write(book, { bookType: 'xlsx', type: 'array' });

                const box = document.createElement('div');
                box.style.width = '420px';
                box.style.height = '300px';
                box.style.position = 'absolute';
                box.style.left = '-9999px';
                document.body.appendChild(box);

                const previewer = jsPreviewExcel.init(box, {});
                await previewer.preview(buffer);
                await new Promise(function (resolve) { setTimeout(resolve, 600); });

                const canvases = box.querySelectorAll('canvas').length;
                previewer.destroy();
                box.remove();

                window.__previewProbe = JSON.stringify({
                    canvases: canvases,
                    docx: typeof docx.renderAsync,
                    pptx: typeof pptxPreview.init
                });
            };

            run().catch(function (error) {
                window.__previewProbe = JSON.stringify({ error: String((error && error.message) || error) });
            });

            return 'started';
        })()"

    Public Async Function Run(webView As WebView2, context As WorkbenchContext,
                              Optional status As StatusBarPresenter = Nothing) As Task
        Dim report As New StringBuilder()
        Dim stamp As String = DateTime.Now.ToString("yyyyMMdd-HHmmss")

        Call report.AppendLine("# Harness 工作台界面冒烟测试")
        Call report.AppendLine()
        Call report.AppendLine($"- 时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}")
        Call report.AppendLine($"- 工作区：{context.Workspace}")

        Dim failures As Integer = 0

        ' 冒烟测试会临时提权，结束后必须还原，否则下次正常启动的默认档位就被改掉了
        Dim originalPolicy As SecurityPolicy = context.Security

        Try
            ' 冒烟测试无人值守，直接提到完全控制，避免权限弹窗把回合卡住
            Call context.SetSecurity(SecurityPolicy.FullControls)

            Call report.AppendLine($"- 沙盒：FullControls（冒烟测试临时提权，结束还原为 {originalPolicy}）")
            Call report.AppendLine()

            Await Task.Delay(BootDelayMs)

            ' 1. 骨架
            Dim skeleton As String = Await EvalAsync(webView, "
                (() => {
                    const activity = document.querySelectorAll('.activity').length;
                    return JSON.stringify({
                        harness: !!window.Harness,
                        view: window.Harness ? window.Harness.state.view : null,
                        activity: activity,
                        sidebar: !!document.getElementById('sidebarBody'),
                        editor: !!document.getElementById('editorBody'),
                        input: !!document.getElementById('chatInput'),
                        send: !!document.getElementById('chatSend'),
                        footerRemoved: !document.querySelector('.statusbar'),
                        skills: window.Harness ? window.Harness.state.skills.length : -1,
                        sessions: window.Harness ? window.Harness.state.sessions.length : -1,
                        welcome: (document.getElementById('chatStream') || {}).innerText
                    });
                })()")

            Dim info As JsonNode = JsonNode.Parse(If(skeleton, "null"))

            failures += Check(report, "前端骨架已加载", info IsNot Nothing AndAlso info("harness").GetValue(Of Boolean)(), skeleton)
            failures += Check(report, "八个活动栏视图", info IsNot Nothing AndAlso info("activity").GetValue(Of Integer)() = 8, $"{info?("activity")}")
            failures += Check(report, "侧边栏与主编辑区存在",
                              info IsNot Nothing AndAlso info("sidebar").GetValue(Of Boolean)() AndAlso info("editor").GetValue(Of Boolean)(),
                              "sidebar/editor")
            failures += Check(report, "输入区可用",
                              info IsNot Nothing AndAlso info("input").GetValue(Of Boolean)() AndAlso info("send").GetValue(Of Boolean)(),
                              "chatInput/chatSend")
            failures += Check(report, "技能清单已注入",
                              info IsNot Nothing AndAlso info("skills").GetValue(Of Integer)() > 0,
                              $"{info?("skills")} skills")
            failures += Check(report, "页面内状态栏已移除",
                              info IsNot Nothing AndAlso info("footerRemoved").GetValue(Of Boolean)(), "footer.statusbar")
            failures += Check(report, "WinForms 状态栏已接管",
                              status IsNot Nothing AndAlso
                              Not String.IsNullOrWhiteSpace(status.LeftText) AndAlso
                              Not String.IsNullOrWhiteSpace(status.TrafficText),
                              If(status Is Nothing, "no presenter", $"{status.LeftText} | {status.TrafficText}"))

            If info IsNot Nothing Then
                Call report.AppendLine()
                Call report.AppendLine("首屏文本片段：")
                Call report.AppendLine()
                Call report.AppendLine("```")
                Call report.AppendLine(Trim(Shorten(If(info("welcome")?.ToString(), ""), 400)))
                Call report.AppendLine("```")
                Call report.AppendLine()
            End If

            ' 2. 权限弹窗：启动时不可见；收到请求时字段完整；点「允许」能把决定送回宿主
            Dim bootModal As String = Await EvalAsync(webView, "
                (() => {
                    const backdrop = document.getElementById('permissionBackdrop');
                    return JSON.stringify({
                        visible: !!backdrop && getComputedStyle(backdrop).display !== 'none'
                    });
                })()")

            Dim bootModalInfo As JsonNode = JsonNode.Parse(If(bootModal, "null"))

            failures += Check(report, "启动时没有弹出权限框",
                              bootModalInfo IsNot Nothing AndAlso Not bootModalInfo("visible").GetValue(Of Boolean)(),
                              bootModal)

            Dim decision As String = Nothing
            Dim asker As New Threading.Thread(
                Sub()
                    Try
                        decision = context.Broker.Ask(New PermissionEventArg With {
                            .Operation = SandboxOperation.Write,
                            .Target = IO.Path.Combine(context.Workspace, "smoke-permission.txt"),
                            .Justification = "smoke test: the modal must render operation / target / scope / reason"
                        })
                    Catch ex As Exception
                        decision = "error: " & ex.Message
                    End Try
                End Sub)

            asker.IsBackground = True
            Call asker.Start()

            Await Task.Delay(600)

            Dim modalJson As String = Await EvalAsync(webView, "
                (() => {
                    const backdrop = document.getElementById('permissionBackdrop');
                    const text = (id) => ((document.getElementById(id) || {}).textContent || '').trim();
                    return JSON.stringify({
                        visible: !!backdrop && getComputedStyle(backdrop).display !== 'none',
                        operation: text('permissionOperation'),
                        target: text('permissionTarget'),
                        scope: text('permissionScope'),
                        justification: text('permissionJustification'),
                        buttons: document.querySelectorAll('#permissionBackdrop .modal-footer .btn').length
                    });
                })()")

            Dim modalInfo As JsonNode = JsonNode.Parse(If(modalJson, "null"))

            failures += Check(report, "收到请求时弹出权限框",
                              modalInfo IsNot Nothing AndAlso modalInfo("visible").GetValue(Of Boolean)(),
                              modalJson)
            failures += Check(report, "权限框显示操作类型",
                              modalInfo IsNot Nothing AndAlso modalInfo("operation").ToString() = "Write",
                              $"{modalInfo?("operation")}")
            failures += Check(report, "权限框显示目标路径",
                              modalInfo IsNot Nothing AndAlso modalInfo("target").ToString().Contains("smoke-permission.txt"),
                              $"{modalInfo?("target")}")
            failures += Check(report, "权限框显示作用范围",
                              modalInfo IsNot Nothing AndAlso modalInfo("scope").ToString() = "工作区内",
                              $"{modalInfo?("scope")}")
            failures += Check(report, "权限框显示模型给的理由",
                              modalInfo IsNot Nothing AndAlso Not String.IsNullOrEmpty(modalInfo("justification").ToString()),
                              $"{modalInfo?("justification")}")
            failures += Check(report, "权限框三个按钮",
                              modalInfo IsNot Nothing AndAlso modalInfo("buttons").GetValue(Of Integer)() = 3,
                              $"{modalInfo?("buttons")} buttons")

            Await EvalAsync(webView, "(() => { document.getElementById('permissionAllow').click(); return 'clicked'; })()")

            Call asker.Join(5000)

            failures += Check(report, "点「允许一次」把 allow 送回宿主",
                              String.Equals(If(decision, ""), "allow", StringComparison.OrdinalIgnoreCase),
                              If(decision, "(null)"))

            Await Task.Delay(300)

            Dim afterClick As String = Await EvalAsync(webView, "
                (() => {
                    const backdrop = document.getElementById('permissionBackdrop');
                    return JSON.stringify({
                        visible: !!backdrop && getComputedStyle(backdrop).display !== 'none'
                    });
                })()")

            Dim afterInfo As JsonNode = JsonNode.Parse(If(afterClick, "null"))

            failures += Check(report, "决定之后弹窗自动关闭",
                              afterInfo IsNot Nothing AndAlso Not afterInfo("visible").GetValue(Of Boolean)(),
                              afterClick)

            ' 3. 切到技能视图，确认详情面板能渲染
            Dim skillView As String = Await EvalAsync(webView, "
                (() => {
                    window.Harness.switchView('skills');
                    return JSON.stringify({
                        view: window.Harness.state.view,
                        items: document.querySelectorAll('#sidebarBody .list-item').length
                    });
                })()")

            Dim skillInfo As JsonNode = JsonNode.Parse(If(skillView, "null"))

            failures += Check(report, "切换到技能视图",
                              skillInfo IsNot Nothing AndAlso skillInfo("view").ToString() = "skills",
                              skillView)

            failures += Check(report, "技能列表已渲染",
                              skillInfo IsNot Nothing AndAlso skillInfo("items").GetValue(Of Integer)() > 0,
                              $"{skillInfo?("items")} items")

            ' 3. 回到会话视图，发一条真实消息
            Await EvalAsync(webView, "(() => { window.Harness.switchView('chat'); return 'ok'; })()")

            Await Task.Delay(300)

            Dim sent As String = Await EvalAsync(webView, $"
                (() => {{
                    const input = document.getElementById('chatInput');
                    input.value = {JsonString(Prompt)};
                    input.dispatchEvent(new Event('input'));
                    document.getElementById('chatSend').click();
                    return 'sent';
                }})()")

            failures += Check(report, "消息已发送", String.Equals(Trim(sent), "sent", StringComparison.OrdinalIgnoreCase), sent)

            ' 4. 轮询直到生成结束
            Dim elapsed As Integer = 0
            Dim stateJson As String = Nothing

            While elapsed < TurnTimeoutMs
                Await Task.Delay(1000)
                elapsed += 1000

                stateJson = Await EvalAsync(webView, "
                    (() => {
                        const stream = document.getElementById('chatStream');
                        return JSON.stringify({
                            busy: window.Harness.state.session ? !!window.Harness.state.session.busy : false,
                            messages: document.querySelectorAll('.msg').length,
                            tools: document.querySelectorAll('.tool-card').length,
                            text: stream ? stream.innerText : ''
                        });
                    })()")

                Dim probe As JsonNode = JsonNode.Parse(If(stateJson, "null"))

                If probe IsNot Nothing AndAlso Not probe("busy").GetValue(Of Boolean)() AndAlso
                   probe("messages").GetValue(Of Integer)() > 0 Then

                    Exit While
                End If
            End While

            Dim finalState As JsonNode = JsonNode.Parse(If(stateJson, "null"))

            If finalState Is Nothing Then
                failures += Check(report, "会话视图状态可读", False, "null")
            Else
                failures += Check(report, "助手消息已出现", finalState("messages").GetValue(Of Integer)() > 1, $"{finalState("messages")} messages")
                failures += Check(report, "工具卡片已渲染", finalState("tools").GetValue(Of Integer)() > 0, $"{finalState("tools")} tool cards")

                Call report.AppendLine()
                Call report.AppendLine($"等待回合耗时：{elapsed / 1000.0:F1}s")
                Call report.AppendLine()
                Call report.AppendLine("对话文本片段：")
                Call report.AppendLine()
                Call report.AppendLine("```")
                Call report.AppendLine(Trim(Shorten(If(finalState("text")?.ToString(), ""), 1200)))
                Call report.AppendLine("```")
            End If

            ' 5. 工具调用历史视图：会话列表 + 记录表
            Await EvalAsync(webView, "(() => { window.Harness.switchView('logs'); return 'ok'; })()")

            Await Task.Delay(1500)

            Dim logView As String = Await EvalAsync(webView, "
                (() => {
                    return JSON.stringify({
                        view: window.Harness.state.view,
                        sessions: document.querySelectorAll('#sidebarBody .list-item').length,
                        rows: document.querySelectorAll('#editorBody table.grid tbody tr').length,
                        note: (document.getElementById('editorBody')||{}).innerText
                    });
                })()")

            Dim logInfo As JsonNode = JsonNode.Parse(If(logView, "null"))

            failures += Check(report, "切换到工具历史视图",
                              logInfo IsNot Nothing AndAlso logInfo("view").ToString() = "logs",
                              logView)
            failures += Check(report, "工具历史列出日志会话",
                              logInfo IsNot Nothing AndAlso logInfo("sessions").GetValue(Of Integer)() > 0,
                              $"{logInfo?("sessions")} sessions")
            failures += Check(report, "工具调用记录表已加载",
                              logInfo IsNot Nothing AndAlso logInfo("rows").GetValue(Of Integer)() > 0,
                              $"{logInfo?("rows")} rows")

            ' 6. 工作区与设置视图的静态检查
            Dim workspaceView As String = Await EvalAsync(webView, "
                (() => {
                    window.Harness.switchView('workspace');
                    return JSON.stringify({
                        policies: document.querySelectorAll('#editorBody .policy-option').length,
                        stats: document.querySelectorAll('#editorBody .stat-card').length,
                        skillTools: !!document.getElementById('skillToolsSwitch'),
                        skillToolsChecked: (document.getElementById('skillToolsSwitch') || {}).checked === true
                    });
                })()")

            Dim workspaceInfo As JsonNode = JsonNode.Parse(If(workspaceView, "null"))

            failures += Check(report, "工作区视图渲染沙盒档位",
                              workspaceInfo IsNot Nothing AndAlso workspaceInfo("policies").GetValue(Of Integer)() = 3,
                              workspaceView)
            failures += Check(report, "工作区视图渲染技能工具开关",
                              workspaceInfo IsNot Nothing AndAlso
                              workspaceInfo("skillTools").GetValue(Of Boolean)(),
                              "skillToolsSwitch")
            failures += Check(report, "工作区视图渲染统计卡片",
                              workspaceInfo IsNot Nothing AndAlso workspaceInfo("stats").GetValue(Of Integer)() > 0,
                              $"{workspaceInfo?("stats")} cards")

            ' 6b. 文件浏览器：目录树、文件预览与产物面板
            Await EvalAsync(webView, "(() => { window.Harness.switchView('files'); return 'ok'; })()")
            Await Task.Delay(800)

            Dim filesTree As String = Await EvalAsync(webView, "
                (() => {
                    const rows = Array.from(document.querySelectorAll('#sidebarBody .tree-row'));
                    const readme = rows.find(function (row) { return (row.textContent || '').indexOf('README.md') >= 0; });
                    if (readme) { readme.click(); }
                    return JSON.stringify({ rows: rows.length, readme: !!readme });
                })()")

            Dim filesTreeInfo As JsonNode = JsonNode.Parse(If(filesTree, "null"))

            failures += Check(report, "文件视图列出目录条目",
                              filesTreeInfo IsNot Nothing AndAlso filesTreeInfo("rows").GetValue(Of Integer)() > 0,
                              $"{filesTreeInfo?("rows")} rows")
            failures += Check(report, "文件视图能找到 README.md",
                              filesTreeInfo IsNot Nothing AndAlso filesTreeInfo("readme").GetValue(Of Boolean)(),
                              filesTree)

            Await Task.Delay(800)

            Dim filesPreview As String = Await EvalAsync(webView, "
                (() => JSON.stringify({
                    preview: ((document.querySelector('.preview-inner') || {}).textContent || '').slice(0, 200),
                    icons: document.querySelectorAll('#sidebarBody .tree-icon').length,
                    iconsLoaded: Array.prototype.filter.call(
                        document.querySelectorAll('#sidebarBody .tree-icon'),
                        function (img) { return img.naturalWidth > 0; }).length
                }))()")

            Dim filesPreviewInfo As JsonNode = JsonNode.Parse(If(filesPreview, "null"))

            failures += Check(report, "文件预览渲染出内容",
                              filesPreviewInfo IsNot Nothing AndAlso
                              filesPreviewInfo("preview").ToString().IndexOf("selftest workspace", StringComparison.OrdinalIgnoreCase) >= 0,
                              filesPreview)
            failures += Check(report, "文件树显示文件图标",
                              filesPreviewInfo IsNot Nothing AndAlso filesPreviewInfo("icons").GetValue(Of Integer)() > 0,
                              $"{filesPreviewInfo?("icons")} icons")
            failures += Check(report, "文件树图标已加载",
                              filesPreviewInfo IsNot Nothing AndAlso filesPreviewInfo("iconsLoaded").GetValue(Of Integer)() > 0,
                              $"{filesPreviewInfo?("iconsLoaded")} loaded")

            ' 6b2. 代码预览：高亮模块已加载且能正确转义尖括号
            Dim highlightProbe As String = Await EvalAsync(webView, "
                (() => {
                    if (!window.HarnessHighlight) {
                        return JSON.stringify({ loaded: false });
                    }

                    const html = window.HarnessHighlight.highlight('const a = ""<x>&""; // 注释', '.js');

                    return JSON.stringify({
                        loaded: true,
                        keyword: html.indexOf('tok-keyword') >= 0,
                        comment: html.indexOf('tok-comment') >= 0,
                        escaped: html.indexOf('&lt;x&gt;') >= 0,
                        raw: html.indexOf('<x>') >= 0
                    });
                })()")

            Dim highlightInfo As JsonNode = JsonNode.Parse(If(highlightProbe, "null"))

            failures += Check(report, "代码预览已启用语法高亮",
                              highlightInfo IsNot Nothing AndAlso
                              highlightInfo("loaded").GetValue(Of Boolean)() AndAlso
                              highlightInfo("keyword").GetValue(Of Boolean)() AndAlso
                              highlightInfo("comment").GetValue(Of Boolean)() AndAlso
                              highlightInfo("escaped").GetValue(Of Boolean)() AndAlso
                              Not highlightInfo("raw").GetValue(Of Boolean)(),
                              highlightProbe)

            ' 6b3. 未知扩展名：按内容嗅探文本，含 NUL 的判为二进制
            Dim textProbe As String = Await EvalAsync(webView, "
                (() => {
                    if (!window.HarnessTextFile) {
                        return JSON.stringify({ loaded: false });
                    }

                    const ascii = new Uint8Array([0x41, 0x0A, 0x42]);
                    const binary = new Uint8Array([0x89, 0x50, 0x00, 0x01, 0x02]);

                    const a = window.HarnessTextFile.probe(ascii);
                    const b = window.HarnessTextFile.probe(binary);

                    return JSON.stringify({
                        loaded: true,
                        text: a.text,
                        encoding: a.encoding,
                        binary: b.text
                    });
                })()")

            Dim textInfo As JsonNode = JsonNode.Parse(If(textProbe, "null"))

            failures += Check(report, "未知扩展名可按内容识别文本",
                              textInfo IsNot Nothing AndAlso
                              textInfo("loaded").GetValue(Of Boolean)() AndAlso
                              textInfo("text").GetValue(Of Boolean)() AndAlso
                              textInfo("encoding").ToString() = "utf-8" AndAlso
                              Not textInfo("binary").GetValue(Of Boolean)(),
                              textProbe)

            ' 6b4. markdown 图片：相对路径按文件所在目录解析成 /__file/ 地址
            Dim markdownProbe As String = Await EvalAsync(webView, "
                (() => {
                    if (!window.HarnessMarkdown || !window.HarnessPreview) {
                        return JSON.stringify({ loaded: false });
                    }

                    const html = window.HarnessMarkdown.render('![logo](images/logo.png)', {
                        images: function (src) { return window.HarnessPreview.resolveImage('docs/README.md', src); }
                    });

                    return JSON.stringify({
                        loaded: true,
                        image: html.indexOf('<img ') >= 0,
                        resolved: html.indexOf('/__file/docs/images/logo.png') >= 0
                    });
                })()")

            Dim markdownInfo As JsonNode = JsonNode.Parse(If(markdownProbe, "null"))

            failures += Check(report, "markdown 图片地址已解析",
                              markdownInfo IsNot Nothing AndAlso
                              markdownInfo("loaded").GetValue(Of Boolean)() AndAlso
                              markdownInfo("image").GetValue(Of Boolean)() AndAlso
                              markdownInfo("resolved").GetValue(Of Boolean)(),
                              markdownProbe)

            ' 6b5. 二进制查看：十六进制行格式、签名识别与偏移解析
            Dim binaryProbe As String = Await EvalAsync(webView, "
                (() => {
                    if (!window.HarnessBinary) {
                        return JSON.stringify({ loaded: false });
                    }

                    const bytes = new Uint8Array([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x41]);
                    const line = window.HarnessBinary.dump(bytes, 0, bytes.length);

                    return JSON.stringify({
                        loaded: true,
                        line: line.indexOf('00000000  89 50 4e 47 0d 0a 1a 0a  00 41') === 0,
                        signature: window.HarnessBinary.signature(bytes) === 'PNG 图片',
                        offset: window.HarnessBinary.parseOffset('0x1000') === 4096
                    });
                })()")

            Dim binaryInfo As JsonNode = JsonNode.Parse(If(binaryProbe, "null"))

            failures += Check(report, "二进制文件可十六进制查看",
                              binaryInfo IsNot Nothing AndAlso
                              binaryInfo("loaded").GetValue(Of Boolean)() AndAlso
                              binaryInfo("line").GetValue(Of Boolean)() AndAlso
                              binaryInfo("signature").GetValue(Of Boolean)() AndAlso
                              binaryInfo("offset").GetValue(Of Boolean)(),
                              binaryProbe)

            ' 6c. Office 端到端：工作区里若有 xlsx/docx/pptx，就逐个点开看预览
            Dim officeTargets As String = Await EvalAsync(webView, "
                (() => {
                    const rows = Array.from(document.querySelectorAll('#sidebarBody .tree-row'));
                    return JSON.stringify(rows
                        .map(function (row) { return ((row.querySelector('.tree-name') || {}).textContent || ''); })
                        .filter(function (name) {
                            const lower = name.toLowerCase();
                            return lower.endsWith('.xlsx') || lower.endsWith('.docx') || lower.endsWith('.pptx');
                        }));
                })()")

            Dim officeNames As JsonArray = TryCast(JsonNode.Parse(If(officeTargets, "[]")), JsonArray)

            If officeNames Is Nothing OrElse officeNames.Count = 0 Then
                Call report.AppendLine("- 跳过 Office 端到端：工作区根目录没有 xlsx/docx/pptx")
            Else
                For Each nameNode As JsonNode In officeNames
                    Dim fileName As String = nameNode.ToString()

                    Await EvalAsync(webView, $"
                        (() => {{
                            const rows = Array.from(document.querySelectorAll('#sidebarBody .tree-row'));
                            const row = rows.find(function (item) {{
                                const name = ((item.querySelector('.tree-name') || {{}}).textContent || '');
                                return name === {JsonString(fileName)};
                            }});
                            if (row) {{ row.click(); }}
                            return 'ok';
                        }})()")

                    Await Task.Delay(6000)

                    Dim officePreview As String = Await EvalAsync(webView, "
                        (() => JSON.stringify({
                            canvases: document.querySelectorAll('.preview-inner canvas').length,
                            docxNodes: document.querySelectorAll('.preview-inner [class*=""docx""]').length,
                            slides: document.querySelectorAll('.preview-inner [class*=""pptx-preview-slide-wrapper""]').length,
                            pptCards: document.querySelectorAll('.preview-inner .ppt-text-card').length,
                            error: ((document.querySelector('.preview-inner .preview-unsupported p') || {}).textContent || '')
                        }))()")

                    Dim officePreviewInfo As JsonNode = JsonNode.Parse(If(officePreview, "null"))
                    Dim rendered As Integer = 0

                    If officePreviewInfo IsNot Nothing Then
                        Dim lower As String = fileName.ToLowerInvariant()

                        If lower.EndsWith(".xlsx") OrElse lower.EndsWith(".xlsm") OrElse lower.EndsWith(".xls") Then
                            rendered = officePreviewInfo("canvases").GetValue(Of Integer)()
                        ElseIf lower.EndsWith(".docx") Then
                            rendered = officePreviewInfo("docxNodes").GetValue(Of Integer)()
                        ElseIf lower.EndsWith(".pptx") Then
                            rendered = officePreviewInfo("slides").GetValue(Of Integer)() +
                                       officePreviewInfo("pptCards").GetValue(Of Integer)()
                        Else
                            rendered = 1
                        End If
                    End If

                    failures += Check(report, "Office 文件渲染出预览：" & fileName,
                                      rendered > 0, officePreview)
                Next
            End If

            ' 6d. 渲染库：只有点到对应格式才加载；这里主动触发一次，验证三套库真的能渲染
            Await EvalAsync(webView, VendorProbe)
            Await Task.Delay(6000)

            Dim probeRaw As String = Await EvalAsync(webView, "window.__previewProbe || ''")
            Dim probeInfo As JsonNode = JsonNode.Parse(If(probeRaw, "null"))
            Dim probeObject As JsonObject = TryCast(probeInfo, JsonObject)

            failures += Check(report, "渲染库可加载并真实渲染（xlsx canvas / docx / pptx）",
                              probeObject IsNot Nothing AndAlso
                              Not probeObject.ContainsKey("error") AndAlso
                              probeObject("canvases").GetValue(Of Integer)() >= 1 AndAlso
                              probeObject("docx").ToString() = "function" AndAlso
                              probeObject("pptx").ToString() = "function",
                              probeRaw)

            Dim settingsView As String = Await EvalAsync(webView, "
                (() => {
                    window.Harness.switchView('settings');
                    const provider = document.getElementById('cfgProvider');
                    return JSON.stringify({
                        provider: provider ? provider.value : null,
                        model: (document.getElementById('cfgModel')||{}).value,
                        save: !!document.querySelector('#editorBody .btn-primary'),
                        integration: !!document.getElementById('integrationSection'),
                        integrationButtons: document.querySelectorAll('#integrationSection button').length,
                        temperature: !!document.getElementById('cfgTemperature'),
                        maxRounds: !!document.getElementById('cfgMaxRounds'),
                        maxContext: !!document.getElementById('cfgMaxContext')
                    });
                })()")

            Dim settingsInfo As JsonNode = JsonNode.Parse(If(settingsView, "null"))

            failures += Check(report, "设置视图填入当前 provider/model",
                              settingsInfo IsNot Nothing AndAlso
                              Not String.IsNullOrEmpty(settingsInfo("provider").ToString()) AndAlso
                              Not String.IsNullOrEmpty(settingsInfo("model").ToString()),
                              settingsView)
            failures += Check(report, "设置视图有保存按钮",
                              settingsInfo IsNot Nothing AndAlso settingsInfo("save").GetValue(Of Boolean)(),
                              "btn-primary")
            failures += Check(report, "设置视图有资源管理器右键菜单区域",
                              settingsInfo IsNot Nothing AndAlso
                              settingsInfo("integration").GetValue(Of Boolean)() AndAlso
                              settingsInfo("integrationButtons").GetValue(Of Integer)() >= 2,
                              $"{settingsInfo?("integrationButtons")} buttons")

            failures += Check(report, "设置视图提供运行参数表单",
                              settingsInfo IsNot Nothing AndAlso
                              settingsInfo("temperature").GetValue(Of Boolean)() AndAlso
                              settingsInfo("maxRounds").GetValue(Of Boolean)() AndAlso
                              settingsInfo("maxContext").GetValue(Of Boolean)(),
                              settingsView)

            ' 6c2. 运行参数：保存后快照立即反映新值，随后恢复原值
            Await EvalAsync(webView, "
                (() => {
                    window.__harnessRuntime = 'pending';

                    const agent = window.Harness.state.agent || {};
                    const before = agent.maxRounds || 40;
                    const target = before + 17;

                    window.Harness.call('agent.settings.save', {
                        temperature: agent.temperature,
                        maxRounds: target,
                        maxContextTokens: agent.maxContextTokens
                    }).then(function (saved) {
                        return window.Harness.call('app.snapshot').then(function (snapshot) {
                            window.__harnessRuntime = JSON.stringify({
                                target: target,
                                saved: saved.agent.maxRounds,
                                snapshot: snapshot.agent.maxRounds,
                                session: (snapshot.session && snapshot.session.maxRounds) || -1
                            });

                            return window.Harness.call('agent.settings.save', {
                                temperature: saved.agent.temperature,
                                maxRounds: before,
                                maxContextTokens: saved.agent.maxContextTokens
                            });
                        });
                    }).catch(function (error) {
                        window.__harnessRuntime = JSON.stringify({
                            error: String((error && error.message) || error)
                        });
                    });

                    return 'started';
                })()")

            Await Task.Delay(1800)

            Dim runtimeProbe As String = Await EvalAsync(webView, "window.__harnessRuntime || ''")
            Dim runtimeInfo As JsonObject = TryCast(JsonNode.Parse(If(runtimeProbe, "null")), JsonObject)

            failures += Check(report, "运行参数可保存并生效",
                              runtimeInfo IsNot Nothing AndAlso
                              runtimeInfo.ContainsKey("saved") AndAlso
                              runtimeInfo("saved").GetValue(Of Integer)() = runtimeInfo("target").GetValue(Of Integer)() AndAlso
                              runtimeInfo("snapshot").GetValue(Of Integer)() = runtimeInfo("target").GetValue(Of Integer)() AndAlso
                              runtimeInfo("session").GetValue(Of Integer)() = runtimeInfo("target").GetValue(Of Integer)(),
                              runtimeProbe)

            ' 6d. 会话模式：四个模式按钮（标准 / 计划 / 问答 / 创建技能）
            Dim modeProbe As String = Await EvalAsync(webView, "
                (() => {
                    window.Harness.switchView('chat');
                    const buttons = Array.prototype.map.call(
                        document.querySelectorAll('.mode-option'),
                        function (button) { return button.textContent; });
                    return JSON.stringify({ count: buttons.length, labels: buttons });
                })()")

            Dim modeInfo As JsonNode = JsonNode.Parse(If(modeProbe, "null"))

            Dim modeLabels As JsonArray = If(modeInfo IsNot Nothing, TryCast(modeInfo("labels"), JsonArray), Nothing)
            Dim hasCreateSkill As Boolean = modeLabels IsNot Nothing AndAlso
                                            modeLabels.Any(Function(node As JsonNode) node IsNot Nothing AndAlso
                                                                                       node.ToString() = "创建技能")

            failures += Check(report, "会话视图有四个工作模式",
                              modeInfo IsNot Nothing AndAlso
                              modeInfo("count").GetValue(Of Integer)() = 4 AndAlso
                              hasCreateSkill,
                              modeProbe)

            ' 6e. Git 视图：入口存在，切换后侧栏与主区都能渲染
            Dim gitProbe As String = Await EvalAsync(webView, "
                (() => {
                    window.Harness.switchView('git');

                    return JSON.stringify({
                        view: window.Harness.state.view,
                        button: !!document.querySelector('.activity[data-view=""git""]'),
                        mounted: !!window.HarnessViews.git
                    });
                })()")

            Dim gitInfo As JsonNode = JsonNode.Parse(If(gitProbe, "null"))

            failures += Check(report, "Git 视图已注册",
                              gitInfo IsNot Nothing AndAlso
                              gitInfo("view").ToString() = "git" AndAlso
                              gitInfo("button").GetValue(Of Boolean)() AndAlso
                              gitInfo("mounted").GetValue(Of Boolean)(),
                              gitProbe)

            Await Task.Delay(900)

            Dim gitRender As String = Await EvalAsync(webView, "
                (() => JSON.stringify({
                    sidebar: ((document.getElementById('sidebarBody') || {}).textContent || '').trim(),
                    editor: ((document.getElementById('editorBody') || {}).textContent || '').trim(),
                    summaries: document.querySelectorAll('.git-summary').length,
                    commits: document.querySelectorAll('#sidebarBody .git-commit').length
                }))()")

            Dim gitRenderInfo As JsonNode = JsonNode.Parse(If(gitRender, "null"))

            failures += Check(report, "Git 视图内容已渲染",
                              gitRenderInfo IsNot Nothing AndAlso
                              gitRenderInfo("sidebar").ToString().Length > 0 AndAlso
                              gitRenderInfo("editor").ToString().Length > 0,
                              gitRender)

            ' 6e2. Git diff：log → commit → diff 的整条链路
            Await EvalAsync(webView, "
                (() => {
                    window.__harnessGitDiff = 'pending';

                    window.Harness.call('git.log', { limit: 1 }).then(function (log) {
                        const commit = (log.commits || [])[0];

                        if (!commit) {
                            window.__harnessGitDiff = JSON.stringify({ skipped: 'no commits' });
                            return null;
                        }

                        return window.Harness.call('git.commit', { hash: commit.hash }).then(function (detail) {
                            const file = (detail.files || [])[0];

                            if (!file) {
                                window.__harnessGitDiff = JSON.stringify({ skipped: 'no files' });
                                return null;
                            }

                            return window.Harness.call('git.diff', { hash: detail.hash, path: file.path }).then(function (diff) {
                                window.__harnessGitDiff = JSON.stringify({
                                    ok: !diff.error,
                                    path: diff.path,
                                    hasDiff: String(diff.diff || '').length > 0
                                });
                            });
                        });
                    }).catch(function (error) {
                        window.__harnessGitDiff = JSON.stringify({ error: String((error && error.message) || error) });
                    });

                    return 'started';
                })()")

            Await Task.Delay(2000)

            Dim gitDiffProbe As String = Await EvalAsync(webView, "window.__harnessGitDiff || ''")
            Dim gitDiffInfo As JsonObject = TryCast(JsonNode.Parse(If(gitDiffProbe, "null")), JsonObject)
            Dim gitDiffOk As Boolean = False

            If gitDiffInfo IsNot Nothing Then
                If gitDiffInfo.ContainsKey("skipped") Then
                    gitDiffOk = True
                ElseIf gitDiffInfo.ContainsKey("ok") Then
                    gitDiffOk = gitDiffInfo("ok").GetValue(Of Boolean)()
                End If
            End If

            failures += Check(report, "Git 文件 diff 可读取", gitDiffOk, gitDiffProbe)

            ' 6e3. 跨视图跳转：从 Git 视图打开文件浏览器里的文件
            Await EvalAsync(webView, "
                (() => {
                    window.HarnessViews.files.openFile('README.md');
                    return 'ok';
                })()")

            Await Task.Delay(900)

            Dim jumpProbe As String = Await EvalAsync(webView, "
                (() => JSON.stringify({
                    view: window.Harness.state.view,
                    header: ((document.querySelector('#editorBody .view-title h1') || {}).textContent || ''),
                    title: ((document.querySelector('#editorBody .view-title .sub') || {}).textContent || '')
                }))()")

            Dim jumpInfo As JsonNode = JsonNode.Parse(If(jumpProbe, "null"))

            failures += Check(report, "可从 Git 视图跳到文件视图",
                              jumpInfo IsNot Nothing AndAlso
                              jumpInfo("view").ToString() = "files" AndAlso
                              jumpInfo("header").ToString() = "README.md",
                              jumpProbe)

            ' 6f. 工具页面：脚本工具编辑器入口（只打开模板，不写盘）
            Await EvalAsync(webView, "(() => { window.Harness.switchView('tools'); return 'ok'; })()")
            Await Task.Delay(900)

            Dim scriptButton As String = Await EvalAsync(webView, "
                (() => {
                    const button = document.getElementById('toolsNewScript');

                    if (button) {
                        button.click();
                    }

                    return JSON.stringify({
                        view: window.Harness.state.view,
                        button: !!button
                    });
                })()")

            Await Task.Delay(400)

            Dim scriptEditor As String = Await EvalAsync(webView, "
                (() => {
                    const input = document.querySelector('.script-editor-input');
                    const cancel = Array.prototype.find.call(
                        document.querySelectorAll('.view-actions .btn'),
                        function (button) { return (button.textContent || '').indexOf('取消') >= 0; });

                    const state = {
                        editor: !!input,
                        template: !!input && String(input.value || '').indexOf('function new_tool') >= 0,
                        cancel: !!cancel,
                        language: !!document.getElementById('scriptLanguage')
                    };

                    if (cancel) {
                        cancel.click();
                    }

                    return JSON.stringify(state);
                })()")

            Await Task.Delay(300)

            Dim scriptButtonInfo As JsonNode = JsonNode.Parse(If(scriptButton, "null"))
            Dim scriptEditorInfo As JsonNode = JsonNode.Parse(If(scriptEditor, "null"))

            failures += Check(report, "工具页面提供脚本编辑器",
                              scriptButtonInfo IsNot Nothing AndAlso
                              scriptButtonInfo("view").ToString() = "tools" AndAlso
                              scriptButtonInfo("button").GetValue(Of Boolean)() AndAlso
                              scriptEditorInfo IsNot Nothing AndAlso
                              scriptEditorInfo("editor").GetValue(Of Boolean)() AndAlso
                              scriptEditorInfo("template").GetValue(Of Boolean)() AndAlso
                              scriptEditorInfo("cancel").GetValue(Of Boolean)(),
                              If(scriptEditor, scriptButton))

            ' 6g. 脚本工具：保存 → 出现在工具目录 → 删除（临时文件位于 .harness\tools，随后清理）
            Await EvalAsync(webView, "
                (() => {
                    window.__harnessScriptTool = 'pending';

                    const source = [
                        '/**',
                        ' * 冒烟测试用的回显工具。',
                        ' *',
                        ' * @param {string} text 要回显的文本。',
                        ' */',
                        'function harness_smoke_echo(text) {',
                        '    return ""echo:"" + text;',
                        '}'
                    ].join('\n');

                    window.Harness.call('scripttool.save', { source: source })
                        .then(function (saved) {
                            return window.Harness.call('tool.list').then(function (list) {
                                const found = (list.tools || []).filter(function (tool) {
                                    return tool.name === 'harness_smoke_echo';
                                })[0];

                                window.__harnessScriptTool = JSON.stringify({
                                    file: saved.file,
                                    listed: !!found,
                                    source: found && found.source,
                                    editable: found && found.editable,
                                    params: found ? (found.parameters || []).length : -1
                                });

                                return window.Harness.call('scripttool.delete', { file: saved.file });
                            });
                        })
                        .catch(function (error) {
                            window.__harnessScriptTool = JSON.stringify({
                                error: String((error && error.message) || error)
                            });
                        });

                    return 'started';
                })()")

            Await Task.Delay(2500)

            Dim scriptToolProbe As String = Await EvalAsync(webView, "window.__harnessScriptTool || ''")
            Dim scriptToolInfo As JsonObject = TryCast(JsonNode.Parse(If(scriptToolProbe, "null")), JsonObject)

            failures += Check(report, "脚本工具可保存并出现在目录",
                              scriptToolInfo IsNot Nothing AndAlso
                              scriptToolInfo.ContainsKey("listed") AndAlso
                              scriptToolInfo("listed").GetValue(Of Boolean)() AndAlso
                              scriptToolInfo("source").ToString() = "script" AndAlso
                              scriptToolInfo("editable").GetValue(Of Boolean)() AndAlso
                              scriptToolInfo("params").GetValue(Of Integer)() = 1,
                              scriptToolProbe)

            failures += Check(report, "脚本编辑器提供语言选择",
                              scriptEditorInfo IsNot Nothing AndAlso
                              scriptEditorInfo("language").GetValue(Of Boolean)(),
                              scriptEditor)

            ' 6h. Lua 脚本工具：language=lua 保存 → 目录里是 .lua → 删除
            Await EvalAsync(webView, "
                (() => {
                    window.__harnessLuaTool = 'pending';

                    const source = [
                        '--- 冒烟测试用的 Lua 回显工具。',
                        '---',
                        '---@param text string 要回显的文本。',
                        '---@return string',
                        'function harness_smoke_lua(text)',
                        '    return ""lua:"" .. text',
                        'end'
                    ].join('\n');

                    window.Harness.call('scripttool.save', { language: 'lua', source: source })
                        .then(function (saved) {
                            return window.Harness.call('tool.list').then(function (list) {
                                const found = (list.tools || []).filter(function (tool) {
                                    return tool.name === 'harness_smoke_lua';
                                })[0];

                                window.__harnessLuaTool = JSON.stringify({
                                    file: saved.file,
                                    language: saved.language,
                                    listed: !!found,
                                    scriptPath: found ? String(found.scriptPath || '') : '',
                                    params: found ? (found.parameters || []).length : -1
                                });

                                return window.Harness.call('scripttool.delete', { file: saved.file });
                            });
                        })
                        .catch(function (error) {
                            window.__harnessLuaTool = JSON.stringify({
                                error: String((error && error.message) || error)
                            });
                        });

                    return 'started';
                })()")

            Await Task.Delay(2500)

            Dim luaToolProbe As String = Await EvalAsync(webView, "window.__harnessLuaTool || ''")
            Dim luaToolInfo As JsonObject = TryCast(JsonNode.Parse(If(luaToolProbe, "null")), JsonObject)

            failures += Check(report, "Lua 脚本工具可保存并出现在目录",
                              luaToolInfo IsNot Nothing AndAlso
                              luaToolInfo.ContainsKey("listed") AndAlso
                              luaToolInfo("listed").GetValue(Of Boolean)() AndAlso
                              luaToolInfo("language").ToString() = "lua" AndAlso
                              luaToolInfo("scriptPath").ToString().EndsWith(".lua", StringComparison.OrdinalIgnoreCase) AndAlso
                              luaToolInfo("params").GetValue(Of Integer)() = 1,
                              luaToolProbe)

            Await EvalAsync(webView, "(() => { window.Harness.switchView('chat'); return 'ok'; })()")

            ' 7. 默认档位（AskPermission）下的完整回合：弹窗出现 → 自动批准 → 脚本执行成功
            Call context.SetSecurity(SecurityPolicy.AskPermission)
            Await Task.Delay(500)

            Await EvalAsync(webView, "(() => { window.Harness.switchView('chat'); return 'ok'; })()")
            Await Task.Delay(300)

            Dim baseline As String = Await EvalAsync(webView, "
                (() => JSON.stringify({ messages: document.querySelectorAll('.msg').length }))()")

            Dim baselineInfo As JsonNode = JsonNode.Parse(If(baseline, "null"))
            Dim baselineMessages As Integer = If(baselineInfo Is Nothing, 0, baselineInfo("messages").GetValue(Of Integer)())

            Await EvalAsync(webView, $"
                (() => {{
                    const input = document.getElementById('chatInput');
                    input.value = {JsonString("You must call execute_skill_script for skill workspace-inventory and script scripts/inventory.ps1, then answer with the file count in one short sentence.")};
                    input.dispatchEvent(new Event('input'));
                    document.getElementById('chatSend').click();
                    return 'sent';
                }})()")

            Dim approvals As Integer = 0
            Dim waited As Integer = 0
            Dim askState As String = Nothing

            While waited < TurnTimeoutMs
                Await Task.Delay(500)
                waited += 500

                askState = Await EvalAsync(webView, "
                    (() => {
                        const backdrop = document.getElementById('permissionBackdrop');
                        return JSON.stringify({
                            visible: !!backdrop && getComputedStyle(backdrop).display !== 'none',
                            busy: window.Harness.state.session ? !!window.Harness.state.session.busy : false,
                            messages: document.querySelectorAll('.msg').length,
                            okCards: document.querySelectorAll('.tool-card.status-ok').length,
                            deniedCards: document.querySelectorAll('.tool-card.status-denied').length
                        });
                    })()")

                Dim probe As JsonNode = JsonNode.Parse(If(askState, "null"))

                If probe Is Nothing Then
                    Continue While
                End If

                If probe("visible").GetValue(Of Boolean)() Then
                    Await EvalAsync(webView, "(() => { document.getElementById('permissionAllow').click(); return 'ok'; })()")
                    approvals += 1
                    Continue While
                End If

                If Not probe("busy").GetValue(Of Boolean)() AndAlso
                   probe("messages").GetValue(Of Integer)() > baselineMessages AndAlso
                   waited > 1500 Then

                    Exit While
                End If
            End While

            Dim askInfo As JsonNode = JsonNode.Parse(If(askState, "null"))

            failures += Check(report, "AskPermission 模式下弹出授权框",
                              approvals > 0,
                              $"{approvals} approvals")
            failures += Check(report, "批准后脚本执行成功",
                              askInfo IsNot Nothing AndAlso askInfo("okCards").GetValue(Of Integer)() > 0,
                              $"{askInfo?("okCards")} ok / {askInfo?("deniedCards")} denied")

            ' 8. 会话视图的新交互：工具历史折叠、复制按钮、左栏目录
            Dim replayUi As String = Await EvalAsync(webView, "
                (() => JSON.stringify({
                    outline: !!document.getElementById('outlineSection'),
                    copyButtons: document.querySelectorAll('.msg-copy').length,
                    toolGroups: document.querySelectorAll('.tool-history').length,
                    toolGroupsOpen: document.querySelectorAll('.tool-history[open]').length
                }))()")

            Dim replayInfo As JsonNode = JsonNode.Parse(If(replayUi, "null"))

            failures += Check(report, "左侧栏显示目录分区",
                              replayInfo IsNot Nothing AndAlso replayInfo("outline").GetValue(Of Boolean)(),
                              "outlineSection")
            failures += Check(report, "回答末尾有复制 Markdown 按钮",
                              replayInfo IsNot Nothing AndAlso replayInfo("copyButtons").GetValue(Of Integer)() > 0,
                              $"{replayInfo?("copyButtons")} buttons")
            failures += Check(report, "工具历史按批折叠且默认收起",
                              replayInfo IsNot Nothing AndAlso
                              replayInfo("toolGroups").GetValue(Of Integer)() > 0 AndAlso
                              replayInfo("toolGroupsOpen").GetValue(Of Integer)() = 0,
                              $"{replayInfo?("toolGroups")} groups / {replayInfo?("toolGroupsOpen")} open")
        Catch ex As Exception
            Call report.AppendLine()
            Call report.AppendLine($"- [FAIL] 冒烟测试异常：{ex.GetType().Name}: {ex.Message}")
            Call report.AppendLine()
            Call report.AppendLine("```")
            Call report.AppendLine(ex.ToString())
            Call report.AppendLine("```")

            failures += 1
        End Try

        ' 还原沙盒档位
        Try
            If context.Security <> originalPolicy Then
                Call context.SetSecurity(originalPolicy)
            End If
        Catch ex As Exception
            Call report.AppendLine()
            Call report.AppendLine($"- [WARN] 还原沙盒档位失败：{ex.Message}")
        End Try

        Call report.AppendLine()
        Call report.AppendLine("## 结论")
        Call report.AppendLine()
        Call report.AppendLine($"- 失败 {failures} 条")

        Dim path As String = IO.Path.Combine(WorkbenchLog.LogFolder, $"ui-smoke-{stamp}.md")
        Dim consoleLine As String = $"界面冒烟测试完成：失败 {failures} 条，报告 {path}"

        Try
            If Not Directory.Exists(WorkbenchLog.LogFolder) Then
                Call Directory.CreateDirectory(WorkbenchLog.LogFolder)
            End If

            Call File.WriteAllText(path, report.ToString(), New UTF8Encoding(False))
            Call WorkbenchLog.Write("ui", consoleLine)
        Catch ex As Exception
            Call Console.Error.WriteLine(ex.Message)
        End Try

        Call Console.WriteLine(consoleLine)

        Call Environment.Exit(If(failures = 0, 0, 1))
    End Function

    ' ========================================================================
    ' helpers
    ' ========================================================================

    ''' <summary>执行一段 JS 并把返回的 JSON 字符串解码成原始文本。</summary>
    Private Async Function EvalAsync(webView As WebView2, script As String) As Task(Of String)
        Dim raw As String = Await webView.CoreWebView2.ExecuteScriptAsync(script)

        If String.IsNullOrEmpty(raw) OrElse raw = "null" Then
            Return ""
        End If

        Try
            Dim node As JsonNode = JsonNode.Parse(raw)

            If node Is Nothing Then
                Return ""
            End If

            Return node.ToString()
        Catch ex As Exception
            Return raw
        End Try
    End Function

    Private Function Check(report As StringBuilder, name As String, condition As Boolean, detail As String) As Integer
        Dim ok As Boolean = DebugAudit.Test(condition, name)

        Call report.AppendLine($"- [{(If(ok, "PASS", "FAIL"))}] {name} — {Shorten(If(detail, ""), 200)}")

        Return If(ok, 0, 1)
    End Function

    Private Function JsonString(text As String) As String
        Return BridgeProtocol.Serialize(text)
    End Function

    Private Function Shorten(text As String, limit As Integer) As String
        If String.IsNullOrEmpty(text) Then
            Return ""
        End If

        Dim oneLine As String = text.Replace(vbCrLf, " ").Replace(vbLf, " ").Trim()

        Return If(oneLine.Length <= limit, oneLine, oneLine.Substring(0, limit) & "…")
    End Function

End Module
