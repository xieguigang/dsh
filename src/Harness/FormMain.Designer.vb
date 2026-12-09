<Global.Microsoft.VisualBasic.CompilerServices.DesignerGenerated()>
Partial Class FormMain
    Inherits System.Windows.Forms.Form

    'Form overrides dispose to clean up the component list.
    <System.Diagnostics.DebuggerNonUserCode()>
    Protected Overrides Sub Dispose(disposing As Boolean)
        Try
            If disposing AndAlso components IsNot Nothing Then
                components.Dispose()
            End If
        Finally
            MyBase.Dispose(disposing)
        End Try
    End Sub

    'Required by the Windows Form Designer
    Private components As System.ComponentModel.IContainer

    'NOTE: The following procedure is required by the Windows Form Designer
    'It can be modified using the Windows Form Designer.
    'Do not modify it using the code editor.
    <System.Diagnostics.DebuggerStepThrough()>
    Private Sub InitializeComponent()
        components = New ComponentModel.Container()
        Dim resources As System.ComponentModel.ComponentResourceManager = New System.ComponentModel.ComponentResourceManager(GetType(FormMain))
        WebView21 = New Microsoft.Web.WebView2.WinForms.WebView2()
        VisualStudioToolStripExtender1 = New Microsoft.VisualStudio.WinForms.Docking.VisualStudioToolStripExtender(components)
        VS2015LightTheme1 = New ThemeVS2015.VS2015LightTheme()
        VS2015BlueTheme1 = New ThemeVS2015.VS2015BlueTheme()
        VS2015DarkTheme1 = New ThemeVS2015.VS2015DarkTheme()
        StatusStrip1 = New StatusStrip()
        ToolStripStatusLabel1 = New ToolStripStatusLabel()
        ToolStripStatusLabel2 = New ToolStripStatusLabel()
        ToolStripStatusLabelRightWorkspace = New ToolStripStatusLabel()
        ToolStripStatusLabelRightTraffic = New ToolStripStatusLabel()
        CType(WebView21, ComponentModel.ISupportInitialize).BeginInit()
        StatusStrip1.SuspendLayout()
        SuspendLayout()
        ' 
        ' WebView21
        ' 
        WebView21.AllowExternalDrop = True
        WebView21.CreationProperties = Nothing
        WebView21.DefaultBackgroundColor = Color.FromArgb(CByte(248), CByte(248), CByte(248))
        WebView21.Dock = DockStyle.Fill
        WebView21.Location = New Point(0, 0)
        WebView21.Name = "WebView21"
        WebView21.Size = New Size(1176, 667)
        WebView21.TabIndex = 0
        WebView21.ZoomFactor = 1R
        ' 
        ' VisualStudioToolStripExtender1
        ' 
        VisualStudioToolStripExtender1.DefaultRenderer = Nothing
        ' 
        ' StatusStrip1
        ' 
        StatusStrip1.Items.AddRange(New ToolStripItem() {ToolStripStatusLabel1, ToolStripStatusLabel2, ToolStripStatusLabelRightWorkspace, ToolStripStatusLabelRightTraffic})
        StatusStrip1.Location = New Point(0, 667)
        StatusStrip1.Name = "StatusStrip1"
        StatusStrip1.ShowItemToolTips = True
        StatusStrip1.Size = New Size(1176, 22)
        StatusStrip1.TabIndex = 1
        StatusStrip1.Text = "StatusStrip1"
        ' 
        ' ToolStripStatusLabel1
        ' 
        ToolStripStatusLabel1.Name = "ToolStripStatusLabel1"
        ToolStripStatusLabel1.Size = New Size(68, 17)
        ToolStripStatusLabel1.Text = "正在连接…"
        ' 
        ' ToolStripStatusLabel2
        ' 
        ToolStripStatusLabel2.Name = "ToolStripStatusLabel2"
        ToolStripStatusLabel2.Size = New Size(966, 17)
        ToolStripStatusLabel2.Spring = True
        ' 
        ' ToolStripStatusLabelRightWorkspace
        ' 
        ToolStripStatusLabelRightWorkspace.Name = "ToolStripStatusLabelRightWorkspace"
        ToolStripStatusLabelRightWorkspace.Size = New Size(59, 17)
        ToolStripStatusLabelRightWorkspace.Text = "无工作区"
        ' 
        ' ToolStripStatusLabelRightTraffic
        ' 
        ToolStripStatusLabelRightTraffic.Name = "ToolStripStatusLabelRightTraffic"
        ToolStripStatusLabelRightTraffic.Size = New Size(68, 17)
        ToolStripStatusLabelRightTraffic.Text = "0 ctx · 0↑ 0↓"
        ' 
        ' FormMain
        ' 
        AutoScaleDimensions = New SizeF(7F, 15F)
        AutoScaleMode = AutoScaleMode.Font
        BackColor = Color.FromArgb(CByte(248), CByte(248), CByte(248))
        ClientSize = New Size(1176, 689)
        Controls.Add(WebView21)
        Controls.Add(StatusStrip1)
        Icon = CType(resources.GetObject("$this.Icon"), Icon)
        MinimumSize = New Size(1024, 680)
        Name = "FormMain"
        StartPosition = FormStartPosition.CenterScreen
        Text = "Harness · LLM Agent 工作台"
        CType(WebView21, ComponentModel.ISupportInitialize).EndInit()
        StatusStrip1.ResumeLayout(False)
        StatusStrip1.PerformLayout()
        ResumeLayout(False)
        PerformLayout()
    End Sub

    Friend WithEvents WebView21 As Microsoft.Web.WebView2.WinForms.WebView2
    Friend WithEvents VisualStudioToolStripExtender1 As Microsoft.VisualStudio.WinForms.Docking.VisualStudioToolStripExtender
    Friend WithEvents VS2015LightTheme1 As ThemeVS2015.VS2015LightTheme
    Friend WithEvents VS2015BlueTheme1 As ThemeVS2015.VS2015BlueTheme
    Friend WithEvents VS2015DarkTheme1 As ThemeVS2015.VS2015DarkTheme
    Friend WithEvents StatusStrip1 As StatusStrip
    Friend WithEvents ToolStripStatusLabel1 As ToolStripStatusLabel
    Friend WithEvents ToolStripStatusLabel2 As ToolStripStatusLabel
    Friend WithEvents ToolStripStatusLabelRightWorkspace As ToolStripStatusLabel
    Friend WithEvents ToolStripStatusLabelRightTraffic As ToolStripStatusLabel

End Class
