param(
    [Parameter(Mandatory)] [string] $UIHostPath,
    [Parameter(Mandatory)] [string] $Fixture
)

$ErrorActionPreference = 'Stop'
if (![IO.Path]::IsPathFullyQualified($Fixture) -or (Test-Path -LiteralPath $Fixture)) {
    throw 'The Runner connection smoke requires a new absolute fixture directory.'
}
$pipeName = 'YequToolCollection.Tests.Control.' + [Guid]::NewGuid().ToString('N')
$options = [IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly
$pipe = [IO.Pipes.NamedPipeServerStream]::new($pipeName, [IO.Pipes.PipeDirection]::InOut, 1,
    [IO.Pipes.PipeTransmissionMode]::Byte, $options)
$deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(35))
$process = $null
$state = @{ Input = $null }

function Read-Frame {
    $header = [byte[]]::new(4)
    $null = $pipe.ReadExactlyAsync($header, 0, 4, $deadline.Token).AsTask().GetAwaiter().GetResult()
    $length = [BitConverter]::ToUInt32($header)
    if ($length -eq 0 -or $length -gt 1048576) { throw "Invalid Control.v1 frame size $length." }
    $body = [byte[]]::new([int]$length)
    $null = $pipe.ReadExactlyAsync($body, 0, $body.Length, $deadline.Token).AsTask().GetAwaiter().GetResult()
    $frame = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json -AsHashtable
    if ($frame.version -ne 1 -or !$frame.type) { throw 'Invalid Control.v1 envelope.' }
    return $frame
}

function Write-Frame([string] $type, [hashtable] $fields) {
    $frame = @{ version = 1; type = $type } + $fields
    $body = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $frame -Depth 12 -Compress))
    $header = [BitConverter]::GetBytes([uint32]$body.Length)
    $null = $pipe.WriteAsync($header, 0, $header.Length, $deadline.Token).GetAwaiter().GetResult()
    $null = $pipe.WriteAsync($body, 0, $body.Length, $deadline.Token).GetAwaiter().GetResult()
}

function Complete-Request([hashtable] $frame, [hashtable] $payload = @{}) {
    if (!$frame.id) { throw "Control.v1 request $($frame.type) had no ID." }
    Write-Frame 'ok' @{ replyTo = $frame.id; payload = $payload }
}

function Read-Request([string] $type) {
    do {
        $frame = Read-Frame
        if ($frame.type -eq $type) { return $frame }
        if ($frame.type -ne 'input.replace') { throw "Unexpected $($frame.type) while waiting for $type." }
        if ($state.RejectYanzi -and 'yanzi.open' -in $frame.payload.hotkeys.id) {
            Write-Frame 'error' @{ replyTo = $frame.id; payload = @{ message = 'Shortcut in use' } }
            $state.RejectYanzi = $false
            continue
        }
        $state.Input = $frame.payload
        Complete-Request $frame
    } while ($true)
}

function Read-Tray {
    $frame = Read-Request 'tray.replace'
    Complete-Request $frame
    return $frame.payload
}

function Get-TrayAction([hashtable] $tray, [string] $module, [string] $command) {
    $items = @($tray.items | Where-Object { $_.activation.moduleId -eq $module -and $_.activation.command -eq $command })
    if ($items.Count -ne 1) { throw "Missing tray action for $module $command." }
    return $items[0]
}

function Wait-HistoryWindow([bool] $visible, [string] $route) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "UIHost exited during Clipboard history activation via $route." }
        $hwnd = [ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, '剪貼簿記錄')
        $shown = $hwnd -ne [IntPtr]::Zero
        if ($shown -eq $visible) {
            if ($shown -and !([ClipboardHistoryWindowProbe]::GetWindowLong($hwnd, -20) -band 0x8)) {
                throw "Clipboard history opened via $route without the WS_EX_TOPMOST window style."
            }
            return
        }
        Start-Sleep -Milliseconds 50
    } while ($watch.ElapsedMilliseconds -lt 6000)
    throw "Clipboard history visibility did not become $visible via $route."
}

