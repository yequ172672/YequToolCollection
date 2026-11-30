param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$instance = & $vswhere -latest -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$instance) { throw 'Screenshot native build requires Visual Studio 2022 x64 C++ tools and the Windows SDK.' }
$msbuild = Join-Path $instance 'MSBuild\Current\Bin\MSBuild.exe'
& $msbuild (Join-Path $PSScriptRoot 'Screenshot.Native.vcxproj') /nologo /v:minimal /m:1 /nr:false "/p:Configuration=$Configuration;Platform=x64"
exit $LASTEXITCODE
