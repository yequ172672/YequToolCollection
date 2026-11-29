$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/YequToolCollection.Host/YequToolCollection.Host.csproj'
$publishRoot = Join-Path $PSScriptRoot 'publish'
$output = Join-Path $publishRoot 'YequToolCollection'
$suffix = [Guid]::NewGuid().ToString('N')
$staging = Join-Path $publishRoot ".stage-$suffix"
$backup = Join-Path $publishRoot ".old-$suffix"

if ((Test-Path -LiteralPath $publishRoot) -and
    ((Get-Item -LiteralPath $publishRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Publish directory is a reparse point: $publishRoot"
}
if ((Test-Path -LiteralPath $output) -and
    ((Get-Item -LiteralPath $output -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Publish output is a reparse point: $output"
}

try {
    dotnet publish $project --configuration Release --runtime win-x64 --no-self-contained --output $staging `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish exited with code $LASTEXITCODE." }

    $launcher = Join-Path $staging 'YequToolCollection.exe'
    Copy-Item -LiteralPath $launcher -Destination (Join-Path $staging 'Uninstall.exe')
    $unexpectedFiles = @(Get-ChildItem -LiteralPath $staging -File -Force |
        Where-Object Name -NotIn 'YequToolCollection.exe', 'Uninstall.exe')
    if ($unexpectedFiles.Count) { throw "Unexpected files at the publish root: $($unexpectedFiles.Name -join ', ')" }

    if ([IO.Directory]::Exists($output)) { [IO.Directory]::Move($output, $backup) }
    try { [IO.Directory]::Move($staging, $output) }
    catch {
        if ([IO.Directory]::Exists($backup)) { [IO.Directory]::Move($backup, $output) }
        throw
    }
    if ([IO.Directory]::Exists($backup)) { [IO.Directory]::Delete($backup, $true) }
    Write-Output "Published framework-dependent win-x64 Release to $output"
}
finally {
    if ([IO.Directory]::Exists($staging)) { [IO.Directory]::Delete($staging, $true) }
}
