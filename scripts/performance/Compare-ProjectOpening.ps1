param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
$a=@(Get-Content -Raw -LiteralPath $Before|ConvertFrom-Json)
$b=@(Get-Content -Raw -LiteralPath $After|ConvertFrom-Json)
if($a.Count -ne $b.Count){throw 'Scenario count differs'}
for($i=0;$i -lt $a.Count;$i++){
 foreach($key in @('name','pass','frame','size','depth','profile')){
  if(($a[$i].$key|ConvertTo-Json -Compress) -cne ($b[$i].$key|ConvertTo-Json -Compress)){throw "Frame/state mismatch row $i / $key"}
 }
}
Write-Host "All $($a.Count) first-frame states and full pixel-span hashes match."
foreach($kind in @('card','banner')){
 foreach($metric in @('frameMs','publicationMs','maxPump','maxGap','privateBytes','workingBytes')){
  $old=@($a|Where-Object name -eq $kind|ForEach-Object $metric|Sort-Object)
  $new=@($b|Where-Object name -eq $kind|ForEach-Object $metric|Sort-Object)
  [pscustomobject]@{Scenario=$kind;Metric=$metric;BeforeP50=$old[2];BeforeMax=$old[4];AfterP50=$new[2];AfterMax=$new[4]}
 }
}
