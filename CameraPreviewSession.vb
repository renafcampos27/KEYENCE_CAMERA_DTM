Imports System.Threading
Imports System.Drawing
Imports System.Windows.Forms
Imports Keyence.AutoID.SDK

' All SDK preview objects live on one STA thread with its own message pump.
' The main form never waits for a preview SDK call.
Friend NotInheritable Class CameraPreviewSession
    Private ReadOnly _ip As String
    Private ReadOnly _position As Point
    Private ReadOnly _log As Action(Of String)
    Private ReadOnly _thread As Thread
    Private _stop As Integer
    Private _show As Integer
    Private _receiving As Integer

    Friend Sub New(ip As String, position As Point, log As Action(Of String))
        _ip = ip
        _position = position
        _log = log
        _thread = New Thread(AddressOf Run)
        _thread.IsBackground = True
        _thread.Name = "Keyence-preview-STA"
        _thread.SetApartmentState(ApartmentState.STA)
    End Sub

    Friend ReadOnly Property IsAlive As Boolean
        Get
            Return _thread.IsAlive
        End Get
    End Property

    Friend ReadOnly Property IsReceiving As Boolean
        Get
            Return Interlocked.CompareExchange(_receiving, 0, 0) <> 0
        End Get
    End Property

    Friend Sub Start()
        _thread.Start()
    End Sub

    Friend Sub RequestStop()
        Interlocked.Exchange(_stop, 1)
    End Sub

    Friend Sub RequestShow()
        Interlocked.Exchange(_show, 1)
    End Sub

    Private Sub Run()
        Try
            If Interlocked.CompareExchange(_stop, 0, 0) <> 0 Then Return
            Using window As New PreviewWindow(_ip, _position, _log,
                    Function() Interlocked.CompareExchange(_stop, 0, 0) <> 0,
                    Function() Interlocked.Exchange(_show, 0) <> 0,
                    Sub(value As Boolean) Interlocked.Exchange(_receiving, If(value, 1, 0)))
                Application.Run(window)
            End Using
        Catch ex As Exception
            _log("Preview thread failed: " & ex.ToString())
        Finally
            Interlocked.Exchange(_receiving, 0)
            _log("Preview thread ended")
        End Try
    End Sub

    Private NotInheritable Class PreviewWindow
        Inherits Form
        Private ReadOnly _ip As String
        Private ReadOnly _log As Action(Of String)
        Private ReadOnly _stopRequested As Func(Of Boolean)
        Private ReadOnly _showRequested As Func(Of Boolean)
        Private ReadOnly _setReceiving As Action(Of Boolean)
        Private ReadOnly _timer As New Windows.Forms.Timer()
        Private _view As LiveviewForm
        Private _closing As Boolean
        Private _initializing As Boolean
        Private _closeRequested As Boolean

        Friend Sub New(ip As String, position As Point, log As Action(Of String),
                       stopRequested As Func(Of Boolean), showRequested As Func(Of Boolean),
                       setReceiving As Action(Of Boolean))
            _ip = ip
            _log = log
            _stopRequested = stopRequested
            _showRequested = showRequested
            _setReceiving = setReceiving
            Text = "Keyence preview - " & ip
            StartPosition = FormStartPosition.Manual
            Location = position
            ClientSize = New Size(680, 500)
            BackColor = Color.Black
            ShowInTaskbar = False
            _timer.Interval = 100
            AddHandler _timer.Tick, AddressOf CheckRequests
            AddHandler Shown, AddressOf StartReceive
        End Sub

        Protected Overrides ReadOnly Property ShowWithoutActivation As Boolean
            Get
                Return True
            End Get
        End Property

        Protected Overrides ReadOnly Property CreateParams As CreateParams
            Get
                Dim cp As CreateParams = MyBase.CreateParams
                cp.ExStyle = cp.ExStyle Or &H8000000 ' WS_EX_NOACTIVATE
                Return cp
            End Get
        End Property

        Private Sub StartReceive(sender As Object, e As EventArgs)
            If _stopRequested() Then
                Close()
                Return
            End If
            _initializing = True
            Try
                _log("Preview constructing SDK LiveviewForm")
                _view = New LiveviewForm()
                _view.BackColor = Color.Black
                _view.BinningType = LiveviewForm.ImageBinningType.OneQuarter
                _view.ImageFormat = LiveviewForm.ImageFormatType.Jpeg
                _view.ImageQuality = 5
                _view.IpAddress = _ip
                _view.PullTimeSpan = 250
                _view.TimeoutMs = 2000
                _view.Dock = DockStyle.Fill
                Controls.Add(_view)
                If _stopRequested() OrElse _closeRequested Then
                    _closeRequested = True
                    Return
                End If
                _log("Preview BeginReceive entered")
                Dim started As Boolean = _view.BeginReceive()
                _setReceiving(started)
                _log("Preview BeginReceive returned " & started.ToString())
                If Not started Then _closeRequested = True
            Catch ex As Exception
                _log("Preview initialization failed: " & ex.ToString())
                _closeRequested = True
            Finally
                _initializing = False
                If _closeRequested OrElse _stopRequested() Then
                    Close()
                Else
                    _timer.Start()
                End If
            End Try
        End Sub

        Private Sub CheckRequests(sender As Object, e As EventArgs)
            If _stopRequested() Then
                Close()
            ElseIf _showRequested() Then
                If WindowState = FormWindowState.Minimized Then WindowState = FormWindowState.Normal
                Show()
                BringToFront()
            End If
        End Sub

        Protected Overrides Sub OnFormClosing(e As FormClosingEventArgs)
            If _initializing Then
                _closeRequested = True
                e.Cancel = True
                Return
            End If
            If Not _closing Then
                _closing = True
                _timer.Stop()
                _setReceiving(False)
                If _view IsNot Nothing Then
                    Try
                        _log("Preview EndReceive entered")
                        _view.EndReceive()
                        _log("Preview EndReceive returned")
                    Catch ex As Exception
                        _log("Preview EndReceive failed: " & ex.ToString())
                    End Try
                    Try
                        Controls.Remove(_view)
                        _view.Dispose()
                    Catch ex As Exception
                        _log("Preview Dispose failed: " & ex.ToString())
                    End Try
                    _view = Nothing
                End If
            End If
            MyBase.OnFormClosing(e)
        End Sub

        Protected Overrides Sub Dispose(disposing As Boolean)
            If disposing Then _timer.Dispose()
            MyBase.Dispose(disposing)
        End Sub
    End Class
End Class