function Assert-YanziInput([bool] $enabled) {
    $launcher = @($state.Input.hotkeys | Where-Object id -eq 'yanzi.open')
    if ($launcher.Count -ne [int]$enabled -or ($enabled -and
        ($launcher[0].modifiers -ne 1 -or $launcher[0].virtualKey -ne 32)) -or
        $state.Input.mouseHold.enabled -ne $enabled -or
        'WinV' -notin $state.Input.gestures.gesture -or 'BareWin' -notin $state.Input.gestures.gesture) {
        throw 'Yanzi launcher, mouse policy or shared Runner gestures are incorrect.'
    }
}

function Wait-YanziWindow([string] $title) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $process.Refresh()
        if ([ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, $title) -ne [IntPtr]::Zero) { return }
        if ($process.HasExited -or $watch.ElapsedMilliseconds -ge 6000) { throw "UIHost did not show $title." }
        Start-Sleep -Milliseconds 50
    } while ($true)
}

function Find-Control($root, [string] $id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $control = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if ($control) { return $control }
        Start-Sleep -Milliseconds 20
    } while ($watch.ElapsedMilliseconds -lt 2000)
    throw "Settings did not expose $id."
}

# UI Automation can wait on the dispatcher while a settings change is waiting on Runner.
function Invoke-Control($pattern, [string] $method, [scriptblock] $readRequests) {
    $invoker = [PowerShell]::Create()
    try {
        $null = $invoker.AddScript({ param($p, $m) $p.$m() }).AddArgument($pattern).AddArgument($method)
        $pending = $invoker.BeginInvoke()
        & $readRequests
        $null = $invoker.EndInvoke($pending)
        if ($invoker.HadErrors) { throw $invoker.Streams.Error[0] }
    } finally { $invoker.Dispose() }
}

