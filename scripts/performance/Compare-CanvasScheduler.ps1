param(
    [Parameter(Mandatory)][string]$Dotnet,
    [Parameter(Mandatory)][string]$Before,
    [Parameter(Mandatory)][string]$After,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Output,
    [int]$Pairs = 4,
    [string]$TestClass = 'CanvasSchedulerPerformance',
    [string]$OutputVariable = 'COMPOSA_SCHEDULER_PERF',
    [switch]$SkipActivityMonitoring,
    [string[]]$QueueUrls = @('http://127.0.0.1:8000/queue', 'http://127.0.0.1:8192/queue')
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Output | Out-Null
$env:COMPOSA_SCHEDULER_FIXTURES = (Resolve-Path $Fixtures).Path
$PID | Set-Content (Join-Path $Output "monitor.pid")
$activity = Join-Path $Output 'activity.jsonl'
$script:previousCpu = $null; $script:previousTime = $null
function Sample([string]$phase) {
    if ($SkipActivityMonitoring) { ([pscustomobject]@{ utc=[DateTime]::UtcNow.ToString("o"); phase=$phase; monitoring=$false; reason="User confirmed ComfyUI stopped" }|ConvertTo-Json -Compress)|Add-Content $activity -Encoding utf8; return $false }
    $now = [DateTime]::UtcNow; $queues = @(); $unknown = $false
    foreach ($url in $QueueUrls) {
        try {
            $q = Invoke-RestMethod -Uri $url -NoProxy -TimeoutSec 2
            if ($null -eq $q.queue_running -or $null -eq $q.queue_pending) { throw 'Queue unavailable' }
            $queues += [pscustomobject]@{ url=$url; running=@($q.queue_running).Count; pending=@($q.queue_pending).Count }
        } catch { $unknown = $true; $queues += [pscustomobject]@{ url=$url; unavailable=$true } }
    }
    $cpu = (Get-Process python,pythonw -ErrorAction SilentlyContinue | Measure-Object CPU -Sum).Sum
    $cpuRate = 0.0
    if ($null -ne $script:previousTime) { $cpuRate = [Math]::Max(0, ($cpu - $script:previousCpu) / ($now - $script:previousTime).TotalSeconds) }
    $script:previousTime = $now; $script:previousCpu = $cpu
    $gpu = (& nvidia-smi --query-gpu=utilization.gpu --format=csv,noheader,nounits 2>$null | Select-Object -First 1)
    $gpuPercent = -1; [void][int]::TryParse("$gpu", [ref]$gpuPercent)
    $busy = $unknown -or $gpuPercent -lt 0 -or $gpuPercent -gt 10 -or $cpuRate -gt .25 -or
        @($queues | Where-Object { $_.running -gt 0 -or $_.pending -gt 0 }).Count -gt 0
    $row = [pscustomobject]@{ utc=$now.ToString('o'); phase=$phase; queues=$queues; pythonCpuCores=$cpuRate; gpuPercent=$gpuPercent; contaminated=$busy }
    ($row | ConvertTo-Json -Depth 5 -Compress) | Add-Content $activity -Encoding utf8
    return $busy
}
$accepted = 0; $attempt = 0
while ($accepted -lt $Pairs -and $attempt -lt 24) {
    $attempt++
    $quiet = if ($SkipActivityMonitoring) { 4 } else { 0 }
    while ($quiet -lt 4) {
        if (Test-Path (Join-Path $Output "hold")) { [void](Sample "held"); $quiet = 0; Start-Sleep -Milliseconds 250; continue }
        if (Sample 'waiting') { $quiet = 0 } else { $quiet++ }
        Start-Sleep -Milliseconds 250
    }
    $order = if ($accepted % 2 -eq 0) { @('before','after') } else { @('after','before') }
    $contaminated = $false; $records = @()
    foreach ($version in $order) {
        while (Test-Path (Join-Path $Output "hold")) { $contaminated = $true; [void](Sample "held"); Start-Sleep -Milliseconds 250 }
        $name = "attempt-$attempt-$version"
        [Environment]::SetEnvironmentVariable($OutputVariable, [IO.Path]::GetFullPath((Join-Path $Output "$name.json")), 'Process')
        $binary = if ($version -eq 'before') { $Before } else { $After }
        if (Sample "$name-start") { $contaminated = $true }
        $process = Start-Process -FilePath $Dotnet -ArgumentList @(('"'+$binary+'"'),'-class',('*'+$TestClass),'-nocolor') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $Output "$name.log") -RedirectStandardError (Join-Path $Output "$name.err")
        $peakWorkingSet = 0L; $peakPrivate = 0L
        while (!$process.HasExited) {
            if (!$SkipActivityMonitoring -and (Sample $name)) { $contaminated = $true }
            try {
                $peakWorkingSet = [Math]::Max($peakWorkingSet, $process.WorkingSet64)
                $peakPrivate = [Math]::Max($peakPrivate, $process.PrivateMemorySize64)
            } catch { if (!$process.HasExited) { throw } }
            Start-Sleep -Milliseconds 250
            $process.Refresh()
        }
        $process.WaitForExit()
        [pscustomobject]@{ run=$name; pollMs=250; workingSet=$peakWorkingSet; privateBytes=$peakPrivate; exitCode=$process.ExitCode } |
            ConvertTo-Json -Compress | Add-Content (Join-Path $Output 'process-memory.jsonl') -Encoding utf8
        if ($process.ExitCode -ne 0) { throw "$name failed, see log" }
        if (Sample "$name-end") { $contaminated = $true }
        $records += $name
    }
    if (!$contaminated) { $accepted++ }
    [pscustomobject]@{ attempt=$attempt; order=$order; records=$records; contaminated=$contaminated; accepted=$accepted } |
        ConvertTo-Json -Compress | Add-Content (Join-Path $Output 'pairs.jsonl') -Encoding utf8
}
if ($accepted -lt $Pairs) { throw 'Insufficient uncontaminated pairs' }
