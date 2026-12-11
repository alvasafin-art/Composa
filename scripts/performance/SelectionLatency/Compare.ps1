param([Parameter(Mandatory)][string]$Before, [Parameter(Mandatory)][string]$After)
$ErrorActionPreference = 'Stop'
$a = Get-Content -Raw -LiteralPath $Before | ConvertFrom-Json
$b = Get-Content -Raw -LiteralPath $After | ConvertFrom-Json
if ($a.rows.Count -ne $b.rows.Count) { throw 'Scenario counts differ' }
for ($i = 0; $i -lt $a.rows.Count; $i++) {
    $left = $a.rows[$i]; $right = $b.rows[$i]
    foreach ($property in @('name', 'width', 'height', 'state', 'committed', 'undo', 'redo', 'cancel')) {
        $l = $left.$property | ConvertTo-Json -Depth 10 -Compress
        $r = $right.$property | ConvertTo-Json -Depth 10 -Compress
        if ($l -cne $r) { throw "Mismatch at row $i / $property" }
    }
    if ($null -ne $left.p50) {
        [pscustomobject]@{ Scenario = $left.name; Width = $left.width; Height = $left.height; BeforeP50 = $left.p50; AfterP50 = $right.p50; BeforeP95 = $left.p95; AfterP95 = $right.p95 }
    }
}
Write-Host "All $($a.rows.Count) scenario states match (SHA256 of full pixel spans)."
