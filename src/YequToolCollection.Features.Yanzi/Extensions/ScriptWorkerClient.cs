using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace YequToolCollection.Features.Yanzi.Extensions;

public sealed record ScriptRequest(string ProfileDirectory, string ExtensionId, string InputText, string LaunchSource,
    IReadOnlyList<string>? SelectedFiles = null);

public sealed record ScriptResult(bool Success, string Output, string? Error = null);

public sealed class ScriptWorkerClient(string executable)
{
    public async Task<ScriptResult> ExecuteAsync(ScriptRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scratch = Directory.CreateTempSubdirectory("yanzi-worker-");
        try
        {
            return await ExecuteCoreAsync(request, scratch.FullName, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private async Task<ScriptResult> ExecuteCoreAsync(ScriptRequest request, string scratch, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["YANZI_WORKER_TEMP"] = scratch;

        cancellationToken.ThrowIfCancellationRequested();
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Unable to start the Yanzi script worker.");
        var output = worker.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = worker.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await worker.StandardInput.WriteAsync(JsonSerializer.Serialize(request).AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            var response = await output.ConfigureAwait(false);
            var diagnostics = await error.ConfigureAwait(false);
            if (worker.ExitCode != 0)
                return new(false, "", string.IsNullOrWhiteSpace(diagnostics) ? $"Script worker exited with code {worker.ExitCode}." : diagnostics);

            return JsonSerializer.Deserialize<ScriptResult>(response)
                ?? new(false, "", "The script worker returned an empty response.");
        }
        finally
        {
            if (!worker.HasExited)
            {
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await worker.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
