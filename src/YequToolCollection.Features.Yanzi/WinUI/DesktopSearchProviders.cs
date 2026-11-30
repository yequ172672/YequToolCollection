using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YequToolCollection.Features.Yanzi.Commands;
using YequToolCollection.Features.Yanzi.Search;
using YequToolCollection.Features.Yanzi.Settings;

namespace YequToolCollection.Features.Yanzi.WinUI;

internal sealed class DesktopApplicationCatalog : IApplicationCatalog
{
    private readonly Lazy<Task<IReadOnlyList<CommandDescriptor>>> catalog = new(() =>
        Task.Run<IReadOnlyList<CommandDescriptor>>(() =>
        {
            var roots = new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu };
            return roots.Select(folder => Environment.GetFolderPath(folder))
                .SelectMany(DesktopFileSearch.EnumerateFiles)
                .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".appref-ms" or ".url")
                .Select(path => new CommandDescriptor(path, Path.GetFileNameWithoutExtension(path), CommandKind.Application)
                {
                    OpenTarget = path
                }).ToArray();
        }));

    public Task<IReadOnlyList<CommandDescriptor>> GetApplicationsAsync(CancellationToken cancellationToken) =>
        catalog.Value.WaitAsync(cancellationToken);
}

internal sealed class DesktopFileSearch(Func<YanziSettings> getSettings) : IFileSearchProvider
{
    private static readonly EnumerationOptions Enumeration = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 8,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
    };

    public async Task<IReadOnlyList<CommandDescriptor>> SearchAsync(string query, int limit, CancellationToken token)
    {
        var settings = getSettings();
        var local = Task.Run(() => MatchFiles(settings.LocalSearchRoots.SelectMany(root => EnumerateFiles(root).Take(20_000)),
            query, limit, token), token);
        var indexed = settings.UseEverything ? SearchEverythingAsync(query, limit, token) : Task.FromResult<string[]>([]);
        await Task.WhenAll(local, indexed);
        var matches = await local;
        return matches.Concat(MatchFiles(await indexed, query, limit, token))
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Command.Title, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(match => match.Command.Id, StringComparer.OrdinalIgnoreCase)
            .Take(limit).Select(match => match.Command).ToArray();
    }

    private static SearchResult[] MatchFiles(IEnumerable<string> paths, string query, int limit, CancellationToken token)
    {
        List<SearchResult> matches = [];
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var command = new CommandDescriptor(path, Path.GetFileName(path), CommandKind.File)
            {
                OpenTarget = path,
                Description = Path.GetDirectoryName(path)
            };
            if (SearchRanking.Match(command, query) is { } match)
                matches.Add(match);
        }

        return matches.OrderByDescending(match => match.Score)
            .ThenBy(match => match.Command.Title, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
    }

    internal static IEnumerable<string> EnumerateFiles(string root)
    {
        if (!Directory.Exists(root))
            yield break;
        IEnumerator<string> paths;
        try { paths = Directory.EnumerateFiles(root, "*", Enumeration).GetEnumerator(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning(error.Message);
            yield break;
        }

        using (paths)
        {
            while (true)
            {
                try
                {
                    if (!paths.MoveNext())
                        yield break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning(error.Message);
                    yield break;
                }
                yield return paths.Current;
            }
        }
    }

    private static async Task<string[]> SearchEverythingAsync(string query, int limit, CancellationToken token)
    {
        var executable = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, "es.exe")).FirstOrDefault(File.Exists);
        if (executable is null || query.Contains('"'))
            return [];

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-n", limit.ToString(CultureInfo.InvariantCulture), "-full-path",
            "-no-header", "-no-footer", "-r", $"(?:{Regex.Escape(query)})" })
            start.ArgumentList.Add(argument);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return [];
            string output;
            try
            {
                output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
            }
            return process.ExitCode == 0
                ? output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(File.Exists).ToArray()
                : [];
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            Trace.TraceWarning(error.Message);
            return [];
        }
    }
}
