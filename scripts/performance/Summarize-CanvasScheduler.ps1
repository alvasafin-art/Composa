param([Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
$accepted = @(Get-Content (Join-Path $Results 'pairs.jsonl') | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { !$_.contaminated })
$all = @(); $checked = 0
foreach ($pair in $accepted) {
    $b = Get-Content (Join-Path $Results "attempt-$($pair.attempt)-before.json") -Raw | ConvertFrom-Json
    $a = Get-Content (Join-Path $Results "attempt-$($pair.attempt)-after.json") -Raw | ConvertFrom-Json
    if ($a.Count -ne $b.Count) { throw "Different state count in pair $($pair.attempt)" }
    for ($i=0; $i -lt $b.Count; $i++) {
        if ($a[$i].name -ne $b[$i].name -or $a[$i].mode -ne $b[$i].mode -or $a[$i].i -ne $b[$i].i -or $a[$i].factor -ne $b[$i].factor) { throw 'Mismatched scenarios' }
        if ($b[$i].hash) {
            $checked++
            if ($b[$i].hash -ne $a[$i].hash) { throw "Pixel mismatch pair=$($pair.attempt) case=$($b[$i].name) mode=$($b[$i].mode) index=$($b[$i].i) factor=$($b[$i].factor)" }
        }
    }
    foreach ($version in 'before','after') {
        $data = if ($version -eq 'before') { $b } else { $a }
        foreach ($row in $data) { $all += [pscustomobject]@{ version=$version; pair=$pair.attempt; row=$row } }
    }
}
function Quantile($values, [double]$p) {
    $sorted = @($values | Where-Object { $null -ne $_ } | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    return [double]$sorted[[Math]::Min($sorted.Count-1,[Math]::Max(0,[Math]::Ceiling($p*$sorted.Count)-1))]
}
$metrics = @(foreach ($name in 'card','banner','photo') {
    foreach ($mode in 'first','isolated','zoom','cold','burst','uiPulse') {
        foreach ($version in 'before','after') {
            $rows = @($all | Where-Object { $_.version -eq $version -and $_.row.name -eq $name -and $_.row.mode -eq $mode } | ForEach-Object row)
            [pscustomobject]@{ name=$name; mode=$mode; version=$version; samples=$rows.Count;
                inputP50=(Quantile $rows.inputMs .5); uiP50=(Quantile $rows.uiMs .5); uiP95=(Quantile $rows.uiMs .95); uiMax=(Quantile $rows.uiMs 1);
                currentP50=(Quantile $rows.currentMs .5); currentP95=(Quantile $rows.currentMs .95);
                pulseP95=(Quantile $rows.gaps .95); pulseMax=(Quantile $rows.gaps 1);
                ageP95=(Quantile $rows.ages .95); tailP95=(Quantile $rows.tailMs .95);
                burstPumpP95=(Quantile $rows.pumps .95); durationP50=(Quantile $rows.durationMs .5);
                observedVersionsP50=(Quantile $rows.uniquePresentedVersions .5) }
        }
    }
})
[pscustomobject]@{ pairs=$accepted.Count; checkedPixelStates=$checked; metrics=$metrics } |
    ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Results 'summary.json') -Encoding utf8
$metrics | Format-Table name,mode,version,uiP50,uiP95,currentP50,currentP95,pulseP95,pulseMax,ageP95 -AutoSize |
    Out-String -Width 220 | Set-Content (Join-Path $Results 'summary.txt') -Encoding utf8
"$($accepted.Count) pairs; $checked exact pixel states matched"
