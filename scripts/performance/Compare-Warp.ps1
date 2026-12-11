param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
$a=@(Get-Content -Raw $Before|ConvertFrom-Json);$b=@(Get-Content -Raw $After|ConvertFrom-Json)
if($a.Count -ne $b.Count){throw 'Sample counts differ'}
for($i=0;$i -lt $a.Count;$i++){
 foreach($key in @('depth','round','phase','iteration','folded','masked','scale','width','height','bounds','hash')){
  if($a[$i].$key -cne $b[$i].$key){throw "Mismatch row $i / $key"}
 }
}
Write-Host "All $($a.Count) full pixel hashes and scenario states match."
function Quantile($values,$q){$s=@($values|Sort-Object);if($s.Count){$s[[Math]::Max(0,[int][Math]::Ceiling($s.Count*$q)-1)]}}
foreach($group in ($a|Group-Object depth,phase,folded,masked,scale)){
 $old=@($group.Group|Where-Object {($_.round -eq $null -or $_.round -gt 0) -and ($_.phase -ne $null -or $_.iteration -gt 0)})
 $key=$group.Group[0]; $new=@($b|Where-Object { $_.depth -eq $key.depth -and $_.phase -eq $key.phase -and $_.folded -eq $key.folded -and $_.masked -eq $key.masked -and $_.scale -eq $key.scale }|Where-Object {($_.round -eq $null -or $_.round -gt 0) -and ($_.phase -ne $null -or $_.iteration -gt 0)})
 foreach($metric in @('inputMs','frameMs','ms','Warp tessellation and rasterization')){
  $get={param($r)if($metric -eq 'Warp tessellation and rasterization'){if($r.trace){($r.trace.Stages|Where-Object Name -eq $metric|Measure-Object Milliseconds -Sum).Sum}}else{$r.$metric}}
  $v=@($old|ForEach-Object {& $get $_}|Where-Object {$null -ne $_});$w=@($new|ForEach-Object {& $get $_}|Where-Object {$null -ne $_})
  if($v.Count){[pscustomobject]@{Scenario=$group.Name;Metric=$metric;N=$v.Count;BeforeP50=Quantile $v .5;BeforeP95=Quantile $v .95;AfterP50=Quantile $w .5;AfterP95=Quantile $w .95}}
 }
}
