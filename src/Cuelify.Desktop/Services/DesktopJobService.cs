using System.Text.Json;
using System.Text.Json.Nodes;
using Cuelify.Core.Media;
using Cuelify.Core.Projects;
using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Media;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Desktop.Services;

public interface IDesktopJobService : IAsyncDisposable
{
    string EngineDiagnostic => "";
    void ValidateAssets(TaskStage kind, AppSettings settings, string inputPath);
    Task<MediaInfo> ProbeAsync(string input, AppSettings settings, CancellationToken token);
    Task<ChunkingResult> PrepareChunksAsync(string input, AppSettings settings, string directory, bool restart, IProgress<TranscriptionProgress> progress, CancellationToken token);
    Task<TranscriptionResult> RecognizeChunksAsync(ChunkingResult prepared, AppSettings settings, string key, string directory, bool reuseShared,
        IReadOnlySet<int>? retryChunks, IProgress<TranscriptionProgress> progress, CancellationToken token);
    Task<SubtitlePipelineResult> GenerateStageAsync(TranscriptionResult source, AppSettings settings, string key, string directory, bool reuseShared,
        IReadOnlySet<string>? retryBlocks, IProgress<TranslationProgress> progress, CancellationToken token);
    Task<TranslationResult> TranslateStageAsync(IReadOnlyList<SubtitleCue> cues, AppSettings settings, string key, string directory, bool reuseShared,
        IReadOnlySet<string>? selectedIds, IProgress<TranslationProgress> progress, CancellationToken token);
    Task<string> TestEngineAsync(AppSettings settings, string key, CancellationToken token, IProgress<LocalPreparationProgress>? progress = null);
    Task ValidateLocalAsync(AppSettings settings, CancellationToken token, IProgress<LocalPreparationProgress>? progress = null);
    string Preview(IReadOnlyList<SubtitleCue> cues, AppSettings settings);
    Task<string> PreviewAsync(IReadOnlyList<SubtitleCue> cues, AppSettings settings, CancellationToken token) => Task.FromResult(Preview(cues, settings));
    Task<string> PreviewPipelineAsync(TranscriptionResult source, IReadOnlyList<SubtitleCue> cues, AppSettings settings, CancellationToken token) => PreviewAsync(cues, settings, token);
    ValueTask ReleaseEmbeddedModelAsync() => ValueTask.CompletedTask;
}

public sealed class DesktopJobService : IDesktopJobService
{
    public string EngineDiagnostic { get; private set; } = "";
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private LocalTranslationEngine? _local;
    private LlamaServerBinary? _localBinary;
    private string? _localIdentity;
    private CrispAsrClient? _speech;
    public void ValidateAssets(TaskStage kind, AppSettings settings, string inputPath)
    {
        if (kind == TaskStage.Chunking)
        {
            if (!File.Exists(inputPath)) throw new FileNotFoundException("请先重新定位源文件。", inputPath);
            if (!File.Exists(settings.VadPath)) throw new FileNotFoundException("找不到 VAD 模型。", settings.VadPath);
        }
        if (kind == TaskStage.Asr)
        {
            if (settings.SpeechProvider == SpeechProvider.CrispASR) settings.CrispOptions().Validate();
            else AsrOptions(settings).Validate();
        }
        if (StageExecutionPolicy.NeedsModel(kind, settings) && settings.Provider == TranslationProvider.Local)
        {
            if (!File.Exists(settings.ModelPath)) throw new FileNotFoundException("请先下载或选择翻译模型。", settings.ModelPath);
            if (!File.Exists(settings.LlamaServerPath)) throw new FileNotFoundException("请先下载或选择本地翻译运行程序。", settings.LlamaServerPath);
        }
    }

    private IAudioProcessor Audio(AppSettings settings) => new FfmpegAudioProcessor(new ProcessCommandRunner(), settings.FfmpegPath, settings.FfprobePath);
    public Task<MediaInfo> ProbeAsync(string input, AppSettings settings, CancellationToken token) => Audio(settings).ProbeAsync(input, token);

    private static ElevenLabsAsrOptions AsrOptions(AppSettings settings) => new() { ModelId = settings.AsrModel,
        LanguageCode = string.IsNullOrWhiteSpace(settings.SourceCode) ? null : settings.SourceCode, MaximumUploadBytes = settings.MaximumUploadBytes };
    private static TranscriptionOptions RecognitionOptions(AppSettings settings) => new()
    {
        Cues = new CueBuilderOptions { ZeroDurationTolerance = TimeSpan.FromMilliseconds(settings.ZeroDurationToleranceMs) },
        Concurrency = settings.SpeechProvider == SpeechProvider.CrispASR ? 1 : settings.AsrConcurrency, MaximumAttempts = settings.MaximumAttempts
    };
    private static ChunkPlannerOptions ChunkOptions(AppSettings settings) => settings.RecognitionChunks();
    // 同一媒体的各个版本共享音频准备和识别缓存，删除媒体即可一起清理。
    private static string AudioCache(string directory)
    {
        var media = new DirectoryInfo(directory).Parent?.Parent;
        return Path.Combine(media?.Parent?.Name == "Media" ? media.FullName : directory, "Cache");
    }

