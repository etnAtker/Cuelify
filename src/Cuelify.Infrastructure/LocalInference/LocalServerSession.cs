using System.Diagnostics;
using System.Text;
using Cuelify.Infrastructure.Media;

namespace Cuelify.Infrastructure.LocalInference;

public enum LocalServerState { CheckingRuntime, StartingService, LoadingModel, CheckingService, Ready, ReusingService }
public sealed class LocalServerModelException(Exception inner) : IOException("无法读取模型文件，请检查路径、读取权限和文件占用。", inner);

public sealed record LocalServerLaunch(string ProgramPath, IReadOnlyList<string> Arguments,
    IReadOnlyList<string> ModelPaths, Func<string, Uri?> FindAddress)
{
    public IReadOnlyList<string> RemovedEnvironmentPrefixes { get; init; } = [];
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> SensitiveValues { get; init; } = [];
    public Action<HttpClient>? ConfigureHttp { get; init; }
}

public interface ILocalServerSession : IAsyncDisposable
{
    HttpClient Http { get; }
    string Diagnostic { get; }
    int? ProcessId { get; }
    bool IsRunning { get; }
    Task EnsureStartedAsync(CancellationToken token, Func<CancellationToken, Task>? prepare = null,
        Func<HttpClient, CancellationToken, Task>? validate = null, Action<LocalServerState>? progress = null);
    Task<bool> IsReadyAsync(CancellationToken token);
    Task StopAsync();
}

// 共用生命周期；启动参数、地址发现及 HTTP 协议由后端适配器提供。
public sealed class LocalServerSession(Func<LocalServerLaunch> launch,
    Func<HttpClient, CancellationToken, Task<bool>> ready, TimeSpan startupTimeout) : ILocalServerSession
{
    private readonly SemaphoreSlim _startup = new(1);
    private readonly object _logSync = new();
    private readonly StringBuilder _log = new();
    private string _lastDiagnostic = "";
    private LocalServerLaunch? _launch;
    private Process? _process;
    private bool _processStarted, _started, _disposed;
    private WindowsProcessJob? _job;
    private Task? _stdout, _stderr;
    private readonly List<FileStream> _models = [];
    private HttpClient? _http;
    public HttpClient Http => _http ?? throw new InvalidOperationException("本地服务尚未启动。");
    public int? ProcessId => _processStarted ? _process?.Id : null;
    public bool IsRunning => _processStarted && _process is { HasExited: false };
    public string Diagnostic { get { lock (_logSync) return _log.Length == 0 ? _lastDiagnostic : _log.ToString(); } }

    public async Task EnsureStartedAsync(CancellationToken token, Func<CancellationToken, Task>? prepare = null,
        Func<HttpClient, CancellationToken, Task>? validate = null, Action<LocalServerState>? progress = null)
    {
        await _startup.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                if (!IsRunning) { await StopCoreAsync(); throw new IOException("本地服务已退出，请重新开始处理。"); }
                progress?.Invoke(LocalServerState.ReusingService);
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(startupTimeout);
            try
            {
                lock (_logSync) _lastDiagnostic = "";
                progress?.Invoke(LocalServerState.CheckingRuntime);
                if (prepare is not null) await prepare(timeout.Token);
                _launch = launch();
                try
                {
                    foreach (var model in _launch.ModelPaths)
                        _models.Add(new(model, FileMode.Open, FileAccess.Read, FileShare.Read));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { throw new LocalServerModelException(exception); }
                var start = ProcessCommandRunner.CreateStartInfo(new(_launch.ProgramPath, _launch.Arguments, startupTimeout));
                start.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(_launch.ProgramPath))!;
                start.StandardOutputEncoding = Encoding.UTF8;
                start.StandardErrorEncoding = Encoding.UTF8;
                foreach (var name in start.Environment.Keys.Where(name => _launch.RemovedEnvironmentPrefixes.Any(prefix =>
                    name.StartsWith(prefix, StringComparison.Ordinal))).ToArray()) start.Environment.Remove(name);
                foreach (var pair in _launch.Environment) start.Environment[pair.Key] = pair.Value;
                _process = new() { StartInfo = start };
                progress?.Invoke(LocalServerState.StartingService);
                _processStarted = _process.Start();
                if (!_processStarted) throw new IOException("无法启动本地服务。");
                if (OperatingSystem.IsWindows()) _job = WindowsProcessJob.Attach(_process);
                _stdout = ConsumeAsync(_process.StandardOutput);
                _stderr = ConsumeAsync(_process.StandardError);
                progress?.Invoke(LocalServerState.LoadingModel);
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!IsRunning) throw new IOException("本地服务在启动时退出，请检查运行包、模型和显存。");
                    var address = _launch.FindAddress(Diagnostic);
                    if (address is not null)
                    {
                        if (address.Scheme != "http" || address.Host != "127.0.0.1" || address.Port <= 0)
                            throw new InvalidDataException("本地服务必须监听回环地址。");
                        _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
                        { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = address };
                        _launch.ConfigureHttp?.Invoke(_http);
                        break;
                    }
                    await Task.Delay(100, timeout.Token);
                }
                while (!await ProbeAsync(timeout.Token))
                {
                    if (!IsRunning) throw new IOException("本地服务在加载模型时退出。");
                    await Task.Delay(100, timeout.Token);
                }
                progress?.Invoke(LocalServerState.CheckingService);
                if (validate is not null) await validate(Http, timeout.Token);
                _started = true;
                progress?.Invoke(LocalServerState.Ready);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { await StopCoreAsync(); throw new TimeoutException("本地模型加载超时，请检查运行包、模型和显存。"); }
            catch { await StopCoreAsync(); throw; }
        }
        finally { _startup.Release(); }
    }

    public async Task<bool> IsReadyAsync(CancellationToken token)
    {
        await _startup.WaitAsync(token);
        try { return _started && IsRunning && await ProbeAsync(token); }
        finally { _startup.Release(); }
    }
    private async Task<bool> ProbeAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await ready(Http, timeout.Token); }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }
    private async Task ConsumeAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            foreach (var secret in _launch!.SensitiveValues.Where(s => s.Length > 0))
                line = line.Replace(secret, "[redacted]", StringComparison.Ordinal);
            lock (_logSync)
            {
                const int limit = 1_048_576;
                if (_log.Length + line.Length + 2 > limit)
                    _log.Remove(0, Math.Min(_log.Length, Math.Max(262_144, _log.Length + line.Length + 2 - limit)));
                _log.AppendLine(line.Length <= limit - 2 ? line : line[..(limit - 2)]);
            }
        }
    }
    public async Task StopAsync()
    {
        await _startup.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _startup.Release(); }
    }
    private async Task StopCoreAsync()
    {
        try
        {
            if (IsRunning)
            { _process!.Kill(entireProcessTree: true); await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            if (_stdout is not null && _stderr is not null)
                await Task.WhenAll(_stdout, _stderr).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            _job?.Dispose(); _job = null;
            _process?.Dispose(); _process = null; _processStarted = false;
            foreach (var model in _models) model.Dispose();
            _models.Clear(); _stdout = null; _stderr = null;
            _http?.Dispose(); _http = null; _started = false;
            lock (_logSync) { if (_log.Length > 0) _lastDiagnostic = _log.ToString(); _log.Clear(); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        await _startup.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopCoreAsync();
        }
        finally { _startup.Release(); }
    }
}
