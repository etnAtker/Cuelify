using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Cuelify.Infrastructure.LocalInference;
using Cuelify.Core.Media;
using Cuelify.Core.Speech;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Infrastructure.Speech;

public static class CrispAsrModels
{
    public static readonly EmbeddedModel Default = new("qwen3-asr-1.7b-q8_0", "Qwen3-ASR-1.7B · Q8_0", "cstr/qwen3-asr-1.7b-GGUF", "Q8_0");
    public static readonly EmbeddedModel Aligner = new("qwen3-forced-aligner-0.6b-q8_0", "Qwen3-ForcedAligner-0.6B · Q8_0", "cstr/qwen3-forced-aligner-0.6b-GGUF", "Q8_0");
    public static readonly EmbeddedModel Parakeet = new("parakeet-tdt-0.6b-ja-q8_0", "Parakeet 日语 0.6B · Q8_0", "cstr/parakeet-tdt-0.6b-ja-GGUF", "Q8_0");
    public static IReadOnlyList<EmbeddedModel> Presets { get; } = [Default, Parakeet];
    public static EmbeddedModel Get(string id) => Presets.FirstOrDefault(m => m.Id == id)
        ?? throw new ArgumentException("请选择支持的 CrispASR 模型。");
    public static CrispAsrModel Describe(string id) => Get(id).Id == Parakeet.Id
        ? new(Parakeet, "parakeet", null, "ja", new() { TargetDuration = TimeSpan.FromSeconds(10), MaximumDuration = TimeSpan.FromSeconds(12), SearchRadius = TimeSpan.FromSeconds(2.5) })
        : new(Default, "qwen3", Aligner, null, new() { TargetDuration = TimeSpan.FromSeconds(30), MaximumDuration = TimeSpan.FromSeconds(30), SearchRadius = TimeSpan.FromSeconds(5) });
    public static string? LanguageCode(string? code, string? modelId = null)
    {
        var model = Describe(modelId ?? Default.Id);
        if (model.Language is { } soleLanguage)
        {
            if (!string.IsNullOrWhiteSpace(code) && SpeechLanguages.Resolve(code)?.TwoLetterCode != soleLanguage)
                throw new ArgumentException("Parakeet 日语模型只支持日语，请选择日语、自动识别或其他识别模型。");
            return soleLanguage;
        }
        if (string.IsNullOrWhiteSpace(code)) return null;
        var language = SpeechLanguages.Resolve(code)!;
        var value = language.TwoLetterCode ?? language.Code;
        if (value is not ("zh" or "en" or "yue" or "fr" or "de" or "it" or "ja" or "ko" or "pt" or "ru" or "es"))
            throw new ArgumentException("CrispASR 配套对齐模型暂不支持所选源语言，请选择其他语言或使用 ElevenLabs。");
        return value;
    }
}

public sealed record CrispAsrModel(EmbeddedModel File, string Backend, EmbeddedModel? Aligner, string? Language, ChunkPlannerOptions Chunks);

public sealed record CrispAsrOptions(string ProgramPath, string ModelPath, string AlignerPath, string? LanguageCode,
    TimeSpan Timeout)
{
    public string ModelId { get; init; } = CrispAsrModels.Default.Id;
    public CrispAsrModel Model => CrispAsrModels.Describe(ModelId);
    public string? EffectiveLanguage => CrispAsrModels.LanguageCode(LanguageCode, ModelId);
    public IReadOnlyList<string> ModelPaths => Model.Aligner is null ? [ModelPath] : [ModelPath, AlignerPath];
    public string Identity => Model.Backend == "qwen3" ? AtomicFile.Hash(new { Program = ModelFileVersion.Read(ProgramPath),
        Libraries = Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(ProgramPath))!, "*.dll").Order(StringComparer.Ordinal).Select(ModelFileVersion.Read).ToArray(),
        Model = ModelFileVersion.Read(ModelPath), Aligner = ModelFileVersion.Read(AlignerPath), LanguageCode = EffectiveLanguage,
        Protocol = "crisp-qwen-http-words-v1", Temperature = 0, MaximumTokens = 4096, Backend = "vulkan" }) : AtomicFile.Hash(new { Program = ModelFileVersion.Read(ProgramPath),
        Libraries = Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(ProgramPath))!, "*.dll").Order(StringComparer.Ordinal).Select(ModelFileVersion.Read).ToArray(),
        ModelId, Model = ModelFileVersion.Read(ModelPath), Aligner = Model.Aligner is null ? null : ModelFileVersion.Read(AlignerPath), LanguageCode = EffectiveLanguage,
        Protocol = "crisp-http-words-v2", Temperature = 0, MaximumTokens = Model.Backend == "qwen3" ? 4096 : (int?)null, Backend = "vulkan" });
    public void Validate()
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromHours(1)) throw new ArgumentException("CrispASR 超时配置无效。");
        _ = EffectiveLanguage;
        var required = new List<(string Path, string Name)> { (ProgramPath, "CrispASR 运行程序"), (ModelPath, "识别模型") };
        if (Model.Aligner is not null) required.Add((AlignerPath, "对齐模型"));
        foreach (var (path, name) in required)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException($"请先下载或选择{name}。", path);
            using var file = File.OpenRead(path);
            if (file.Length == 0) throw new InvalidDataException($"{name}文件为空，请重新下载或选择。");
        }
    }
}

