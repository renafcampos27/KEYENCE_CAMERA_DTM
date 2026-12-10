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
        WaitingForWebTarget
        WebTransferUncertain
        Recovering
        Closing
    End Enum

    Private Enum CommandOutcome
        Success
        ExplicitFailure
        NoResponse
        UnexpectedResponse
        ReadResult
        ExceptionThrown
    End Enum

    Private Enum WebTransferOutcome
        Dispatched
        Duplicate
        TargetUnavailable
        Uncertain
    End Enum

    Private m_worker As KeyenceWorker
    Private WorkerInitializationAttempted As Boolean = False
    Private StartupConfigurationValid As Boolean = False

    Private LastValue As String = String.Empty
    Private LastDtmDispatchAt As Long
    Private LastDtmTargetWindow As IntPtr
    Private LastDtmTargetProcessId As UInteger
    Private DtmDuplicateWindowMs As Integer = 2000

    Private SearchActive As Boolean = False
    Private AutoDiscoveryEnabled As Boolean = True
    Private DiscoveryRetryAt As Long
    Private Const DiscoveryRetryMs As Integer = 5000
    Private ActiveReaderIp As String = String.Empty
    Private PreviewSession As CameraPreviewSession
    Private PreviewRestartRequested As Boolean = False
    Private PreviewStopRequestedAt As Long
    Private PreviewStartRequestedAt As Long
    Private ReaderShutdownCompleted As Boolean = False
    Private TriggerOnAt As Long
    Private TriggerOffAt As Long
    Private TriggerOnMinimumMs As Integer = 1000
    Private TriggerOffDelayMs As Integer = 1500
    Private PendingWebDtm As String = String.Empty
    Private PendingWebUncertain As Boolean = False
    Private WebRetryAt As Long
    Private Const WebRetryMs As Integer = 1000
    Private DtmTargetProcess As String = String.Empty
    Private DtmTargetWindowTitle As String = String.Empty
    Private TransferInProgress As Boolean = False

    Private Const DefaultNetworkCardIP As String = "192.168.100.99"
    Private Const DefaultKeyenceReaderIP As String = "192.168.100.100"

    Private Const MinimumDtmLength As Integer = 27
    Private Const MainTimerIntervalMs As Integer = 50
    Private Const InitialCommandDelayMs As Integer = 250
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

    Private ReadOnly LogFilePath As String =
        Path.Combine(Application.StartupPath, "KeyenceTrigger.log")

    Private Sub Form1_Load(
        sender As Object,
        e As EventArgs
    ) Handles MyBase.Load

        StartupDiagnostics.Write("FORM LOAD entered")
        Try
            Dim appVersion As String = Me.GetType().Assembly.GetName().Version.ToString()
            Dim buildId As String = Me.GetType().Assembly.ManifestModule.ModuleVersionId.ToString("N")
            Me.Text = "FirstStepApp v" & appVersion & " | build " & buildId.Substring(0, 8).ToUpperInvariant()
            DataText.MaxLength = 32767
            TriggerOnMinimumMs = ReadIntervalSetting("TriggerOnMinimumMs", 1000, 1000, 10000)
            TriggerOffDelayMs = ReadIntervalSetting("TriggerOffDelayMs", 1500, 1000, 30000)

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
                HeartbeatRequired = False
                LogStatus("Invalid KeyenceHeartbeatRequired setting; supervision disabled.")
            End If

            ' Identify the exact executable instance, including older builds.
            LogStatus("APP START | version=" + appVersion +
                      " | buildId=" + buildId +
                      " | exe=" + Application.ExecutablePath)

            Timer1.Stop()
            Timer1.Interval = MainTimerIntervalMs

            ' Let the form become visible before any Ethernet discovery.
            DiscoveryRetryAt = 0
            StartupConfigurationValid = True
            LogStatus("Startup ready; automatic discovery scheduled. ON minimum " &
                      TriggerOnMinimumMs.ToString() & " ms, OFF pause " &
                      TriggerOffDelayMs.ToString() & " ms.")

        Catch ex As Exception
            StartupDiagnostics.Write("FORM LOAD failed: " & ex.ToString())
            AutoDiscoveryEnabled = False
            LogStatus("Application startup error: " + ex.Message)
        End Try

    End Sub

    Private Sub Form1_Shown(sender As Object, e As EventArgs) Handles Me.Shown
        StartupDiagnostics.Write("FORM SHOWN")
        Timer1.Start()
    End Sub

    ' Keep SDK loading outside Form.Load and the initial window creation.
    <System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>
    Private Sub InitializeReaderWorker()
            StartupDiagnostics.Write("Creating reader worker")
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
    End Sub

    Private Function ReadIntervalSetting(key As String, defaultValue As Integer,
                                         minimum As Integer, maximum As Integer) As Integer
        Dim value As Integer
        Dim setting As String = System.Configuration.ConfigurationManager.AppSettings(key)
        If String.IsNullOrWhiteSpace(setting) Then Return defaultValue
        If Integer.TryParse(setting, value) AndAlso value >= minimum AndAlso value <= maximum Then
            Return value
        End If
        LogStatus("Invalid " & key & "; using " & defaultValue.ToString() & " ms.")
        Return defaultValue
    End Function

    Private Sub SchBtn_Click(sender As Object, e As EventArgs) Handles SchBtn.Click
        AutoDiscoveryEnabled = False
        BeginReaderDiscovery(False)
    End Sub

    Private Sub BeginReaderDiscovery(automatic As Boolean)
        If ClosingApplication OrElse SearchActive OrElse SctBtn.Checked OrElse
           CurrentState <> CameraState.Disconnected Then Return
        If m_worker Is Nothing Then Return

        Dim selectedNic As String = String.Empty
        If Not automatic AndAlso NICcomboBox.SelectedItem IsNot Nothing Then
            selectedNic = NICcomboBox.SelectedItem.ToString()
        End If

        SearchActive = True
        NICcomboBox.Enabled = False
        SchBtn.Enabled = False
        SctBtn.Enabled = False
        comboBox1.Enabled = False
        comboBox1.Items.Clear()

        InvalidateReaderGeneration()
        If Not m_worker.TryDiscover(selectedNic, ReaderGeneration) Then
            SearchActive = False
            NICcomboBox.Enabled = True
            SchBtn.Enabled = True
            comboBox1.Enabled = True
            AutoDiscoveryEnabled = False
            LogStatus("Reader discovery could not be queued.")
            Return
        End If

        LogStatus("Searching for Keyence reader on worker (5 s per network adapter).")
    End Sub

    Private Sub CompleteDiscovery(result As KeyenceWorker.OperationResult)
        If Not SearchActive Then Return
        SearchActive = False

        Dim selectedNic As String = If(NICcomboBox.SelectedItem Is Nothing,
                                      String.Empty, NICcomboBox.SelectedItem.ToString())
        NICcomboBox.Items.Clear()
        If result.NicAddresses IsNot Nothing Then
            For Each address As String In result.NicAddresses
                NICcomboBox.Items.Add(address)
            Next
        End If
        If NICcomboBox.Items.Contains(selectedNic) Then
            NICcomboBox.SelectedItem = selectedNic
        ElseIf NICcomboBox.Items.Contains(DefaultNetworkCardIP) Then
            NICcomboBox.SelectedItem = DefaultNetworkCardIP
        ElseIf NICcomboBox.Items.Count > 0 Then
            NICcomboBox.SelectedIndex = 0
        End If

        comboBox1.Items.Clear()
        If result.ReaderAddresses IsNot Nothing Then
            For Each address As String In result.ReaderAddresses
                comboBox1.Items.Add(address)
            Next
        End If

        NICcomboBox.Enabled = True
        SchBtn.Enabled = True
        comboBox1.Enabled = True
        SctBtn.Enabled = result.Failure Is Nothing AndAlso comboBox1.Items.Count > 0
        If result.DiscoveryWarnings IsNot Nothing Then
            For Each warning As String In result.DiscoveryWarnings
                SafeWriteLog("Discovery warning: " & warning)
            Next
        End If

        If result.Failure IsNot Nothing Then
            AutoDiscoveryEnabled = False
            LogStatus("Reader discovery failed: " & result.Failure.Message)
            Return
        End If

        If comboBox1.Items.Contains(DefaultKeyenceReaderIP) Then
            comboBox1.SelectedItem = DefaultKeyenceReaderIP
        ElseIf comboBox1.Items.Count = 1 Then
            comboBox1.SelectedIndex = 0
        ElseIf comboBox1.Items.Count > 1 Then
            AutoDiscoveryEnabled = False
            LogStatus("Multiple readers found; select the intended reader.")
            Return
        Else
            DiscoveryRetryAt = Stopwatch.GetTimestamp()
            LogStatus("No readers found; " &
                      If(AutoDiscoveryEnabled, "automatic retry in 5 s.", "press Search to retry."))
            Return
        End If

        AutoDiscoveryEnabled = False
        LogStatus("Keyence reader selected automatically: " & comboBox1.SelectedItem.ToString())
        SctBtn.Checked = True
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
            AutoDiscoveryEnabled = False
            PreserveUnsentRead()
            CurrentState = CameraState.Disconnected
            ReaderConnected = False
            NextActionAt = DateTime.MinValue

            CommandInProgress = False
            PendingReadData = String.Empty
            HeartbeatSeen = False
            InvalidateReaderGeneration()
            StopLiveview()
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

        AutoDiscoveryEnabled = False
        ActiveReaderIp = ipAddress.Trim()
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

        ' Prefer a valid label over an early ERROR while the same ON cycle is still pending.
        If CurrentState = CameraState.ProcessingRead AndAlso
           Not String.IsNullOrEmpty(PendingReadData) AndAlso
           Not IsValidDtm(PendingReadData) AndAlso IsValidDtm(cleanData) Then
            PendingReadData = cleanData
            LogStatus("Valid DTM replaced an early unsuccessful result in the current cycle.")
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
        ' Timer1 enforces the minimum ON interval before sending one LOFF.
        LogStatus("Reader result accepted; waiting for minimum ON interval.")

    End Sub

    Private Sub TgrBtn_Click(
        sender As Object,
        e As EventArgs
    ) Handles TgrBtn.Click

        If ClosingApplication OrElse SearchActive OrElse TransferInProgress Then Return

        If CurrentState = CameraState.WebTransferUncertain Then
            Dim answer As DialogResult = MessageBox.Show(
                "Verify the production web page before proceeding." & Environment.NewLine &
                "Yes: DTM already registered. No: verified not registered, retry. Cancel: keep pending.",
                "DTM transfer uncertain", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning)
            If ClosingApplication OrElse CurrentState <> CameraState.WebTransferUncertain Then Return
            If answer = DialogResult.Yes Then
                PendingWebDtm = String.Empty
                PendingWebUncertain = False
                ResumeAfterOff()
            ElseIf answer = DialogResult.No Then
                PendingWebUncertain = False
                ResumeAfterOff()
            End If
            Return
        End If

        If Not ReaderConnected Then
            StartRecovery("Manual reconnect request")
            Return
        End If

        If CommandInProgress OrElse CurrentState <> CameraState.WaitingForRead OrElse
           ElapsedMilliseconds(TriggerOnAt) < TriggerOnMinimumMs Then
            LogStatus("Manual trigger request ignored: current cycle or minimum ON interval pending.")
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
            If Not AllowFinalClose Then
                If ReaderShutdownCompleted AndAlso
                   (PreviewSession Is Nothing OrElse Not PreviewSession.IsAlive) Then
                    FinishClosing()
                ElseIf ElapsedMilliseconds(ShutdownStartedAt) >= ShutdownTimeoutMs Then
                    StartupDiagnostics.Write("Graceful shutdown deadline; reader completed=" &
                                             ReaderShutdownCompleted.ToString())
                    LogStatus("WARNING: shutdown timeout; remaining SDK cleanup not confirmed.")
                    FinishClosing()
                End If
            End If
            Return
        End If

        If StartupHost.ConsumeActivationRequest() Then
            If WindowState = FormWindowState.Minimized Then WindowState = FormWindowState.Normal
            Show()
            Activate()
            StartupHost.AcknowledgeActivation()
        End If

        PollPreviewSession()

        If Not WorkerInitializationAttempted Then
            WorkerInitializationAttempted = True
            If StartupConfigurationValid Then
                Try
                    InitializeReaderWorker()
                    StartupDiagnostics.Write("Reader worker initialized")
                Catch ex As Exception
                    AutoDiscoveryEnabled = False
                    SchBtn.Enabled = False
                    StartupDiagnostics.Write("Reader SDK initialization failed: " & ex.ToString())
                    LogStatus("Reader SDK unavailable; check dependencies and Startup.log.")
                End Try
            End If
        End If

        If SearchActive Then Return
        If AutoDiscoveryEnabled AndAlso CurrentState = CameraState.Disconnected AndAlso
           ElapsedMilliseconds(DiscoveryRetryAt) >= If(DiscoveryRetryAt = 0, 0, DiscoveryRetryMs) Then
            BeginReaderDiscovery(True)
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
                    If ElapsedMilliseconds(TriggerOffAt) < TriggerOffDelayMs Then Return

                    If QueueTriggerCommand("LON", "StartRead") Then
                        CurrentState = CameraState.TurningOn
                    Else
                        StartRecovery("Unable to queue LON")
                    End If

                Case CameraState.ProcessingRead
                    If TransferInProgress OrElse String.IsNullOrEmpty(PendingReadData) Then Return
                    If ElapsedMilliseconds(TriggerOnAt) < TriggerOnMinimumMs Then Return
                    If Not QueueTriggerCommand("LOFF", "AfterRead") Then
                        StartRecovery("Unable to queue LOFF after reader result")
                    End If

                Case CameraState.WaitingForWebTarget
                    If HeartbeatRequired AndAlso
                       ElapsedMilliseconds(LastReaderActivityAt) >= HeartbeatTimeoutMs Then
                        StartRecovery("No Keyence heartbeat/data while web transfer pending")
                        Return
                    End If
                    If ElapsedMilliseconds(WebRetryAt) >= WebRetryMs Then
                        WebRetryAt = Stopwatch.GetTimestamp()
                        RetryPendingWebDtm()
                    End If

                Case CameraState.WebTransferUncertain
                    If HeartbeatRequired AndAlso
                       ElapsedMilliseconds(LastReaderActivityAt) >= HeartbeatTimeoutMs Then
                        StartRecovery("No Keyence heartbeat/data while transfer uncertain")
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
                ReaderShutdownCompleted = True
                StartupDiagnostics.Write("Reader shutdown result received")
            End If
            Return
        End If

        If ClosingApplication OrElse result.Generation <> ReaderGeneration Then Return

        If result.Kind = KeyenceWorker.OperationKind.Discover Then
            CompleteDiscovery(result)
            Return
        End If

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
            Dim liveviewGeneration As Integer = ReaderGeneration
            BeginInvoke(New Action(Sub() StartLiveview(liveviewGeneration)))
            Return
        End If

        If result.Kind <> KeyenceWorker.OperationKind.Command Then Return

        CommandInProgress = False
        WorkerRequestAt = DateTime.MinValue
        WorkerStallReported = False

        Dim outcome As CommandOutcome = CommandOutcome.ExceptionThrown
        Dim response As String = NormalizeReaderData(result.Response)

        If result.Failure Is Nothing Then
            outcome = ClassifyCommandResponse(response)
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
                   outcome = CommandOutcome.ExplicitFailure OrElse
                   outcome = CommandOutcome.ReadResult Then
                    LogStatus("LOFF OFF state not independently confirmed; read result is not a command failure.")
                End If

                ResumeAfterOff()

            Case "AfterRead"
                If CurrentState <> CameraState.ProcessingRead Then Return

                If outcome = CommandOutcome.ReadResult Then
                    If IsValidDtm(response) AndAlso Not IsValidDtm(PendingReadData) Then
                        PendingReadData = response
                        LogStatus("LOFF returned the valid DTM for the current cycle.")
                    Else
                        LogStatus("LOFF returned read data, not a command acknowledgement; original cycle retained.")
                    End If
                End If
                CompleteReaderCycle(outcome)

            Case "StartRead"
                If CurrentState <> CameraState.TurningOn Then Return

                Select Case outcome
                    Case CommandOutcome.ReadResult
                        ' The real SDK can return the label/ERROR from ExecCommand itself.
                        TriggerOnAt = Stopwatch.GetTimestamp()
                        CurrentState = CameraState.WaitingForRead
                        LonResyncAttempt = 0
                        ReceivedDataWrite(result.Generation, response)

                    Case CommandOutcome.Success
                        TriggerOnAt = Stopwatch.GetTimestamp()
                        CurrentState = CameraState.WaitingForRead
                        NextActionAt = DateTime.MinValue
                        LonResyncAttempt = 0
                        LogStatus("LON accepted by reader; waiting for a label.")

                    Case CommandOutcome.NoResponse
                        TriggerOnAt = Stopwatch.GetTimestamp()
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
                            NextActionAt = DateTime.Now.AddMilliseconds(TriggerOffDelayMs)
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
        Dim transferOutcome As WebTransferOutcome = WebTransferOutcome.Dispatched

        Try
            If IsValidDtm(cleanData) Then
                LogStatus("Valid DTM received: " + cleanData)
                PendingWebDtm = cleanData
                PendingWebUncertain = True
                transferOutcome = EnviarComoTeclado(cleanData)
            ElseIf upperData = "ERROR" OrElse upperData = "4552524F52" Then
                LogStatus("Reader returned ERROR.")
            Else
                LogStatus("Invalid reader data ignored: " + cleanData)
            End If
        Catch ex As Exception
            transferOutcome = WebTransferOutcome.Uncertain
            LogStatus("Web transfer error: " + ex.Message)
        End Try

        If transferOutcome = WebTransferOutcome.Dispatched OrElse
           transferOutcome = WebTransferOutcome.Duplicate Then
            PendingWebDtm = String.Empty
            PendingWebUncertain = False
        Else
            PendingWebUncertain = transferOutcome = WebTransferOutcome.Uncertain
        End If

        ' SendWait can pump UI messages. Never revive a disconnected/closed session.
        If ClosingApplication OrElse cycleGeneration <> ReaderGeneration OrElse
           CurrentState <> CameraState.ProcessingRead Then Return

        If loffOutcome = CommandOutcome.ExceptionThrown OrElse
           loffOutcome = CommandOutcome.UnexpectedResponse Then

            StartRecovery("LOFF exception or unexpected response after reading")
        Else
            If loffOutcome = CommandOutcome.NoResponse OrElse
               loffOutcome = CommandOutcome.ExplicitFailure OrElse
               loffOutcome = CommandOutcome.ReadResult Then
                LogStatus("LOFF OFF state not independently confirmed; continuing normal cycle.")
            End If

            ' Actual read data (including ERROR) proves the read channel responded.
            ' Reset only after that cycle has completed without a fatal LOFF outcome.
            If readConfirmed AndAlso RecoveryAttempt > 0 Then
                RecoveryAttempt = 0
                LogStatus("Reader recovery verified by completed read cycle; retry counter reset.")
            End If

            ResumeAfterOff()
        End If

    End Sub

    Private Sub PreserveUnsentRead()
        If String.IsNullOrEmpty(PendingWebDtm) AndAlso IsValidDtm(PendingReadData) Then
            PendingWebDtm = PendingReadData
            PendingWebUncertain = False
            LogStatus("DTM retained before reader disconnect/recovery.")
        End If
    End Sub

    Private Sub ResumeAfterOff()
        If ClosingApplication OrElse Not ReaderConnected Then Return
        TgrBtn.Text = "Trigger On"
        If String.IsNullOrEmpty(PendingWebDtm) Then
            ScheduleTriggerOnAfterOffDelay()
        ElseIf PendingWebUncertain Then
            CurrentState = CameraState.WebTransferUncertain
            TgrBtn.Text = "Resolve DTM"
            LogStatus("WARNING: DTM retained; transfer uncertain. Verify web registration before resolving.")
        Else
            CurrentState = CameraState.WaitingForWebTarget
            WebRetryAt = Stopwatch.GetTimestamp()
            LogStatus("DTM retained; waiting automatically for configured foreground web page.")
        End If
    End Sub

    Private Sub RetryPendingWebDtm()
        If ClosingApplication OrElse Not ReaderConnected OrElse
           CurrentState <> CameraState.WaitingForWebTarget OrElse
           String.IsNullOrEmpty(PendingWebDtm) OrElse TransferInProgress Then Return

        Dim generation As Integer = ReaderGeneration
        Dim outcome As WebTransferOutcome
        PendingWebUncertain = True
        Try
            outcome = EnviarComoTeclado(PendingWebDtm)
        Catch ex As Exception
            LogStatus("Pending DTM transfer error: " & ex.Message)
            outcome = WebTransferOutcome.Uncertain
        End Try
        Select Case outcome
            Case WebTransferOutcome.Dispatched, WebTransferOutcome.Duplicate
                PendingWebDtm = String.Empty
                PendingWebUncertain = False
            Case WebTransferOutcome.TargetUnavailable
                PendingWebUncertain = False
        End Select

        If ClosingApplication OrElse generation <> ReaderGeneration Then Return
        If outcome <> WebTransferOutcome.TargetUnavailable Then ResumeAfterOff()
    End Sub

    Private Sub WorkerFaultReported(message As String)

        If ClosingApplication Then Return

        PreserveUnsentRead()
        ReaderConnected = False
        CommandInProgress = False
        SearchActive = False
        AutoDiscoveryEnabled = False
        CurrentState = CameraState.Disconnected
        StopLiveview()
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
        TriggerOffAt = Stopwatch.GetTimestamp()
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
           normalized = "NG" OrElse normalized = "ER" OrElse
           normalized.StartsWith("ER,LON,", StringComparison.Ordinal) OrElse
           normalized.StartsWith("ER,LOFF,", StringComparison.Ordinal) Then
            Return CommandOutcome.ExplicitFailure
        End If

        If normalized = "ERROR" OrElse normalized = "4552524F52" OrElse
           (IsValidDtm(response) AndAlso Not normalized.StartsWith("OK,", StringComparison.Ordinal) AndAlso
            Not normalized.StartsWith("ER,", StringComparison.Ordinal)) Then
            Return CommandOutcome.ReadResult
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
               normalized = "ER" OrElse
               normalized.StartsWith("ER,LON,", StringComparison.Ordinal) OrElse
               normalized.StartsWith("ER,LOFF,", StringComparison.Ordinal)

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

        PreserveUnsentRead()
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
        StopLiveview()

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

        ActiveReaderIp = readerIp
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

        ' Remove only envelope characters; never join two frames by deleting internal delimiters.
        Return value.Trim(ChrW(13), ChrW(10), ChrW(0), " "c, ChrW(9))

    End Function

    Private Function IsValidDtm(value As String) As Boolean
        Return Not String.IsNullOrWhiteSpace(value) AndAlso value.Length >= MinimumDtmLength AndAlso
               Not value.Any(Function(ch As Char) Char.IsControl(ch)) AndAlso
               Not value.StartsWith("OK,", StringComparison.OrdinalIgnoreCase) AndAlso
               Not value.StartsWith("ER,", StringComparison.OrdinalIgnoreCase)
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
           Not ReaderConnected OrElse
           (CurrentState <> CameraState.ProcessingRead AndAlso
            CurrentState <> CameraState.WaitingForWebTarget) Then Return False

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

    Private Function EnviarComoTeclado(valorKeyence As String) As WebTransferOutcome

        If String.IsNullOrWhiteSpace(valorKeyence) OrElse TransferInProgress Then Return WebTransferOutcome.Uncertain

        Dim cleanValue As String = valorKeyence.Trim()
        If cleanValue.Length < MinimumDtmLength Then Return WebTransferOutcome.Uncertain

        ' Validate the entire payload before any destructive keyboard action.
        Dim escapedValue As String = EscapeSendKeysText(cleanValue)
        Dim targetWindow As IntPtr
        Dim targetProcessId As UInteger
        If Not TryGetDtmTarget(targetWindow, targetProcessId) Then
            Return WebTransferOutcome.TargetUnavailable
        End If

        ' Suppress only rapid repeats of the last dispatched DTM to the same window.
        ' A blocked duplicate does not extend the window.
        If CheckBox1.Checked AndAlso DtmDuplicateWindowMs > 0 AndAlso
           LastDtmDispatchAt <> 0 AndAlso cleanValue = LastValue AndAlso
           targetWindow = LastDtmTargetWindow AndAlso
           targetProcessId = LastDtmTargetProcessId AndAlso
           ElapsedMilliseconds(LastDtmDispatchAt) < DtmDuplicateWindowMs Then

            LogStatus("Rapid duplicate DTM blocked: " + cleanValue)
            Return WebTransferOutcome.Duplicate
        End If

        Dim transferGeneration As Integer = ReaderGeneration
        TransferInProgress = True
        Try
            If CheckBox2.Checked Then
                If Not SendToDtmTarget("^a", targetWindow, targetProcessId,
                                       transferGeneration) Then Return WebTransferOutcome.Uncertain
                If Not SendToDtmTarget("{DEL}", targetWindow, targetProcessId,
                                       transferGeneration) Then Return WebTransferOutcome.Uncertain
            End If

            If Not SendToDtmTarget(escapedValue, targetWindow, targetProcessId,
                                   transferGeneration) Then Return WebTransferOutcome.Uncertain
            If Not SendToDtmTarget("{ENTER}", targetWindow, targetProcessId,
                                   transferGeneration) Then Return WebTransferOutcome.Uncertain

            ' No server acknowledgement exists with keyboard emulation.
            If ClosingApplication OrElse transferGeneration <> ReaderGeneration Then
                Return WebTransferOutcome.Uncertain
            End If
            If Not ClosingApplication AndAlso transferGeneration = ReaderGeneration Then
                LastValue = cleanValue
                LastDtmDispatchAt = Stopwatch.GetTimestamp()
                LastDtmTargetWindow = targetWindow
                LastDtmTargetProcessId = targetProcessId
                LogStatus("DTM keystrokes dispatched; web submission not confirmed: " + cleanValue)
            End If
            Return WebTransferOutcome.Dispatched
        Catch ex As Exception
            LogStatus("Web transfer uncertain: " & ex.Message)
            Return WebTransferOutcome.Uncertain
        Finally
            TransferInProgress = False
        End Try

    End Function

    Private Sub StartLiveview(generation As Integer)
        If ClosingApplication OrElse generation <> ReaderGeneration OrElse
           Not ReaderConnected Then Return

        PreviewButton.Enabled = True
        If PreviewSession IsNot Nothing AndAlso PreviewSession.IsAlive Then
            If PreviewStopRequestedAt <> 0 Then PreviewRestartRequested = True
            Return
        End If

        PreviewRestartRequested = False
        PreviewStopRequestedAt = 0
        PreviewStartRequestedAt = Stopwatch.GetTimestamp()
        PreviewStatus.Text = "Starting camera preview in separate window..."
        Try
            Dim screenArea As Rectangle = Screen.FromControl(Me).WorkingArea
            Dim left As Integer = Math.Min(Me.Right + 8, screenArea.Right - 700)
            Dim position As New Point(Math.Max(screenArea.Left, left),
                                      Math.Max(screenArea.Top, Math.Min(Me.Top, screenArea.Bottom - 540)))
            PreviewSession = New CameraPreviewSession(ActiveReaderIp, position,
                Sub(message As String) StartupDiagnostics.Write(message))
            PreviewSession.Start()
            LogStatus("Camera preview startup requested: " & ActiveReaderIp)
        Catch ex As Exception
            PreviewStatus.Text = "Preview unavailable; barcode reading remains active."
            StartupDiagnostics.Write("Preview launch failed: " & ex.ToString())
        End Try
    End Sub

    Private Sub StopLiveview()
        PreviewRestartRequested = False
        PreviewButton.Enabled = False
        If PreviewSession Is Nothing Then Return
        PreviewStopRequestedAt = Stopwatch.GetTimestamp()
        PreviewSession.RequestStop()
        PreviewStatus.Text = "Camera preview stopping."
    End Sub

    Private Sub PollPreviewSession()
        If PreviewSession Is Nothing Then Return
        If Not PreviewSession.IsAlive Then
            PreviewSession = Nothing
            PreviewStopRequestedAt = 0
            PreviewStatus.Text = "Preview closed or unavailable. Reading is independent."
            If PreviewRestartRequested AndAlso ReaderConnected Then
                StartLiveview(ReaderGeneration)
            End If
        ElseIf PreviewStopRequestedAt <> 0 AndAlso
               ElapsedMilliseconds(PreviewStopRequestedAt) >= ShutdownTimeoutMs Then
            PreviewStatus.Text = "Preview SDK has not stopped; reading is independent."
        ElseIf PreviewSession.IsReceiving Then
            PreviewStatus.Text = "Camera image is in a separate preview window."
        ElseIf ElapsedMilliseconds(PreviewStartRequestedAt) >= ShutdownTimeoutMs Then
            PreviewStatus.Text = "Preview SDK has not responded; reading is independent."
        End If
    End Sub

    Private Sub PreviewButton_Click(sender As Object, e As EventArgs) Handles PreviewButton.Click
        If Not ReaderConnected OrElse ClosingApplication Then Return
        If PreviewSession IsNot Nothing AndAlso PreviewSession.IsAlive Then
            If PreviewStopRequestedAt <> 0 Then
                PreviewRestartRequested = True
            Else
                PreviewSession.RequestShow()
            End If
        Else
            StartLiveview(ReaderGeneration)
        End If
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
                StartupDiagnostics.Write("FORM CLOSING requested")
                StartupHost.ArmShutdownDeadline()
                ClosingApplication = True
                CurrentState = CameraState.Closing
                SearchActive = False
                AutoDiscoveryEnabled = False
                PreserveUnsentRead()
                If Not String.IsNullOrEmpty(PendingWebDtm) Then
                    LogStatus("WARNING: closing with unconfirmed DTM in memory: " & PendingWebDtm)
                End If
                InvalidateReaderGeneration()
                ShutdownStartedAt = Stopwatch.GetTimestamp()

                TgrBtn.Enabled = False
                SchBtn.Enabled = False
                SctBtn.Enabled = False
                LogStatus("Closing: requesting LOFF and reader cleanup on worker.")

                ' Keep the UI pumping messages until completion or deadline.
                Timer1.Start()
                m_worker.Shutdown()
                StopLiveview()
            End If
            Return
        End If

        ClosingApplication = True
        CurrentState = CameraState.Closing
        Timer1.Stop()

        StartupHost.ArmShutdownDeadline()
        StopLiveview()
        StartupDiagnostics.Write("FORM CLOSING allowed; no SDK call on UI thread")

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
            File.AppendAllText(
                LogFilePath,
                message + Environment.NewLine,
                Encoding.UTF8
            )
        Catch
            ' Logging must never stop trigger control.
        End Try

    End Sub

End Class
