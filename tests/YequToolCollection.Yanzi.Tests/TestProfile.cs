using System.Diagnostics;

namespace YequToolCollection.Yanzi.Tests;

internal sealed class TestProfile : IDisposable
{
    private readonly List<string> directoryLinks = [];

    public TestProfile()
    {
        var workspace = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(workspace.FullName, "YequToolCollection.sln")))
            workspace = workspace.Parent ?? throw new DirectoryNotFoundException("Could not locate the test worktree.");

        var candidate = Path.Combine(ResolveExistingPath(workspace), ".tmp");
        Directory.CreateDirectory(candidate);
        Root = Directory.CreateDirectory(Path.Combine(candidate, $"yanzi-test-{Guid.NewGuid():N}")).FullName;
    }

    public string Root { get; }

    public void Dispose()
    {
        foreach (var link in directoryLinks)
            Directory.Delete(link);
        Directory.Delete(Root, recursive: true);
    }

    private static string ResolveExistingPath(DirectoryInfo directory)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            directory.ResolveLinkTarget(returnFinalTarget: true) is { } resolved)
            return resolved.FullName;

        return directory.Parent is { } parent
            ? Path.Combine(ResolveExistingPath(parent), directory.Name)
            : directory.FullName;
    }

    public void LinkDirectory(string link, string target)
    {
        directoryLinks.Add(link);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(process.StandardError.ReadToEnd());
    }
}
