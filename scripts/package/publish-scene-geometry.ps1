param(
    [string]$Commit,
    [string]$WorkspaceRoot = 'D:/Composa-Depth',
    [string]$DotnetExe = $env:COMPOSA_DEPTH_DOTNET
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$root = (Resolve-Path -LiteralPath $WorkspaceRoot).Path.TrimEnd([char[]]@('\','/'))
$branch = 'codex/scene-geometry-preview'
$package = 'ComposaSceneDepth'
$channel = 'scene-geometry-win-x64'
$rid = 'win-x64'
$base = (Get-Content -LiteralPath "$PSScriptRoot/scene-geometry-base.txt" -Raw).Trim()

function Git-Value {
    $value = git -C $source @args
    if ($LASTEXITCODE) { throw "git failed: $args" }
    return "$value".Trim()
}

$head = Git-Value rev-parse "refs/heads/$branch"
$sha = if ($Commit) { Git-Value rev-parse "$Commit^{commit}" } else { $head }
git -C $source merge-base --is-ancestor $sha $head
if ($LASTEXITCODE) { throw 'Commit is outside the scene geometry branch.' }
git -C $source merge-base --is-ancestor $base $sha
if ($LASTEXITCODE -or $sha -eq $base) { throw "Commit must follow the recorded branch base $base." }
$count = [int](Git-Value rev-list --first-parent --count "$base..$sha")
$version = "1.0.0-depth.$count"
$short = $sha.Substring(0,8)
$change = Git-Value log -1 '--format=%s' $sha
if ($change.Length -gt 120 -or $change -match '[;%,]') { throw 'Use a short commit subject without semicolons, percent signs or commas.' }

$feed = [IO.Directory]::CreateDirectory("$root/feed").FullName
$null = [IO.Directory]::CreateDirectory("$root/builds")
$null = [IO.Directory]::CreateDirectory("$root/logs")
$null = [IO.Directory]::CreateDirectory("$root/temp")
$lockPath = Join-Path $root 'publisher.lock'
$lock = $null
$limit = [DateTime]::UtcNow.AddMinutes(20)
while (!$lock) {
    try { $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch [System.IO.IOException] {
        if ([DateTime]::UtcNow -gt $limit) { throw }
        Start-Sleep -Seconds 2
    }
}

function Publish-File([string]$Path, [string]$Name, [string]$ExpectedHash) {
    $destination = Join-Path $feed $Name
    if (Test-Path -LiteralPath $destination) {
        if ((Get-FileHash -LiteralPath $destination).Hash -ne $ExpectedHash) { throw "Immutable publication conflicts with $Name." }
        return
    }
    $part = "$destination.$([Guid]::NewGuid().ToString('N')).part"
    try {
        Copy-Item -LiteralPath $Path -Destination $part
        if ((Get-FileHash -LiteralPath $part).Hash -ne $ExpectedHash) { throw "SHA-256 mismatch copying $Name." }
        [IO.File]::Move($part,$destination)
    } finally {
        if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part }
    }
}

try {
    $index = Join-Path $feed "releases.$channel.json"
    $previous = $null
    $oldAssets = @()
    if (Test-Path -LiteralPath $index) {
        $old = Get-Content -LiteralPath $index -Raw | ConvertFrom-Json
        if ($old.Publication.PackageId -ne $package -or $old.Publication.Channel -ne $channel -or
             $old.Publication.Branch -ne $branch -or $old.Publication.BaseCommit -ne $base) { throw 'Feed identity differs.' }
        if ($old.Publication.Commit -eq $sha) {
            Write-Output "$version ($short) already published."
            return
        }
        if ([semver]$old.Publication.Version -ge [semver]$version) { throw "Refusing to replace $($old.Publication.Version) with $version." }
        git -C $source merge-base --is-ancestor $old.Publication.Commit $sha
        if ($LASTEXITCODE) { throw 'Refusing a non-forward change to the publication index.' }
        $oldAssets = @($old.Assets)
        foreach ($asset in $oldAssets) {
            $oldFile = Get-Item -LiteralPath (Join-Path $feed $asset.FileName)
            if ($oldFile.Length -ne $asset.Size -or (Get-FileHash -LiteralPath $oldFile.FullName).Hash -ne $asset.SHA256) {
                throw "Previously published asset changed: $($asset.FileName)"
            }
        }
        $previous = Join-Path $feed "$package-$($old.Publication.Version)-$channel-full.nupkg"
        if (!(Test-Path -LiteralPath $previous)) { throw 'Prior release package missing.' }
    }

    $env:TEMP = "$root/temp"
    $env:TMP = "$root/temp"
    $env:TMPDIR = $env:TMP
    $env:VELOPACK_TEMP = "$root/temp/velopack"
    $env:DOTNET_CLI_HOME = "$root/dotnet-home"
    $env:NUGET_PACKAGES = "$root/nuget"
    $env:NUGET_HTTP_CACHE_PATH = "$root/nuget-http"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    if (!$DotnetExe) { $DotnetExe = (Get-Command dotnet -CommandType Application).Source }
    $DotnetExe = (Resolve-Path -LiteralPath $DotnetExe).Path
    $env:DOTNET_ROOT = Split-Path -Parent $DotnetExe
    $vpk = "$root/tools/vpk.exe"
    if (!(Test-Path -LiteralPath $vpk)) { throw "Install vpk 1.2.161 at $vpk first." }
    $run = [IO.Directory]::CreateDirectory("$root/builds/$version-$short-$([Guid]::NewGuid().ToString('N').Substring(0,6))").FullName
    $tree = "$run/publish"
    $snapshot = "$run/source"
    $zip = "$run/source.zip"
    git -C $source archive --format=zip "--output=$zip" $sha
    if ($LASTEXITCODE) { throw 'Could not snapshot the source commit.' }
    Expand-Archive -LiteralPath $zip -DestinationPath $snapshot
    $models = [ordered]@{
        'efficient_sam_vits_encoder.onnx' = '4cacbb23c6903b1acf87f1d77ed806b840800c5fcd4ac8f650cbffed474b8896'
        'efficient_sam_vits_decoder.onnx' = '4727baf23dacfb51d4c16795b2ac382c403505556d0284e84c6ff3d4e8e36f22'
        'vitmatte_small.onnx' = 'bf28d2e0be2c073286e88d60ad649d7123da2749a2d99133fd1098d5887e0225'
        'moge2_vits_normal.onnx' = '7e52bc32741b33b8136342f776d7a71936f80464cb4b24c620411410fb35a086'
    }
    foreach ($model in $models.Keys) {
        $inputPath = "$source/src/Composa.Core/Models/$model"
        if ((Get-FileHash -LiteralPath $inputPath).Hash -ne $models[$model]) { throw "Pinned model differs: $model." }
        Copy-Item -LiteralPath $inputPath -Destination "$snapshot/src/Composa.Core/Models/$model"
    }
    & $DotnetExe publish "$snapshot/src/Composa.App/Composa.App.csproj" -c Release -r $rid --self-contained true -o $tree '-p:UseDirectML=true' "-p:DirectMLRid=$rid" '-p:DebugType=none' '-p:MinVerSkip=true' "-p:Version=$version" "-p:SourceRevisionId=$sha" '-p:UpdateChannel=scene-geometry-preview' "-p:SceneDepthFeed=$feed" "-p:SceneDepthCommit=$sha" "-p:SceneDepthChange=$change"
    if ($LASTEXITCODE) { throw 'dotnet publish failed.' }
    foreach ($file in 'composa.exe','onnxruntime.dll','DirectML.dll','THIRD-PARTY-NOTICES.txt','ImageMagick-NOTICE.txt','DirectML-LICENSE.txt','DirectML-ThirdPartyNotices.txt','model-licenses/MoGe-2-model.txt','model-licenses/MoGe-MIT.txt','model-licenses/DINOv2-Apache-2.0.txt','model-licenses/utils3d-MIT.txt') {
        if ((Get-Item -LiteralPath "$tree/$file").Length -le 0) { throw "Publish is missing $file." }
    }
    foreach ($model in $models.Keys) {
        if ((Get-FileHash -LiteralPath "$tree/models/$model").Hash -ne $models[$model]) { throw "Bundled model differs: $model." }
    }
    if ((Get-ChildItem -LiteralPath "$tree/models" -Filter '*.onnx').Count -ne $models.Count) { throw 'Unexpected bundled model.' }
    foreach ($file in 'LICENSE','README.md','CHANGELOG.md') { Copy-Item -LiteralPath "$snapshot/$file" -Destination $tree }

    $output = "$run/packages"
    & "$snapshot/scripts/package/studio-update.ps1" -Tree $tree -Output $output -Version $version -Rid $rid -Vpk $vpk -PreviousPackage $previous -PackageId $package -PackTitle 'Composa Depth Preview' -Channel $channel
    $new = Get-Content -LiteralPath "$output/releases.$channel.json" -Raw | ConvertFrom-Json
    $portable = "$package-$version-$rid-Portable.zip"
    $notes = "$package-$version-notes.txt"
    $portableSource = "$output/$package-$channel-Portable.zip"
    $portableHash = (Get-FileHash -LiteralPath $portableSource).Hash
    $portableArchive = [IO.Compression.ZipFile]::OpenRead($portableSource)
    try {
        foreach ($name in 'Composa Depth Preview.exe','Update.exe','portable-baseline.json','current/composa.dll') {
            if (!$portableArchive.GetEntry($name)) { throw "Portable ZIP is missing $name." }
        }
    } finally { $portableArchive.Dispose() }
    $note = @"
Composa Depth Preview
Version: $version
Channel: $branch
Package: $package
Source commit: $sha
Base main: $base
Changes: $change

Portable ZIP: $portable
SHA-256: $portableHash

Extract once and start Composa Depth Preview.exe. Use Help > Check for Updates, then Download changes and Restart to update.
If a patch cannot be installed, use the full ZIP from this same folder and keep the preview profile.
"@
    $notePath = "$output/$notes"
    [IO.File]::WriteAllText($notePath,$note)
    foreach ($entry in $new.Assets) { Publish-File "$output/$($entry.FileName)" $entry.FileName $entry.SHA256 }
    Publish-File $portableSource $portable $portableHash
    Publish-File $notePath $notes (Get-FileHash -LiteralPath $notePath).Hash
    $publication = [ordered]@{
        PackageId=$package; Channel=$channel; Branch=$branch; Version=$version; Commit=$sha; BaseCommit=$base
        Change=$change; Notes=$notes; Portable=$portable; PortableSha256=$portableHash
    }
    $payload = [ordered]@{ Assets = @($oldAssets) + @($new.Assets); Publication = $publication }
    $pending = "$index.$([Guid]::NewGuid().ToString('N')).part"
    try {
        [IO.File]::WriteAllText($pending, ($payload | ConvertTo-Json -Depth 10))
        [IO.File]::Move($pending,$index,$true)
    } finally {
        if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending }
    }
    Write-Output "Published $version $short $portableHash $(Join-Path $feed $portable)"
} finally { $lock.Dispose() }
