using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using YequToolCollection.Features.Yanzi.Extensions;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(false);
var responseWriter = Console.Out;

ScriptResult result;
using var capturedOutput = new StringWriter();
try
{
    var request = JsonSerializer.Deserialize<ScriptRequest>(await Console.In.ReadToEndAsync())
        ?? throw new InvalidDataException("A script request is required.");
    var catalog = new ExtensionCatalog(request.ProfileDirectory);
    var installed = await catalog.LoadAsync();
    var extension = installed.Extensions.FirstOrDefault(item => item.Manifest.Enabled &&
        string.Equals(item.Manifest.Id, request.ExtensionId, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"Enabled extension '{request.ExtensionId}' could not be loaded.");

    var context = new YanziActionContext
    {
        ExtensionId = extension.Manifest.Id,
        ExtensionDirectory = extension.DirectoryPath,
        InputText = request.InputText ?? "",
        LaunchSource = request.LaunchSource ?? "",
        SelectedFiles = request.SelectedFiles ?? []
    };
    Directory.SetCurrentDirectory(extension.DirectoryPath);
    Console.SetOut(capturedOutput);
    result = extension.Manifest.ScriptLanguage switch
    {
        "csharp" => new(true, await RunCSharpAsync(extension, context)),
        "powershell" => await RunPowerShellAsync(extension, context),
        _ => new(false, "", "This extension does not define a supported script.")
    };
    result = result with { Output = capturedOutput.ToString() + result.Output };
}
catch (Exception exception)
{
    var cause = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
    result = new(false, capturedOutput.ToString(), cause.Message);
}
await responseWriter.WriteAsync(JsonSerializer.Serialize(result));

static async Task<string> RunCSharpAsync(LocalExtension extension, YanziActionContext context)
{
    var entry = extension.ResolveScriptEntry();
    Assembly assembly;
    if (entry is not null && Path.GetExtension(entry).Equals(".dll", StringComparison.OrdinalIgnoreCase))
    {
        assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(entry);
    }
    else
    {
        var source = entry is null ? extension.Manifest.Script!.Source : await File.ReadAllTextAsync(entry);
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => string.Equals(Path.GetDirectoryName(path), runtimeDirectory, StringComparison.OrdinalIgnoreCase))
            .Append(typeof(YanziActionContext).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("YanziAction_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; " +
                    "global using System.Linq; global using System.Threading; global using System.Threading.Tasks;"),
                CSharpSyntaxTree.ParseText(source, path: entry ?? "inline.cs")
            ],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var binary = new MemoryStream();
        var emit = compilation.Emit(binary);
        if (!emit.Success)
            throw new InvalidDataException(string.Join(Environment.NewLine,
                emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));

        binary.Position = 0;
        assembly = AssemblyLoadContext.Default.LoadFromStream(binary);
    }

    var action = assembly.GetType("YanziAction")?.GetMethod("RunAsync",
        BindingFlags.Public | BindingFlags.Static, [typeof(YanziActionContext)])
        ?? throw new InvalidDataException("Define public static YanziAction.RunAsync(YanziActionContext context).");
    return action.Invoke(null, [context]) switch
    {
        Task<string> task => await task ?? "",
        ValueTask<string> task => await task ?? "",
        Task task => await CompleteAsync(task),
        ValueTask task => await CompleteAsync(task.AsTask()),
        string value => value,
        _ => throw new InvalidDataException("RunAsync must return a string, Task or ValueTask.")
    };

    static async Task<string> CompleteAsync(Task task)
    {
        await task;
        return "";
    }
}

static async Task<ScriptResult> RunPowerShellAsync(LocalExtension extension, YanziActionContext context)
{
    const string wrapper = """
        $ErrorActionPreference = 'Stop'
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $action = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $context = $action.Context
        $scratch = if ($env:YANZI_WORKER_TEMP) { $env:YANZI_WORKER_TEMP } else { [IO.Path]::GetTempPath() }
        $contextPath = [IO.Path]::Combine($scratch, "yanzi-$([Guid]::NewGuid().ToString('N')).json")
        try {
            [IO.File]::WriteAllText($contextPath, ($context | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
            if ($action.Entry) {
                & $action.Entry -InputText $context.InputText -ContextPath $contextPath
            } else {
                & ([ScriptBlock]::Create($action.Source)) -InputText $context.InputText -ContextPath $contextPath
            }
        } finally {
            [IO.File]::Delete($contextPath)
        }
        """;

    var executable = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
        : "pwsh";
    var start = new ProcessStartInfo(executable)
    {
        WorkingDirectory = extension.DirectoryPath,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false),
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
        Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapper)) })
        start.ArgumentList.Add(argument);

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start PowerShell.");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new
    {
        Context = context,
        Source = extension.Manifest.Script?.Source,
        Entry = extension.ResolveScriptEntry()
    }));
    process.StandardInput.Close();
    await process.WaitForExitAsync();

    var output = await stdout;
    var error = await stderr;
    return process.ExitCode == 0 ? new(true, output.TrimEnd('\r', '\n'))
        : new(false, output, string.IsNullOrWhiteSpace(error) ? $"PowerShell exited with code {process.ExitCode}." : error);
}