public sealed class CrispAsrException(string message) : Exception(message);

public sealed class CrispAsrClient : IAsrClient, IAsyncDisposable
{
    private readonly CrispAsrOptions _options;
    private readonly string _workRoot;
    private readonly ILocalServerSession _server;
    private readonly SemaphoreSlim _requests = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _disposeSync = new();
    private Task? _disposal;
    public string ExecutionIdentity { get; }
    public int? ProcessId => _server.ProcessId;
    public string Diagnostic => _server.Diagnostic;

    public CrispAsrClient(CrispAsrOptions options, string workRoot, ILocalServerSession? server = null)
    {
        _options = options; _workRoot = workRoot; ExecutionIdentity = options.Identity;
        _server = server ?? new LocalServerSession(() =>
        {
            // CrispASR 不报告 port=0 的实际端口。选取临时端口，冲突时明确启动失败。
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var secret = Guid.NewGuid().ToString("N");
            return new(options.ProgramPath, Arguments(options, port), options.ModelPaths,
                log => log.Contains($"listening on 127.0.0.1:{port}", StringComparison.Ordinal) ? new Uri($"http://127.0.0.1:{port}/") : null)
            {
                RemovedEnvironmentPrefixes = ["CRISPASR_", "GGML_BACKEND_PATH", "HF_TOKEN"],
                Environment = new Dictionary<string, string> { ["CRISPASR_API_KEYS"] = secret },
                SensitiveValues = [secret],
                ConfigureHttp = http => http.DefaultRequestHeaders.Authorization = new("Bearer", secret)
            };
        }, ReadyAsync, TimeSpan.FromMinutes(5));
    }

    public static IReadOnlyList<string> Arguments(CrispAsrOptions options, int port)
    {
        var args = new List<string>
        {
        "--server", "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--server-workers", "1",
        "--backend", options.Model.Backend, "--gpu-backend", "vulkan", "-dev", "0",
        "-m", NativePath(options.ModelPath),
        "-l", options.EffectiveLanguage ?? "auto", "--lid-backend", "off", "--chunk-seconds", "0",
        "-tp", "0", "-bs", "1", "--no-fallback", "--strict-pipeline", "--require-word-timestamps"
        };
        if (options.Model.Aligner is not null) args.AddRange(["-am", NativePath(options.AlignerPath)]);
        if (options.Model.Backend == "qwen3") args.AddRange(["-n", "4096"]);
        return args;
    }

    private async Task<bool> ReadyAsync(HttpClient http, CancellationToken token)
    {
        using var response = await http.GetAsync("health", token);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return false;
        if (!response.IsSuccessStatusCode) throw new CrispAsrException("CrispASR 健康检查失败，请检查运行包。");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        if (json.RootElement.GetProperty("status").GetString() != "ok" || json.RootElement.GetProperty("backend").GetString() != _options.Model.Backend) return false;
        // /health 无认证；验证同一进程的随机会话凭据，不连接占用端口的其他服务。
        using var owned = await http.GetAsync("progress", token);
        if (!owned.IsSuccessStatusCode) throw new CrispAsrException("无法确认应用启动的 CrispASR 服务，请重新识别。");
        return true;
    }
    private void ValidateFiles()
    {
        _options.Validate();
        if (ExecutionIdentity != _options.Identity) throw new IOException("CrispASR 运行文件在准备后发生变化，请重新识别。");
    }
    private void ValidateVulkan()
    {
        if (!Diagnostic.Contains("using preferred GPU backend: Vulkan", StringComparison.Ordinal) ||
            Diagnostic.Contains("failed to init", StringComparison.OrdinalIgnoreCase))
            throw new CrispAsrException("CrispASR 未使用 Vulkan，请检查显卡驱动及 Vulkan 运行包。");
    }

