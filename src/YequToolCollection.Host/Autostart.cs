using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace YequToolCollection.Host;

internal static class Autostart
{
    private const string Product = "YequToolCollection";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static StartupMode Read()
    {
        using var identity = WindowsIdentity.GetCurrent();
        dynamic root = ConnectScheduler().GetFolder(@"\");
        try
        {
            root.GetTask(TaskName(identity));
            return StartupMode.ScheduledTask;
        }
        catch (Exception ex) when (TaskMissing(ex)) { }
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        return run?.GetValue(Product) is string ? StartupMode.Run : StartupMode.Disabled;
    }

    public static void Remove()
    {
        ConfigureTask(false, "", "");
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(Product, throwOnMissingValue: false);
    }

    public static void Repair(string exe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        dynamic root = ConnectScheduler().GetFolder(@"\");
        try
        {
            dynamic registered = root.GetTask(TaskName(identity));
            dynamic task = registered.Definition;
            dynamic action = task.Actions[1];
            if (!string.Equals((string)action.Path, exe, StringComparison.OrdinalIgnoreCase))
            {
                action.Path = exe;
                root.RegisterTaskDefinition(TaskName(identity), task, 4, identity.Name, null, 3);
            }
        }
        catch (Exception ex) when (TaskMissing(ex)) { }
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (run?.GetValue(Product) is string command && command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            if (end > 0 && !string.Equals(command[1..end], exe, StringComparison.OrdinalIgnoreCase))
                run.SetValue(Product, $"\"{exe}\"" + command[(end + 1)..]);
        }
    }

    private static bool TaskMissing(Exception ex) =>
        ex is FileNotFoundException or COMException { HResult: unchecked((int)0x80070002) };

    public static void Change(StartupMode next, string profile)
    {
        var previous = Read();
        var exe = Path.Combine(AppContext.BaseDirectory, SelfInstaller.Executable);
        if (!File.Exists(exe)) throw new FileNotFoundException("Host executable is missing.", exe);
        // Escape trailing slashes before the closing quote (drive roots are valid profiles).
        var trimmed = profile.TrimEnd('\\');
        var args = "--background --profile \"" + trimmed +
            new string('\\', (profile.Length - trimmed.Length) * 2) + "\"";
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        var oldRun = run.GetValue(Product) as string;
        try
        {
            if (next == StartupMode.Run) run.SetValue(Product, $"\"{exe}\" {args}");
            else run.DeleteValue(Product, throwOnMissingValue: false);
            if (previous == StartupMode.ScheduledTask || next == StartupMode.ScheduledTask)
                ConfigureTask(next == StartupMode.ScheduledTask, exe, args);
        }
        catch
        {
            if (oldRun == null) run.DeleteValue(Product, false);
            else run.SetValue(Product, oldRun);
            throw;
        }
    }

    private static string TaskName(WindowsIdentity identity) => Product + "-" + identity.User!.Value;

    private static dynamic ConnectScheduler()
    {
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        return scheduler;
    }

    private static void ConfigureTask(bool enable, string exe, string args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var name = TaskName(identity);
        dynamic scheduler = ConnectScheduler();
        dynamic root = scheduler.GetFolder(@"\");
        if (!enable)
        {
            try { root.DeleteTask(name, 0); }
            catch (Exception ex) when (TaskMissing(ex)) { }
            return;
        }
        dynamic task = scheduler.NewTask(0);
        task.Principal.UserId = identity.Name;
        task.Principal.LogonType = 3; // Interactive token
        task.Principal.RunLevel = 0;
        dynamic trigger = task.Triggers.Create(9); // At logon of this user
        trigger.UserId = identity.Name;
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = "PT0S";
        dynamic action = task.Actions.Create(0);
        action.Path = exe;
        action.Arguments = args;
        root.RegisterTaskDefinition(name, task, 6, identity.Name, null, 3);
    }
}
