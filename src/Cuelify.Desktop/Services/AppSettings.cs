using System.Globalization;
using Cuelify.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;
using Cuelify.Infrastructure.Speech;
using System.Text.Json.Serialization;

namespace Cuelify.Desktop.Services;

public enum TranslationProvider { Compatible, DeepSeek, Local }
public enum SpeechProvider { ElevenLabs, CrispASR }

// 此对象仅包含可持久化的非敏感设置；Key 单独通过主密码加密保存。
public partial class AppSettings : ObservableObject
{
    [ObservableProperty] private string ffmpegPath = "ffmpeg.exe";
    [ObservableProperty] private string ffprobePath = "ffprobe.exe";
    [ObservableProperty] private string vadPath = Path.Combine(AppContext.BaseDirectory, "Assets", "silero_vad.onnx");
    [ObservableProperty] private string asrModel = "scribe_v2";
    [ObservableProperty] private SpeechProvider speechProvider;
    [ObservableProperty] private string crispModelId = Cuelify.Infrastructure.Speech.CrispAsrModels.Default.Id;
    [ObservableProperty] private string crispProgramPath = "";
    [ObservableProperty] private string crispProgramVersion = "";
    [JsonIgnore]
    public string CrispModelPath
    {
        get => ModelFiles.GetValueOrDefault(CrispModelId)?.Path ?? "";
        set { if (value == CrispModelPath) return; ModelFiles[CrispModelId] = new(value, ""); OnPropertyChanged(); }
    }
    [JsonIgnore]
    public string CrispAlignerPath
    {
        get => ModelFiles.GetValueOrDefault(CrispAsrModels.Aligner.Id)?.Path ?? "";
        set { if (value == CrispAlignerPath) return; ModelFiles[CrispAsrModels.Aligner.Id] = new(value, ""); OnPropertyChanged(); }
    }
    public void SetSpeechModelFile(string id, EmbeddedModelFile file)
    {
        ModelFiles[id] = file;
        OnPropertyChanged(id == CrispAsrModels.Aligner.Id ? nameof(CrispAlignerPath) : nameof(CrispModelPath));
    }
    [ObservableProperty] private int crispTimeoutSeconds = 600;
    [ObservableProperty] private string sourceCode = "";
    [ObservableProperty] private string sourceLanguage = "自动识别";
    [ObservableProperty] private string targetLanguage = "中文";
    [ObservableProperty] private string targetStyle = "";
    [ObservableProperty] private TranslationProvider provider = TranslationProvider.DeepSeek;
    [ObservableProperty] private string baseUrl = "https://api.deepseek.com";
    [ObservableProperty] private string cloudModel = "deepseek-flash";
    [ObservableProperty] private string temperature = "";
    [ObservableProperty] private string topP = "";
    [ObservableProperty] private string maximumTokens = "2048";
    [ObservableProperty] private string frequencyPenalty = "";
    [ObservableProperty] private string presencePenalty = "";
    [ObservableProperty] private ReasoningCapability reasoningCapability;
    [ObservableProperty] private string reasoningEffort = "";
    [ObservableProperty] private string advancedJson = "";
    [ObservableProperty] private bool thinkingEnabled;
    [ObservableProperty] private string thinkingEffort = "low";
    [ObservableProperty] private int timeoutSeconds = 120;
    [ObservableProperty] private int translationConcurrency = 4;
    [ObservableProperty] private int maximumAttempts = 3;
    [ObservableProperty] private bool optimizeRetryRequests = true;
    [ObservableProperty] private string modelPath = "";
    [ObservableProperty] private string localModelId = "";
    [ObservableProperty] private string modelSha256 = "";
    [ObservableProperty] private string llamaServerPath = "";
    [ObservableProperty] private string llamaServerVersion = "";
    [ObservableProperty] private int localConcurrency = 2;
    public Dictionary<string, EmbeddedModelFile> ModelFiles { get; set; } = new(StringComparer.Ordinal);
    [ObservableProperty] private int gpuLayers = 99;
    [ObservableProperty] private int contextSize = 4096;
    [ObservableProperty] private int localMaximumTokens = 256;
    public Dictionary<string, ChunkPlannerOptions> AsrChunkProfiles { get; set; } = new(StringComparer.Ordinal);
    [JsonIgnore]
    public string RecognitionModelKey => SpeechProvider == SpeechProvider.CrispASR ? CrispModelId : "elevenlabs:" + AsrModel;
    [JsonIgnore]
    public double ChunkTargetSeconds
    {
        get => CurrentChunks.TargetDuration.TotalSeconds;
        set { AsrChunkProfiles[RecognitionModelKey] = CurrentChunks with { TargetDuration = TimeSpan.FromSeconds(value) }; OnPropertyChanged(); }
    }
    [JsonIgnore]
    public double ChunkMaximumSeconds
    {
        get => CurrentChunks.MaximumDuration.TotalSeconds;
        set { AsrChunkProfiles[RecognitionModelKey] = CurrentChunks with { MaximumDuration = TimeSpan.FromSeconds(value) }; OnPropertyChanged(); }
    }
    [JsonIgnore]
    public double ChunkSearchSeconds
    {
        get => CurrentChunks.SearchRadius.TotalSeconds;
        set { AsrChunkProfiles[RecognitionModelKey] = CurrentChunks with { SearchRadius = TimeSpan.FromSeconds(value) }; OnPropertyChanged(); }
    }
    [ObservableProperty] private bool alwaysChunk;
    [ObservableProperty] private int asrConcurrency = 2;
    [ObservableProperty] private double vadThreshold = .5;
    [ObservableProperty] private int minimumSpeechMs = 250;
    [ObservableProperty] private int minimumSilenceMs = 400;
    [JsonIgnore]
    public double OverlapMs
    {
        get => CurrentChunks.ForcedOverlap.TotalMilliseconds;
        set { AsrChunkProfiles[RecognitionModelKey] = CurrentChunks with { ForcedOverlap = TimeSpan.FromMilliseconds(value) }; OnPropertyChanged(); }
    }
    private ChunkPlannerOptions CurrentChunks => AsrChunkProfiles.GetValueOrDefault(RecognitionModelKey) ??
        (SpeechProvider == SpeechProvider.CrispASR ? CrispAsrModels.Describe(CrispModelId).Chunks : new());
    partial void OnSpeechProviderChanged(SpeechProvider value) => NotifyRecognitionSelection();
    partial void OnCrispModelIdChanged(string value) => NotifyRecognitionSelection();
    partial void OnAsrModelChanged(string value) => NotifyRecognitionSelection();
    private void NotifyRecognitionSelection()
    {
        OnPropertyChanged(nameof(ChunkTargetSeconds)); OnPropertyChanged(nameof(ChunkMaximumSeconds));
        OnPropertyChanged(nameof(ChunkSearchSeconds)); OnPropertyChanged(nameof(OverlapMs));
        OnPropertyChanged(nameof(CrispModelPath));
    }
    [ObservableProperty] private int zeroDurationToleranceMs = 500;
    [ObservableProperty] private long maximumUploadBytes = 2_900_000_000;
    [ObservableProperty] private string theme = "系统";
    [ObservableProperty] private bool reduceMotion = true;
    public const int CurrentSchemaVersion = 6;
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public Dictionary<string, SubtitlePipelineProfile> PipelineLibrary { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, System.Text.Json.JsonElement> ArchivedPipelines { get; set; } = [];
    public Dictionary<string, ModelProfile> Models { get; set; } = [];
    public Dictionary<string, Dictionary<Cuelify.Core.Projects.TaskStage, string>> PipelineModelDefaults { get; set; } = [];
    public Dictionary<Cuelify.Core.Projects.TaskStage, string> ExecutionModels { get; set; } = [];
    public string DefaultPipelineId { get; set; } = SubtitlePipelinePresets.Direct.Id;
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<SubtitlePipelineProfile> AllPipelines => SubtitlePipelinePresets.All.Concat(PipelineLibrary.Values);
    public string? TaskPipelineId { get; set; }

    public string ModelKey(TranslationProvider? provider = null)
    {
        var selected = provider ?? Provider;
        return selected == TranslationProvider.Local ? "local:" + LocalOptions().ModelId :
            "cloud:" + Infrastructure.Storage.AtomicFile.Hash(new { Provider = selected,
                Endpoint = new CloudTranslationOptions { BaseUrl = BaseUrl }.Endpoint().AbsoluteUri, Model = CloudModel.Trim() });
    }
    public string ModelName(TranslationProvider? provider = null) => (provider ?? Provider) == TranslationProvider.Local
        ? LocalOptions().Model.Name : $"{((provider ?? Provider) == TranslationProvider.DeepSeek ? "DeepSeek" : "OpenAI 兼容服务")} · {CloudModel.Trim()} · {BaseUrl.Trim()}";
    public SubtitlePipelineProfile FindPipeline(string id) => AllPipelines.FirstOrDefault(p => p.Id == id)
        ?? throw new ArgumentException("关联的字幕管线不存在，请重新选择。");
    public SubtitlePipelineProfile GetPipeline()
    {
        return FindPipeline(TaskPipelineId ?? DefaultPipelineId);
    }
    public PromptProfile GetProfile() => GetPipeline().EffectiveTranslation;
    public void SetDefaultPipeline(string id)
    {
        _ = FindPipeline(id);
        DefaultPipelineId = id;
        OnPropertyChanged(nameof(DefaultPipelineId));
    }
    public void SavePipeline(SubtitlePipelineProfile profile)
    {
        if (profile.Method == SegmentationMethod.Model) profile = profile with { SegmentationFormat = SegmentationOutputFormat.SourceTexts };
        profile.Validate();
        if (SubtitlePipelinePresets.IsBuiltIn(profile.Id)) throw new ArgumentException("内置管线不可修改，请先创建副本。");
        if (AllPipelines.Any(other => other.Id != profile.Id && other.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("管线名称已存在，请使用其他名称。");
        PipelineLibrary[profile.Id] = profile;
        OnPropertyChanged(nameof(PipelineLibrary));
    }
    public void DeletePipeline(string id)
    {
        if (!PipelineLibrary.ContainsKey(id)) throw new ArgumentException("只能删除自定义管线。");
        PipelineModelDefaults.Remove(id);
        if (DefaultPipelineId == id) DefaultPipelineId = SubtitlePipelinePresets.Direct.Id;
        if (TaskPipelineId == id) TaskPipelineId = null;
        PipelineLibrary.Remove(id);
        OnPropertyChanged(nameof(PipelineLibrary)); OnPropertyChanged(nameof(DefaultPipelineId));
    }
    public TranslationSettings SegmentationSettings() => new()
    {
        SourceLanguage = SourceLanguage, TargetLanguage = TargetLanguage, TargetStyle = TargetStyle,
        Concurrency = Provider == TranslationProvider.Local ? LocalConcurrency : TranslationConcurrency, MaximumAttempts = MaximumAttempts,
        OptimizeRetryRequests = OptimizeRetryRequests
    };
    public TranslationSettings TranslationSettings() => new()
    {
        SourceLanguage = SourceLanguage, TargetLanguage = TargetLanguage, TargetStyle = TargetStyle,
        BatchSize = GetProfile().BatchTranslation ? GetProfile().BatchSize : 1,
        Concurrency = Provider == TranslationProvider.Local ? LocalConcurrency : TranslationConcurrency,
        ContextCues = GetPipeline().BeforeCues, FollowingContextCues = GetPipeline().AfterCues, MaximumAttempts = MaximumAttempts,
        MaximumBatchCharacters = GetProfile().BatchTranslation ? GetProfile().MaximumBatchCharacters : 50000, MaximumContextCharacters = GetPipeline().MaximumContextCharacters
    };
    public AppSettings ForStep(Cuelify.Core.Projects.TaskStage kind, Cuelify.Core.Projects.MediaTaskDocument? task = null)
    {
        var result = ConfigurationStore.Snapshot(this);
        if (kind is Cuelify.Core.Projects.TaskStage.Chunking or Cuelify.Core.Projects.TaskStage.Asr ||
            kind == Cuelify.Core.Projects.TaskStage.Subtitles && GetPipeline().Method == SegmentationMethod.Program) return result;
        var id = StepModelId(kind, task);
        if (id is null) throw new ArgumentException("请为此步骤选择模型。");
        {
            if (!Models.TryGetValue(id, out var model)) throw new ArgumentException("步骤使用的模型不存在，请重新选择。");
            model.Apply(result);
            result.LlamaServerPath = LlamaServerPath; result.LlamaServerVersion = LlamaServerVersion;
            if (result.Provider == TranslationProvider.Local && ModelFiles.TryGetValue(result.LocalOptions().ModelId, out var file))
            { result.ModelPath = file.Path; result.ModelSha256 = file.Sha256; }
        }
        return result;
    }
    public string? StepModelId(Cuelify.Core.Projects.TaskStage kind, Cuelify.Core.Projects.MediaTaskDocument? task = null) =>
        ExecutionModels.GetValueOrDefault(kind) ?? task?.ModelOverrides.GetValueOrDefault(kind) ??
            PipelineModelDefaults.GetValueOrDefault(GetPipeline().Id)?.GetValueOrDefault(kind) ?? GetPipeline().DefaultModels.GetValueOrDefault(kind);
    public CloudTranslationOptions CloudOptions() => new()
    {
        BaseUrl = BaseUrl, Model = CloudModel, Temperature = Number(Temperature, "温度"), TopP = Number(TopP, "采样范围"),
        MaximumTokens = OptionalInteger(MaximumTokens, "最大输出长度"),
        FrequencyPenalty = Number(FrequencyPenalty, "重复惩罚"), PresencePenalty = Number(PresencePenalty, "新词倾向"),
        Timeout = TimeSpan.FromSeconds(TimeoutSeconds), ReasoningCapability = ReasoningCapability,
        ReasoningEffort = string.IsNullOrWhiteSpace(ReasoningEffort) ? null : ReasoningEffort,
        AdditionalParametersJson = AdvancedJson
    };
    public DeepSeekThinkingOptions ThinkingOptions() => new(ThinkingEnabled, ThinkingEnabled ? ThinkingEffort : null);
    public EmbeddedModelOptions LocalOptions() => new()
    {
        ModelId = string.IsNullOrWhiteSpace(LocalModelId) ? EmbeddedModelCatalog.Default.Id : LocalModelId,
        ServerPath = LlamaServerPath, Concurrency = LocalConcurrency,
        ModelPath = ModelPath, GpuLayers = GpuLayers, ContextSize = checked((uint)ContextSize),
        MaximumTokens = LocalMaximumTokens, InferenceTimeout = TimeSpan.FromSeconds(TimeoutSeconds)
    };
    public Cuelify.Infrastructure.Speech.CrispAsrOptions CrispOptions() => new(CrispProgramPath, CrispModelPath,
        CrispAsrModels.Describe(CrispModelId).Aligner is null ? "" : CrispAlignerPath,
        Cuelify.Infrastructure.Speech.CrispAsrModels.LanguageCode(Cuelify.Infrastructure.Speech.SpeechLanguages.AsrCode(
            Cuelify.Infrastructure.Speech.SpeechLanguages.Resolve(SourceLanguage), SourceCode), CrispModelId), TimeSpan.FromSeconds(CrispTimeoutSeconds)) { ModelId = CrispModelId };
    public ChunkPlannerOptions RecognitionChunks()
    {
        var chunks = CurrentChunks with { MinimumSilence = TimeSpan.FromMilliseconds(MinimumSilenceMs),
            MaximumUploadBytes = MaximumUploadBytes, AlwaysChunk = AlwaysChunk };
        chunks.Validate();
        if (SpeechProvider == SpeechProvider.CrispASR && chunks.MaximumDuration > CrispAsrModels.Describe(CrispModelId).Chunks.MaximumDuration)
            throw new ArgumentException($"{CrispAsrModels.Get(CrispModelId).Name} 的分片上限为 {CrispAsrModels.Describe(CrispModelId).Chunks.MaximumDuration.TotalSeconds} 秒，请调整分片设置。");
        return chunks;
    }
    private static double? Number(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!double.TryParse(value, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            throw new ArgumentException($"{label}数值格式无效，请输入数字，小数使用英文句点。留空使用服务默认值。");
        return number;
    }
    private static int? OptionalInteger(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!int.TryParse(value, CultureInfo.InvariantCulture, out var number)) throw new ArgumentException($"{label}数值格式无效，请输入整数，或留空使用服务默认值。");
        return number;
    }
}