    private (TranscriptionPipeline Pipeline, IAsyncDisposable? Session) RecognitionPipeline(AppSettings settings, string key, string directory, IVoiceActivityDetector? vad = null, string signature = "prepared-chunks")
    {
        if (settings.SpeechProvider == SpeechProvider.ElevenLabs)
        {
            var cloud = AsrOptions(settings);
            return (new(Audio(settings), vad, new ElevenLabsAsrClient(_http, () => key, cloud), signature, cloud, AudioCache(directory)), null);
        }
        var options = settings.CrispOptions(); options.Validate();
        var client = _speech = new CrispAsrClient(options, Path.Combine(directory, "Raw"));
        return (new(Audio(settings), vad, client, signature,
            new Cuelify.Infrastructure.Speech.AsrOptions { ModelId = settings.CrispModelId, LanguageCode = options.LanguageCode,
                ExecutionIdentity = client.ExecutionIdentity }, AudioCache(directory), options.Model.Backend == "qwen3" ? "crispasr-qwen" : "crispasr-parakeet"), client);
    }
    private static async Task<(IVoiceActivityDetector Vad, string Signature)> CreateVadAsync(AppSettings settings, CancellationToken token)
    {
        var options = new SileroVadOptions { Threshold = (float)settings.VadThreshold,
            MinimumSpeech = TimeSpan.FromMilliseconds(settings.MinimumSpeechMs), MinimumSilence = TimeSpan.FromMilliseconds(settings.MinimumSilenceMs) };
        var hash = await AtomicFile.HashFileAsync(settings.VadPath, token);
        var signature = AtomicFile.Hash(new VadSignature(hash, options, "silero-16k-v1"), DesktopJson.Default.VadSignature);
        return (new SileroVoiceActivityDetector(settings.VadPath, options), signature);
    }
    public Task<ChunkingResult> PrepareChunksAsync(string input, AppSettings settings, string directory, bool restart,
        IProgress<TranscriptionProgress> progress, CancellationToken token) => Task.Run(async () =>
    {
        var (vad, signature) = await CreateVadAsync(settings, token);
        return await new ChunkingPipeline(Audio(settings), vad, signature, AudioCache(directory))
            .RunAsync(input, ChunkOptions(settings), directory, progress, token, restart);
    }, token);
    public Task<TranscriptionResult> RecognizeChunksAsync(ChunkingResult prepared, AppSettings settings, string key, string directory,
        bool reuseShared, IReadOnlySet<int>? retryChunks, IProgress<TranscriptionProgress> progress, CancellationToken token) => Task.Run(async () =>
    {
        // 识别入口不加载 VAD；它只使用已经验证并持久化的分片成果。
        if (settings.SpeechProvider == SpeechProvider.CrispASR)
        {
            var model = Cuelify.Infrastructure.Speech.CrispAsrModels.Describe(settings.CrispModelId);
            if (prepared.Files.Any(f => f.Chunk.Duration > model.Chunks.MaximumDuration))
                throw new ArgumentException($"{model.File.Name} 使用不超过 {model.Chunks.MaximumDuration.TotalSeconds} 秒的音频分片，请先重新执行分片步骤。");
        }
        if (settings.SpeechProvider == SpeechProvider.CrispASR) await ReleaseEmbeddedModelAsync();
        var (pipeline, session) = RecognitionPipeline(settings, key, directory);
        await using var runtime = session;
        return await pipeline.TranscribePreparedAsync(prepared, RecognitionOptions(settings), directory, retryChunks, progress, token, reuseShared);
    }, token);
    public Task<SubtitlePipelineResult> GenerateStageAsync(TranscriptionResult source, AppSettings settings, string key, string directory,
        bool reuseShared, IReadOnlySet<string>? retryBlocks, IProgress<TranslationProgress> progress, CancellationToken token) => Task.Run(async () =>
    {
        if (settings.GetPipeline().Method == SegmentationMethod.Program)
        {
            progress.Report(new("BuildingCues", []));
            var result = ProgramSegmentation.Build(source.Words, source.Duration, settings.GetPipeline(), TimeSpan.FromMilliseconds(settings.ZeroDurationToleranceMs));
            progress.Report(new("CuesReady", []) { Cues = result.Cues, WorkProgress = new(source.Words.Count, source.Words.Count) { Unit = "词" } });
            return result;
        }
        var engine = await EngineAsync(settings, key, token);
        var audit = new GenerationAuditTrail(directory, settings.ModelName(), [key],
            notice => progress.Report(new("AuditWarning", []) { AuditWarning = notice }));
        var generated = await new SubtitlePipelineOrchestrator(engine, directory, null, audit)
            .GenerateAsync(source.Words, source.Duration, settings.GetPipeline(), settings.SegmentationSettings(), progress, token, retryBlocks);
        generated.ValidateSource(source.Words.Count); return generated;
    }, token);
    public Task<TranslationResult> TranslateStageAsync(IReadOnlyList<SubtitleCue> cues, AppSettings settings, string key, string directory,
        bool reuseShared, IReadOnlySet<string>? selectedIds, IProgress<TranslationProgress> progress, CancellationToken token) =>
        Task.Run(async () =>
    {
        var engine = await EngineAsync(settings, key, token);
        var audit = new GenerationAuditTrail(directory, settings.ModelName(), [key],
            notice => progress.Report(new("AuditWarning", []) { AuditWarning = notice }));
        var result = await new TranslationOrchestrator(engine, directory, null, audit)
            .TranslateAsync(cues, settings.GetProfile(), settings.TranslationSettings(), selectedIds, progress, token, cues);
        return result;
    }, token);

