param([Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
$pairs = @(Get-Content (Join-Path $Results 'pairs.jsonl') | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { !$_.contaminated })
$all = @(); $checked = 0; $shown = 0; $uniqueShown = 0
foreach ($pair in $pairs) {
    $before = @(Get-Content (Join-Path $Results "attempt-$($pair.attempt)-before.json") -Raw | ConvertFrom-Json)
    $after = @(Get-Content (Join-Path $Results "attempt-$($pair.attempt)-after.json") -Raw | ConvertFrom-Json)
    if ($before.Count -ne $after.Count) { throw 'Different state counts' }
    for ($i = 0; $i -lt $before.Count; $i++) {
        $b = $before[$i]; $a = $after[$i]
        if ($a.depth -ne $b.depth -or $a.masked -ne $b.masked -or $a.mode -ne $b.mode -or $a.i -ne $b.i) { throw 'Different scenarios' }
        if ($b.hash) {
            $checked++
            if ($b.hash -ne $a.hash) { throw "Pixel mismatch: pair=$($pair.attempt), depth=$($b.depth), masked=$($b.masked), mode=$($b.mode), i=$($b.i)" }
        }
        foreach ($version in 'before', 'after') {
            $row = if ($version -eq 'before') { $b } else { $a }
            if ($row.mode -eq 'burst') {
                $uniqueShown += @($row.shown | Select-Object -ExpandProperty i -Unique).Count
                foreach ($draw in $row.shown) {
                    $reference = @($before | Where-Object { $_.depth -eq $row.depth -and $_.masked -eq $row.masked -and $_.mode -eq 'isolated' -and $_.i -eq $draw.i })
                    if ($reference.Count -ne 1 -or $draw.Hash -ne $reference[0].hash) { throw "Incoherent shown mesh: $version i=$($draw.i)" }
                    $shown++
                }
            }
            $all += [pscustomobject]@{ version=$version; row=$row }
        }
    }
}
function Q($values, [double]$p) {
    $sorted = @($values | Where-Object { $null -ne $_ } | Sort-Object)
    if (!$sorted.Count) { return $null }
    return [double]$sorted[[Math]::Min($sorted.Count - 1, [Math]::Ceiling($sorted.Count * $p) - 1)]
}
$metrics = @(foreach ($depth in 'Eight', 'Sixteen') {
    foreach ($masked in $false, $true) {
        foreach ($mode in 'start', 'isolated', 'burst', 'release', 'commit', 'immediate-end', 'pulse', 'burst-pulse') {
            foreach ($version in 'before', 'after') {
                $rows = @($all | Where-Object { $_.version -eq $version -and $_.row.depth -eq $depth -and $_.row.masked -eq $masked -and $_.row.mode -eq $mode } | ForEach-Object row)
                [pscustomobject]@{ depth=$depth; masked=$masked; mode=$mode; version=$version; samples=$rows.Count;
                    inputP50=(Q $rows.inputMs .5); inputP95=(Q $rows.inputMs .95); inputMax=(Q $rows.inputMs 1);
                    currentP50=(Q $rows.currentMs .5); currentP95=(Q $rows.currentMs .95);
                    durationP50=(Q $rows.durationMs .5); tailP95=(Q $rows.tailMs .95);
                    ageP95=(Q $rows.ages .95); shownAgeP50=(Q $rows.shown.ageMs .5); shownAgeP95=(Q $rows.shown.ageMs .95);
                    firstShownAgeP95=(Q @($rows | ForEach-Object { $_.shown | Group-Object i | ForEach-Object { $_.Group[0].ageMs } }) .95);
                    shownFramesP50=(Q @($rows | ForEach-Object { @($_.shown | Select-Object -ExpandProperty i -Unique).Count }) .5);
                    pulseP95=(Q $rows.gaps .95); pulseMax=(Q $rows.gaps 1) }
            }
        }
    }
})
[pscustomobject]@{ pairs=$pairs.Count; checkedPixelStates=$checked; checkedShownObservations=$shown; checkedUniqueShownMeshes=$uniqueShown; metrics=$metrics } | ConvertTo-Json -Depth 6 |
    Set-Content (Join-Path $Results 'summary.json') -Encoding utf8
$metrics | Format-Table depth,masked,mode,version,inputP50,inputP95,currentP50,durationP50,shownAgeP95,shownFramesP50,pulseP95,pulseMax -AutoSize |
    Out-String -Width 240 | Set-Content (Join-Path $Results 'summary.txt') -Encoding utf8
"$($pairs.Count) pairs; $checked exact pixel states, $shown shown observations ($uniqueShown unique meshes) matched"
