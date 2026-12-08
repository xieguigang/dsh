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
        WebView21 = New Microsoft.Web.WebView2.WinForms.WebView2()
        VisualStudioToolStripExtender1 = New Microsoft.VisualStudio.WinForms.Docking.VisualStudioToolStripExtender(components)
        VS2015LightTheme1 = New ThemeVS2015.VS2015LightTheme()
        VS2015BlueTheme1 = New ThemeVS2015.VS2015BlueTheme()
        VS2015DarkTheme1 = New ThemeVS2015.VS2015DarkTheme()
        StatusStrip1 = New StatusStrip()
        CType(WebView21, ComponentModel.ISupportInitialize).BeginInit()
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
        WebView21.Size = New Size(1360, 838)
        WebView21.TabIndex = 0
        WebView21.ZoomFactor = 1R
        ' 
        ' VisualStudioToolStripExtender1
        ' 
        VisualStudioToolStripExtender1.DefaultRenderer = Nothing
        ' 
        ' StatusStrip1
        ' 
        StatusStrip1.Location = New Point(0, 838)
        StatusStrip1.Name = "StatusStrip1"
        StatusStrip1.Size = New Size(1360, 22)
        StatusStrip1.TabIndex = 1
        StatusStrip1.Text = "StatusStrip1"
        ' 
        ' FormMain
        ' 
        AutoScaleDimensions = New SizeF(7F, 15F)
        AutoScaleMode = AutoScaleMode.Font
        BackColor = Color.FromArgb(CByte(248), CByte(248), CByte(248))
        ClientSize = New Size(1360, 860)
        Controls.Add(WebView21)
        Controls.Add(StatusStrip1)
        MinimumSize = New Size(1024, 680)
        Name = "FormMain"
        StartPosition = FormStartPosition.CenterScreen
        Text = "Harness · LLM Agent 工作台"
        CType(WebView21, ComponentModel.ISupportInitialize).EndInit()
        ResumeLayout(False)
        PerformLayout()
    End Sub

    Friend WithEvents WebView21 As Microsoft.Web.WebView2.WinForms.WebView2
    Friend WithEvents VisualStudioToolStripExtender1 As Microsoft.VisualStudio.WinForms.Docking.VisualStudioToolStripExtender
    Friend WithEvents VS2015LightTheme1 As ThemeVS2015.VS2015LightTheme
    Friend WithEvents VS2015BlueTheme1 As ThemeVS2015.VS2015BlueTheme
    Friend WithEvents VS2015DarkTheme1 As ThemeVS2015.VS2015DarkTheme
    Friend WithEvents StatusStrip1 As StatusStrip

End Class
