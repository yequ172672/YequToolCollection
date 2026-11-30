using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class Win32Windows
{
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "TrayNotifyWnd", "NotifyIconOverflowWindow",
        "ReBarWindow32", "MSTaskSwWClass", "Button", "ImmersiveLauncher", "ShellExperienceHost",
        "TaskSwitcherWnd", "MultitaskingViewFrame", "#32768"
    };

    internal static nint Root(nint window) => window == 0 ? 0 : GetAncestor(window, 2); // GA_ROOT
    internal static int ProcessId(nint window)
    {
        if (window == 0)
            return 0;
        GetWindowThreadProcessId(window, out uint pid);
        return (int)pid;
    }

    internal static bool IsShellTransition(nint window) => window == 0 || ShellClasses.Contains(ClassName(window));

    internal static string ClassName(nint window)
    {
        var name = new StringBuilder(256);
        return GetClassName(window, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    internal static (string Name, string? Path, int ProcessId) SourceIdentity(nint owner)
    {
        int pid = ProcessId(owner);
        if (pid == 0 || IsShellTransition(owner))
        {
            nint foreground = GetForegroundWindow();
            pid = IsShellTransition(foreground) ? 0 : ProcessId(foreground);
        }
        var identity = ProcessIdentity(pid);
        return (identity.Name, identity.Path, pid);
    }

    internal static (string Name, string? Path) ProcessIdentity(int pid)
    {
        if (pid == 0)
            return ("", null);
        try
        {
            using var process = Process.GetProcessById(pid);
            string? path = null;
            // QueryFullProcessImageName works across process architectures with limited access.
            using var handle = OpenProcess(0x1000, false, (uint)pid);
            if (!handle.IsInvalid)
            {
                var buffer = new StringBuilder(32768);
                int length = buffer.Capacity;
                if (QueryFullProcessImageName(handle, 0, buffer, ref length))
                    path = buffer.ToString();
            }
            string name = path is null ? process.ProcessName : Path.GetFileName(path);
            return (name, path);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return ("", null);
        }
    }

    internal static nint FocusedChild(nint root)
    {
        uint thread = GetWindowThreadProcessId(root, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) && Root(info.Focus) == root ? info.Focus : 0;
    }

    internal static void ActivateWindow(nint window)
    {
        if (SetForegroundWindow(window) || GetForegroundWindow() == window) return;
        // A low-level Win+V hook can recognize the gesture without owning the last input.
        // In that case Windows can decline Runner's foreground grant.
        uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint currentThread = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == currentThread ||
            !AttachThreadInput(currentThread, foregroundThread, true)) return;
        try { SetForegroundWindow(window); }
        finally { AttachThreadInput(currentThread, foregroundThread, false); }
    }

    internal static bool RestorePasteFocus(PasteTarget target)
    {
        if (GetForegroundWindow() != target.RootWindow) return false;
        var child = target.FocusedWindow;
        if (child == 0 || FocusedChild(target.RootWindow) == child) return true;
        if (Root(child) != target.RootWindow) return false;
        uint thread = GetWindowThreadProcessId(child, out _);
        uint current = GetCurrentThreadId();
        if (thread == 0 || (thread != current && !AttachThreadInput(current, thread, true))) return false;
        try
        {
            if (GetForegroundWindow() == target.RootWindow && Root(child) == target.RootWindow) SetFocus(child);
        }
        finally { if (thread != current) AttachThreadInput(current, thread, false); }
        return FocusedChild(target.RootWindow) == child;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int count);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(nint window);
    [DllImport("kernel32.dll")] private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        uint flags, StringBuilder path, ref int length);
}
