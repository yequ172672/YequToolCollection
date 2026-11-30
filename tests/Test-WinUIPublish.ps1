param(
    [string] $Distribution = (Join-Path $PSScriptRoot '../publish/YequToolCollection')
)

$ErrorActionPreference = 'Stop'
$workspace = [IO.DirectoryInfo](Resolve-Path (Join-Path $PSScriptRoot '..')).Path
for ($parent = $workspace; $parent; $parent = $parent.Parent) {
    if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        $relative = [IO.Path]::GetRelativePath($parent.FullName, $workspace.FullName)
        $workspace = [IO.DirectoryInfo](Join-Path $parent.ResolveLinkTarget($true).FullName $relative)
        break
    }
}

$cache = Join-Path $workspace.FullName '.tmp'
$scratch = Join-Path $cache ('winui-smoke-' + [Guid]::NewGuid().ToString('N'))
$published = (Resolve-Path -LiteralPath $Distribution).Path
$rootEntries = @('YequToolCollection.exe', 'Uninstall.exe', 'UI', 'Maintenance', 'StartMenu', 'Licenses')
$actualEntries = @(Get-ChildItem -LiteralPath $published -Force | ForEach-Object Name)
if (Compare-Object $rootEntries $actualEntries) { throw 'The unpackaged distribution root differs from the expected layout.' }
if (!(Test-Path -LiteralPath (Join-Path $published 'UI/Screenshot/native/Screenshot.Native.dll') -PathType Leaf)) {
    throw 'The Screenshot capture DLL is missing.'
}
$exe = Join-Path $published 'UI/YequToolCollection.UIHost.exe'
foreach ($file in 'UI/YequToolCollection.Features.Yanzi.dll', 'UI/YequToolCollection.Features.Yanzi.WinUI.dll',
    'UI/ScriptHost/YequToolCollection.Yanzi.ScriptHost.exe', 'Licenses/yanzi-GPL-3.0.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $published $file) -PathType Leaf)) { throw "Missing $file." }
}
$runtime = Get-Content -LiteralPath (Join-Path $published 'UI/YequToolCollection.UIHost.runtimeconfig.json') -Raw |
    ConvertFrom-Json
$frameworks = @($runtime.runtimeOptions.framework) + @($runtime.runtimeOptions.frameworks)
if ($frameworks.Name -contains 'Microsoft.WindowsDesktop.App') {
    throw 'UIHost unexpectedly depends on the Windows Desktop framework.'
}
$receipt = Join-Path $scratch 'receipt.txt'
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$process = $null
$uninstall = $null
$maintenance = $null
try {
    [IO.Directory]::CreateDirectory($scratch) | Out-Null
    $env:TEMP = $scratch
    $env:TMP = $scratch
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = Split-Path $exe
    $start.ArgumentList.Add('--winui-smoke')
    $start.ArgumentList.Add($receipt)
    $process = [Diagnostics.Process]::Start($start)
    if (!$process.WaitForExit(30000)) { throw "UIHost smoke test timed out for PID $($process.Id)." }
    if (Test-Path -LiteralPath $receipt) { Get-Content -LiteralPath $receipt }
    if ($process.ExitCode -ne 0) { throw "UIHost smoke test exited with code $($process.ExitCode)." }
    if (!(Test-Path -LiteralPath $receipt)) { throw 'UIHost smoke test did not produce a receipt.' }

    & (Join-Path $PSScriptRoot 'Test-WinUIRunnerConnection.ps1') -UIHostPath $exe -Fixture (Join-Path $scratch 'runner-profile')

    # The unowned target must fail validation before shutdown, registration or file removal.
    $target = Join-Path $scratch 'unowned-install'
    [IO.Directory]::CreateDirectory($target) | Out-Null
    $sentinel = Join-Path $target 'sentinel.txt'
    Set-Content -LiteralPath $sentinel -Value 'unowned'
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $published 'Uninstall.exe'))
    $start.WorkingDirectory = $published
    foreach ($argument in '--profile', (Join-Path $scratch 'maintenance-profile'), '--install-dir', $target) {
        $start.ArgumentList.Add($argument)
    }
    $uninstall = [Diagnostics.Process]::Start($start)
    $expectedExe = Join-Path $published 'Maintenance/YequToolCollection.Maintenance.exe'
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $child = Get-CimInstance Win32_Process -Filter "ParentProcessId = $($uninstall.Id) AND Name = 'YequToolCollection.Maintenance.exe'"
        if ($child.ExecutablePath -eq $expectedExe) {
            $maintenance ??= [Diagnostics.Process]::GetProcessById($child.ProcessId)
            $maintenance.Refresh()
            if ($maintenance.MainWindowHandle -and $maintenance.MainWindowTitle -eq 'YequToolCollection') { break }
        }
        Start-Sleep -Milliseconds 100
    } while (!$uninstall.HasExited -and $deadline.ElapsedMilliseconds -lt 10000)
    if (!$maintenance -or !$maintenance.CloseMainWindow()) { throw 'Uninstall did not display the Maintenance validation dialog.' }
    if (!$uninstall.WaitForExit(6000) -or $uninstall.ExitCode -ne 1 -or !(Test-Path -LiteralPath $sentinel -PathType Leaf)) {
        throw 'Uninstall did not reject and preserve the unowned target.'
    }
    Write-Output "Uninstall launched Maintenance (PID=$($maintenance.Id)) and rejected the unowned target with exit code 1."
} finally {
    foreach ($childProcess in $maintenance, $uninstall) {
        if ($childProcess) {
            if (!$childProcess.HasExited) { $childProcess.Kill(); $childProcess.WaitForExit() }
            $childProcess.Dispose()
        }
    }
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    if (Test-Path -LiteralPath $scratch) {
        $fixture = Get-Item -LiteralPath $scratch -Force
        if ($fixture.Parent.FullName -ne $cache -or ($fixture.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected smoke directory: $($fixture.FullName)"
        }
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}
