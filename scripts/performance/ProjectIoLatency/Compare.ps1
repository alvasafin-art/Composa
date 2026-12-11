param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
$a=@(Get-Content -Raw (Join-Path $Before 'results.json')|ConvertFrom-Json)
$b=@(Get-Content -Raw (Join-Path $After 'results.json')|ConvertFrom-Json)
if($a.Count -ne $b.Count){throw 'Different sample counts'}
for($i=0;$i -lt $a.Count;$i++){
 foreach($key in @('name','iteration','phase','source','expected','actual','manifestHash')){
  if(($a[$i].$key|ConvertTo-Json -Depth 30 -Compress) -cne ($b[$i].$key|ConvertTo-Json -Depth 30 -Compress)){throw "Mismatch $i / $key"}
 }
}
Write-Host "All $($a.Count) source/snapshot/decoded-plane/profile/mask/manifest states match."
foreach($name in ($a.name|Select-Object -Unique)){
 foreach($phase in @('first','repeat','edited')){
  $old=@($a|Where-Object {$_.name -eq $name -and $_.phase -eq $phase})
  $new=@($b|Where-Object {$_.name -eq $name -and $_.phase -eq $phase})
  foreach($metric in @('saveMs','loadMs','fileBytes','allocated','workingSet')){
   [pscustomobject]@{Name=$name;Phase=$phase;Metric=$metric;Before=($old|Measure-Object -Property $metric -Average).Average;After=($new|Measure-Object -Property $metric -Average).Average}
  }
 }
}
