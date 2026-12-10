param(
    [Parameter(Mandatory)][string]$Dotnet,
    [Parameter(Mandatory)][string]$Before,
    [Parameter(Mandatory)][string]$After,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$env:COMPOSA_CLOSE_FIXTURES = (Resolve-Path $Fixtures).Path
Remove-Item Env:COMPOSA_CLOSE_HOLD -ErrorAction SilentlyContinue
$env:COMPOSA_CLOSE_DELAY_MS = '30000'
New-Item -ItemType Directory -Force $Output | Out-Null
foreach ($paint in @('0', '1')) {
    $env:COMPOSA_CLOSE_PAINT = $paint
    foreach ($item in @(@('before', $Before), @('after', $After))) {
        $name = "$($item[0])-paint-$paint"
        $env:COMPOSA_CLOSE_PERF = [IO.Path]::GetFullPath((Join-Path $Output "$name.json"))
        & $Dotnet $item[1] -class '*ClosedProjectMemoryTests' -nocolor *> (Join-Path $Output "$name.log")
        if ($LASTEXITCODE -ne 0) { throw "$name failed; see log" }
        $rows = Get-Content $env:COMPOSA_CLOSE_PERF -Raw | ConvertFrom-Json
        if ($item[0] -eq 'after') {
            foreach ($row in ($rows | Where-Object phase -Like '*diagnostic GC 2')) {
                if ($row.session -or ($row.layers -contains $true) -or ($row.pixels -contains $true) -or $row.mapped.Item2 -ne 0) {
                    throw "$name retained a closed model or mapped pixels at $($row.phase)"
                }
            }
            $beforeRows = Get-Content (Join-Path $Output "before-paint-$paint.json") -Raw | ConvertFrom-Json
            if (($beforeRows.hash -join '/') -ne ($rows.hash -join '/')) { throw "$name changed pixel hashes" }
        }
    }
}
