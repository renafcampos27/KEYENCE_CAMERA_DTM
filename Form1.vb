Imports Keyence.AutoID.SDK
Imports System.IO
Imports System.Text
Imports System.Runtime.InteropServices

Public Class Form1

    <DllImport("user32.dll", ExactSpelling:=True)>
    Private Shared Function GetForegroundWindow() As IntPtr
    End Function

    <DllImport("user32.dll", ExactSpelling:=True)>
    Private Shared Function GetWindowThreadProcessId(hWnd As IntPtr,
                                                     ByRef processId As UInteger) As UInteger
    End Function

    <DllImport("user32.dll", EntryPoint:="GetWindowTextW",
               CharSet:=CharSet.Unicode, ExactSpelling:=True)>
    Private Shared Function GetWindowText(hWnd As IntPtr, text As StringBuilder,
                                          maxCount As Integer) As Integer
    End Function

    Private Enum CameraState
        Disconnected
        Connecting
        SynchronizingOff
        TurningOff
        WaitingOffDelay
        TurningOn
        WaitingForRead
        ProcessingRead
        Recovering
        Closing
    End Enum

    Private Enum CommandOutcome
        Success
        ExplicitFailure
        NoResponse
        UnexpectedResponse
        ExceptionThrown
    End Enum

    Private m_worker As KeyenceWorker
    Private m_searcher As ReaderSearcher = New ReaderSearcher()
    Private m_nicList As List(Of NicSearchResult) = New List(Of NicSearchResult)()

    Private LastValue As String = String.Empty
    Private LastDtmDispatchAt As Long
    Private LastDtmTargetWindow As IntPtr
    Private LastDtmTargetProcessId As UInteger
    Private DtmDuplicateWindowMs As Integer = 2000

    Private SearchActive As Boolean = False
    Private SearchGeneration As Integer = 0
    Private SearchStartedAt As Long
    Private Const ReaderSearchTimeoutMs As Integer = 5000
    Private DtmTargetProcess As String = String.Empty
    Private DtmTargetWindowTitle As String = String.Empty
    Private TransferInProgress As Boolean = False

    Private Const DefaultNetworkCardIP As String = "192.168.100.99"
    Private Const DefaultKeyenceReaderIP As String = "192.168.100.100"

    Private Const MinimumDtmLength As Integer = 27
    Private Const MainTimerIntervalMs As Integer = 50
    Private Const InitialCommandDelayMs As Integer = 250
    Private Const TriggerOffDelayMs As Integer = 500
    Private Const ReconnectDelayMs As Integer = 1000
    Private Const LongReconnectDelayMs As Integer = 5000
    Private Const MaxLonResyncAttempts As Integer = 2
    Private Const WorkerStallWarningMs As Integer = 15000
    Private Const HeartbeatTimeoutMs As Integer = 20000
    Private Const HeartbeatToken As String = "HeartBeat"
    Private Const ShutdownTimeoutMs As Integer = 5000

    Private CurrentState As CameraState = CameraState.Disconnected
    Private NextActionAt As DateTime = DateTime.MinValue
    Private ReaderConnected As Boolean = False
    Private CommandInProgress As Boolean = False
    Private ClosingApplication As Boolean = False
    Private RecoveryAttempt As Integer = 0
    Private LonResyncAttempt As Integer = 0
    Private PendingReadData As String = String.Empty
    Private WorkerRequestAt As DateTime = DateTime.MinValue
    Private WorkerStallReported As Boolean = False
    Private HeartbeatRequired As Boolean = False
    Private HeartbeatSeen As Boolean = False
    Private LastReaderActivityAt As Long
    Private ShutdownStartedAt As Long
    Private AllowFinalClose As Boolean = False

    ' Each TCP connection gets a new generation number. Data from an old
    ' connection is ignored after reconnecting.
    Private ReaderGeneration As Integer = 0

    Private Const MaxLogFileBytes As Long = 5L * 1024L * 1024L
    Private Const LogArchiveCount As Integer = 3
    Private Const MaxLogMessageChars As Integer = 65536
    Private Shared ReadOnly LogWriteGate As New Object()
    Private Shared ReadOnly LogEncoding As New UTF8Encoding(False)

    Private ReadOnly LogFilePath As String =
        Path.Combine(Application.StartupPath, "KeyenceTrigger.log")

    Private Sub Form1_Load(
        sender As Object,
        e As EventArgs
    ) Handles MyBase.Load

        Try
            DataText.MaxLength = 32767

            Dim duplicateSetting As String =
                System.Configuration.ConfigurationManager.AppSettings("DtmDuplicateWindowMs")
            Dim duplicateMs As Integer
            If Not String.IsNullOrWhiteSpace(duplicateSetting) Then
                If Integer.TryParse(duplicateSetting, duplicateMs) AndAlso
                   duplicateMs >= 0 AndAlso duplicateMs <= 60000 Then
                    DtmDuplicateWindowMs = duplicateMs
                Else
                    LogStatus("WARNING: invalid DtmDuplicateWindowMs; using 2000 ms.")
                End If
            End If
            CheckBox1.Text = "Block rapid duplicate DTM (" +
                             DtmDuplicateWindowMs.ToString() + " ms)"

            DtmTargetProcess = If(
                System.Configuration.ConfigurationManager.AppSettings("DtmTargetProcess"),
                String.Empty).Trim()
            DtmTargetWindowTitle = If(
                System.Configuration.ConfigurationManager.AppSettings("DtmTargetWindowTitle"),
                String.Empty).Trim()

            If String.IsNullOrWhiteSpace(DtmTargetProcess) OrElse
               String.IsNullOrWhiteSpace(DtmTargetWindowTitle) Then
                LogStatus("WARNING: DTM transfer disabled until target process and exact window title are configured.")
            End If

            ' Opt in only after the reader's 5-second heartbeat is verified.
            ' Native HeartBeat is filtered even when supervision is disabled.
            Dim setting As String =
                System.Configuration.ConfigurationManager.AppSettings("KeyenceHeartbeatRequired")
            If Not String.IsNullOrWhiteSpace(setting) AndAlso
               Not Boolean.TryParse(setting, HeartbeatRequired) Then
                Throw New InvalidOperationException("Invalid KeyenceHeartbeatRequired setting.")
            End If

            m_worker = New KeyenceWorker(
                Sub(action As Action)
                    ' Shutdown completion must still reach the UI while closing.
                    If Me.IsDisposed OrElse Not Me.IsHandleCreated Then Return

                    Try
                        Me.BeginInvoke(action)
                    Catch ex As InvalidOperationException
                        ' Form is closing.
                    End Try
                End Sub
            )
            AddHandler m_worker.OperationCompleted, AddressOf WorkerOperationCompleted
            AddHandler m_worker.TextReceived, AddressOf ReceivedDataWrite
            AddHandler m_worker.DiagnosticCompleted, AddressOf WorkerDiagnosticCompleted
            AddHandler m_worker.WorkerFault, AddressOf WorkerFaultReported

            ' Identify the exact executable instance, including older builds.
            Dim appVersion As String = Me.GetType().Assembly.GetName().Version.ToString()
            Dim buildId As String =
                Me.GetType().Assembly.ManifestModule.ModuleVersionId.ToString("N")

            Me.Text = "FirstStepApp v" + appVersion +
                      " | build " + buildId.Substring(0, 8).ToUpperInvariant()

            LogStatus("APP START | version=" + appVersion +
                      " | buildId=" + buildId +
                      " | exe=" + Application.ExecutablePath)

            Timer1.Stop()
            Timer1.Interval = MainTimerIntervalMs

            Timer1.Start()
            LoadNetworkCards()

            If NICcomboBox.SelectedItem IsNot Nothing AndAlso
               NICcomboBox.SelectedItem.ToString() = DefaultNetworkCardIP Then

                SchBtn.PerformClick()
            Else
                LogStatus("Default network card not found: " + DefaultNetworkCardIP +
                          ". Select a network card or press Search to refresh.")
            End If

        Catch ex As Exception
            LogStatus("Application startup error: " + ex.Message)
        End Try

    End Sub

    Private Sub LoadNetworkCards()

        Dim previousIp As String = If(NICcomboBox.SelectedItem Is Nothing,
                                      String.Empty, NICcomboBox.SelectedItem.ToString())

        NICcomboBox.Items.Clear()
        m_nicList = New List(Of NicSearchResult)()
        m_nicList = m_searcher.ListUpNic()

        If m_nicList Is Nothing OrElse m_nicList.Count = 0 Then
            LogStatus("No network cards found. Press Search to refresh.")
            Return
        End If

        Dim defaultIndex As Integer = -1
        Dim previousIndex As Integer = -1

        For i As Integer = 0 To m_nicList.Count - 1
            NICcomboBox.Items.Add(m_nicList(i).NicIpAddr)

            If m_nicList(i).NicIpAddr = DefaultNetworkCardIP Then defaultIndex = i
            If m_nicList(i).NicIpAddr = previousIp Then previousIndex = i
        Next

        If previousIndex >= 0 Then
            NICcomboBox.SelectedIndex = previousIndex
        ElseIf defaultIndex >= 0 Then
            NICcomboBox.SelectedIndex = defaultIndex
        Else
            NICcomboBox.SelectedIndex = 0
        End If

    End Sub

    Private Sub SchBtn_Click(
        sender As Object,
        e As EventArgs
    ) Handles SchBtn.Click

        If ClosingApplication OrElse SearchActive OrElse SctBtn.Checked OrElse
           CurrentState <> CameraState.Disconnected Then Return

        NICcomboBox.Enabled = False
        SchBtn.Enabled = False
        SctBtn.Enabled = False
        comboBox1.Enabled = False
        comboBox1.Items.Clear()

        Try
            ' Never overlap searches, including a previous SDK Stop failure.
            If m_searcher.IsSearching Then m_searcher.Stop()
            If m_searcher.IsSearching Then
                Throw New InvalidOperationException("Previous reader search is still running.")
            End If

            ' Refresh NICs so a cable/adapter added after startup can be found.
            LoadNetworkCards()
            If m_nicList Is Nothing OrElse
               NICcomboBox.SelectedIndex < 0 OrElse
               NICcomboBox.SelectedIndex >= m_nicList.Count Then

                FinishReaderSearch("No valid network card selected.", False)
                Return
            End If

            m_searcher.SelectedNicSearchResult =
                m_nicList(NICcomboBox.SelectedIndex)

            SearchGeneration += 1
            Dim thisSearch As Integer = SearchGeneration
            SearchStartedAt = Stopwatch.GetTimestamp()
            SearchActive = True

            LogStatus("Searching for Keyence reader (5 s timeout)...")
            m_searcher.Start(
                Sub(result As ReaderSearchResult) ReaderDetectedAction(result, thisSearch)
            )

        Catch ex As Exception
            FinishReaderSearch("Reader search error: " + ex.Message, False)
        End Try

    End Sub

    Private Sub ReaderDetectedAction(result As ReaderSearchResult, generation As Integer)

        If result Is Nothing OrElse Not IsHandleCreated OrElse IsDisposed Then Return

        Try
            BeginInvoke(
                New Action(Of String, Integer)(AddressOf SearchListUp),
                result.IpAddress, generation
            )
        Catch ex As InvalidOperationException
            ' Form is closing.
        End Try

    End Sub

    Private Sub SearchListUp(ipAddress As String, generation As Integer)

        If ClosingApplication OrElse Not SearchActive OrElse
           generation <> SearchGeneration OrElse
           CurrentState <> CameraState.Disconnected Then Return

        If ElapsedMilliseconds(SearchStartedAt) >= ReaderSearchTimeoutMs Then
            FinishReaderSearch("Reader search timed out.", False)
            Return
        End If

        If String.IsNullOrWhiteSpace(ipAddress) Then Return

        Dim cleanIp As String = ipAddress.Trim()

        If Not comboBox1.Items.Contains(cleanIp) Then
            comboBox1.Items.Add(cleanIp)
        End If

        If cleanIp = DefaultKeyenceReaderIP Then
            comboBox1.SelectedItem = cleanIp
            FinishReaderSearch("Default Keyence reader found: " + cleanIp, True)
        End If

    End Sub

    Private Sub FinishReaderSearch(message As String, autoConnect As Boolean)

        ' Invalidate pending callbacks BEFORE calling SDK Stop.
        SearchActive = False
        SearchGeneration += 1
        Dim stopped As Boolean = False

        Try
            If m_searcher.IsSearching Then m_searcher.Stop()
            stopped = Not m_searcher.IsSearching
        Catch ex As Exception
            LogStatus("Reader search stop failed: " + ex.Message)
        End Try

        If ClosingApplication OrElse CurrentState <> CameraState.Disconnected Then Return

        NICcomboBox.Enabled = True
        SchBtn.Enabled = True
        comboBox1.Enabled = True
        SctBtn.Enabled = stopped AndAlso comboBox1.Items.Count > 0

        If comboBox1.SelectedIndex < 0 AndAlso comboBox1.Items.Count > 0 Then
            comboBox1.SelectedIndex = 0
        End If

        LogStatus(message + " Readers found: " + comboBox1.Items.Count.ToString() +
                  If(stopped, ".", ". Search stop not confirmed; press Search to retry."))

        ' Preserve automatic connection ONLY for the known production IP.
        ' Other detected readers require an explicit ReaderSelect click.
        If stopped AndAlso autoConnect AndAlso
           comboBox1.SelectedItem IsNot Nothing AndAlso
           comboBox1.SelectedItem.ToString() = DefaultKeyenceReaderIP AndAlso
           Not SctBtn.Checked Then SctBtn.Checked = True

    End Sub

    Private Sub SctBtn_CheckedChanged(
        sender As Object,
        e As EventArgs
    ) Handles SctBtn.CheckedChanged

        If ClosingApplication Then Return

        If SctBtn.Checked Then
            If SearchActive OrElse CurrentState <> CameraState.Disconnected Then Return
            If comboBox1.SelectedItem Is Nothing Then
                SctBtn.Checked = False
                Return
            End If

            ConnectReader(comboBox1.SelectedItem.ToString())
        Else
            CurrentState = CameraState.Disconnected
            ReaderConnected = False
            NextActionAt = DateTime.MinValue

            CommandInProgress = False
            PendingReadData = String.Empty
            HeartbeatSeen = False
            InvalidateReaderGeneration()
            If m_worker IsNot Nothing Then
                If Not m_worker.TryDisconnect(ReaderGeneration, True) Then
                    LogStatus("WARNING: reader disconnect/LOFF could not be queued.")
                End If
            End If

            NICcomboBox.Enabled = True
            SchBtn.Enabled = True
            comboBox1.Enabled = True
            TgrBtn.Enabled = False

            LogStatus("Reader disconnect requested by user; waiting for worker.")
        End If

    End Sub

    Private Sub ConnectReader(ipAddress As String)

        If ClosingApplication Then Return

        CurrentState = CameraState.Connecting
        NICcomboBox.Enabled = False
        SchBtn.Enabled = False
        comboBox1.Enabled = False
        CommandInProgress = False
        ReaderConnected = False
        LonResyncAttempt = 0
        PendingReadData = String.Empty
        HeartbeatSeen = False
        LastReaderActivityAt = Stopwatch.GetTimestamp()
        WorkerRequestAt = DateTime.Now
        WorkerStallReported = False

        InvalidateReaderGeneration()

        If m_worker Is Nothing OrElse
           Not m_worker.TryConnect(ipAddress.Trim(), ReaderGeneration) Then
            StartRecovery("Reader connection could not be queued")
        Else
            LogStatus("Connecting reader on worker: " + ipAddress.Trim())
        End If

    End Sub



    Private Sub ReceivedDataWrite(generation As Integer, receivedData As String)

        If ClosingApplication Then Return
        If generation <> ReaderGeneration Then
            SafeWriteLog("Stale callback ignored from an old reader session.")
            Return
        End If

        Dim cleanData As String = NormalizeReaderData(receivedData)
        If String.IsNullOrWhiteSpace(cleanData) Then Return

        ' Native heartbeat is data-channel liveness, never a read result.
        ' Data transmission can also restart the reader's heartbeat interval.
        LastReaderActivityAt = Stopwatch.GetTimestamp()

        If String.Equals(cleanData, HeartbeatToken, StringComparison.Ordinal) Then
            If Not HeartbeatSeen Then
                HeartbeatSeen = True
                LogStatus(If(HeartbeatRequired,
                             "First Keyence heartbeat received; supervision active.",
                             "Keyence heartbeat received; supervision disabled by configuration."))
            End If
            Return
        End If

        Dim upperData As String = cleanData.ToUpperInvariant()

        If IsCommandResponse(upperData) OrElse IsDiagnosticResponse(upperData) Then
            LogStatus("Command/diagnostic response on data channel: " + cleanData)
            Return
        End If

        If CurrentState <> CameraState.WaitingForRead Then
            LogStatus("Reader data ignored while state is " +
                      CurrentState.ToString() + ": " + cleanData)
            Return
        End If

        CurrentState = CameraState.ProcessingRead
        NextActionAt = DateTime.MinValue
        PendingReadData = cleanData

        ' LOFF is completed on the worker BEFORE any browser SendKeys.
        If Not QueueTriggerCommand("LOFF", "AfterRead") Then
            StartRecovery("Unable to queue LOFF after reader response")
        End If

    End Sub

    Private Sub TgrBtn_Click(
        sender As Object,
        e As EventArgs
    ) Handles TgrBtn.Click

        If ClosingApplication Then Return

        If Not ReaderConnected Then
            StartRecovery("Manual reconnect request")
            Return
        End If

        If CommandInProgress OrElse CurrentState = CameraState.ProcessingRead Then
            LogStatus("Manual trigger request ignored: read cycle or command already pending.")
            Return
        End If

        ' Manual trigger request is always a complete resynchronization.
        ' We never send a blind second LON.
        LonResyncAttempt = 0
        CurrentState = CameraState.SynchronizingOff
        NextActionAt = DateTime.Now
        LogStatus("Manual trigger resynchronization requested.")

    End Sub

    Private Sub Timer1_Tick(
        sender As Object,
        e As EventArgs
    ) Handles Timer1.Tick

        If ClosingApplication Then
            If Not AllowFinalClose AndAlso
               ElapsedMilliseconds(ShutdownStartedAt) >= ShutdownTimeoutMs Then

                LogStatus("WARNING: shutdown timeout; LOFF/cleanup not confirmed.")
                FinishClosing()
            End If
            Return
        End If

        If SearchActive AndAlso
           ElapsedMilliseconds(SearchStartedAt) >= ReaderSearchTimeoutMs Then

            FinishReaderSearch("Reader search timed out.", False)
            Return
        End If

        If CurrentState = CameraState.Connecting OrElse CommandInProgress Then
            If Not WorkerStallReported AndAlso
               WorkerRequestAt <> DateTime.MinValue AndAlso
               (DateTime.Now - WorkerRequestAt).TotalMilliseconds >= WorkerStallWarningMs Then

                WorkerStallReported = True
                LogStatus("WARNING: Keyence SDK worker has not completed the current " +
                          "operation in 15 seconds; no overlapping command will be sent.")
            End If
            Return
        End If

        Try
            Select Case CurrentState
                Case CameraState.SynchronizingOff
                    If Not IsActionDue() Then Return

                    If QueueTriggerCommand("LOFF", "SyncOff") Then
                        CurrentState = CameraState.TurningOff
                    Else
                        StartRecovery("Unable to queue synchronization LOFF")
                    End If

                Case CameraState.WaitingOffDelay
                    If Not IsActionDue() Then Return

                    If QueueTriggerCommand("LON", "StartRead") Then
                        CurrentState = CameraState.TurningOn
                    Else
                        StartRecovery("Unable to queue LON")
                    End If

                Case CameraState.Recovering
                    If Not IsActionDue() Then Return
                    AttemptReconnect()

                Case CameraState.WaitingForRead
                    ' Monitor communication only, not the absence of a label.
                    If HeartbeatRequired AndAlso
                       ElapsedMilliseconds(LastReaderActivityAt) >= HeartbeatTimeoutMs Then

                        StartRecovery("No Keyence heartbeat/data for 20 seconds")
                    End If

                Case Else
                    ' No read timeout or periodic LON/LOFF.
            End Select
        Catch ex As Exception
            LogStatus("State machine error: " + ex.Message)
            StartRecovery("Unhandled state machine exception")
        End Try

    End Sub

    Private Sub WorkerOperationCompleted(result As KeyenceWorker.OperationResult)

        If result.Kind = KeyenceWorker.OperationKind.Shutdown Then
            If ClosingApplication AndAlso Not AllowFinalClose Then
                ReportStopResult(result, "Shutdown")
                FinishClosing()
            End If
            Return
        End If

        If ClosingApplication OrElse result.Generation <> ReaderGeneration Then Return

        If result.Kind = KeyenceWorker.OperationKind.Disconnect Then
            If result.Purpose = "UserDisconnect" Then ReportStopResult(result, "Disconnect")
            Return
        End If

        If result.Kind = KeyenceWorker.OperationKind.Connect Then
            WorkerRequestAt = DateTime.MinValue
            WorkerStallReported = False

            If result.Failure IsNot Nothing Then
                StartRecovery("Connect failed: " + result.Failure.Message)
                Return
            End If

            ReaderConnected = True
            LastReaderActivityAt = Stopwatch.GetTimestamp()
            HeartbeatSeen = False
            LogStatus(If(HeartbeatRequired,
                         "Keyence heartbeat supervision active (20 s).",
                         "Keyence heartbeat supervision disabled; HeartBeat messages still filtered."))

            ' A TCP connection alone does not prove that reading recovered.
            NICcomboBox.Enabled = False
            SchBtn.Enabled = False
            comboBox1.Enabled = False
            SctBtn.Enabled = True
            TgrBtn.Enabled = True

            CurrentState = CameraState.SynchronizingOff
            NextActionAt = DateTime.Now.AddMilliseconds(InitialCommandDelayMs)
            LogStatus("Reader connected on worker. Trigger synchronization scheduled.")
            Return
        End If

        If result.Kind <> KeyenceWorker.OperationKind.Command Then Return

        CommandInProgress = False
        WorkerRequestAt = DateTime.MinValue
        WorkerStallReported = False

        Dim outcome As CommandOutcome = CommandOutcome.ExceptionThrown

        If result.Failure Is Nothing Then
            outcome = ClassifyCommandResponse(NormalizeReaderData(result.Response))
            LogStatus(result.Purpose + " " +
                      If(result.Purpose = "StartRead", "LON", "LOFF") +
                      " -> " + outcome.ToString() +
                      FormatCommandResponse(NormalizeReaderData(result.Response)))
        Else
            LogStatus(result.Purpose + " SDK exception: " + result.Failure.Message)
        End If

        Select Case result.Purpose
            Case "SyncOff"
                If CurrentState <> CameraState.TurningOff Then Return

                If outcome = CommandOutcome.ExceptionThrown OrElse
                   outcome = CommandOutcome.UnexpectedResponse Then
                    StartRecovery("LOFF exception or unexpected response during synchronization")
                    Return
                End If

                If outcome = CommandOutcome.NoResponse OrElse
                   outcome = CommandOutcome.ExplicitFailure Then
                    LogStatus("LOFF OFF state not independently confirmed.")
                End If

                ScheduleTriggerOnAfterOffDelay()

            Case "AfterRead"
                If CurrentState <> CameraState.ProcessingRead Then Return

                CompleteReaderCycle(outcome)

            Case "StartRead"
                If CurrentState <> CameraState.TurningOn Then Return

                Select Case outcome
                    Case CommandOutcome.Success
                        CurrentState = CameraState.WaitingForRead
                        NextActionAt = DateTime.MinValue
                        LonResyncAttempt = 0
                        LogStatus("LON accepted by reader; waiting for a label.")

                    Case CommandOutcome.NoResponse
                        ' A disabled trigger acknowledgement is normal on some readers.
                        ' Do not delay the read cycle with diagnostic commands.
                        CurrentState = CameraState.WaitingForRead
                        NextActionAt = DateTime.MinValue
                        LonResyncAttempt = 0
                        LogStatus("LON sent without acknowledgement; trigger state UNCONFIRMED.")

                    Case CommandOutcome.ExplicitFailure,
                         CommandOutcome.UnexpectedResponse

                        LonResyncAttempt += 1
                        ' One diagnostic snapshot per failed LON retry sequence.
                        If LonResyncAttempt = 1 Then
                            LogReaderDiagnostics("LON rejected or unexpected response")
                        End If

                        If LonResyncAttempt <= MaxLonResyncAttempts Then
                            CurrentState = CameraState.SynchronizingOff
                            NextActionAt = DateTime.Now.AddMilliseconds(250)
                            LogStatus("LON not confirmed; resynchronizing OFF before retry " +
                                      LonResyncAttempt.ToString() + ".")
                        Else
                            StartRecovery("LON not confirmed after resynchronization")
                        End If

                    Case CommandOutcome.ExceptionThrown
                        StartRecovery("LON communication exception")
                End Select
        End Select

    End Sub

    Private Sub CompleteReaderCycle(loffOutcome As CommandOutcome)

        Dim cycleGeneration As Integer = ReaderGeneration
        Dim cleanData As String = PendingReadData
        PendingReadData = String.Empty
        Dim upperData As String = cleanData.ToUpperInvariant()
        Dim readConfirmed As Boolean = IsValidDtm(cleanData) OrElse
            upperData = "ERROR" OrElse upperData = "4552524F52"

        Try
            If IsValidDtm(cleanData) Then
                LogStatus("Valid DTM received: " + cleanData)
                EnviarComoTeclado(cleanData)
            ElseIf upperData = "ERROR" OrElse upperData = "4552524F52" Then
                LogStatus("Reader returned ERROR.")
            Else
                LogStatus("Invalid reader data ignored: " + cleanData)
            End If
        Catch ex As Exception
            LogStatus("Web transfer error: " + ex.Message)
        End Try

        ' SendWait can pump UI messages. Never revive a disconnected/closed session.
        If ClosingApplication OrElse cycleGeneration <> ReaderGeneration OrElse
           CurrentState <> CameraState.ProcessingRead Then Return

        If loffOutcome = CommandOutcome.ExceptionThrown OrElse
           loffOutcome = CommandOutcome.UnexpectedResponse Then

            StartRecovery("LOFF exception or unexpected response after reading")
        Else
            If loffOutcome = CommandOutcome.NoResponse OrElse
               loffOutcome = CommandOutcome.ExplicitFailure Then
                LogStatus("LOFF OFF state not independently confirmed; continuing normal cycle.")
            End If

            ' Actual read data (including ERROR) proves the read channel responded.
            ' Reset only after that cycle has completed without a fatal LOFF outcome.
            If readConfirmed AndAlso RecoveryAttempt > 0 Then
                RecoveryAttempt = 0
                LogStatus("Reader recovery verified by completed read cycle; retry counter reset.")
            End If

            ScheduleTriggerOnAfterOffDelay()
        End If

    End Sub

    Private Sub WorkerFaultReported(message As String)

        If ClosingApplication Then Return

        ReaderConnected = False
        CommandInProgress = False
        CurrentState = CameraState.Disconnected
        TgrBtn.Enabled = False
        LogStatus("FATAL: Keyence SDK worker stopped. Restart application. " + message)

    End Sub

    Private Sub WorkerDiagnosticCompleted(generation As Integer, lines As String())

        If ClosingApplication OrElse generation <> ReaderGeneration Then Return

        For Each line As String In lines
            LogStatus(line)
        Next

    End Sub

    Private Sub ScheduleTriggerOnAfterOffDelay()

        CurrentState = CameraState.WaitingOffDelay
        NextActionAt = DateTime.Now.AddMilliseconds(TriggerOffDelayMs)

        LogStatus(
            "OFF interval started. Next LON in " +
            TriggerOffDelayMs.ToString() + " ms."
        )

    End Sub

    Private Function IsActionDue() As Boolean
        Return NextActionAt = DateTime.MinValue OrElse DateTime.Now >= NextActionAt
    End Function

    Private Function QueueTriggerCommand(command As String, purpose As String) As Boolean

        If ClosingApplication OrElse Not ReaderConnected OrElse
           CommandInProgress OrElse m_worker Is Nothing Then Return False

        If Not m_worker.TryCommand(command, purpose, ReaderGeneration) Then Return False

        CommandInProgress = True
        WorkerRequestAt = DateTime.Now
        WorkerStallReported = False
        Return True

    End Function

    Private Function ClassifyCommandResponse(response As String) As CommandOutcome

        If String.IsNullOrWhiteSpace(response) Then
            ' Trigger command responses can be disabled in the reader.
            ' An empty response is therefore not automatically a command failure.
            Return CommandOutcome.NoResponse
        End If

        Dim normalized As String = response.Trim().ToUpperInvariant()

        If normalized = "4F4B" OrElse normalized = "OK" Then
            Return CommandOutcome.Success
        End If

        If normalized = "4552" OrElse
           normalized = "NG" OrElse normalized = "ER" Then
            Return CommandOutcome.ExplicitFailure
        End If

        ' Unexpected text is NOT a successful acknowledgement.
        Return CommandOutcome.UnexpectedResponse

    End Function

    Private Function IsCommandResponse(value As String) As Boolean

        If String.IsNullOrWhiteSpace(value) Then Return False

        Dim normalized As String = value.Trim().ToUpperInvariant()

        Return normalized = "4F4B" OrElse
               normalized = "4552" OrElse
               normalized = "NG" OrElse
               normalized = "OK" OrElse
               normalized = "ER"

    End Function

    Private Function IsDiagnosticResponse(value As String) As Boolean

        If String.IsNullOrWhiteSpace(value) Then Return False

        Dim normalized As String = value.Trim().ToUpperInvariant()

        ' These are structured diagnostic replies, not DTM read results.
        ' Do not use StartsWith("OK") or StartsWith("ER") here.
        Return normalized.StartsWith("OK,BUSYSTAT,", StringComparison.Ordinal) OrElse
               normalized.StartsWith("OK,ERRSTAT,", StringComparison.Ordinal) OrElse
               normalized.StartsWith("OK,RLOCK,", StringComparison.Ordinal) OrElse
               normalized.StartsWith("ER,BUSYSTAT,", StringComparison.Ordinal) OrElse
               normalized.StartsWith("ER,ERRSTAT,", StringComparison.Ordinal) OrElse
               normalized.StartsWith("ER,RLOCK,", StringComparison.Ordinal)

    End Function

    Private Sub LogReaderDiagnostics(reason As String)

        If ClosingApplication OrElse Not ReaderConnected OrElse
           m_worker Is Nothing Then Return

        If Not m_worker.TryDiagnostics(reason, ReaderGeneration) Then
            LogStatus("Unable to queue diagnostics: " + reason)
        End If

    End Sub

    Private Function FormatCommandResponse(response As String) As String

        If String.IsNullOrWhiteSpace(response) Then
            Return " (empty response)"
        End If

        Return " (response: " + response + ")"

    End Function

    Private Sub StartRecovery(reason As String)

        If ClosingApplication Then Return

        RecoveryAttempt += 1
        CurrentState = CameraState.Recovering
        ReaderConnected = False
        CommandInProgress = False
        LonResyncAttempt = 0
        PendingReadData = String.Empty
        WorkerRequestAt = DateTime.MinValue
        WorkerStallReported = False

        InvalidateReaderGeneration()

        ' Queue disconnect behind any in-flight command, without blocking UI.
        If m_worker IsNot Nothing Then m_worker.TryDisconnect(ReaderGeneration)

        Dim delayMs As Integer = ReconnectDelayMs
        If RecoveryAttempt > 5 Then delayMs = LongReconnectDelayMs

        NextActionAt = DateTime.Now.AddMilliseconds(delayMs)
        TgrBtn.Enabled = False

        LogStatus("Recovery scheduled in " + delayMs.ToString() +
                  " ms. Reason: " + reason +
                  ". Attempt: " + RecoveryAttempt.ToString())

    End Sub

    Private Sub AttemptReconnect()

        If ClosingApplication Then Return

        Dim readerIp As String = DefaultKeyenceReaderIP

        If comboBox1.SelectedItem IsNot Nothing Then
            readerIp = comboBox1.SelectedItem.ToString().Trim()
        End If

        CurrentState = CameraState.Connecting
        CommandInProgress = False
        ReaderConnected = False
        WorkerRequestAt = DateTime.Now
        WorkerStallReported = False
        InvalidateReaderGeneration()

        If m_worker Is Nothing OrElse
           Not m_worker.TryConnect(readerIp, ReaderGeneration) Then
            StartRecovery("Reconnect could not be queued")
            Return
        End If

        LogStatus("Reconnection queued on Keyence worker.")

    End Sub

    Private Sub InvalidateReaderGeneration()
        ReaderGeneration += 1
        If m_worker IsNot Nothing Then
            m_worker.SetRequestedGeneration(ReaderGeneration)
        End If
    End Sub



    Private Function NormalizeReaderData(value As String) As String

        If value Is Nothing Then Return String.Empty

        Dim normalized As String = value.Replace(vbCr, String.Empty)
        normalized = normalized.Replace(vbLf, String.Empty)
        normalized = normalized.Replace(ChrW(0), String.Empty)

        Return normalized.Trim()

    End Function

    Private Function IsValidDtm(value As String) As Boolean
        Return Not String.IsNullOrWhiteSpace(value) AndAlso value.Length >= MinimumDtmLength
    End Function

    ' Escape the SendKeys grammar in one pass; reject embedded control characters.
    Private Shared Function EscapeSendKeysText(value As String) As String
        Dim escaped As New StringBuilder(value.Length)
        For Each ch As Char In value
            If Char.IsControl(ch) Then
                Throw New ArgumentException("DTM contains an unsupported control character.")
            End If

            Select Case ch
                Case "+"c, "^"c, "%"c, "~"c, "("c, ")"c, "["c, "]"c, "{"c, "}"c
                    escaped.Append("{"c).Append(ch).Append("}"c)
                Case Else
                    escaped.Append(ch)
            End Select
        Next
        Return escaped.ToString()
    End Function

    ' Validate the foreground browser window, not the DOM/input field.
    ' Never change focus or send to an unconfigured target.
    Private Function TryGetDtmTarget(ByRef window As IntPtr,
                                     ByRef processId As UInteger) As Boolean
        window = IntPtr.Zero
        processId = 0

        If String.IsNullOrWhiteSpace(DtmTargetProcess) OrElse
           String.IsNullOrWhiteSpace(DtmTargetWindowTitle) Then Return False

        Dim foreground As IntPtr = GetForegroundWindow()
        If foreground = IntPtr.Zero Then Return False

        Dim pid As UInteger
        If GetWindowThreadProcessId(foreground, pid) = 0 OrElse
           pid = 0 OrElse pid > CUInt(Integer.MaxValue) Then Return False

        Try
            Using target As Process = Process.GetProcessById(CInt(pid))
                If Not String.Equals(target.ProcessName, DtmTargetProcess,
                                     StringComparison.OrdinalIgnoreCase) Then Return False
            End Using

            Dim title As New StringBuilder(1024)
            Dim length As Integer = GetWindowText(foreground, title, title.Capacity)
            If length <= 0 OrElse length >= title.Capacity - 1 Then Return False
            If Not String.Equals(title.ToString(), DtmTargetWindowTitle,
                                 StringComparison.Ordinal) Then Return False

            If GetForegroundWindow() <> foreground Then Return False
            window = foreground
            processId = pid
            Return True
        Catch ex As Exception
            ' A window/process can disappear between the Win32 calls.
            Return False
        End Try
    End Function

    Private Function SendToDtmTarget(keys As String, expectedWindow As IntPtr,
                                     expectedProcessId As UInteger,
                                     generation As Integer) As Boolean
        If ClosingApplication OrElse generation <> ReaderGeneration OrElse
           Not ReaderConnected OrElse CurrentState <> CameraState.ProcessingRead Then Return False

        Dim currentWindow As IntPtr
        Dim currentProcessId As UInteger
        If Not TryGetDtmTarget(currentWindow, currentProcessId) OrElse
           currentWindow <> expectedWindow OrElse
           currentProcessId <> expectedProcessId Then

            LogStatus("DTM transfer stopped: configured destination is not the active window.")
            Return False
        End If

        SendKeys.SendWait(keys)
        Return True
    End Function

    Public Sub EnviarComoTeclado(valorKeyence As String)

        If String.IsNullOrWhiteSpace(valorKeyence) OrElse TransferInProgress Then Return

        Dim cleanValue As String = valorKeyence.Trim()
        If cleanValue.Length < MinimumDtmLength Then Return

        ' Validate the entire payload before any destructive keyboard action.
        Dim escapedValue As String = EscapeSendKeysText(cleanValue)
        Dim targetWindow As IntPtr
        Dim targetProcessId As UInteger
        If Not TryGetDtmTarget(targetWindow, targetProcessId) Then
            LogStatus("DTM transfer blocked: configure and focus the exact destination window.")
            Return
        End If

        ' Suppress only rapid repeats of the last dispatched DTM to the same window.
        ' A blocked duplicate does not extend the window.
        If CheckBox1.Checked AndAlso DtmDuplicateWindowMs > 0 AndAlso
           LastDtmDispatchAt <> 0 AndAlso cleanValue = LastValue AndAlso
           targetWindow = LastDtmTargetWindow AndAlso
           targetProcessId = LastDtmTargetProcessId AndAlso
           ElapsedMilliseconds(LastDtmDispatchAt) < DtmDuplicateWindowMs Then

            LogStatus("Rapid duplicate DTM blocked: " + cleanValue)
            Return
        End If

        Dim transferGeneration As Integer = ReaderGeneration
        TransferInProgress = True
        Try
            If CheckBox2.Checked Then
                If Not SendToDtmTarget("^a", targetWindow, targetProcessId,
                                       transferGeneration) Then Return
                If Not SendToDtmTarget("{DEL}", targetWindow, targetProcessId,
                                       transferGeneration) Then Return
            End If

            If Not SendToDtmTarget(escapedValue, targetWindow, targetProcessId,
                                   transferGeneration) Then Return
            If Not SendToDtmTarget("{ENTER}", targetWindow, targetProcessId,
                                   transferGeneration) Then Return

            ' No server acknowledgement exists with keyboard emulation.
            If Not ClosingApplication AndAlso transferGeneration = ReaderGeneration Then
                LastValue = cleanValue
                LastDtmDispatchAt = Stopwatch.GetTimestamp()
                LastDtmTargetWindow = targetWindow
                LastDtmTargetProcessId = targetProcessId
                LogStatus("DTM keystrokes dispatched; web submission not confirmed: " + cleanValue)
            End If
        Finally
            TransferInProgress = False
        End Try

    End Sub

    Private Function ElapsedMilliseconds(startedAt As Long) As Double
        Return (Stopwatch.GetTimestamp() - startedAt) * 1000.0 / Stopwatch.Frequency
    End Function

    Private Sub ReportStopResult(result As KeyenceWorker.OperationResult, context As String)
        If Not result.HadReader Then
            LogStatus(context + ": no ReaderAccessor available for LOFF.")
        ElseIf result.Failure IsNot Nothing Then
            LogStatus(context + ": LOFF failed: " + result.Failure.Message)
        Else
            Dim response As String = NormalizeReaderData(result.Response)
            Dim outcome As CommandOutcome = ClassifyCommandResponse(response)
            LogStatus(context + ": LOFF -> " + outcome.ToString() +
                      FormatCommandResponse(response) +
                      "; physical OFF not independently verified.")
        End If

        If result.CleanupFailure IsNot Nothing Then
            LogStatus(context + ": SDK cleanup failed: " + result.CleanupFailure.Message)
        End If
    End Sub

    Private Sub FinishClosing()
        If AllowFinalClose Then Return
        AllowFinalClose = True
        Close()
    End Sub

    Private Sub Form1_FormClosing(
        sender As Object,
        e As FormClosingEventArgs
    ) Handles Me.FormClosing

        If Not AllowFinalClose AndAlso m_worker IsNot Nothing Then
            e.Cancel = True

            If Not ClosingApplication Then
                ClosingApplication = True
                CurrentState = CameraState.Closing
                SearchActive = False
                SearchGeneration += 1
                InvalidateReaderGeneration()
                ShutdownStartedAt = Stopwatch.GetTimestamp()

                TgrBtn.Enabled = False
                SchBtn.Enabled = False
                SctBtn.Enabled = False
                LogStatus("Closing: requesting LOFF and reader cleanup on worker.")

                ' Keep the UI pumping messages until completion or deadline.
                Timer1.Start()
                m_worker.Shutdown()
            End If
            Return
        End If

        ClosingApplication = True
        CurrentState = CameraState.Closing
        Timer1.Stop()

        Try
            m_searcher.Stop()
        Catch
        End Try

        Try
            m_searcher.Dispose()
        Catch
        End Try

        Try
            liveviewForm1.EndReceive()
        Catch
        End Try

        Try
            liveviewForm1.Dispose()
        Catch
        End Try

    End Sub

    Private Sub LogStatus(message As String)

        Dim line As String =
            "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + message

        Try
            DataText.Text = line
        Catch
        End Try

        SafeWriteLog(line)

    End Sub

    Private Sub SafeWriteLog(message As String)

        Try
            AppendRotatingLog(LogFilePath, message)
        Catch
            ' Logging must never stop trigger control.
        End Try

    End Sub

    ' Keep the current log plus three archives. Rotate before an append exceeds
    ' the byte limit. Existing oversized legacy logs are preserved as archives.
    Private Shared Sub AppendRotatingLog(logPath As String, message As String)
        Dim record As String = If(message, String.Empty)
        If record.Length > MaxLogMessageChars Then
            record = record.Substring(0, MaxLogMessageChars) & " [TRUNCATED]"
        End If
        record &= Environment.NewLine
        Dim recordBytes As Long = CLng(LogEncoding.GetByteCount(record))

        SyncLock LogWriteGate
            If File.Exists(logPath) AndAlso
               New FileInfo(logPath).Length > MaxLogFileBytes - recordBytes Then

                Dim oldest As String = logPath & "." &
                    LogArchiveCount.ToString(Globalization.CultureInfo.InvariantCulture)
                If File.Exists(oldest) Then File.Delete(oldest)

                For archive As Integer = LogArchiveCount - 1 To 1 Step -1
                    Dim source As String = logPath & "." &
                        archive.ToString(Globalization.CultureInfo.InvariantCulture)
                    Dim destination As String = logPath & "." &
                        (archive + 1).ToString(Globalization.CultureInfo.InvariantCulture)
                    If File.Exists(source) Then File.Move(source, destination)
                Next

                File.Move(logPath, logPath & ".1")
            End If

            File.AppendAllText(logPath, record, LogEncoding)
        End SyncLock
    End Sub

End Class
