Imports System.IO
Imports System.Text
Imports Ollama

''' <summary>
''' llm.ini 的定位与读写。
''' 
''' 查找顺序：
''' 
''' 1. <c>%LOCALAPPDATA%\AthenaDesktop\llm.ini</c> —— 与 AthenaDesktop 共用同一份
'''    模型配置，工作台默认用它，方便直接沿用已经配好的 key / model。
''' 2. <c>%LOCALAPPDATA%\HarnessDev\llm.ini</c> —— 工作台自己的默认配置
'''    （<see cref="LLMConfig.LoadDefault"/> 的落点），仅在上一份不存在时使用。
''' 
''' 注意：本项目 ProductName 是 HarnessDev，因此 <see cref="LLMConfig.LoadDefault"/>
''' 永远不会读到 AthenaDesktop 的那份，必须在这里显式给路径。
''' </summary>
Public Class LlmConfigStore

    ''' <summary>与 AthenaDesktop 共享的配置目录名。</summary>
    Public Const SharedProduct As String = "AthenaDesktop"

    ''' <summary>AthenaDesktop 的 llm.ini 路径（可能与工作台共享）。</summary>
    Public Shared Function SharedConfigPath() As String
        Return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            SharedProduct,
            "llm.ini")
    End Function

    ''' <summary>工作台自身的 llm.ini 路径。</summary>
    Public Shared Function WorkbenchConfigPath() As String
        Return Path.Combine(App.ProductProgramData, "llm.ini")
    End Function

    ''' <summary>
    ''' 当前生效的配置文件：AthenaDesktop 的那份存在就用它，否则用工作台自己的。
    ''' </summary>
    Public ReadOnly Property ActiveFile As String
        Get
            Dim sharedFile As String = SharedConfigPath()

            If IO.File.Exists(sharedFile) Then
                Return sharedFile
            End If

            Return WorkbenchConfigPath()
        End Get
    End Property

    ''' <summary>
    ''' 读取当前生效配置。文件缺失或内容损坏时返回一个空配置对象，
    ''' 让界面仍能启动并由用户填写（而不是直接抛异常白屏）。
    ''' </summary>
    Public Function Load() As LLMConfig
        Dim file As String = ActiveFile

        If Not IO.File.Exists(file) Then
            Return New LLMConfig()
        End If

        Try
            Dim config As LLMConfig = LLMConfig.Load(file)

            If config Is Nothing Then
                Return New LLMConfig()
            End If

            Return config
        Catch ex As Exception
            Call Console.Error.WriteLine($"[llm.ini] '{file}' 读取失败: {ex.Message}")
            Return New LLMConfig()
        End Try
    End Function

    ''' <summary>
    ''' 保存配置。<paramref name="target"/> 为空时写回当前生效文件。
    ''' </summary>
    ''' <returns>实际写入的文件路径。</returns>
    Public Function Save(config As LLMConfig, Optional target As String = Nothing) As String
        If config Is Nothing Then
            Throw New ArgumentNullException(NameOf(config))
        End If

        Dim file As String = If(String.IsNullOrWhiteSpace(target), ActiveFile, Path.GetFullPath(target))
        Dim folder As String = Path.GetDirectoryName(file)

        If Not String.IsNullOrEmpty(folder) AndAlso Not Directory.Exists(folder) Then
            Call Directory.CreateDirectory(folder)
        End If

        Call config.Save(file)

        Return file
    End Function

    ''' <summary>
    ''' 供界面展示的配置快照：密钥只返回掩码，绝不把明文 key 送进页面。
    ''' </summary>
    Public Function Snapshot(Optional config As LLMConfig = Nothing) As Object
        Dim current As LLMConfig = If(config, Load())

        Return New With {
            .activeFile = ActiveFile,
            .sharedFile = SharedConfigPath(),
            .workbenchFile = WorkbenchConfigPath(),
            .sharedExists = IO.File.Exists(SharedConfigPath()),
            .provider = If(current.provider, ""),
            .model = If(current.model, ""),
            .apiKey = Mask(If(current.key, "")),
            .hasApiKey = Not String.IsNullOrWhiteSpace(current.key),
            .endpoint = EndpointOf(If(current.provider, "")),
            .summaryProvider = If(current.summary_provider, ""),
            .summaryModel = If(current.summary_model, ""),
            .summaryApiKey = Mask(If(current.summary_key, "")),
            .hasSummaryModel = current.HasSummaryModel,
            .hasSummaryKey = Not String.IsNullOrWhiteSpace(current.summary_key)
        }
    End Function

    ''' <summary>把 key 折成 <c>sk-786…4288</c> 这样的掩码。</summary>
    Public Shared Function Mask(key As String) As String
        If String.IsNullOrEmpty(key) Then
            Return ""
        End If

        If key.Length <= 10 Then
            Return New String("*"c, key.Length)
        End If

        Return key.Substring(0, 6) & New String("*"c, Math.Min(8, key.Length - 10)) & key.Substring(key.Length - 4)
    End Function

    ''' <summary>把 <c>openai://api.deepseek.com</c> 里的主机部分取出来展示。</summary>
    Public Shared Function EndpointOf(provider As String) As String
        If String.IsNullOrWhiteSpace(provider) Then
            Return ""
        End If

        Dim text As String = provider.Trim()
        Dim idx As Integer = text.IndexOf("://", StringComparison.Ordinal)

        If idx >= 0 Then
            Return text.Substring(idx + 3).Trim("/"c)
        End If

        Return text
    End Function

End Class
