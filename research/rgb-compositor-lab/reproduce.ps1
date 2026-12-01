param(
    [Parameter(Mandatory)][string]$AppBuild,
    [string]$DotNet = 'dotnet',
    [string]$Python = 'python',
    [string]$RgbModels
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$AppBuild = (Resolve-Path -LiteralPath $AppBuild).Path
$expected = '5F7A591F8D8CAFBA62EACC2B0004723E300E8D370C11AA0F99ACCB86E2804857'
if ((Get-FileHash -LiteralPath "$AppBuild/Composa.Core.dll" -Algorithm SHA256).Hash -ne $expected) {
    throw 'AppBuild must contain the exact portable depth.16 Core.'
}
function Invoke-Checked([string]$Program,[string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program exited with $LASTEXITCODE." }
}
Invoke-Checked $DotNet @('build',"$root/Runner",'-c','Release',"-p:AppBuild=$AppBuild",'-o',"$root/bin")
$runner = "$root/bin/Composa.Core.Tests.dll"
if ($RgbModels) {
    $RgbModels = (Resolve-Path -LiteralPath $RgbModels).Path
    if (Get-ChildItem -LiteralPath $RgbModels -Filter '*moge*') { throw 'The RGB models directory must be independent of depth.' }
    $verification = Get-Content -LiteralPath "$root/segmentation-repro.json" -Raw | ConvertFrom-Json
    foreach ($model in $verification.models) {
        if ((Get-FileHash -LiteralPath "$RgbModels/$($model.Path)" -Algorithm SHA256).Hash -ne $model.Hash) {
            throw "Unexpected RGB model checksum for $($model.Path)."
        }
    }
    $previous = $env:COMPOSA_MODELS_DIR
    try {
        $env:COMPOSA_MODELS_DIR = $RgbModels
        Invoke-Checked $DotNet @($runner,'mask',$root)
    } finally {
        $env:COMPOSA_MODELS_DIR = $previous
    }
}
Invoke-Checked $Python @("$root/continue.py",'truth')
Invoke-Checked $DotNet @($runner,'depth',$root)
Invoke-Checked $Python @("$root/continue.py")
Invoke-Checked $DotNet @($runner,'candidate',$root)
Invoke-Checked $Python @("$root/evaluate.py")
Invoke-Checked $Python @("$root/gallery.py")
Invoke-Checked 'node' @("$root/verify-gallery.cjs")
