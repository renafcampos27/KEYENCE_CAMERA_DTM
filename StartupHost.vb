Imports System.IO
Imports System.Text
Imports System.Threading
Imports System.Diagnostics

' Keep startup diagnostics independent of the Keyence SDK and the main form.
Friend Module StartupDiagnostics
    Private ReadOnly Gate As New Object()
    Friend Sub Write(message As String)
        Dim record As String = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") &
            " | PID=" & Process.GetCurrentProcess().Id.ToString() & " | " & message &
            Environment.NewLine
        SyncLock Gate
            For Each folder As String In New String() {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FirstStepApp"),
                Path.Combine(Path.GetTempPath(), "FirstStepApp")
            }
                Try
                    Directory.CreateDirectory(folder)
                    Dim fileName As String = Path.Combine(folder, "Startup.log")
                    If File.Exists(fileName) AndAlso New FileInfo(fileName).Length >= 1024L * 1024L Then
                        Dim archive As String = fileName & ".1"
                        If File.Exists(archive) Then File.Delete(archive)
                        File.Move(fileName, archive)
                    End If
                    File.AppendAllText(fileName, record, New UTF8Encoding(False))
                    Return
                Catch
                    ' Startup must remain possible if diagnostics cannot be written.
                End Try
            Next
        End SyncLock
    End Sub
End Module

Friend Module StartupHost
    Private Const InstanceName As String = "Global\FirstStepApp.KeyenceDtm.2026"
    Private ActivationRequest As EventWaitHandle
    Private ActivationAck As EventWaitHandle
    Private ShutdownArmed As Integer

    <STAThread>
    Public Sub Main(args As String())
        StartupDiagnostics.Write("PROCESS START: " & Application.ExecutablePath)
        AddHandler AppDomain.CurrentDomain.UnhandledException,
            Sub(sender As Object, e As UnhandledExceptionEventArgs)
                StartupDiagnostics.Write("UNHANDLED: " & Convert.ToString(e.ExceptionObject))
            End Sub

        Try
            Using instance As New Mutex(False, InstanceName)
                Dim ownsInstance As Boolean
                Try
                    ownsInstance = instance.WaitOne(0)
                Catch ex As AbandonedMutexException
                    ownsInstance = True
                    StartupDiagnostics.Write("Previous instance mutex abandoned")
                End Try

                If Not ownsInstance Then
                    NotifyExistingInstance()
                    Return
                End If

                Try
                    Using request As New EventWaitHandle(False, EventResetMode.AutoReset, InstanceName & ".Activate"),
                          ack As New EventWaitHandle(False, EventResetMode.AutoReset, InstanceName & ".Ack")
                        ActivationRequest = request
                        ActivationAck = ack
                        ' The legacy VB guard is retained; the named mutex additionally
                        ' prevents new builds from overlapping across Windows sessions.
                        StartupDiagnostics.Write("Starting VB application framework")
                        Application.SetCompatibleTextRenderingDefault(False)
                        My.Application.Run(args)
                        StartupDiagnostics.Write("VB application framework returned")
                        ' End any remaining SDK foreground threads while still owning the mutex.
                        Environment.Exit(0)
                    End Using
                Finally
                    ActivationRequest = Nothing
                    ActivationAck = Nothing
                    instance.ReleaseMutex()
                End Try
            End Using
        Catch ex As Exception
            StartupDiagnostics.Write("STARTUP FAILURE: " & ex.ToString())
            MessageBox.Show("FirstStepApp could not start." & Environment.NewLine &
                            ex.Message & Environment.NewLine &
                            "See %LOCALAPPDATA%\FirstStepApp\Startup.log.",
                            "FirstStepApp", MessageBoxButtons.OK, MessageBoxIcon.Error)
        End Try
    End Sub

    Private Sub NotifyExistingInstance()
        StartupDiagnostics.Write("Duplicate launch detected")
        Dim acknowledged As Boolean = False
        Try
            Using request As EventWaitHandle = EventWaitHandle.OpenExisting(InstanceName & ".Activate"),
                  ack As EventWaitHandle = EventWaitHandle.OpenExisting(InstanceName & ".Ack")
                ack.Reset()
                request.Set()
                acknowledged = ack.WaitOne(2000)
            End Using
        Catch ex As Exception
            StartupDiagnostics.Write("Duplicate activation unavailable: " & ex.Message)
        End Try
        If acknowledged Then
            StartupDiagnostics.Write("Existing instance acknowledged activation")
        Else
            StartupDiagnostics.Write("Existing instance did not acknowledge activation")
            MessageBox.Show("FirstStepApp is already running but did not respond." &
                            Environment.NewLine &
                            "Check the existing process in Task Manager. No second reader session was opened.",
                            "FirstStepApp", MessageBoxButtons.OK, MessageBoxIcon.Warning)
        End If
    End Sub

    Friend Function ConsumeActivationRequest() As Boolean
        Return ActivationRequest IsNot Nothing AndAlso ActivationRequest.WaitOne(0)
    End Function

    Friend Sub AcknowledgeActivation()
        If ActivationAck IsNot Nothing Then ActivationAck.Set()
    End Sub

    ' Only arm on explicit form shutdown. Never kill a different process or
    ' restart automatically when a label is absent.
    Friend Sub ArmShutdownDeadline()
        If Interlocked.Exchange(ShutdownArmed, 1) <> 0 Then Return
        Dim watchdog As New Thread(
            Sub()
                Thread.Sleep(8000)
                ' Keep the deadline independent of UI/SDK and a stuck log writer.
                Dim logThread As New Thread(Sub() StartupDiagnostics.Write(
                    "EMERGENCY EXIT: shutdown deadline exceeded; physical LOFF not guaranteed"))
                logThread.IsBackground = True
                logThread.Start()
                logThread.Join(200)
                Process.GetCurrentProcess().Kill()
            End Sub)
        watchdog.IsBackground = True
        watchdog.Name = "FirstStepApp-shutdown-watchdog"
        watchdog.Start()
    End Sub
End Module

Namespace My
    Partial Friend Class MyApplication
        Private Sub LogApplicationException(sender As Object,
            e As Global.Microsoft.VisualBasic.ApplicationServices.UnhandledExceptionEventArgs) Handles Me.UnhandledException
            StartupDiagnostics.Write("VB application exception: " & e.Exception.ToString())
            e.ExitApplication = True
        End Sub
    End Class
End Namespace
