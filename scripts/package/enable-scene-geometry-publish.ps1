param(
    [string]$WorkspaceRoot = 'D:/Composa-Depth',
    [Parameter(Mandatory)][string]$DotnetExe
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$root = (Resolve-Path -LiteralPath $WorkspaceRoot).Path.Replace('\','/')
$dotnet = (Resolve-Path -LiteralPath $DotnetExe).Path.Replace('\','/')
$publisher = (Join-Path $PSScriptRoot 'publish-scene-geometry.ps1').Replace('\','/')
$power = (Get-Command pwsh -CommandType Application).Source.Replace('\','/')
if (($root + $dotnet + $publisher + $power) -match '[\r\n\$\x60"]') { throw 'Unsupported character in tool path.' }
$hook = Join-Path $source '.git/hooks/post-commit'
if (Test-Path -LiteralPath $hook) { throw 'A post-commit hook already exists. Inspect before replacing it.' }
$script = @(
    '#!/bin/sh',
    '[ "$(git branch --show-current)" = "codex/scene-geometry-preview" ] || exit 0',
    'sha=$(git rev-parse HEAD) || exit 1',
    ('"{0}" -NoProfile -File "{1}" -WorkspaceRoot "{2}" -DotnetExe "{3}" -Commit "$sha" > "{2}/logs/publish-$sha.log" 2>&1' -f $power,$publisher,$root,$dotnet),
    'rc=$?',
    ('if [ "$rc" -ne 0 ]; then echo "Scene Geometry publication failed. See {0}/logs/publish-$sha.log" >&2; fi' -f $root),
    'exit "$rc"'
) -join [char]10
[IO.File]::WriteAllText($hook, $script + [char]10, [Text.UTF8Encoding]::new($false))
Write-Output "Installed local publication hook at $hook"
