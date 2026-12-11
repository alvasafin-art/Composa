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
        if ($a.name -ne $b.name -or $a.mode -ne $b.mode -or $a.periodMs -ne $b.periodMs -or $a.count -ne $b.count) { throw 'Different scenarios or arrival schedules' }
        if ($b.count -and ($b.displayHz -ne 60 -or $a.displayHz -ne 60)) { throw 'Expected common 60 Hz display schedule' }
        if ($a.hash -ne $b.hash) { throw "Final pixels differ: $($b.name)/$($b.mode)" }; $checked++
        if ($b.oracle) {
            foreach ($property in $b.oracle.psobject.Properties) {
                if ($a.oracle.($property.Name) -ne $property.Value) { throw "Oracle pixels differ: $($b.name)/$($b.mode)/$($property.Name)" }; $checked++
            }
        }
        $all += [pscustomobject]@{version='before';row=$b}, [pscustomobject]@{version='after';row=$a}
    }
}
function Q($values,[double]$p) {
    $s=@($values|Where-Object{$null -ne $_}|Sort-Object)
    if (!$s.Count) {return $null}; [double]$s[[Math]::Min($s.Count-1,[Math]::Ceiling($s.Count*$p)-1)]
}
$metrics=@(foreach($group in ($all|Group-Object {$_.row.name+'/'+$_.row.mode})) {
    foreach($version in 'before','after') {
        $rows=@($group.Group|Where-Object version -eq $version|ForEach-Object row)
        [pscustomobject]@{name=$rows[0].name;mode=$rows[0].mode;version=$version;samples=$rows.Count;
            inputP95=(Q $rows.inputsMs .95);queuedP95=(Q $rows.queueDelayMs .95);pixelsP50=(Q $rows.latencyMs .5);pixelsP95=(Q $rows.latencyMs .95);
            ageP95=(Q $rows.displayAgeMs .95);ageMax=(Q $rows.displayAgeMs 1);behindP95=(Q $rows.behindEvents .95);
            finalP50=(Q $rows.finalAtMs .5);tailP95=(Q $rows.tailMs .95);shownP50=(Q $rows.uniqueShown .5);provisionalMax=(Q $rows.provisional 1);
            pumpP95=(Q $rows.pumpsMs .95);pumpMax=(Q $rows.pumpsMs 1);jitterMax=(Q $rows.postJitterMs 1);
            endInputP50=(Q $rows.inputMs .5);endCurrentP50=(Q $rows.currentMs .5)}
    }
})
[pscustomobject]@{pairs=$pairs.Count;checkedPixelStates=$checked;metrics=$metrics}|ConvertTo-Json -Depth 5|Set-Content (Join-Path $Results 'summary.json') -Encoding utf8
$metrics|Format-Table name,mode,version,queuedP95,pixelsP95,ageP95,finalP50,tailP95,shownP50,pumpP95,jitterMax,endCurrentP50 -AutoSize|Out-String -Width 240|Set-Content (Join-Path $Results 'summary.txt') -Encoding utf8
"$($pairs.Count) pairs; $checked pixel states matched on equal schedules"
