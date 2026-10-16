using System.Diagnostics;
using System.Text.RegularExpressions;
using Cuelify.Infrastructure.LocalInference;
using Xunit;

namespace Cuelify.Tests;

public sealed class LocalServerSessionTests
{
    private static string PowerShell => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
    private static LocalServerLaunch Launch(string model, string command) => new(PowerShell,
        ["-NoProfile", "-NonInteractive", "-Command", command], [model], log =>
        {
            var address = Regex.Match(log, @"http://127\.0\.0\.1:\d+/");
            return address.Success ? new Uri(address.Value) : null;
        })
    {
        Environment = new Dictionary<string, string> { ["CUELIFY_TEST_SECRET"] = "private-session-value" },
        SensitiveValues = ["private-session-value"]
    };
    private static bool Alive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [Fact]
    public async Task SharedLifecycleStartsOnceRedactsLogsLocksModelsAndReleasesProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(); var model = directory.File("模型.gguf");
        await File.WriteAllTextAsync(model, "fixture");
        var starts = 0; var validations = 0;
        await using var session = new LocalServerSession(() =>
        {
            starts++;
            return Launch(model, "Write-Output $env:CUELIFY_TEST_SECRET; Write-Output 'http://127.0.0.1:12345/'; Start-Sleep -Seconds 60");
        }, (_, _) => Task.FromResult(true), TimeSpan.FromSeconds(10));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var states = new List<LocalServerState>();
        Task Validate(HttpClient http, CancellationToken token)
        { Assert.Equal("127.0.0.1", http.BaseAddress!.Host); validations++; return Task.CompletedTask; }
        await session.EnsureStartedAsync(timeout.Token, validate: Validate, progress: states.Add);
        var pid = session.ProcessId!.Value;
        await session.EnsureStartedAsync(timeout.Token, validate: Validate, progress: states.Add);
        Assert.Equal(1, starts); Assert.Equal(1, validations); Assert.Equal(pid, session.ProcessId);
        Assert.True(await session.IsReadyAsync(timeout.Token));
        Assert.Equal(LocalServerState.ReusingService, states[^1]);
        Assert.DoesNotContain("private-session-value", session.Diagnostic); Assert.Contains("[redacted]", session.Diagnostic);
        Assert.Throws<IOException>(() => File.Open(model, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        var diagnostic = session.Diagnostic;
        await session.StopAsync(); await session.StopAsync();
        Assert.Equal(diagnostic, session.Diagnostic);
        await session.DisposeAsync(); await session.DisposeAsync();
        Assert.False(Alive(pid)); Assert.False(await session.IsReadyAsync(timeout.Token));
        using var writable = File.Open(model, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task MissingModelIsClassifiedAndReleasesAlreadyOpenedModels()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(); var model = directory.File("model");
        await File.WriteAllTextAsync(model, "fixture");
        await using var session = new LocalServerSession(() => Launch(model, "") with { ModelPaths = [model, directory.File("missing")] },
            (_, _) => Task.FromResult(true), TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<LocalServerModelException>(() => session.EnsureStartedAsync(default));
        Assert.Null(session.ProcessId);
        using var writable = File.Open(model, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task CancelledStartupAndFailedValidationReleaseModelsAndCanRestart()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(); var model = directory.File("model");
        await File.WriteAllTextAsync(model, "fixture");
        await using var waiting = new LocalServerSession(() => Launch(model, "Start-Sleep -Seconds 60"),
            (_, _) => Task.FromResult(false), TimeSpan.FromSeconds(10));
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.EnsureStartedAsync(cancellation.Token));
        Assert.False(waiting.IsRunning); Assert.Null(waiting.ProcessId);
        await using var session = new LocalServerSession(() => Launch(model, "Write-Output 'http://127.0.0.1:12345/'; Start-Sleep -Seconds 60"),
            (_, _) => Task.FromResult(true), TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.EnsureStartedAsync(default,
            validate: (_, _) => throw new InvalidDataException("fixture")));
        Assert.False(session.IsRunning); Assert.Null(session.ProcessId);
        await session.EnsureStartedAsync(default);
        var pid = session.ProcessId!.Value;
        await session.StopAsync(); Assert.False(Alive(pid));
        using var writable = File.Open(model, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}