    public Task<AsrTranscript> TranscribeAsync(string path, CancellationToken token) => TranscribeAsync(path, token, null);
    public async Task<AsrTranscript> TranscribeAsync(string path, CancellationToken token, IProgress<string>? progress)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _requests.WaitAsync(linked.Token);
        var directory = Path.Combine(_workRoot, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            ValidateFiles();
            progress?.Report("AsrLocalRunning");
            await _server.EnsureStartedAsync(linked.Token, _ => { ValidateFiles(); return Task.CompletedTask; },
                (_, _) => { ValidateFiles(); ValidateVulkan(); return Task.CompletedTask; });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            timeout.CancelAfter(_options.Timeout);
            try
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StreamContent(File.OpenRead(path)) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", Path.GetFileName(path));
                foreach (var (name, value) in new[] {
                    ("response_format", "verbose_json"), ("language", _options.EffectiveLanguage ?? "auto"),
                    ("temperature", "0"), ("no_fallback", "true"), ("lid_backend", "off"),
                    ("chunk_seconds", "0"), ("strict_pipeline", "true"), ("require_word_timestamps", "true"),
                    ("punctuation", "true"), ("vad", "false") }) form.Add(new StringContent(value), name);
                if (_options.Model.Backend == "qwen3") form.Add(new StringContent("4096"), "max_tokens");
                using var response = await _server.Http.PostAsync("v1/audio/transcriptions", form, timeout.Token);
                if (!response.IsSuccessStatusCode)
                    throw new CrispAsrException($"CrispASR 识别失败（HTTP {(int)response.StatusCode}），请检查模型、运行程序及显存。诊断：{directory}");
                var json = await response.Content.ReadAsStringAsync(timeout.Token);
                await AtomicFile.WriteTextAsync(Path.Combine(directory, "transcription.json"), json, true, timeout.Token);
                ValidateFiles(); ValidateVulkan();
                progress?.Report("AsrValidating");
                return Parse(json);
            }
            catch (OperationCanceledException) when (!linked.IsCancellationRequested)
            {
                await _server.StopAsync();
                throw new TimeoutException("CrispASR 识别超时，已停止本地推理。");
            }
        }
        catch (OperationCanceledException)
        {
            // HTTP 断开不保证 ggml 中止计算，取消时停止自有服务。
            await _server.StopAsync();
            throw;
        }
        catch (LocalServerModelException)
        { throw new CrispAsrException("无法读取 CrispASR 模型，请检查路径、读取权限和文件占用。"); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or HttpRequestException)
        {
            await _server.StopAsync();
            throw new CrispAsrException($"CrispASR 服务启动或连接失败，请检查运行包、模型和显存。诊断：{directory}");
        }
        finally
        {
            try { if (Directory.Exists(directory)) await AtomicFile.WriteTextAsync(Path.Combine(directory, "runtime.log"), Diagnostic, true, CancellationToken.None); }
            finally { _requests.Release(); }
        }
    }

    public static string NativePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows() || full.Length < 248 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    public static AsrTranscript Parse(string json)
    {
        try { return ParseCore(json); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new InvalidDataException("CrispASR 响应格式无效。"); }
    }
    private static AsrTranscript ParseCore(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var language = root.GetProperty("language").GetString();
        if (language == "auto" || string.IsNullOrWhiteSpace(language)) language = null;
        var words = new List<WordToken>();
        foreach (var segment in root.GetProperty("segments").EnumerateArray())
        {
            var text = segment.GetProperty("text").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (!segment.TryGetProperty("words", out var units) || units.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("CrispASR 未返回字词时间戳，请检查模型和运行程序。");
            var current = new List<WordToken>();
            var cursor = 0;
            foreach (var word in units.EnumerateArray())
            {
                var start = TimeSpan.FromTicks(checked((long)(word.GetProperty("start").GetDecimal() * TimeSpan.TicksPerSecond)));
                var end = TimeSpan.FromTicks(checked((long)(word.GetProperty("end").GetDecimal() * TimeSpan.TicksPerSecond)));
                var label = word.GetProperty("word").GetString() ?? "";
                if (string.IsNullOrWhiteSpace(label) || start < TimeSpan.Zero || end < start)
                    throw new InvalidDataException("CrispASR 返回了不合法的字词时间戳。");
                if (!text.AsSpan(cursor).StartsWith(label, StringComparison.Ordinal))
                {
                    var separator = cursor;
                    while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
                    if (!text.AsSpan(cursor).StartsWith(label, StringComparison.Ordinal)) throw new InvalidDataException("CrispASR 字词与原文不一致。");
                    label = text[separator..cursor] + label;
                    cursor = separator;
                }
                cursor += label.Length;
                current.Add(new(label, start, end, null));
            }
            if (current.Count > 0 && cursor < text.Length && text.AsSpan(cursor).Trim().IsEmpty)
                current[^1] = current[^1] with { Text = current[^1].Text + text[cursor..] };
            if (string.Concat(current.Select(w => w.Text)) != text) throw new InvalidDataException("CrispASR 字词与原文不一致。");
            words.AddRange(current);
        }
        return new(language, words);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync) return new(_disposal ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        await _lifetime.CancelAsync();
        await _requests.WaitAsync();
        await _server.DisposeAsync();
    }
}
