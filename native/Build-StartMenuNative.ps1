param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $installer)) {
    throw 'Start Menu native build requires Visual Studio 2022 C++ build tools and a Windows SDK.'
}
$instance = & $installer -latest -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$instance) { throw 'Visual Studio 2022 C++ build tools were not found.' }
$msbuild = Join-Path $instance 'MSBuild\Current\Bin\MSBuild.exe'
foreach ($name in 'TileStart.ShellHook', 'TileStart.Injector') {
    $project = Join-Path $PSScriptRoot "$name\$name.vcxproj"
    & $msbuild $project /nologo /v:minimal /m:1 /nr:false "/p:Configuration=$Configuration;Platform=x64"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}