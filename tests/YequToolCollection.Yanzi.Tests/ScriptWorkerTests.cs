using System.Text.Json;
using Xunit;
using YequToolCollection.Features.Yanzi.Extensions;

namespace YequToolCollection.Yanzi.Tests;

public sealed class ScriptWorkerTests
{
    private static readonly ScriptWorkerClient Worker = new(Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "YequToolCollection.Yanzi.ScriptHost.exe" : "YequToolCollection.Yanzi.ScriptHost"));

    [Fact]
    public async Task CSharpWorkerPassesContextAndCapturesReturnedAndConsoleOutput()
    {
        using var profile = new TestProfile();
        await InstallAsync(profile, "csharp", """
            public static class YanziAction
            {
                public static Task<string> RunAsync(YanziActionContext context)
                {
                    Console.Write("prefix:");
                    return Task.FromResult($"{context.LaunchSource}|{context.InputText}|{context.SelectedFiles.Single()}");
                }
            }
            """);
        var result = await Worker.ExecuteAsync(new(profile.Root, "test-script", "雪 & +", "radial", ["文档.txt"]));
        Assert.True(result.Success, result.Error);
        Assert.Equal("prefix:radial|雪 & +|文档.txt", result.Output);
    }

    [Fact]
    public async Task PowerShellInlinePreservesArgumentLiterallyAndProvidesContextFile()
    {
        using var profile = new TestProfile();
        await InstallAsync(profile, "powershell", """
            param([string]$InputText, [string]$ContextPath)
            $context = Get-Content -LiteralPath $ContextPath -Encoding UTF8 -Raw | ConvertFrom-Json
            Write-Output ($context.LaunchSource + '|' + $InputText + '|' + $context.SelectedFiles[0])
            """);
        const string input = "雪 ' \"; $(Write-Output expanded)\n第二行";
        var result = await Worker.ExecuteAsync(new(profile.Root, "test-script", input, "panel", ["文档.txt"]));
        Assert.True(result.Success, result.Error);
        Assert.Equal("panel|" + input + "|文档.txt", result.Output);
    }

    [Theory]
    [InlineData("csharp", "run.cs",
        "public static class YanziAction { public static string RunAsync(YanziActionContext context) => context.InputText; }")]
    [InlineData("powershell", "run.ps1", "param([string]$InputText, [string]$ContextPath) Write-Output $InputText")]
    public async Task ImportedFileEntryRunsInWorker(string runtime, string entry, string source)
    {
        using var profile = new TestProfile();
        var directory = Directory.CreateDirectory(Path.Combine(profile.Root, "package")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, entry), source);
        await File.WriteAllTextAsync(Path.Combine(directory, "manifest.json"),
            JsonSerializer.Serialize(new { id = "test-script", name = "Test script", runtime, entryPoint = entry }));
        await new ExtensionImporter(profile.Root).ImportDirectoryAsync(directory);
        var result = await Worker.ExecuteAsync(new(profile.Root, "test-script", "local entry", "launcher"));
        Assert.True(result.Success, result.Error);
        Assert.Equal("local entry", result.Output);
    }

    [Fact]
    public async Task ReturnsCompilerDiagnostics()
    {
        using var profile = new TestProfile();
        await InstallAsync(profile, "csharp", "public static class YanziAction { invalid }");
        var result = await Worker.ExecuteAsync(new(profile.Root, "test-script", "", "launcher"));
        Assert.False(result.Success);
        Assert.Contains("error CS", result.Error);
    }

    [Fact]
    public async Task DisabledExtensionIsNotExecuted()
    {
        using var profile = new TestProfile();
        await InstallAsync(profile, "powershell", "throw 'unexpected'", enabled: false);
        var result = await Worker.ExecuteAsync(new(profile.Root, "test-script", "", "launcher"));
        Assert.False(result.Success);
        Assert.Contains("could not be loaded", result.Error);
    }

    [Fact]
    public async Task CancelsRunningWorker()
    {
        using var profile = new TestProfile();
        await InstallAsync(profile, "csharp", """
            public static class YanziAction
            {
                public static async Task RunAsync(YanziActionContext context) => await Task.Delay(TimeSpan.FromMinutes(1));
            }
            """);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Worker.ExecuteAsync(new(profile.Root, "test-script", "", "launcher"), cancellation.Token));
    }

    private static Task<LocalExtension> InstallAsync(TestProfile profile, string runtime, string source, bool enabled = true) =>
        new ExtensionImporter(profile.Root).ImportJsonAsync(JsonSerializer.Serialize(new
        {
            id = "test-script", name = "Test script", runtime, entryMode = "inline", enabled, script = new { source }
        }));
}
