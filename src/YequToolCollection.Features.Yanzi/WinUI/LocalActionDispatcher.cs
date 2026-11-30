using System.Diagnostics;
using YequToolCollection.Features.Yanzi.Commands;
using YequToolCollection.Features.Yanzi.Extensions;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed class LocalActionDispatcher(string profileDirectory, ScriptWorkerClient worker)
{
    public async Task<string?> ExecuteAsync(SearchResult result, LocalExtension? extension, string rawInput,
        string launchSource, Func<CancellationToken, Task<SelectionContext>> selection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Command.Kind == CommandKind.Extension)
        {
            if (extension is null)
                throw new InvalidOperationException("This extension is no longer enabled.");
            result = result with { Command = extension.Manifest.ToCommand() };
        }

        if (extension?.Manifest.ScriptLanguage is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var context = string.IsNullOrWhiteSpace(rawInput)
                    ? await selection(timeout.Token)
                    : SelectionContext.Empty;
                var script = await worker.ExecuteAsync(new(profileDirectory, extension.Manifest.Id,
                    result.Argument ?? (string.IsNullOrWhiteSpace(rawInput) ? context.Text : rawInput),
                    launchSource, context.Files), timeout.Token);
                if (!script.Success)
                    throw new InvalidOperationException(script.Error ?? "The script failed.");
                return script.Output;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The script exceeded 60 seconds.");
            }
        }

        if (result.Command.QueryTargetTemplate is not null && result.Argument is null && launchSource is "radial" or "panel")
        {
            var context = await selection(cancellationToken);
            if (!string.IsNullOrWhiteSpace(context.Text))
                result = result with { Argument = context.Text };
        }

        var target = result.ResolveTarget();
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("Enter a query after the extension prefix.");

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.IsFile)
        {
            target = Environment.ExpandEnvironmentVariables(target);
            if (extension is not null && !Path.IsPathFullyQualified(target) && uri?.IsFile != true)
                target = Path.GetFullPath(target, extension.DirectoryPath);
        }

        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        return null;
    }
}
