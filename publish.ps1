param([switch] $WinUI)

$ErrorActionPreference = 'Stop'
$publishRoot = Join-Path $PSScriptRoot 'publish'
$output = Join-Path $publishRoot 'YequToolCollection'
$suffix = [Guid]::NewGuid().ToString('N')
$staging = Join-Path $publishRoot ".stage-$suffix"
$backup = Join-Path $publishRoot ".old-$suffix"
$zipName = 'YequToolCollection-win-x64.zip'
$zip = Join-Path $publishRoot $zipName
$zipStaging = Join-Path $publishRoot ".package-$suffix.zip"

function Publish-Managed([string] $Name, [string] $Destination, [string[]] $Options = @(), [string] $ProjectDirectory = $Name) {
    $managedProject = Join-Path $PSScriptRoot "src/$ProjectDirectory/$Name.csproj"
    dotnet publish $managedProject --configuration Release --runtime win-x64 --no-self-contained --output $Destination `
        -p:DebugType=None -p:DebugSymbols=false @Options
    if ($LASTEXITCODE -ne 0) { throw "$Name publish exited with code $LASTEXITCODE." }
}

if ((Test-Path -LiteralPath $publishRoot) -and
    ((Get-Item -LiteralPath $publishRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Publish directory is a reparse point: $publishRoot"
}
if ((Test-Path -LiteralPath $output) -and
    ((Get-Item -LiteralPath $output -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Publish output is a reparse point: $output"
}

try {
    $launcher = Join-Path $staging 'YequToolCollection.exe'
    Publish-Managed 'YequToolCollection.UIHost' (Join-Path $staging 'UI') @('-p:BuildNativeRunner=false', '-p:PublishYanziWorkerSeparately=true')
    Publish-Managed 'YequToolCollection.Yanzi.ScriptHost' (Join-Path $staging 'UI/ScriptHost') -ProjectDirectory 'YequToolCollection.Features.Yanzi/ScriptHost'
    Publish-Managed 'YequToolCollection.Maintenance' (Join-Path $staging 'Maintenance')

    $nativeScript = Join-Path $PSScriptRoot 'native/Build-Native.ps1'
    & $nativeScript -Configuration Release
    if ($LASTEXITCODE -ne 0) { throw "Native build exited with code $LASTEXITCODE." }
    $nativeOut = Join-Path $PSScriptRoot 'native/out/Release/x64'
    $startMenu = Join-Path $staging 'StartMenu/native'
    New-Item -ItemType Directory -Path $startMenu -Force | Out-Null
    foreach ($file in 'TileStart.ShellHook.dll', 'TileStart.Injector.exe') {
        Copy-Item -LiteralPath (Join-Path $nativeOut $file) -Destination $startMenu
    }
    Copy-Item -LiteralPath (Join-Path $nativeOut 'YequToolCollection.exe') -Destination $launcher
    Copy-Item -LiteralPath $launcher -Destination (Join-Path $staging 'Uninstall.exe')

    $licenses = Join-Path $staging 'Licenses'
    New-Item -ItemType Directory -Path $licenses -Force | Out-Null
    foreach ($file in 'NOTICE', 'LICENSE', 'src/YequToolCollection.Features.StartMenu/LICENSE.AcrylicNoise') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $licenses
    }
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'LICENSES') -Filter '*.txt' -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $licenses
    }
    foreach ($required in 'UI/YequToolCollection.UIHost.exe', 'UI/YequToolCollection.UIHost.pri',
        'UI/Microsoft.UI.Xaml.dll', 'UI/Screenshot/native/Screenshot.Native.dll',
        'UI/YequToolCollection.Features.Yanzi.dll', 'UI/YequToolCollection.Features.Yanzi.WinUI.dll',
        'UI/ScriptHost/YequToolCollection.Yanzi.ScriptHost.exe', 'UI/ScriptHost/YequToolCollection.Yanzi.ScriptHost.runtimeconfig.json',
        'Licenses/yanzi-GPL-3.0.txt',
        'Maintenance/YequToolCollection.Maintenance.exe') {
        if (!(Test-Path -LiteralPath (Join-Path $staging $required) -PathType Leaf)) {
            throw "Publish output is missing $required."
        }
    }
    $unexpectedFiles = @(Get-ChildItem -LiteralPath $staging -File -Force |
        Where-Object Name -NotIn 'YequToolCollection.exe', 'Uninstall.exe')
    if ($unexpectedFiles.Count) { throw "Unexpected files at the publish root: $($unexpectedFiles.Name -join ', ')" }

    $runnerVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($launcher).ProductVersion
    $hostVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $staging 'UI/YequToolCollection.UIHost.dll')).ProductVersion.Split('+')[0]
    if ($runnerVersion -cne $hostVersion) { throw "Runner version $runnerVersion differs from UIHost version $hostVersion." }
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $zipStaging)
    $sha256 = (Get-FileHash -LiteralPath $zipStaging -Algorithm SHA256).Hash.ToLowerInvariant()

    if ([IO.Directory]::Exists($output)) { [IO.Directory]::Move($output, $backup) }
    try { [IO.Directory]::Move($staging, $output) }
    catch {
        if ([IO.Directory]::Exists($backup)) { [IO.Directory]::Move($backup, $output) }
        throw
    }
    if ([IO.Directory]::Exists($backup)) { [IO.Directory]::Delete($backup, $true) }
    [IO.File]::Move($zipStaging, $zip, $true)
    [IO.File]::WriteAllText("$zip.sha256", "$sha256  $zipName`n")
    Write-Output "Published framework-dependent win-x64 Release to $output"
}
finally {
    if ([IO.File]::Exists($zipStaging)) { [IO.File]::Delete($zipStaging) }
    if ([IO.Directory]::Exists($staging)) { [IO.Directory]::Delete($staging, $true) }
}