try {
    if (!('ClipboardHistoryWindowProbe' -as [type])) {
        Add-Type @'
using System;
using System.Text;
using System.Runtime.InteropServices;

public static class ClipboardHistoryWindowProbe
{
    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true)]
    public static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hwnd, StringBuilder buffer, int maxCount);

    public static IntPtr FindVisibleWindow(int processId, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != processId) return true;
            var sb = new StringBuilder(256);
            GetWindowText(hwnd, sb, sb.Capacity);
            if (sb.ToString() == title)
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@
    }
    [IO.Directory]::CreateDirectory($Fixture) | Out-Null
    Set-Content -LiteralPath (Join-Path $Fixture 'host.json') -Value '{"Theme":"Dark","Language":"tw"}'
    $start = [Diagnostics.ProcessStartInfo]::new($UIHostPath)
    $start.WorkingDirectory = Split-Path -Parent $UIHostPath
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    foreach ($argument in '--runner-child', '--background', '--no-install', '--profile', $Fixture,
            '--runner-smoke-pipe', $pipeName) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $pipe.WaitForConnectionAsync($deadline.Token).GetAwaiter().GetResult()
    $hello = Read-Request 'hello'
    if ($hello.payload.role -ne 'legacyHost' -or $hello.payload.processId -ne $process.Id) {
        throw 'UIHost sent the wrong supervised role or process ID.'
    }
    Complete-Request $hello @{ processId = $PID; profileDirectory = $Fixture }
    $tray = Read-Tray
    $bindings = @($state.Input.hotkeys | Where-Object { $_.modifiers -eq 6 -and $_.virtualKey -eq 65 })
    if ($bindings.Count -ne 1 -or 'BareWin' -notin $state.Input.gestures.gesture) {
        throw 'UIHost did not publish its Screenshot shortcut and Start Menu gesture.'
    }
    if (!(Get-TrayAction $tray 'clipboard' 'open').enabled -or !(Get-TrayAction $tray 'screenshot' 'capture-region').enabled -or
            $tray.labels.settings -ne '設定') { throw 'UIHost did not publish localized and enabled tray actions.' }
    $ready = Read-Request 'ready'
    if (!$ready.payload.startMenuAvailable) { throw 'UIHost reported Start Menu unavailable.' }
    Complete-Request $ready
    Assert-YanziInput $true
    foreach ($command in 'open', 'panel', 'radial', 'extensions', 'settings') {
        if (!(Get-TrayAction $tray 'yanzi' $command).enabled) { throw "Disabled Yanzi action: $command" }
    }

    Write-Frame 'ping' @{ id = 'desktop-heartbeat' }
    $pong = Read-Frame
    if ($pong.type -ne 'pong' -or $pong.replyTo -ne 'desktop-heartbeat') { throw 'UIHost heartbeat failed.' }

    $historyAction = Get-TrayAction $tray 'clipboard' 'open'
    $winV = @($state.Input.gestures | Where-Object gesture -eq 'WinV')

    # Open history as the first window of a supervised, background UIHost.
    Write-Frame 'activate' @{ payload = $historyAction.activation }
    Complete-Request (Read-Request 'foreground.freeze')
    Wait-HistoryWindow $true 'tray open'

    if ($winV.Count -ne 1) { throw 'UIHost did not publish the Clipboard Win+V gesture.' }
    Write-Frame 'input.triggered' @{ payload = @{ id = $winV[0].id } }
    Wait-HistoryWindow $false 'Win+V toggle'
    Write-Frame 'input.triggered' @{ payload = @{ id = $winV[0].id; target = @{ handle = 1; processId = $PID } } }
    $validate = Read-Request 'foreground.validate'
    if ($validate.payload.handle -ne 1 -or $validate.payload.processId -ne $PID) {
        throw 'Clipboard did not use the foreground target delivered with Win+V.'
    }
    Complete-Request $validate @{ valid = $false }
    Wait-HistoryWindow $true 'Win+V reopen'

    Write-Frame 'input.triggered' @{ payload = @{ id = $winV[0].id } }
    Wait-HistoryWindow $false 'Win+V toggle'

    foreach ($route in @(@('panel', '燕子快速面板'), @('radial', '燕子輪盤'), @('open', '燕子'))) {
        Write-Frame 'activate' @{ payload = (Get-TrayAction $tray 'yanzi' $route[0]).activation }
        Complete-Request (Read-Request 'foreground.freeze')
        Wait-YanziWindow $route[1]
        $yanziHwnd = [ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, $route[1])
        if ($yanziHwnd -eq [IntPtr]::Zero -or ![ClipboardHistoryWindowProbe]::PostMessage($yanziHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) {
            throw "Could not close the $($route[0]) fixture window."
        }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        do {
            $process.Refresh()
            if ([ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, $route[1]) -eq [IntPtr]::Zero) { break }
            if ($watch.ElapsedMilliseconds -ge 6000) { throw "The $($route[0]) window stayed visible." }
            Start-Sleep -Milliseconds 50
        } while ($true)
    }
    Write-Frame 'input.triggered' @{ payload = @{ id = 'yanzi.open' } }
    Complete-Request (Read-Request 'foreground.freeze')
    Wait-YanziWindow '燕子'
    foreach ($paused in $true, $false) {
        Write-Frame 'module.state' @{ payload = @{ moduleId = 'yanzi'; paused = $paused } }
        $tray = Read-Tray
        Assert-YanziInput (!$paused)
        if ((Get-TrayAction $tray 'yanzi' 'open').enabled -eq $paused) { throw 'Incorrect Yanzi tray state.' }
    }

    # A registration conflict must leave the tray usable so the shortcut can be changed.
    Write-Frame 'module.state' @{ payload = @{ moduleId = 'yanzi'; paused = $true } }
    $null = Read-Tray
    $state.RejectYanzi = $true
    Write-Frame 'module.state' @{ payload = @{ moduleId = 'yanzi'; paused = $false } }
    $tray = Read-Tray
    Assert-YanziInput $false
    if ($state.RejectYanzi -or !(Get-TrayAction $tray 'yanzi' 'settings').enabled) { throw 'Yanzi did not recover from a shortcut conflict.' }
    Write-Frame 'module.state' @{ payload = @{ moduleId = 'yanzi'; paused = $true } }
    $null = Read-Tray
    Write-Frame 'module.state' @{ payload = @{ moduleId = 'yanzi'; paused = $false } }
    $tray = Read-Tray
    Assert-YanziInput $true

    $point = @{ x = 300; y = 300 }
    Write-Frame 'input.gesture.started' @{ payload = @{ generation = 1; point = $point; target = @{ handle = 1; processId = $PID } } }
    $shown = Read-Request 'input.gesture.shown'
    if ($shown.payload.generation -ne 1) { throw 'Yanzi acknowledged the wrong gesture overlay.' }
    Complete-Request $shown
    Write-Frame 'input.gesture.ended' @{ payload = @{ generation = 1; reason = 'released'; point = $point } }

    Write-Frame 'settings.open' @{ payload = @{ sectionId = 'about' } }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $process.Refresh()
        if ([ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, 'YequToolCollection · 設定') -ne [IntPtr]::Zero) { break }
        if ($process.HasExited -or $watch.ElapsedMilliseconds -ge 6000) { throw 'Control.v1 did not open localized Settings.' }
        Start-Sleep -Milliseconds 50
    } while ($true)

    Write-Frame 'activate' @{ payload = @{ kind = 'ActivateModule'; moduleId = 'clipboard'; command = 'toggle-capture' } }
    $tray = Read-Tray
    if (!(Get-TrayAction $tray 'clipboard' 'toggle-capture').checked) { throw 'Clipboard capture activation did not pause.' }
    Write-Frame 'module.state' @{ payload = @{ moduleId = 'clipboard'; paused = $true } }
    $tray = Read-Tray
    if ((Get-TrayAction $tray 'clipboard' 'open').enabled) { throw 'Clipboard remained available while paused.' }
    Write-Frame 'module.state' @{ payload = @{ moduleId = 'clipboard'; paused = $false } }
    $tray = Read-Tray
    if (!(Get-TrayAction $tray 'clipboard' 'open').enabled -or !(Get-TrayAction $tray 'clipboard' 'toggle-capture').checked) {
        throw 'Clipboard resume did not reopen the profile with its persisted capture state.'
    }

    Add-Type -AssemblyName UIAutomationClient
    foreach ($route in @(@('settings', 'HoldOwner'), @('extensions', 'ManifestText'))) {
        Write-Frame 'activate' @{ payload = (Get-TrayAction $tray 'yanzi' $route[0]).activation }
        $condition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $route[1])
        $watch = [Diagnostics.Stopwatch]::StartNew()
        do {
            $process.Refresh()
            $settingsHwnd = [ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, 'YequToolCollection · 設定')
            if ($settingsHwnd -ne [IntPtr]::Zero) {
                $root = [System.Windows.Automation.AutomationElement]::FromHandle($settingsHwnd)
                $control = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
                if ($control -and !$control.Current.IsOffscreen) { break }
            }
            if ($watch.ElapsedMilliseconds -ge 6000) { throw "The Yanzi $($route[0]) route did not show $($route[1])." }
            Start-Sleep -Milliseconds 50
        } while ($true)
        if ($route[0] -eq 'settings') {
            $control.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
            $panel = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, '快速面板'))
            $panel.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $control.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
            foreach ($id in 'LauncherEnabled', 'HoldEnabled') {
                (Find-Control $root $id).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
            }
            $invoke = (Find-Control $root 'ApplyButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            Invoke-Control $invoke 'Invoke' {
                $replace = Read-Request 'input.replace'
                $state.Input = $replace.payload
                Complete-Request $replace
            }
            Assert-YanziInput $false
            $settingsPath = Join-Path $Fixture 'yanzi/settings.json'
            $watch.Restart()
            while (!(Test-Path -LiteralPath $settingsPath) -and $watch.ElapsedMilliseconds -lt 3000) { Start-Sleep -Milliseconds 20 }
            $saved = Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json
            if ($saved.launcherHotkeyEnabled -ne $false -or $saved.rightHoldEnabled -ne $false -or $saved.rightHoldOwner -ne 'panel') {
                throw 'Host Apply did not persist the edited Yanzi input settings.'
            }
        }
    }
    $modules = 'clipboard', 'screenshot', 'startmenu', 'yanzi'
    foreach ($module in $modules) {
        $pauseItem = $tray.items | Where-Object { $_.pause.moduleId -eq $module }
        Write-Frame 'module.pause' @{ payload = $pauseItem.pause }
        $tray = Read-Tray
    }
    $preferences = Get-Content -Raw -LiteralPath (Join-Path $Fixture 'host.json') | ConvertFrom-Json
    if ((Compare-Object $modules $preferences.PausedModules) -or $preferences.Language -ne 'tw') {
        throw 'The tray did not persist the four module pauses alongside the host preferences.'
    }
    Write-Frame 'shutdown' @{}
    if (!$process.WaitForExit(7000) -or $process.ExitCode -ne 0) { throw 'UIHost did not exit cleanly on Runner shutdown.' }
    $process.Dispose()
    $pipe.Disconnect()
    $state.Input = $null
    $deadline.CancelAfter([TimeSpan]::FromSeconds(20))
    $process = [Diagnostics.Process]::Start($start)
    $pipe.WaitForConnectionAsync($deadline.Token).GetAwaiter().GetResult()
    Complete-Request (Read-Request 'hello') @{ processId = $PID; profileDirectory = $Fixture }
    $tray = Read-Tray
    foreach ($module in $modules) {
        $pauseItem = $tray.items | Where-Object { $_.pause.moduleId -eq $module }
        if (!$pauseItem.checked -or $pauseItem.pause.paused) { throw "Restart lost the $module pause." }
    }
    if ($state.Input.hotkeys.Count -or $state.Input.gestures.Count -or $state.Input.mouseHold.enabled) {
        throw 'The restarted host registered input for a paused module.'
    }
    Complete-Request (Read-Request 'ready')
    Write-Frame 'settings.open' @{ payload = @{ sectionId = 'general' } }
    Wait-YanziWindow 'YequToolCollection · 設定'
    $settingsHwnd = [ClipboardHistoryWindowProbe]::FindVisibleWindow($process.Id, 'YequToolCollection · 設定')
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($settingsHwnd)
    $toggle = (Find-Control $root 'PauseModule_yanzi').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $tray = Invoke-Control $toggle 'Toggle' { Read-Tray }
    if (!(Get-TrayAction $tray 'yanzi' 'open').enabled -or $state.Input.mouseHold.enabled -or
        'yanzi.open' -in $state.Input.hotkeys.id) {
        throw 'Resuming Yanzi after restart lost its saved launcher and hold settings.'
    }
    $invoke = (Find-Control $root 'ApplyButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $null = Invoke-Control $invoke 'Invoke' { Read-Tray }
    $preferences = Get-Content -Raw -LiteralPath (Join-Path $Fixture 'host.json') | ConvertFrom-Json
    if (Compare-Object @('clipboard','screenshot','startmenu') $preferences.PausedModules) {
        throw 'Applying general preferences lost the latest module pause selections.'
    }
    Write-Frame 'shutdown' @{}
    if (!$process.WaitForExit(7000) -or $process.ExitCode -ne 0) { throw 'Restarted UIHost did not shut down.' }
    Write-Output 'All four pauses restored before Runner ready on a second UIHost process. Yanzi resumed with its saved input settings.'
    Write-Output "Published UIHost (PID=$($process.Id)) passed private Control.v1 handshake, heartbeat, Settings, Clipboard history tray open and Win+V toggle/reopen, Yanzi Alt+Space, mouse-hold overlay, pause/resume, and shutdown."
}
finally {
    $pipe.Dispose()
    $deadline.Dispose()
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}
