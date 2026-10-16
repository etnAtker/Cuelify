using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.LocalInference;

namespace Cuelify.Infrastructure.Translation.Local;

public sealed class LlamaServerSession : ILlamaServerSession
{
    private readonly EmbeddedModelOptions _options;
    private readonly LlamaServerBinary _binary;
    private readonly ILocalServerSession _server;
    private LlamaServerProtocol? _protocol;
    public VulkanEvidence? Evidence { get; private set; }
    public int? ProcessId => _server.ProcessId;
    public bool IsRunning => _server.IsRunning;
    public string Diagnostic => _server.Diagnostic;

    public LlamaServerSession(EmbeddedModelOptions options, LlamaServerBinary binary, ILocalServerSession? server = null)
    {
        _options = options; _binary = binary;
        _server = server ?? new LocalServerSession(() => new(binary.Path, Arguments(options, binary), [options.ModelPath], log =>
        {
            var address = Regex.Match(log, @"http://127\.0\.0\.1:(\d+)", RegexOptions.CultureInvariant);
            return address.Success ? new Uri($"http://127.0.0.1:{address.Groups[1].Value}/") : null;
        }) { RemovedEnvironmentPrefixes = ["LLAMA_ARG_", "AIP_", "GGML_BACKEND_PATH", "HF_TOKEN"] }, ReadyAsync, TimeSpan.FromMinutes(5));
    }

    public static IReadOnlyList<string> Arguments(EmbeddedModelOptions options, LlamaServerBinary binary) =>
    [
        "--model", Path.GetFullPath(options.ModelPath), "--host", "127.0.0.1", "--port", "0",
        "--device", binary.Device, "--gpu-layers", options.GpuLayers.ToString(CultureInfo.InvariantCulture),
        "--parallel", options.Concurrency.ToString(CultureInfo.InvariantCulture),
        "--ctx-size", checked((long)options.ContextSize * options.Concurrency).ToString(CultureInfo.InvariantCulture),
        "--no-kv-unified", "--fit", "off", "--no-webui", "--log-colors", "off", "--cors-origins", "",
        "--jinja", "--chat-template-kwargs", "{\"enable_thinking\":false}", "--log-verbosity", "4"
    ];

    public Task EnsureStartedAsync(CancellationToken token) => EnsureStartedAsync(token, null);
    public async Task EnsureStartedAsync(CancellationToken token, IProgress<LocalPreparationProgress>? progress)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new LocalTranslationException("WindowsX64Required", "本地翻译仅支持 Windows x64。");
        try
        {
            await _server.EnsureStartedAsync(token, async timeout =>
            {
                Evidence = null;
                if (await LlamaServerBinary.FingerprintAsync(_binary.Path, timeout) != _binary.Identity)
                    throw new LocalTranslationException("ServerChanged", "llama.cpp 运行包已改变，请重新测试。");
                if (_options.FileVersion is { } version && ModelFileVersion.Read(_options.ModelPath) != version)
                    throw new LocalTranslationException("ModelFile", "模型文件在准备过程中发生变化，请重新开始处理。");
            }, async (http, timeout) =>
            {
                if (_options.FileVersion is { } version && ModelFileVersion.Read(_options.ModelPath) != version)
                    throw new LocalTranslationException("ModelFile", "模型文件在准备过程中发生变化，请重新开始处理。");
                Evidence = VulkanEvidence.Parse(Diagnostic);
                if (!Evidence.HasGpuOffload)
                    throw new LocalTranslationException("VulkanOffload", "本次模型加载没有有效的 Vulkan GPU 卸载记录。");
                var protocol = new LlamaServerProtocol(http, _options.ContextSize, _options.MaximumTokens, _options.Model.DefaultParameters);
                await protocol.ValidateCapacityAsync(_options.Concurrency, timeout);
                _protocol = protocol;
            }, state => progress?.Report(new(state switch
            {
                LocalServerState.CheckingRuntime => LocalPreparationStage.CheckingRuntime,
                LocalServerState.StartingService => LocalPreparationStage.StartingService,
                LocalServerState.LoadingModel => LocalPreparationStage.LoadingModel,
                LocalServerState.CheckingService => LocalPreparationStage.CheckingService,
                LocalServerState.ReusingService => LocalPreparationStage.ReusingService,
                _ => LocalPreparationStage.Ready
            })));
        }
        catch (LocalServerModelException exception)
        { throw new LocalTranslationException("ModelFile", exception.Message); }
        catch (System.ComponentModel.Win32Exception)
        { throw new LocalTranslationException("NativeLibrary", "无法启动完整的 llama.cpp 运行包，请检查所选程序及配套库。"); }
        catch (IOException)
        { throw Failure("无法启动或复用 llama.cpp 服务，请检查运行包、模型和显存。"); }
    }

    public Task<PreparedInferencePrompt> PrepareAsync(TranslationRequest request, CancellationToken token) => _protocol!.PrepareAsync(request, token);
    public Task<LocalCompletion> CompleteAsync(string prompt, IProgress<int>? progress, CancellationToken token) => CompleteCoreAsync(prompt, null, progress, token);
    public Task<LocalCompletion> CompleteAsync(string prompt, TranslationRequest request, IProgress<int>? progress, CancellationToken token) => CompleteCoreAsync(prompt, request, progress, token);
    private async Task<LocalCompletion> CompleteCoreAsync(string prompt, TranslationRequest? request, IProgress<int>? progress, CancellationToken token)
    {
        try { return request is null ? await _protocol!.CompleteAsync(prompt, progress, token) : await _protocol!.CompleteAsync(prompt, progress, token, request); }
        catch (Exception exception) when (exception is HttpRequestException or IOException && !token.IsCancellationRequested)
        { throw Failure("本地服务连接中断，请检查运行包和显存后重试。"); }
    }
    public Task<bool> IsReadyAsync(CancellationToken token) => _server.IsReadyAsync(token);
    private static async Task<bool> ReadyAsync(HttpClient http, CancellationToken token)
    {
        using var response = await http.GetAsync("health", token);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return false;
        if (!response.IsSuccessStatusCode) throw new LocalTranslationException("ServerIncompatible", "本地服务的健康检查接口不可用。");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return json.RootElement.TryGetProperty("status", out var status) && status.GetString() == "ok";
    }
    private LocalTranslationException Failure(string message)
    {
        var log = Diagnostic;
        var category = log.Contains("out of memory", StringComparison.OrdinalIgnoreCase) || log.Contains("VK_ERROR_OUT_OF_DEVICE_MEMORY", StringComparison.Ordinal) ?
            "GpuMemory" : log.Contains("unknown model architecture", StringComparison.OrdinalIgnoreCase) ? "ModelArchitecture" :
            log.Contains("failed to load model", StringComparison.OrdinalIgnoreCase) || log.Contains("error loading model", StringComparison.OrdinalIgnoreCase) ? "ModelLoad" : "ServerExited";
        return new(category, category == "ModelLoad" ? "llama.cpp 无法加载模型，请重新选择模型文件或下载模型。" : message, log);
    }
    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
