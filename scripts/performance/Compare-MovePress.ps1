param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
$a=@(Get-Content -Raw $Before|ConvertFrom-Json);$b=@(Get-Content -Raw $After|ConvertFrom-Json)
if($a.Count -ne $b.Count){throw 'Sample counts differ'}
for($i=0;$i -lt $a.Count;$i++){foreach($key in @('name','iteration','events','active','focus','hash')){if($a[$i].$key -cne $b[$i].$key){throw "Mismatch row $i / $key"}}}
Write-Host "All $($a.Count) frame, selection-event and focus states match."
foreach($kind in @('card','banner')){
 foreach($metric in @('inputMs','frameMs','Options decision','Options rebuild','Options refresh','Options forced layout','Options properties build','Main window layer update options')){
  $get={param($row)if($metric -in @('inputMs','frameMs')){$row.$metric}else{[double](($row.trace.Stages|Where-Object Name -eq $metric|Measure-Object Milliseconds -Sum).Sum)}}
  $old=@($a|Where-Object name -eq $kind|ForEach-Object{& $get $_}|Sort-Object);$new=@($b|Where-Object name -eq $kind|ForEach-Object{& $get $_}|Sort-Object)
  [pscustomobject]@{Scenario=$kind;Metric=$metric;BeforeP50=$old[7];BeforeMax=$old[14];AfterP50=$new[7];AfterMax=$new[14]}
 }
}
