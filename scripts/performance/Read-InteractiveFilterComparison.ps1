param(
    [Parameter(Mandatory)] [string[]] $Baseline,
    [Parameter(Mandatory)] [string[]] $Candidate
)

$ErrorActionPreference = 'Stop'

function Measure-Distribution($Values) {
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    @{
        n = $sorted.Count
        p50 = [Math]::Round($sorted[[Math]::Ceiling($sorted.Count * .50) - 1], 2)
        p95 = [Math]::Round($sorted[[Math]::Ceiling($sorted.Count * .95) - 1], 2)
    }
}

function Read-Run([string] $Path) {
    $cases = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    foreach ($case in $cases) {
        $caseName = "$($case.depth)/$($case.kind)"
        if ($case.label) { $caseName += "/$($case.label)" }
        if ($null -ne $case.native) { $caseName += if ($case.native) { '/100%' } else { '/fit' } }
        Add-Member -InputObject $case -NotePropertyName scenario -NotePropertyValue $caseName -PassThru
    }
}

function Summarize($Cases) {
    $first = @()
    $gaps = @()
    $totalFrames = 0
    foreach ($case in $Cases) {
        if ($case.kind -eq 'Warp') {
            $first += $case.times[0]
            $totalFrames += $case.times.Count
            $gaps += $case.times | Select-Object -Skip 1
            continue
        }
        $frames = if ($case.kind -eq 'Liquify') { $case.frames } else { $case.snapshots }
        if ($frames.Count -eq 0) { continue }
        $totalFrames += $frames.Count
        $first += $frames[0]
        for ($i = 1; $i -lt $frames.Count; $i++) { $gaps += $frames[$i] - $frames[$i - 1] }
    }
    @{
        trials = $Cases.Count
        frames = $totalFrames
        first = Measure-Distribution $first
        between = Measure-Distribution $gaps
        input = Measure-Distribution @($Cases | ForEach-Object { $_.input ?? $_.preparation })
        afterRelease = Measure-Distribution @($Cases | ForEach-Object { $_.releaseMs })
        apply = Measure-Distribution @($Cases | ForEach-Object { $_.applyMs })
        hashes = @($Cases | ForEach-Object { $_.hash } | Sort-Object -Unique)
    }
}

$before = @($Baseline | ForEach-Object { Read-Run $_ })
$after = @($Candidate | ForEach-Object { Read-Run $_ })
$report = foreach ($group in ($before | Group-Object scenario | Sort-Object Name)) {
    $a = Summarize $group.Group
    $b = Summarize @($after | Where-Object scenario -EQ $group.Name)
    [pscustomobject]@{ scenario = $group.Name; A = $a; B = $b; equivalent = !(Compare-Object $a.hashes $b.hashes) }
}
ConvertTo-Json -InputObject @($report) -Depth 6
