param([Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
$pairs = @(Get-Content (Join-Path $Results 'pairs.jsonl') | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { !$_.contaminated })
$all = @(); $checked = 0
foreach ($pair in $pairs) {
    $before = @(Get-Content (Join-Path $Results "attempt-$($pair.attempt)-before.json") -Raw | ConvertFrom-Json)
    $after = @(Get-Content (Join-Path $Results "attempt-$($pair.attempt)-after.json") -Raw | ConvertFrom-Json)
    if ($before.Count -ne $after.Count) { throw 'Different state counts' }
    for ($i = 0; $i -lt $before.Count; $i++) {
        $b = $before[$i]; $a = $after[$i]
        if ($a.name -ne $b.name -or $a.mode -ne $b.mode -or $a.x -ne $b.x) { throw 'Different scenarios' }
        if ($b.hash) {
            $checked++
            if ($b.hash -ne $a.hash) { throw "Pixel mismatch: pair=$($pair.attempt), name=$($b.name), mode=$($b.mode), x=$($b.x)" }
        }
        foreach ($version in 'before', 'after') {
            $row = if ($version -eq 'before') { $b } else { $a }
            $all += [pscustomobject]@{ version=$version; row=$row; movingPan=($a.current -gt 1 -or $b.current -gt 1) }
        }
    }
}
function Q($values, [double]$p) {
    $sorted = @($values | Where-Object { $null -ne $_ } | Sort-Object)
    if (!$sorted.Count) { return $null }
    return [double]$sorted[[Math]::Min($sorted.Count - 1, [Math]::Ceiling($sorted.Count * $p) - 1)]
}
$metrics = @(foreach ($name in 'card', 'banner', 'photo') {
    foreach ($mode in 'local', 'scattered', 'active', 'pan', 'memory') {
        foreach ($version in 'before', 'after') {
            $rows = @($all | Where-Object { $_.version -eq $version -and $_.row.name -eq $name -and $_.row.mode -eq $mode -and ($mode -ne 'pan' -or $_.movingPan) } | ForEach-Object row)
            [pscustomobject]@{ name=$name; mode=$mode; version=$version; samples=$rows.Count;
                durationP50=(Q $rows.durationMs .5); activeP50=(Q $rows.ms .5); tailP95=(Q $rows.tailMs .95);
                panP50=(Q $rows.current .5); panP95=(Q $rows.current .95);
                inputP95=(Q $rows.inputs .95); pumpP95=(Q $rows.pumps .95); activePauseP95=(Q $rows.pauses .95);
                ageP95=(Q $rows.ages .95); pulseP95=(Q $rows.pulseGaps .95); pulseMax=(Q $rows.pulseGaps 1);
                jobsP50=(Q $rows.work.jobs .5); copiedBytesP50=((Q $rows.work.copiedPixels .5) * 4);
                renderedPixelsP50=(Q $rows.work.renderedPixels .5); bufferBytesMax=(Q $rows.work.bufferBytes 1);
                compositionP50=(Q @($rows | ForEach-Object { ($_.trace.Stages | Where-Object Name -eq 'CPU composition bands').Milliseconds }) .5);
                workingSetP50=(Q $rows.workingSet .5); privateBytesP50=(Q $rows.privateBytes .5); peakWorkingSetP50=(Q $rows.peakWorkingSet .5) }
        }
    }
})
[pscustomobject]@{ pairs=$pairs.Count; checkedPixelStates=$checked; metrics=$metrics } | ConvertTo-Json -Depth 6 |
    Set-Content (Join-Path $Results 'summary.json') -Encoding utf8
$metrics | Format-Table name,mode,version,durationP50,panP50,activePauseP95,ageP95,copiedBytesP50,bufferBytesMax,compositionP50 -AutoSize |
    Out-String -Width 220 | Set-Content (Join-Path $Results 'summary.txt') -Encoding utf8
"$($pairs.Count) pairs; $checked exact pixel states matched"
