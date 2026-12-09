param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
if ([IntPtr]::Size -ne 4) { throw 'Expected an x86 PowerShell process.' }

$assembly = [Reflection.Assembly]::LoadFrom($AssemblyPath)
$type = $assembly.GetType('FirstStepApp.Form1', $true)
$method = $type.GetMethod('AppendRotatingLog', [Reflection.BindingFlags]'NonPublic, Static')
if ($null -eq $method) { throw 'Log rotation method not found.' }

$dir = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
$log = Join-Path $dir 'KeyenceTrigger.log'
$limit = 5MB
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Append-Log([string]$Message) {
    [void]$method.Invoke($null, [object[]]@($log, $Message))
}
function Set-LogLength([long]$Length) {
    $stream = [IO.File]::Open($log, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write)
    try { $stream.SetLength($Length) } finally { $stream.Dispose() }
}

try {
    Append-Log 'first'
    Append-Log 'second'
    Assert-True ([IO.File]::ReadAllText($log) -eq ("first" + [Environment]::NewLine + "second" + [Environment]::NewLine)) 'Normal append failed.'
    Assert-True (-not [IO.File]::Exists("$log.1")) 'Premature rotation.'

    [IO.File]::WriteAllText("$log.1", 'archive-one')
    [IO.File]::WriteAllText("$log.2", 'archive-two')
    [IO.File]::WriteAllText("$log.3", 'discard-me')

    $unicodeRecord = [string][char]0xE9
    $recordBytes = $utf8.GetByteCount($unicodeRecord + [Environment]::NewLine)
    Set-LogLength ($limit - $recordBytes)
    Append-Log $unicodeRecord
    Assert-True ((Get-Item -LiteralPath $log).Length -eq $limit) 'UTF-8 exact byte boundary failed.'
    Assert-True ([IO.File]::ReadAllText("$log.1") -eq 'archive-one') 'Exact boundary rotated unexpectedly.'

    Append-Log 'new-current'
    Assert-True ((Get-Item -LiteralPath "$log.1").Length -eq $limit) 'Archive size incorrect.'
    Assert-True ([IO.File]::ReadAllText("$log.2") -eq 'archive-one') 'Archive order incorrect.'
    Assert-True ([IO.File]::ReadAllText("$log.3") -eq 'archive-two') 'Oldest archive not replaced.'
    Assert-True ([IO.File]::ReadAllText($log) -eq ('new-current' + [Environment]::NewLine)) 'New active log incorrect.'

    Set-LogLength $limit
    Append-Log ('x' * 70000)
    $text = [IO.File]::ReadAllText($log)
    Assert-True ($text.EndsWith(' [TRUNCATED]' + [Environment]::NewLine)) 'Oversize entry not marked.'
    Assert-True ($text.Length -lt 70000) 'Oversize entry not truncated.'
    Assert-True ((Get-Item -LiteralPath $log).Length -le $limit) 'Current log exceeds cap.'
    Assert-True (@(Get-ChildItem -LiteralPath $dir -File).Count -eq 4) 'Archive count incorrect.'

    Set-LogLength ($limit + 10)
    Append-Log 'legacy rollover'
    Assert-True ((Get-Item -LiteralPath "$log.1").Length -eq ($limit + 10)) 'Legacy oversized log was lost.'
    Assert-True ((Get-Item -LiteralPath $log).Length -le $limit) 'Legacy rollover failed.'

    Write-Host 'PASS: append, exact UTF-8 byte limit, rotation, archive order/count, truncation and legacy rollover.'
} finally {
    Remove-Item -LiteralPath $dir -Recurse -Force
}
