#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string] $UIHostPath,
    [Parameter(Mandatory)][string] $Fixture,
    [switch] $CheckIme
)

$ErrorActionPreference = 'Stop'

function Resolve-PhysicalDirectory([IO.DirectoryInfo] $directory) {
    if (!$directory.Parent) { return $directory.FullName }
    if ($link = $directory.ResolveLinkTarget($true)) { return $link.FullName }
    return Join-Path (Resolve-PhysicalDirectory $directory.Parent) $directory.Name
}

if (![IO.Path]::IsPathFullyQualified($Fixture) -or (Test-Path -LiteralPath $Fixture)) {
    throw 'Use a new absolute disposable fixture directory under the worktree .tmp directory.'
}
$workspace = Get-Item -LiteralPath (Join-Path $PSScriptRoot '../..')
$fixtureRoot = Join-Path (Resolve-PhysicalDirectory $workspace) '.tmp'
$fixtureParent = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Fixture)))
$Fixture = Join-Path (Resolve-PhysicalDirectory $fixtureParent) ([IO.Path]::GetFileName($Fixture))
if (!$Fixture.StartsWith($fixtureRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The fixture must resolve inside the worktree .tmp directory.'
}
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$env:TEMP = $env:TMP = $fixtureRoot
$pipeName = 'YequToolCollection.Tests.Control.' + [Guid]::NewGuid().ToString('N')
$options = [IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly
$pipe = [IO.Pipes.NamedPipeServerStream]::new($pipeName, 'InOut', 1, 'Byte', $options)
$deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(70))
$process = $null
$state = @{ Input = $null }

function Read-Frame {
    $header = [byte[]]::new(4)
    $pipe.ReadExactlyAsync($header, 0, 4, $deadline.Token).AsTask().GetAwaiter().GetResult()
    $length = [BitConverter]::ToUInt32($header)
    if ($length -eq 0 -or $length -gt 1048576) { throw "Invalid Control.v1 frame size $length." }
    $body = [byte[]]::new([int]$length)
    $pipe.ReadExactlyAsync($body, 0, $body.Length, $deadline.Token).AsTask().GetAwaiter().GetResult()
    return [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json -AsHashtable
}

function Send-Frame([string] $type, [hashtable] $fields) {
    $frame = @{ version = 1; type = $type } + $fields
    $body = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $frame -Depth 12 -Compress))
    $header = [BitConverter]::GetBytes([uint32]$body.Length)
    $pipe.WriteAsync($header, 0, $header.Length, $deadline.Token).GetAwaiter().GetResult()
    $pipe.WriteAsync($body, 0, $body.Length, $deadline.Token).GetAwaiter().GetResult()
}

function Receive-Request([string] $type) {
    do {
        $frame = Read-Frame
        if ($frame.type -eq 'input.replace') { $state.Input = $frame.payload }
        if ($frame.type -eq $type) { return $frame }
        if ($frame.type -ne 'input.replace') { throw "Got $($frame.type) while waiting for $type." }
        Reply $frame
    } while ($true)
}

function Reply([hashtable] $request, [hashtable] $payload = @{}) {
    if (!$request.id) { throw "Missing ID on $($request.type)." }
    Send-Frame 'ok' @{ replyTo = $request.id; payload = $payload }
}

function Wait-For([scriptblock] $check, [string] $label) {
    $time = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $check
        if ($result) { return $result }
        if ($process.HasExited) { throw "UIHost exited with $($process.ExitCode) while waiting for $label." }
        Start-Sleep -Milliseconds 60
    } while ($time.ElapsedMilliseconds -lt 6500)
    throw "Timed out waiting for $label."
}

function Wait-Window([string] $title) {
    Wait-For {
        $handle = [YanziWindowProbe]::Find($process.Id, $title)
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } "window '$title'"
}

function Control([IntPtr] $window, [string] $value, [switch] $ByName) {
    $property = if ($ByName) { [Windows.Automation.AutomationElement]::NameProperty } else {
        [Windows.Automation.AutomationElement]::AutomationIdProperty
    }
    $condition = [Windows.Automation.PropertyCondition]::new($property, $value)
    Wait-For {
        $root = [Windows.Automation.AutomationElement]::FromHandle($window)
        $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    } "control '$value'"
}

