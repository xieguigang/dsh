Imports System.ComponentModel
Imports Galaxy.Workbench
Imports Microsoft.VisualStudio.WinForms.Docking

''' <summary>
''' 工作台主窗体：只做「装配」这一件事。
''' 
''' <list>
'''   <item>初始化 WebView2（复用 <see cref="WebViewLoader.Init"/> 的环境与缓存目录）；</item>
'''   <item>创建 <see cref="AppResourceServer"/>，把 <c>dist\apps</c> 挂到虚拟域名；</item>
'''   <item>创建 <see cref="WebBridge"/> 与 <see cref="CommandRouter"/>，连通页面与 VB 侧运行时；</item>
'''   <item>导航到首页，并在关闭时收好会话、日志与监听。</item>
''' </list>
''' 
''' 界面本身完全由 WebView2 内的页面负责，WinForms 侧不放置任何业务控件。
''' 
''' 启动顺序刻意不是「初始化 → 装配 → 导航」的串行流程：
''' 
''' 1. 窗体一出现就先盖一层与主题同色的启动画面（<c>#F8F8F8</c> + 标题条 + 状态条），
'''    因此窗口立刻有内容，用户看到的不是一整块白；
''' 2. WebView2 在首屏画出来之前保持隐藏——它的 HWND 会盖住普通控件，
'''    隐藏之后启动画面才真的可见；页面就绪时再一次性显示，避免「白块 → 页面」的跳变；
''' 3. 浏览器进程启动与 VB 侧运行时装配（技能扫描、状态恢复）并行进行，
'''    两者互不依赖，串行等待等于把两段耗时相加。
''' </summary>
Public Class FormMain : Implements AppHost

    Dim _workPage As FormWorkPage

    Public ReadOnly Property ActiveDocument As Form Implements AppHost.ActiveDocument
        Get
            Return DockPanel1.ActiveDocument
        End Get
    End Property

    Private ReadOnly Property AppHost_ClientRectangle As Rectangle Implements AppHost.ClientRectangle
        Get
            Return New Rectangle(Location, Size)
        End Get
    End Property

    Public Event ResizeForm As AppHost.ResizeFormEventHandler Implements AppHost.ResizeForm
    Public Event CloseWorkbench As AppHost.CloseWorkbenchEventHandler Implements AppHost.CloseWorkbench

    Private Sub FormMain_Load(sender As Object, e As EventArgs) Handles Me.Load
        DockPanel1.Theme = VS2015LightTheme1
        DockPanel1.ShowDocumentIcon = True
        VisualStudioToolStripExtender1.SetStyle(StatusStrip1, VisualStudioToolStripExtender.VsVersion.Vs2015, VS2015LightTheme1)

        If DockPanel1.Theme.ColorPalette IsNot Nothing Then
            StatusStrip1.BackColor = DockPanel1.Theme.ColorPalette.MainWindowStatusBarDefault.Background
        End If

        Call CommonRuntime.Hook(Me)

        _workPage = CommonRuntime.ShowSingleDocument(Of FormWorkPage)
        ' 状态栏由 WinForms 侧渲染：数值取自宿主运行态，刷新由出站事件驱动
        _workPage._status = New StatusBarPresenter(_workPage._context, StatusStrip1, ToolStripStatusLabel1,
                                         ToolStripStatusLabel2, ToolStripStatusLabelRightWorkspace,
                                         ToolStripStatusLabelRightTraffic)

        AddHandler _workPage._bridge.EventPushed, AddressOf _workPage._status.Observe
        AddHandler _workPage._status.WorkspaceClicked, AddressOf _workPage.OnStatusWorkspaceClicked

        Call _workPage._status.Refresh()
    End Sub

    Public Sub SetWorkbenchVisible(visible As Boolean) Implements AppHost.SetWorkbenchVisible
        Me.Visible = visible
    End Sub

    Public Sub SetWindowState(stat As FormWindowState) Implements AppHost.SetWindowState
        WindowState = stat
    End Sub

    Public Sub SetTitle(title As String) Implements AppHost.SetTitle
        Call Invoke(Sub() Text = title & " - Vallina Development")
    End Sub

    Public Sub StatusMessage(msg As String, Optional icon As Image = Nothing) Implements AppHost.StatusMessage

    End Sub

    Public Sub Warning(msg As String) Implements AppHost.Warning

    End Sub

    Public Sub LogText(text As String) Implements AppHost.LogText
        Call CommonRuntime.GetOutputWindow.AppendLine(text)
    End Sub

    Public Sub ShowProperties(obj As Object) Implements AppHost.ShowProperties
        Call CommonRuntime.GetPropertyWindow.SetObject(obj)
    End Sub

    Public Function GetDesktopLocation() As Point Implements AppHost.GetDesktopLocation
        Return Location
    End Function

    Public Function GetClientSize() As Size Implements AppHost.GetClientSize
        Return Size
    End Function

    Public Function GetDocuments() As IEnumerable(Of Form) Implements AppHost.GetDocuments
        Return DockPanel1.Documents.OfType(Of Form)
    End Function

    Public Function GetDockPanel() As Control Implements AppHost.GetDockPanel
        Return DirectCast(DockPanel1, Control)
    End Function

    Public Function GetWindowState() As FormWindowState Implements AppHost.GetWindowState
        Return WindowState
    End Function

    Private Sub FormMain_Closing(sender As Object, e As CancelEventArgs) Handles Me.Closing
        Call CommonRuntime.SaveUISettings()
        RaiseEvent CloseWorkbench(e)
    End Sub

    Private Sub FormMain_ResizeEnd(sender As Object, e As EventArgs) Handles Me.ResizeEnd
        RaiseEvent ResizeForm(Location, Size)
    End Sub
End Class
