[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$PythonPackages,
    [string]$Dotnet = 'dotnet',
    [string]$RestoreSources
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$pythonHome = Split-Path -Parent (Resolve-Path -LiteralPath $Python).Path
$packages = (Resolve-Path -LiteralPath $PythonPackages).Path
if ((Test-Path -LiteralPath $output) -and (Get-ChildItem -LiteralPath $output -Force)) {
    throw 'Choose an empty output directory.'
}

$pythonFiles = @('python.exe', 'python3.dll', 'python312.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'LICENSE.txt', 'DLLs', 'Lib')
$packageFiles = @('cv2', 'numpy', 'numpy.libs', 'PIL', 'numpy-2.2.6.dist-info', 'pillow-12.0.0.dist-info', 'opencv_python_headless-4.12.0.88.dist-info')
foreach ($file in $pythonFiles) { $null = Get-Item -LiteralPath "$pythonHome/$file" }
foreach ($file in $packageFiles) { $null = Get-Item -LiteralPath "$packages/$file" }
$models = "$source/src/Composa.Core/Models"
foreach ($name in 'moge2_vits_normal', 'vitmatte_small', 'efficient_sam_vitt_encoder', 'efficient_sam_vitt_decoder', 'u2netp') {
    $null = Get-Item -LiteralPath "$models/$name.onnx"
}

$commit = & git -C $source rev-parse HEAD
if ($LASTEXITCODE) { throw 'Could not determine the source commit.' }
$current = Join-Path $output 'current'
$publish = @('publish', "$source/src/Composa.App/Composa.App.csproj", '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '-o', $current, '-p:UpdateChannel=scene-geometry-preview',
    "-p:SceneDepthCommit=$commit", '-p:SceneDepthChange=Wide-band depth coverage and sky fog', '-p:DebugType=none')
if ($RestoreSources) { $publish += "-p:RestoreSources=$RestoreSources" }
& $Dotnet @publish
if ($LASTEXITCODE) { throw 'Composa publish failed.' }

$runtime = Join-Path $current 'depth-processing'
New-Item -ItemType Directory -Path $runtime, "$runtime/packages", "$runtime/Lib" -Force | Out-Null
foreach ($file in $pythonFiles | Where-Object { $_ -ne 'Lib' }) {
    Copy-Item -LiteralPath "$pythonHome/$file" -Destination $runtime -Recurse
}
Get-ChildItem -LiteralPath "$pythonHome/Lib" -Force | Where-Object Name -notin 'site-packages', '__pycache__', 'test' |
    Copy-Item -Destination "$runtime/Lib" -Recurse
foreach ($file in $packageFiles) { Copy-Item -LiteralPath "$packages/$file" -Destination "$runtime/packages" -Recurse }
foreach ($file in 'continue.py', 'desktop_depth.py', 'cases.json') { Copy-Item -LiteralPath "$PSScriptRoot/$file" -Destination $runtime }
foreach ($name in 'efficient_sam_vitt_encoder', 'efficient_sam_vitt_decoder', 'u2netp') {
    Copy-Item -LiteralPath "$models/$name.onnx" -Destination "$current/models"
}
& "$runtime/python.exe" -I -B -c "import sys; from pathlib import Path; sys.path.insert(0, str(Path(sys.executable).parent)); import desktop_depth"
if ($LASTEXITCODE) { throw 'The bundled depth worker could not load.' }
Write-Output (Join-Path $current 'composa.exe')
