Imports Keyence.AutoID.SDK
Imports System.Collections.Concurrent
Imports System.Text
Imports System.Threading

' Owns the Keyence ReaderAccessor on ONE dedicated background thread.
' UI and SDK callbacks may enqueue jobs; only this thread calls ReaderAccessor.
Friend NotInheritable Class KeyenceWorker

    Friend Enum OperationKind
        Discover
        Connect
        Disconnect
        Command
        Diagnostics
        ReaderData
        Shutdown
    End Enum

    Friend NotInheritable Class OperationResult
        Public Kind As OperationKind
        Public Generation As Integer
        Public Purpose As String
        Public Response As String
        Public Failure As Exception
        Public HadReader As Boolean
        Public CleanupFailure As Exception
        Public NicAddresses As String()
        Public ReaderAddresses As String()
        Public DiscoveryWarnings As String()
    End Class

    Private NotInheritable Class WorkItem
        Public Kind As OperationKind
        Public Generation As Integer
        Public IpAddress As String
        Public Command As String
        Public Purpose As String
        Public ReaderText As String
    End Class

    Private ReadOnly _queue As New BlockingCollection(Of WorkItem)(
        New ConcurrentQueue(Of WorkItem)()
    )
    Private ReadOnly _queueGate As New Object()
    Private ReadOnly _postToUi As Action(Of Action)
    Private ReadOnly _thread As Thread
    Private _reader As ReaderAccessor
    ' Requested generation is published by the UI; reader generation is worker-owned.
    Private _requestedGeneration As Integer = 0
    Private _readerGeneration As Integer = -1
    Private _stopping As Integer = 0

    Friend Event OperationCompleted(result As OperationResult)
    Friend Event TextReceived(generation As Integer, value As String)
    Friend Event DiagnosticCompleted(generation As Integer, lines As String())
    Friend Event WorkerFault(message As String)

    Public Sub New(postToUi As Action(Of Action))
        If postToUi Is Nothing Then Throw New ArgumentNullException("postToUi")
        _postToUi = postToUi

        _thread = New Thread(AddressOf WorkerLoop)
        _thread.Name = "Keyence-ReaderAccessor-Worker"
        _thread.IsBackground = True
        ' Match the original WinForms STA thread's apartment model for SDK calls.
        _thread.SetApartmentState(ApartmentState.STA)
        _thread.Start()
    End Sub

    ' Invalidate queued work immediately without waiting for a blocked SDK call.
    Friend Sub SetRequestedGeneration(generation As Integer)
        Interlocked.Exchange(_requestedGeneration, generation)
    End Sub

    Private Function IsCurrentGeneration(generation As Integer) As Boolean
        Return Interlocked.CompareExchange(_stopping, 0, 0) = 0 AndAlso
               Interlocked.CompareExchange(_requestedGeneration, 0, 0) = generation
    End Function

    Friend Function TryDiscover(selectedNic As String, generation As Integer) As Boolean
        Return Enqueue(New WorkItem With {
            .Kind = OperationKind.Discover,
            .IpAddress = selectedNic,
            .Generation = generation
        })
    End Function

    Friend Function TryConnect(ipAddress As String, generation As Integer) As Boolean
        Return Enqueue(New WorkItem With {
            .Kind = OperationKind.Connect,
            .IpAddress = ipAddress,
            .Generation = generation
        })
    End Function

    Friend Function TryDisconnect(generation As Integer,
                                  Optional stopTrigger As Boolean = False) As Boolean
        Return Enqueue(New WorkItem With {
            .Kind = OperationKind.Disconnect,
            .Generation = generation,
            .Purpose = If(stopTrigger, "UserDisconnect", String.Empty)
        })
    End Function

    Friend Function TryCommand(
        command As String,
        purpose As String,
        generation As Integer
    ) As Boolean
        Return Enqueue(New WorkItem With {
            .Kind = OperationKind.Command,
            .Command = command,
            .Purpose = purpose,
            .Generation = generation
        })
    End Function

    Friend Function TryDiagnostics(reason As String, generation As Integer) As Boolean
        Return Enqueue(New WorkItem With {
            .Kind = OperationKind.Diagnostics,
            .Purpose = reason,
            .Generation = generation
        })
    End Function

    Private Function Enqueue(item As WorkItem) As Boolean
        SyncLock _queueGate
            If Interlocked.CompareExchange(_stopping, 0, 0) <> 0 Then Return False
            If item.Kind <> OperationKind.Disconnect AndAlso
               Not IsCurrentGeneration(item.Generation) Then Return False

            Try
                Return _queue.TryAdd(item)
            Catch ex As InvalidOperationException
                Return False
            End Try
        End SyncLock
    End Function

    ' Stop accepting work. Finish the in-flight SDK call, then prioritize LOFF.
    Friend Sub Shutdown()
        If Interlocked.Exchange(_stopping, 1) <> 0 Then Return

        SyncLock _queueGate
            Try
                _queue.CompleteAdding()
            Catch ex As InvalidOperationException
                ' Worker may have already stopped; UI has a bounded close timeout.
            End Try
        End SyncLock
    End Sub

    Private Sub WorkerLoop()
        Try
            For Each item As WorkItem In _queue.GetConsumingEnumerable()
                ' Do not execute queued LON/diagnostics after shutdown was requested.
                If Interlocked.CompareExchange(_stopping, 0, 0) <> 0 Then Exit For

                ' Disconnect is a cleanup barrier for older readers, not a read command.
                ' A manual LOFF must not be lost if a new connection was requested.
                If item.Kind = OperationKind.Disconnect Then
                    If _reader IsNot Nothing AndAlso
                       _readerGeneration >= item.Generation Then Continue For
                ElseIf Not IsCurrentGeneration(item.Generation) Then
                    Continue For
                End If

                If item.Kind = OperationKind.ReaderData Then
                    If _readerGeneration <> item.Generation Then Continue For
                    Dim capturedItem As WorkItem = item
                    PostToUi(Sub()
                                 EmitTextReceived(
                                     capturedItem.Generation,
                                     capturedItem.ReaderText
                                 )
                             End Sub)
                    Continue For
                End If

                If item.Kind = OperationKind.Diagnostics Then
                    ProcessDiagnostics(item)
                    Continue For
                End If

                Dim result As New OperationResult With {
                    .Kind = item.Kind,
                    .Generation = item.Generation,
                    .Purpose = item.Purpose,
                    .Response = String.Empty
                }

                Try
                    Select Case item.Kind
                        Case OperationKind.Discover
                            DiscoverReaders(item, result)

                        Case OperationKind.Connect
                            If Not IsCurrentGeneration(item.Generation) Then Continue For
                            CloseReader()
                            ' Cleanup may take time; recheck before opening a new reader.
                            If Not IsCurrentGeneration(item.Generation) Then Continue For

                            Dim reader As New ReaderAccessor()
                            _reader = reader
                            _readerGeneration = item.Generation
                            reader.IpAddress = item.IpAddress

                            If Not IsCurrentGeneration(item.Generation) Then
                                CloseReader()
                                Continue For
                            End If

                            Dim connectionGeneration As Integer = item.Generation
                            Dim connected As Boolean = reader.Connect(
                                Sub(data As Byte())
                                    If data Is Nothing OrElse data.Length = 0 Then Return

                                    Dim text As String = Encoding.ASCII.GetString(data)
                                    Enqueue(New WorkItem With {
                                        .Kind = OperationKind.ReaderData,
                                        .Generation = connectionGeneration,
                                        .ReaderText = text
                                    })
                                End Sub
                            )
                            If Not connected Then
                                Throw New InvalidOperationException("Keyence ReaderAccessor.Connect returned False.")
                            End If

                        Case OperationKind.Disconnect
                            If item.Purpose = "UserDisconnect" Then
                                StopAndCloseReader(result)
                            Else
                                CloseReader()
                            End If

                        Case OperationKind.Command
                            If _reader Is Nothing OrElse _readerGeneration <> item.Generation Then
                                Throw New InvalidOperationException("Keyence reader is not connected for this generation.")
                            End If

                            ' Recheck at the SDK boundary, without holding a lock across the call.
                            If Not IsCurrentGeneration(item.Generation) Then Continue For
                            result.Response = _reader.ExecCommand(item.Command)
                    End Select

                Catch ex As Exception
                    result.Failure = ex
                    If item.Kind = OperationKind.Connect Then CloseReader()
                End Try

                Dim completed As OperationResult = result
                PostToUi(Sub() EmitOperationCompleted(completed))
            Next
        Catch ex As Exception
            Dim failureMessage As String = ex.ToString()
            PostToUi(Sub() EmitWorkerFault(failureMessage))
        Finally
            If Interlocked.CompareExchange(_stopping, 0, 0) <> 0 Then
                Dim shutdownResult As New OperationResult With {
                    .Kind = OperationKind.Shutdown,
                    .Purpose = "Shutdown",
                    .Response = String.Empty
                }
                StopAndCloseReader(shutdownResult)
                PostToUi(Sub() EmitOperationCompleted(shutdownResult))
            Else
                CloseReader()
            End If

            ' No concurrent producers should use a disposed BlockingCollection.
            ' Reject further work before disposing the queue.
            Interlocked.Exchange(_stopping, 1)
            SyncLock _queueGate
                Try
                    _queue.Dispose()
                Catch
                End Try
            End SyncLock
        End Try
    End Sub

    ' Search only while disconnected, on the serialized worker, not the UI.
    Private Sub DiscoverReaders(item As WorkItem, result As OperationResult)
        Dim addresses As New HashSet(Of String)(StringComparer.Ordinal)
        Dim warnings As New List(Of String)()
        result.NicAddresses = New String() {}
        Dim searcher As ReaderSearcher = Nothing

        Try
            If _reader IsNot Nothing Then
                Throw New InvalidOperationException("Cannot discover readers while a reader is connected.")
            End If

            searcher = New ReaderSearcher()
            Dim nics As List(Of NicSearchResult) = searcher.ListUpNic()
            If nics Is Nothing Then Return
            result.NicAddresses = nics.Select(Function(nic) nic.NicIpAddr).ToArray()

            ' Prefer the known production subnet, but do not require .99.
            Dim ordered = nics.OrderBy(Function(nic) If(nic.NicIpAddr = "192.168.100.99", 0,
                                    If(nic.NicIpAddr.StartsWith("192.168.100.", StringComparison.Ordinal), 1, 2)))

            For Each nic As NicSearchResult In ordered
                If Not IsCurrentGeneration(item.Generation) Then Exit For
                If Not String.IsNullOrEmpty(item.IpAddress) AndAlso
                   nic.NicIpAddr <> item.IpAddress Then Continue For

                Try
                    For Each address As String In DiscoverOnNic(searcher, nic, item.Generation)
                        addresses.Add(address)
                    Next
                Catch ex As Exception
                    warnings.Add(nic.NicIpAddr & ": " & ex.Message)
                    ' Do not overlap a search that failed to stop.
                    If searcher.IsSearching Then Throw
                End Try

                If addresses.Contains("192.168.100.100") Then Exit For
            Next
        Finally
            result.ReaderAddresses = addresses.OrderBy(Function(address) address).ToArray()
            result.DiscoveryWarnings = warnings.ToArray()
            If searcher IsNot Nothing Then searcher.Dispose()
        End Try
    End Sub

    Private Function DiscoverOnNic(searcher As ReaderSearcher, nic As NicSearchResult,
                                   generation As Integer) As String()
        Dim gate As New Object()
        Dim found As New HashSet(Of String)(StringComparer.Ordinal)
        Dim accepting As Boolean = True
        searcher.SelectedNicSearchResult = nic

        Try
            If Not searcher.Start(
                Sub(detected As ReaderSearchResult)
                    If detected Is Nothing Then Return
                    SyncLock gate
                        If accepting AndAlso Not String.IsNullOrWhiteSpace(detected.IpAddress) Then
                            found.Add(detected.IpAddress.Trim())
                        End If
                    End SyncLock
                End Sub) Then
                Throw New InvalidOperationException("ReaderSearcher.Start returned False.")
            End If

            Dim started As Long = Stopwatch.GetTimestamp()
            While IsCurrentGeneration(generation) AndAlso
                  (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency < 5000
                SyncLock gate
                    If found.Contains("192.168.100.100") Then Exit While
                End SyncLock
                Thread.Sleep(50)
            End While
        Finally
            SyncLock gate
                accepting = False
            End SyncLock
            If searcher.IsSearching Then searcher.Stop()
            If searcher.IsSearching Then
                Throw New InvalidOperationException("Reader search stop not confirmed.")
            End If
        End Try

        SyncLock gate
            Return found.ToArray()
        End SyncLock
    End Function

    Private Sub ProcessDiagnostics(item As WorkItem)
        Dim output As New List(Of String)()
        Dim commands() As String = {"BUSYSTAT", "ERRSTAT", "RLOCK"}

        For Each command As String In commands
            If Not IsCurrentGeneration(item.Generation) Then Exit For
            Try
                If _reader Is Nothing OrElse _readerGeneration <> item.Generation Then
                    Throw New InvalidOperationException("Keyence reader is not connected for this generation.")
                End If

                If Not IsCurrentGeneration(item.Generation) Then Exit For
                Dim response As String = _reader.ExecCommand(command)
                If String.IsNullOrWhiteSpace(response) Then
                    output.Add("DIAG " + command + " -> no response | " + item.Purpose)
                Else
                    Dim normalized As String = response.Trim()
                    output.Add("DIAG " + command + " -> " + normalized + " | " + item.Purpose)

                    If command = "RLOCK" AndAlso
                       normalized.Equals("OK,RLOCK,LOCK", StringComparison.OrdinalIgnoreCase) Then
                        output.Add("DIAG WARNING: reader reports RLOCK=LOCK; no UNLOCK sent.")
                    End If
                End If
            Catch ex As Exception
                output.Add("DIAG " + command + " failed: " + ex.Message +
                           "; remaining diagnostics skipped.")
                Exit For
            End Try
        Next

        Dim capturedGeneration As Integer = item.Generation
        Dim messages() As String = output.ToArray()
        PostToUi(Sub() EmitDiagnosticCompleted(capturedGeneration, messages))
    End Sub

    Private Sub StopAndCloseReader(result As OperationResult)
        result.HadReader = _reader IsNot Nothing

        Try
            If result.HadReader Then result.Response = _reader.ExecCommand("LOFF")
        Catch ex As Exception
            result.Failure = ex
        Finally
            result.CleanupFailure = CloseReader()
        End Try
    End Sub

    Private Function CloseReader() As Exception
        Dim oldReader As ReaderAccessor = _reader
        _reader = Nothing
        _readerGeneration = -1
        If oldReader Is Nothing Then Return Nothing

        Dim failure As Exception = Nothing
        Try
            oldReader.Disconnect()
        Catch ex As Exception
            failure = ex
        End Try

        Try
            oldReader.Dispose()
        Catch ex As Exception
            If failure Is Nothing Then failure = ex
        End Try

        Return failure
    End Function

    Private Sub EmitOperationCompleted(result As OperationResult)
        RaiseEvent OperationCompleted(result)
    End Sub

    Private Sub EmitTextReceived(generation As Integer, value As String)
        RaiseEvent TextReceived(generation, value)
    End Sub

    Private Sub EmitDiagnosticCompleted(generation As Integer, lines As String())
        RaiseEvent DiagnosticCompleted(generation, lines)
    End Sub

    Private Sub EmitWorkerFault(message As String)
        RaiseEvent WorkerFault(message)
    End Sub

    Private Sub PostToUi(action As Action)
        Try
            _postToUi(action)
        Catch
            ' The UI may already have closed.
        End Try
    End Sub
End Class
