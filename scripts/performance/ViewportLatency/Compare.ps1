param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
$a=@(Get-Content -Raw $Before | ConvertFrom-Json)
$b=@(Get-Content -Raw $After | ConvertFrom-Json)
if($a.Count -ne $b.Count){throw 'Scenario count differs'}
for($i=0;$i -lt $a.Count;$i++){
 foreach($key in @('name','pass','hash','mismatchedRows')){
  if(($a[$i].$key | ConvertTo-Json -Compress) -cne ($b[$i].$key | ConvertTo-Json -Compress)){throw "Mismatch row $i / $key"}
 }
}
Write-Host "All $($a.Count) full-span frame hashes and baseline partial-grid characteristics match."
foreach($kind in @('hidden','cold','warm')){
 $old=@($a | Where-Object name -eq $kind | Sort-Object ms)
 $new=@($b | Where-Object name -eq $kind | Sort-Object ms)
 [pscustomobject]@{Scenario=$kind;BeforeP50=$old[15].ms;BeforeP95=$old[29].ms;AfterP50=$new[15].ms;AfterP95=$new[29].ms;BeforePyramidCalls=($old | Measure-Object calls -Sum).Sum;AfterPyramidCalls=($new | Measure-Object calls -Sum).Sum}
}
