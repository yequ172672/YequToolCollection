param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'Build-Native.ps1') -Configuration $Configuration -Component StartMenu
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
