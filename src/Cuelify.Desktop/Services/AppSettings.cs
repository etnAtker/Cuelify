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
    // 两个源生成器均需在编译前看到属性声明。原有生成属性排在普通属性之后。
    [ObservableProperty, JsonPropertyOrder(1)] public partial string FfmpegPath { get; set; } = "ffmpeg.exe";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string FfprobePath { get; set; } = "ffprobe.exe";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string VadPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "Assets", "silero_vad.onnx");
    [ObservableProperty, JsonPropertyOrder(1)] public partial string AsrModel { get; set; } = "scribe_v3";
    [ObservableProperty, JsonPropertyOrder(1)] public partial SpeechProvider SpeechProvider { get; set; }
    [ObservableProperty, JsonPropertyOrder(1)] public partial string CrispModelId { get; set; } = Cuelify.Infrastructure.Speech.CrispAsrModels.Default.Id;
    [ObservableProperty, JsonPropertyOrder(1)] public partial string CrispProgramPath { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string CrispProgramVersion { get; set; } = "";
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
    [ObservableProperty, JsonPropertyOrder(1)] public partial int CrispTimeoutSeconds { get; set; } = 600;
    [ObservableProperty, JsonPropertyOrder(1)] public partial string SourceCode { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string SourceLanguage { get; set; } = "自动识别";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string TargetLanguage { get; set; } = "中文";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string TargetStyle { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial TranslationProvider Provider { get; set; } = TranslationProvider.DeepSeek;
    [ObservableProperty, JsonPropertyOrder(1)] public partial string BaseUrl { get; set; } = "https://api.deepseek.com";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string CloudModel { get; set; } = "deepseek-flash";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string Temperature { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string TopP { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string MaximumTokens { get; set; } = "2048";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string FrequencyPenalty { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string PresencePenalty { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial ReasoningCapability ReasoningCapability { get; set; }
    [ObservableProperty, JsonPropertyOrder(1)] public partial string ReasoningEffort { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string AdvancedJson { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial bool ThinkingEnabled { get; set; }
    [ObservableProperty, JsonPropertyOrder(1)] public partial string ThinkingEffort { get; set; } = "low";
    [ObservableProperty, JsonPropertyOrder(1)] public partial int TimeoutSeconds { get; set; } = 120;
    [ObservableProperty, JsonPropertyOrder(1)] public partial int TranslationConcurrency { get; set; } = 4;
    [ObservableProperty, JsonPropertyOrder(1)] public partial int MaximumAttempts { get; set; } = 3;
    [ObservableProperty, JsonPropertyOrder(1)] public partial bool OptimizeRetryRequests { get; set; } = true;
    [ObservableProperty, JsonPropertyOrder(1)] public partial string ModelPath { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string LocalModelId { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string ModelSha256 { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string LlamaServerPath { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial string LlamaServerVersion { get; set; } = "";
    [ObservableProperty, JsonPropertyOrder(1)] public partial int LocalConcurrency { get; set; } = 2;
    public Dictionary<string, EmbeddedModelFile> ModelFiles { get; set; } = new(StringComparer.Ordinal);
    [ObservableProperty, JsonPropertyOrder(1)] public partial int GpuLayers { get; set; } = 99;
    [ObservableProperty, JsonPropertyOrder(1)] public partial int ContextSize { get; set; } = 4096;
    [ObservableProperty, JsonPropertyOrder(1)] public partial int LocalMaximumTokens { get; set; } = 256;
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
    [ObservableProperty, JsonPropertyOrder(1)] public partial bool AlwaysChunk { get; set; }
    [ObservableProperty, JsonPropertyOrder(1)] public partial int AsrConcurrency { get; set; } = 2;
    [ObservableProperty, JsonPropertyOrder(1)] public partial double VadThreshold { get; set; } = .5;
    [ObservableProperty, JsonPropertyOrder(1)] public partial int MinimumSpeechMs { get; set; } = 250;
    [ObservableProperty, JsonPropertyOrder(1)] public partial int MinimumSilenceMs { get; set; } = 400;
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
    [ObservableProperty, JsonPropertyOrder(1)] public partial int ZeroDurationToleranceMs { get; set; } = 500;
    [ObservableProperty, JsonPropertyOrder(1)] public partial long MaximumUploadBytes { get; set; } = 2_900_000_000;
    [ObservableProperty, JsonPropertyOrder(1)] public partial string Theme { get; set; } = "系统";
    [ObservableProperty, JsonPropertyOrder(1)] public partial bool ReduceMotion { get; set; } = true;
    [JsonIgnore] public IReadOnlyList<string> ScribeModels => ["scribe_v3", "scribe_v2"];
    public const int CurrentSchemaVersion = 7;
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public Dictionary<string, SubtitlePipelineProfile> PipelineLibrary { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ModelProfile> Models { get; set; } = [];
    public Dictionary<string, Dictionary<Cuelify.Core.Projects.TaskStage, string>> PipelineModelDefaults { get; set; } = [];
    public Dictionary<Cuelify.Core.Projects.TaskStage, string> ExecutionModels { get; set; } = [];
    public string DefaultPipelineId { get; set; } = SubtitlePipelinePresets.Direct.Id;
    [JsonIgnore]
    public IEnumerable<SubtitlePipelineProfile> AllPipelines => SubtitlePipelinePresets.All.Concat(PipelineLibrary.Values);
    public string? TaskPipelineId { get; set; }

    public string ModelKey(TranslationProvider? provider = null)
    {
        var selected = provider ?? Provider;
        return selected == TranslationProvider.Local ? "local:" + LocalOptions().ModelId :
            "cloud:" + Infrastructure.Storage.AtomicFile.Hash(new CloudModelKey(selected,
                new CloudTranslationOptions { BaseUrl = BaseUrl }.Endpoint().AbsoluteUri, CloudModel.Trim()), DesktopJson.Default.CloudModelKey);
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
    public AppSettings ForStep(Cuelify.Core.Projects.TaskStage kind)
    {
        var result = ConfigurationStore.Snapshot(this);
        if (kind is Cuelify.Core.Projects.TaskStage.Chunking or Cuelify.Core.Projects.TaskStage.Asr ||
            kind == Cuelify.Core.Projects.TaskStage.Subtitles && GetPipeline().Method == SegmentationMethod.Program) return result;
        var id = StepModelId(kind);
        if (id is null) throw new ArgumentException("请为此步骤选择模型。");
        if (!Models.TryGetValue(id, out var model)) throw new ArgumentException("步骤使用的模型不存在，请重新选择。");
        model.Apply(result);
        if (result.Provider == TranslationProvider.Local && ModelFiles.TryGetValue(result.LocalOptions().ModelId, out var file))
        {
            result.ModelPath = file.Path; result.ModelSha256 = file.Sha256;
        }
        return result;
    }
    public string? StepModelId(Cuelify.Core.Projects.TaskStage kind) =>
        ExecutionModels.GetValueOrDefault(kind) ??
            PipelineModelDefaults.GetValueOrDefault(GetPipeline().Id)?.GetValueOrDefault(kind);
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
