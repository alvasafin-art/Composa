param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
$a=@(Get-Content -Raw $Before | ConvertFrom-Json)
$b=@(Get-Content -Raw $After | ConvertFrom-Json)
if($a.Count -ne $b.Count){throw 'Scenario counts differ'}
for($i=0;$i -lt $a.Count;$i++){
 foreach($key in @('name','iteration','hashes','oldHash','frame')){
  if(($a[$i].$key | ConvertTo-Json -Depth 12 -Compress) -cne ($b[$i].$key | ConvertTo-Json -Depth 12 -Compress)){throw "Mismatch row $i / $key"}
 }
}
Write-Host "All $($a.Count) scenario states match; full level and frame hashes are identical."
foreach($kind in @('Eight','Sixteen','ready-preparation')){
 $old=@($a | Where-Object name -eq $kind | Sort-Object ms)
 $new=@($b | Where-Object name -eq $kind | Sort-Object ms)
 [pscustomobject]@{Scenario=$kind;BeforeP50=$old[15].ms;BeforeP95=$old[29].ms;AfterP50=$new[15].ms;AfterP95=$new[29].ms;BeforeChecks=($old | Measure-Object checks -Sum).Sum;AfterChecks=($new | Measure-Object checks -Sum).Sum}
}
