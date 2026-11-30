param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [ValidateSet('All', 'Runner', 'StartMenu')]
    [string] $Component = 'All',
    [switch] $Test,
    [switch] $Rebuild
)

$ErrorActionPreference = 'Stop'
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $installer)) {
    throw 'Native build requires Visual Studio 2022 C++ build tools and a Windows SDK.'
}
$instance = & $installer -latest -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$instance) { throw 'Visual Studio 2022 C++ build tools were not found.' }
$msbuild = Join-Path $instance 'MSBuild\Current\Bin\amd64\MSBuild.exe'

function Build-Project([string] $Path) {
    $target = if ($Rebuild) { '/t:Rebuild' } else { '/t:Build' }
    & $msbuild $Path $target /nologo /v:minimal /clp:Summary /m:1 /nr:false "/p:Configuration=$Configuration;Platform=x64"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($Component -in 'All', 'StartMenu') {
    foreach ($name in 'TileStart.ShellHook', 'TileStart.Injector') {
        Build-Project (Join-Path $PSScriptRoot "$name\$name.vcxproj")
    }
}
if ($Component -in 'All', 'Runner') {
    Build-Project (Join-Path $PSScriptRoot 'YequToolCollection.Runner\YequToolCollection.Runner.vcxproj')
}
if ($Test) {
    $root = Split-Path $PSScriptRoot
    Build-Project (Join-Path $root 'tests\YequToolCollection.Runner.Tests\YequToolCollection.Runner.Tests.vcxproj')
    $exe = Join-Path $PSScriptRoot "out\$Configuration\x64\YequToolCollection.Runner.Tests.exe"
    & $exe (Join-Path $root 'src\YequToolCollection.Contracts\protocol\v1')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