    private async Task<ITranslationEngine> EngineAsync(AppSettings settings, string key, CancellationToken token, IProgress<LocalPreparationProgress>? progress = null)
    {
        if (_speech is not null) { await _speech.DisposeAsync(); _speech = null; }
        if (settings.Provider != TranslationProvider.Local)
            return settings.Provider == TranslationProvider.DeepSeek
                ? new DeepSeekOfficialProvider(_http, () => key, settings.CloudOptions(), settings.ThinkingOptions())
                : new OpenAiCompatibleTranslationEngine(_http, () => key, settings.CloudOptions());
        var options = settings.LocalOptions();
        options = options with { FileVersion = ModelFileVersion.Read(options.ModelPath) };
        var runtimeIdentity = LlamaServerBinary.FileVersionIdentity(options.ServerPath);
        var identity = AtomicFile.Hash(new LocalSessionKey(options, runtimeIdentity), DesktopJson.Default.LocalSessionKey);
        if (_localIdentity == identity && _local is not null && await _local.IsReadyAsync(token)) return _local;
        if (_local is not null) await _local.DisposeAsync();
        _local = null; _localIdentity = null; _localBinary = null;
        progress?.Report(new(LocalPreparationStage.CheckingRuntime));
        _localBinary = await LlamaServerBinary.InspectAsync(options.ServerPath, token);
        if (ModelFileVersion.Read(options.ModelPath) != options.FileVersion || LlamaServerBinary.FileVersionIdentity(options.ServerPath) != runtimeIdentity)
        {
            throw new IOException("本地运行文件在准备过程中发生变化，请重新开始处理。");
        }
        _local = new(options, _localBinary);
        _localIdentity = identity;
        return _local!;
    }

    public Task<string> TestEngineAsync(AppSettings settings, string key, CancellationToken token, IProgress<LocalPreparationProgress>? progress = null) => Task.Run(async () =>
    {
        EngineDiagnostic = "";
        var cue = new SubtitleCue("connection-test", TimeSpan.Zero, TimeSpan.FromSeconds(1), "Hello.", null);
        var request = new PromptBuilder().Build(settings.GetProfile(), settings.TranslationSettings(), [cue], []);
        var engine = await EngineAsync(settings, key, token, progress);
        if (engine is LocalTranslationEngine prepared) await prepared.WarmupAsync(token, progress);
        progress?.Report(new(LocalPreparationStage.TestingTranslation));
        var response = await engine.TranslateAsync(request, token);
        var aligned = AlignmentValidator.Parse(response.Content, [cue], settings.GetProfile().OutputFormat);
        if (aligned.FailedIds.Count > 0) throw new InvalidDataException("服务已响应，但译文不完整或格式不正确。请检查提示词后重试。");
        if (engine is LocalTranslationEngine local)
        {
            EngineDiagnostic = $"{_localBinary?.Version}；Vulkan：{string.Join("; ", local.Evidence?.DeviceLines ?? [])}；GPU 卸载 {local.Evidence?.OffloadedLayers}/{local.Evidence?.TotalLayers} 层；并发 {settings.LocalConcurrency}。";
            return "本地翻译测试成功";
        }
        return "连接成功，翻译测试通过";
    }, token);

