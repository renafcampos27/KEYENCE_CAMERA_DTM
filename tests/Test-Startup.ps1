param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
# Verify real startup in an isolated folder without any Keyence DLLs.
# The main form must be visible even when the worker cannot load the SDK.
$dir = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
$exe = Join-Path $dir 'FirstStepApp.exe'
Copy-Item -LiteralPath $AssemblyPath -Destination $exe
Copy-Item -LiteralPath ($AssemblyPath + '.config') -Destination ($exe + '.config')
$p = $null
$q = $null
try {
    $p = Start-Process -FilePath $exe -WorkingDirectory $dir -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        Start-Sleep -Milliseconds 200
        $p.Refresh()
        if ($p.HasExited) { throw 'Application exited before opening a window.' }
    } until ($p.MainWindowHandle -ne [IntPtr]::Zero -or [DateTime]::UtcNow -ge $deadline)
    if ($p.MainWindowHandle -eq [IntPtr]::Zero) { throw 'Main window not created.' }
    if ($p.MainWindowTitle -notlike 'FirstStepApp v*') { throw ('Unexpected main window: ' + $p.MainWindowTitle) }

    $q = Start-Process -FilePath $exe -WorkingDirectory $dir -PassThru
    if (-not $q.WaitForExit(6000)) { throw 'Second instance did not exit after activation.' }
    if ($p.HasExited) { throw 'Second instance terminated original application.' }

    if (-not $p.CloseMainWindow()) { throw 'Could not request application close.' }
    if (-not $p.WaitForExit(11000)) { throw 'Application remained alive after shutdown deadline.' }
    Write-Host 'PASS: main window opens without SDK, second launch exits, shutdown terminates process.'
} finally {
    foreach ($process in @($q, $p)) {
        if ($null -ne $process -and -not $process.HasExited) {
            $process.Kill()
            [void]$process.WaitForExit(5000)
        }
    }
    Remove-Item -LiteralPath $dir -Recurse -Force
}