function Invoke-Control($element) {
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Invoke-AndReply($element, [string] $type) {
    $invoker = [PowerShell]::Create()
    try {
        $null = $invoker.AddScript({
            param($control)
            $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }).AddArgument($element)
        $operation = $invoker.BeginInvoke()
        Reply (Receive-Request $type)
        $null = $invoker.EndInvoke($operation)
        if ($invoker.HadErrors) { throw $invoker.Streams.Error[0] }
    }
    finally { $invoker.Dispose() }
}

function Set-Field($element, [string] $value) {
    $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}

function Select-Item($element) {
    $element.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
}

function Expand-Combo($element) {
    $element.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
}

function Start-Gesture([long] $generation) {
    Send-Frame 'input.gesture.started' @{ payload = @{ generation = $generation; point = $point; target = $target } }
    $shown = Receive-Request 'input.gesture.shown'
    if ($shown.payload.generation -ne $generation) { throw 'Incorrect gesture generation.' }
    Reply $shown
}

function End-Gesture([long] $generation, [hashtable] $release) {
    Send-Frame 'input.gesture.ended' @{ payload = @{ generation = $generation; reason = 'released'; point = $release } }
}

function Assert-Hotkey([string] $id, [int] $modifiers, [int] $key) {
    $binding = @($state.Input.hotkeys | Where-Object id -eq $id)
    if ($binding.Count -ne 1 -or $binding[0].modifiers -ne $modifiers -or $binding[0].virtualKey -ne $key) {
        throw "Wrong binding for $id."
    }
}

try {
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class YanziWindowProbe
{
    private delegate bool Callback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    public static bool PressEnter(IntPtr window) => Press(window, 13);
    public static bool Press(IntPtr window, byte key)
    {
        if (GetForegroundWindow() != window)
            SetForegroundWindow(window);
        if (GetForegroundWindow() != window)
            return false;
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 2, UIntPtr.Zero);
        return true;
    }
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    public static IntPtr Find(int process, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((window, state) => {
            GetWindowThreadProcessId(window, out int owner);
            if (owner != process || !IsWindowVisible(window)) return true;
            var name = new StringBuilder(512);
            GetWindowText(window, name, name.Capacity);
            if (name.ToString() != title) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
}
'@
    $extensionDir = Join-Path $Fixture 'yanzi/Extensions/receipt'
    [IO.Directory]::CreateDirectory($extensionDir) | Out-Null
    Set-Content (Join-Path $Fixture 'host.json') '{"Theme":"Dark","Language":"tw"}'
    $manifest = @{
        id = 'receipt'; name = 'FixtureReceipt'; runtime = 'csharp'; entryMode = 'inline'; queryPrefixes = @('fx:')
        script = @{ source = 'public static class YanziAction { public static string RunAsync(YanziActionContext context) => "ran-" + context.LaunchSource + "-" + context.InputText; }' }
    }
    Set-Content (Join-Path $extensionDir 'manifest.json') ($manifest | ConvertTo-Json -Depth 5)
    $panelSlots = [object[]]::new(12)
    $panelSlots[11] = 'receipt'
    $searchRoot = Join-Path $Fixture 'search'
    [IO.Directory]::CreateDirectory($searchRoot) | Out-Null
    Set-Content (Join-Path $searchRoot 'YanziFixtureDocument.txt') 'search fixture'
    $settings = @{
        launcherHotkey = 'Ctrl+F10'; quickPanelHotkey = 'Ctrl+F11'; quickPanelHotkeyEnabled = $true
        rightHoldMilliseconds = 450; rightHoldDragThresholdPixels = 10; rightHoldOwner = 'radial'
        localSearchRoots = @($searchRoot); useEverything = $true
        radialPages = @(@{ id = 'default'; slots = @('receipt') })
        quickPanelGlobalGroups = @(@{ id = 'default'; slots = $panelSlots })
    }
    Set-Content (Join-Path $Fixture 'yanzi/settings.json') ($settings | ConvertTo-Json -Depth 8)
    $start = [Diagnostics.ProcessStartInfo]::new([IO.Path]::GetFullPath($UIHostPath))
    $start.WorkingDirectory = Split-Path -Parent $start.FileName
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    foreach ($argument in '--runner-child', '--background', '--no-install', '--profile', $Fixture,
        '--runner-smoke-pipe', $pipeName) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $connected = $pipe.WaitForConnectionAsync($deadline.Token)
    $exited = $process.WaitForExitAsync($deadline.Token)
    if ([Threading.Tasks.Task]::WhenAny($connected, $exited).GetAwaiter().GetResult() -eq $exited) {
        $exited.GetAwaiter().GetResult()
        throw "UIHost exited before the Control.v1 handshake ($($process.ExitCode))."
    }
    $connected.GetAwaiter().GetResult()
    Reply (Receive-Request 'hello') @{ processId = $PID; profileDirectory = $Fixture }
    Reply (Receive-Request 'tray.replace')
    Reply (Receive-Request 'ready')
    Assert-Hotkey 'yanzi.open' 2 121
    Assert-Hotkey 'yanzi.panel' 2 122
    if (!$state.Input.mouseHold.enabled -or $state.Input.mouseHold.holdMilliseconds -ne 450 -or
        'WinV' -notin $state.Input.gestures.gesture -or 'BareWin' -notin $state.Input.gestures.gesture) {
        throw 'Incorrect merged Yanzi registration.'
    }
    'Merged Yanzi bindings and hold policy verified.'
    $target = @{ handle = 1; processId = $PID }
    $point = @{ x = 420; y = 370 }
    Send-Frame 'input.triggered' @{ payload = @{ id = 'yanzi.open'; target = $target } }
    $launcher = Wait-Window '燕子'
    $query = Control $launcher 'Query'
    if ($query.Current.Name -ne '搜尋') { throw "Incorrect launcher search name: $($query.Current.Name)." }
    Set-Field $query 'fx: 雪 + &'
    $result = Control $launcher 'FixtureReceipt' -ByName
    if (!$query.Current.HasKeyboardFocus) { $query.SetFocus() }
    if (![YanziWindowProbe]::PressEnter($launcher)) {
        throw 'Could not safely send Enter because the fixture Launcher lacks foreground permission.'
    }
    try { $status = Control $launcher 'ran-launcher-雪 + &' -ByName }
    catch {
        $actualStatus = (Control $launcher 'Status').Current.Name
        throw "Launcher returned '$actualStatus' (focus=$($query.Current.HasKeyboardFocus)). $_"
    }
    'Launcher found the extension and forwarded the exact prefix argument.'
    if ($CheckIme) {
        Set-Field $query 'fx:'
        $null = Control $launcher 'FixtureReceipt' -ByName
        [YanziWindowProbe]::Press($launcher, 0x23) | Out-Null
        [YanziWindowProbe]::Press($launcher, 0x4e) | Out-Null
        [YanziWindowProbe]::Press($launcher, 0x49) | Out-Null
        Start-Sleep -Milliseconds 300
        $root = [Windows.Automation.AutomationElement]::FromHandle($launcher)
        $resultCondition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty, 'FixtureReceipt')
        if ($root.FindFirst('Descendants', $resultCondition)) {
            'IME composition unavailable in the active input mode.'
        }
        else {
            [YanziWindowProbe]::PressEnter($launcher) | Out-Null
            try { $null = Control $launcher 'FixtureReceipt' -ByName }
            catch {
                $value = $query.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
                throw "No result after IME commit for '$value'. $_"
            }
            Start-Sleep -Milliseconds 500
            if ((Control $launcher 'Status').Current.Name -like 'ran-launcher-*') {
                throw 'The IME commit executed the selected result.'
            }
            $argument = $query.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value.Substring(3).Trim()
            [YanziWindowProbe]::PressEnter($launcher) | Out-Null
            $null = Control $launcher "ran-launcher-$argument" -ByName
            'An IME commit refreshed the query and a separate Enter executed it.'
        }
    }
    Send-Frame 'settings.open' @{ payload = @{ sectionId = 'general' } }
    $hostWindow = Wait-Window 'YequToolCollection · 設定'
    Expand-Combo (Control $hostWindow '語言' -ByName)
    Select-Item (Control $hostWindow 'English' -ByName)
    Invoke-AndReply (Control $hostWindow 'ApplyButton') 'tray.replace'
    $null = Wait-Window 'Yanzi'
    $null = Control $launcher 'Search' -ByName
    Expand-Combo (Control $hostWindow 'Language' -ByName)
    Select-Item (Control $hostWindow '繁體中文' -ByName)
    Invoke-AndReply (Control $hostWindow 'ApplyButton') 'tray.replace'
    $null = Wait-Window '燕子'
    'An open Launcher followed General settings before the Yanzi page was loaded.'

    Set-Field $query 'YanziFixtureDocument'
    $null = Control $launcher 'YanziFixtureDocument.txt' -ByName
    'Local file search remained available with the Everything toggle on.'

    $characterMap = Get-StartApps | Where-Object AppID -like '*\charmap.exe' | Select-Object -First 1
    if (!$characterMap) { throw 'The Character Map app is required for the app launch fixture.' }
    $previous = @(Get-Process charmap -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
    Set-Field $query $characterMap.Name
    $null = Control $launcher $characterMap.Name -ByName
    if (!$query.Current.HasKeyboardFocus) { $query.SetFocus() }
    if (![YanziWindowProbe]::PressEnter($launcher)) { throw 'Launcher did not receive focus for the app test.' }
    $launched = Wait-For {
        Get-Process charmap -ErrorAction SilentlyContinue |
            Where-Object { $_.Id -notin $previous -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    } 'Character Map process launched from the catalog'
    $launched.CloseMainWindow() | Out-Null
    $null = Wait-For { [YanziWindowProbe]::Find($process.Id, '燕子') -eq [IntPtr]::Zero } 'Launcher closing after app launch'
    'Launcher found and started a Windows catalog application.'

    Start-Gesture 1
    $radial = Wait-Window '燕子輪盤'
    $null = Control $radial '空白欄位 32' -ByName
    End-Gesture 1 $point
    $null = Wait-For { [YanziWindowProbe]::Find($process.Id, '燕子輪盤') -eq [IntPtr]::Zero } 'center cancellation'

    Start-Gesture 2
    $radial = Wait-Window '燕子輪盤'
    $offset = [int][Math]::Round(68 * [YanziWindowProbe]::GetDpiForWindow($radial) / 96.0)
    End-Gesture 2 @{ x = $point.x; y = $point.y - $offset }
    Reply (Receive-Request 'foreground.validate') @{ valid = $false }
    $resultWindow = Wait-Window 'FixtureReceipt'
    $null = Wait-For {
        $root = [Windows.Automation.AutomationElement]::FromHandle($resultWindow)
        $fields = $root.FindAll('Descendants', [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
        @($fields | Where-Object { $_.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq 'ran-radial-' }).Count
    } 'radial ScriptHost result'
    [YanziWindowProbe]::PostMessage($resultWindow, 0x10, [IntPtr]0, [IntPtr]0) | Out-Null
    'Radial 32-slot rendering, center cancellation, and release execution verified.'

    Send-Frame 'input.triggered' @{ payload = @{ id = 'yanzi.panel'; target = $target } }
    $panel = Wait-Window '燕子快速面板'
    $null = Control $panel '空白欄位 11' -ByName
    Invoke-Control (Control $panel 'FixtureReceipt' -ByName)
    Reply (Receive-Request 'foreground.validate') @{ valid = $false }
    $resultWindow = Wait-Window 'FixtureReceipt'
    [YanziWindowProbe]::PostMessage($resultWindow, 0x10, [IntPtr]0, [IntPtr]0) | Out-Null
    'Quick Panel shortcut and slot 12 execution verified.'

    Send-Frame 'settings.open' @{ payload = @{ sectionId = 'yanzi' } }
    $hostWindow = Wait-Window 'YequToolCollection · 設定'
    $null = Control $hostWindow '啟用滑鼠右鍵長按' -ByName
    Expand-Combo (Control $hostWindow 'HoldOwner')
    Select-Item (Control $hostWindow '快速面板' -ByName)
    Invoke-AndReply (Control $hostWindow 'SaveButton') 'input.replace'
    $null = Control $hostWindow '設定已儲存。' -ByName
    Assert-Hotkey 'yanzi.panel' 2 122
    Start-Gesture 3
    $panel = Wait-Window '燕子快速面板'
    End-Gesture 3 $point
    $null = Control $panel 'FixtureReceipt' -ByName
    'Settings save updated Runner and routed right-hold to Quick Panel.'

    Send-Frame 'settings.open' @{ payload = @{ sectionId = 'general' } }
    Expand-Combo (Control $hostWindow '語言' -ByName)
    Select-Item (Control $hostWindow 'English' -ByName)
    Invoke-AndReply (Control $hostWindow 'ApplyButton') 'tray.replace'
    $null = Wait-Window 'Yanzi quick panel'
    Send-Frame 'settings.open' @{ payload = @{ sectionId = 'general' } }
    Expand-Combo (Control $hostWindow 'Language' -ByName)
    Select-Item (Control $hostWindow '简体中文' -ByName)
    Invoke-AndReply (Control $hostWindow 'ApplyButton') 'tray.replace'
    $null = Wait-Window '燕子快捷面板'
    Invoke-Control (Control $panel '关闭' -ByName)
    Send-Frame 'settings.open' @{ payload = @{ sectionId = 'yanzi' } }
    $null = Control $hostWindow '启用鼠标右键长按' -ByName
    Expand-Combo (Control $hostWindow 'AddLayout')
    Invoke-Control (Control $hostWindow '环形菜单页面' -ByName)
    Set-Field (Control $hostWindow 'LayoutName') 'FixtureRadial'
    Invoke-Control (Control $hostWindow 'DefaultLayout')
    Expand-Combo (Control $hostWindow 'AssignedAction')
    Select-Item (Control $hostWindow 'FixtureReceipt' -ByName)
    Invoke-AndReply (Control $hostWindow 'SaveButton') 'input.replace'
    $null = Control $hostWindow '设置已保存。' -ByName
    $saved = Get-Content (Join-Path $Fixture 'yanzi/settings.json') | ConvertFrom-Json
    $newPage = $saved.radialPages | Where-Object name -eq 'FixtureRadial'
    if ($saved.radialPages.Count -ne 2 -or $newPage.id -ne $saved.selectedRadialPageId -or
        $newPage.slots.Count -ne 32 -or $newPage.slots[0] -ne 'receipt') {
        throw 'The radial editor did not persist the new default page and slot assignment.'
    }
    'Radial page, default selection, and slot assignment persisted through Settings.'

    Expand-Combo (Control $hostWindow 'AddLayout')
    Invoke-Control (Control $hostWindow '全局快捷面板分组' -ByName)
    Set-Field (Control $hostWindow 'LayoutName') 'FixturePanel'
    Invoke-Control (Control $hostWindow 'DefaultLayout')
    Expand-Combo (Control $hostWindow 'SlotIndex')
    Select-Item (Control $hostWindow '槽位 12' -ByName)
    Expand-Combo (Control $hostWindow 'AssignedAction')
    Select-Item (Control $hostWindow 'FixtureReceipt' -ByName)
    Invoke-AndReply (Control $hostWindow 'SaveButton') 'input.replace'
    $null = Control $hostWindow '设置已保存。' -ByName
    $saved = Get-Content (Join-Path $Fixture 'yanzi/settings.json') | ConvertFrom-Json
    $newGroup = $saved.quickPanelGlobalGroups | Where-Object name -eq 'FixturePanel'
    if ($saved.quickPanelGlobalGroups.Count -ne 2 -or $newGroup.id -ne $saved.selectedQuickPanelGlobalGroupId -or
        $newGroup.slotItems.Count -ne 12 -or $newGroup.slotItems[11].extensionId -ne 'receipt') {
        throw 'Quick Panel settings did not persist the new default group and slot assignment.'
    }
    'Quick Panel group, default selection, and slot assignment persisted through Settings.'

    Send-Frame 'activate' @{ payload = @{ kind = 'ActivateModule'; moduleId = 'yanzi'; command = 'extensions' } }
    $null = Control $hostWindow '+ 导入文件夹' -ByName
    Expand-Combo (Control $hostWindow 'Installed')
    Select-Item (Control $hostWindow 'FixtureReceipt' -ByName)
    Invoke-Control (Control $hostWindow '禁用' -ByName)
    $null = Wait-For { (Get-Content (Join-Path $extensionDir 'manifest.json') | ConvertFrom-Json).enabled -eq $false } 'disabled extension'
    $null = Control $hostWindow '已保存 FixtureReceipt。' -ByName
    Invoke-Control (Control $hostWindow '启用' -ByName)
    $null = Wait-For { (Get-Content (Join-Path $extensionDir 'manifest.json') | ConvertFrom-Json).enabled -eq $true } 'enabled extension'
    Invoke-Control (Control $hostWindow 'DeleteButton')
    Invoke-Control (Control $hostWindow 'ConfirmDelete')
    $null = Wait-For { !(Test-Path -LiteralPath $extensionDir) } 'deletion of the fixture extension'
    'Live zh-TW, en-US, and zh-CN labels and extension enable/disable/delete verified.'

    Send-Frame 'shutdown' @{}
    if (!$process.WaitForExit(7000) -or $process.ExitCode -ne 0) { throw 'UIHost did not exit cleanly.' }
}
catch {
    if ($process -and $process.HasExited) { Write-Output "Fixture UIHost exited with $($process.ExitCode)." }
    Write-Output $_.ScriptStackTrace
    throw
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    $pipe.Dispose()
    $deadline.Dispose()
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}