    public string Preview(IReadOnlyList<SubtitleCue> cues, AppSettings settings)
    {
        var batch = TranslationOrchestrator.Plan(cues, settings.TranslationSettings()).FirstOrDefault() ?? [];
        var request = new PromptBuilder().Build(settings.GetProfile(), settings.TranslationSettings(), batch, [], cues.Skip(batch.Count).ToArray());
        if (settings.Provider == TranslationProvider.Local)
            return JsonSerializer.Serialize(request.Messages, DesktopJson.Preview.IReadOnlyListPromptMessage);
        var body = CloudRequestBuilder.Build(settings.CloudOptions(), request, settings.Provider == TranslationProvider.DeepSeek ? settings.ThinkingOptions() : null);
        return JsonSerializer.Serialize(body, DesktopJson.Preview.JsonObject);
    }
    public async Task<string> PreviewAsync(IReadOnlyList<SubtitleCue> cues, AppSettings settings, CancellationToken token)
    {
        if (settings.Provider != TranslationProvider.Local) return Preview(cues, settings);
        return await Task.Run(async () =>
        {
            var all = cues.Select(cue => cue with { TranslatedText = null }).ToArray();
            var source = TranslationOrchestrator.Plan(all, settings.TranslationSettings()).FirstOrDefault() ?? [];
            var engine = (LocalTranslationEngine)await EngineAsync(settings, "", token);
            PreparedInferencePrompt prepared;
            TranslationRequest request;
            while (true)
            {
                request = new PromptBuilder().Build(settings.GetProfile(), settings.TranslationSettings(), source, [], all.Skip(source.Count).ToArray());
                try { prepared = await engine.PrepareAsync(request, token); break; }
                catch (PromptCapacityException) when (source.Count > 1) { source = source.Take(source.Count / 2).ToArray(); }
            }
            return JsonSerializer.Serialize(new LocalPreview(prepared, request.Parameters,
                EmbeddedModelCatalog.Get(settings.LocalModelId).DefaultParameters,
                request.Parameters.MaximumTokens ?? settings.LocalMaximumTokens), DesktopJson.Preview.LocalPreview);
        }, token);
    }
    public async Task<string> PreviewPipelineAsync(TranscriptionResult source, IReadOnlyList<SubtitleCue> cues, AppSettings settings, CancellationToken token)
    {
        var profile = settings.GetPipeline();
        var previews = new List<JsonObject>();
        if (profile.Method != SegmentationMethod.Program && source.Words.Count > 0)
        {
            var block = PipelinePromptBuilder.Plan(source.Words, profile)[0];
            var engine = await EngineAsync(settings, "", token);
            while (true)
            {
                var request = PipelinePromptBuilder.Build(source.Words, block, profile, settings.SegmentationSettings());
                try
                {
                    var value = engine is LocalTranslationEngine local ? JsonSerializer.SerializeToNode(
                        new SegmentationPreview(await local.PrepareAsync(request, token), request.Parameters, request.OutputContract), DesktopJson.Preview.SegmentationPreview) :
                        CloudRequestBuilder.Build(settings.CloudOptions(), request, settings.Provider == TranslationProvider.DeepSeek ? settings.ThinkingOptions() : null);
                    previews.Add(new JsonObject { ["Stage"] = "分句", ["Request"] = value });
                    break;
                }
                catch (PromptCapacityException) when (block.Boundaries.Count > 1)
                {
                    var last = block.Boundaries[(block.Boundaries.Count - 1) / 2];
                    block = PipelinePromptBuilder.CreateBlock(source.Words, block.First, last, profile);
                }
            }
        }
        previews.Add(new JsonObject { ["Stage"] = "翻译", ["Request"] = await PreviewAsync(cues, settings, token) });
        return JsonSerializer.Serialize(previews, DesktopJson.Preview.ListJsonObject);
    }
    public Task ValidateLocalAsync(AppSettings settings, CancellationToken token, IProgress<LocalPreparationProgress>? progress = null) => Task.Run(async () =>
    {
        var engine = (LocalTranslationEngine)await EngineAsync(settings, "", token, progress);
        await engine.WarmupAsync(token, progress);
    }, token);
    public async ValueTask ReleaseEmbeddedModelAsync()
    {
        if (_speech is not null) await _speech.DisposeAsync();
        _speech = null;
        if (_local is not null) await _local.DisposeAsync();
        _local = null; _localIdentity = null; _localBinary = null;
    }
    public async ValueTask DisposeAsync()
    {
        await ReleaseEmbeddedModelAsync();
        _http.Dispose();
    }
}
