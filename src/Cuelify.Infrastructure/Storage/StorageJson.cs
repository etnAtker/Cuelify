using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Cuelify.Core.Media;
using Cuelify.Core.Projects;
using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Infrastructure.Storage;

// 已有缓存依赖紧凑 JSON 的字段名称、顺序和空值。文件缩进不能参与身份计算。
internal sealed record InputFingerprint(string Path, long Length, DateTime ModifiedUtc, string Sha256, string PreparationVersion);
internal sealed record ChunkFingerprint(AudioChunk Chunk, long Bytes, string Sha256);
internal sealed record ChunkIdentity(string AudioSha256, TimeSpan Duration, ChunkFingerprint[] Chunks);
internal sealed record VadIdentity(string Sha256, string vadSignature);
internal sealed record AsrIdentity(string Sha256, TimeSpan Start, TimeSpan End, string asrCacheNamespace,
    string ModelId, string? LanguageCode, string FileFormat, string Protocol);
internal sealed record AsrExecution(string cacheKey, string ExecutionIdentity);
internal sealed record RecognitionStatus(string Stage, int AsrRequests, int CacheHits);
internal sealed record RecognitionFailure(string Stage, string Category, KeyValuePair<int, string>[] FailedChunks, int AsrRequests, int CacheHits);
internal sealed record TranslationStatus(string Stage, int EngineCalls, int CacheHits, KeyValuePair<string, string>[] Failures);
internal sealed record QwenIdentity(ModelFileVersion Program, ModelFileVersion[] Libraries, ModelFileVersion Model,
    ModelFileVersion Aligner, string? LanguageCode, string Protocol, int Temperature, int MaximumTokens, string Backend);
internal sealed record CrispIdentity(ModelFileVersion Program, ModelFileVersion[] Libraries, string ModelId, ModelFileVersion Model,
    ModelFileVersion? Aligner, string? LanguageCode, string Protocol, int Temperature, int? MaximumTokens, string Backend);
internal sealed record ServerFile(string Name, string Sha256);
internal sealed record LocalIdentity(string Provider, string Runtime, string ModelId, ModelFileVersion FileVersion,
    int GpuLayers, uint ContextSize, int MaximumTokens, int Concurrency, InferenceParameters Sampling, string Protocol);
internal sealed record CloudIdentity(string Provider, string Endpoint, JsonObject Body);
internal sealed record SegmentationCache(string CacheIdentity, JsonElement Profile, string SourceLanguage, string TargetLanguage,
    string TargetStyle, IReadOnlyList<WordToken> Words, TimeSpan Duration, string Schema);
internal sealed record LogicalRequest(IReadOnlyList<PromptMessage> Messages, InferenceParameters Parameters, GenerationOutputContract? OutputContract);
internal sealed record RepairRequest(IReadOnlyList<PromptMessage> Messages, InferenceParameters Parameters,
    GenerationOutputContract? OutputContract, string Strategy);
internal sealed record BatchRequest(IReadOnlyList<SubtitleCue> Cues, IReadOnlyList<PromptMessage> Messages,
    InferenceParameters Parameters, GenerationOutputContract? OutputContract);
internal sealed record SourceCue(string Id, TimeSpan Start, TimeSpan End, string SourceText);
internal sealed record TranslationCache(string CacheIdentity, JsonElement Prompt, int BatchSize, int MaximumBatchCharacters,
    string SourceLanguage, string TargetLanguage, string TargetStyle, int ContextCues, int FollowingContextCues,
    int MaximumContextCharacters, SourceCue[] Input, string Schema);
internal sealed record CueOutput(IReadOnlyList<SubtitleCue> Cues, IReadOnlyList<SourceWordRange> Ranges);
internal sealed record WordOutput(IReadOnlyList<WordToken> Words, TimeSpan Duration);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(CredentialValues))]
[JsonSerializable(typeof(CredentialStore.Envelope))]
[JsonSerializable(typeof(StageRecord))]
[JsonSerializable(typeof(ProjectDocument))]
[JsonSerializable(typeof(MediaTaskDocument))]
[JsonSerializable(typeof(WorkspaceState))]
[JsonSerializable(typeof(ChunkingPipeline.AudioCache))]
[JsonSerializable(typeof(ChunkingPipeline.VadCache))]
[JsonSerializable(typeof(ChunkingResult))]
[JsonSerializable(typeof(PreparedChunk))]
[JsonSerializable(typeof(IReadOnlyList<AudioChunk>))]
[JsonSerializable(typeof(ModelFileVersion[]))]
[JsonSerializable(typeof(TranscriptionResult))]
[JsonSerializable(typeof(WordToken[]))]
[JsonSerializable(typeof(AsrTranscript))]
[JsonSerializable(typeof(SubtitlePipelineResult))]
[JsonSerializable(typeof(TranslationResult))]
[JsonSerializable(typeof(GenerationAuditRecord))]
[JsonSerializable(typeof(PromptProfile))]
[JsonSerializable(typeof(TranslationOrchestrator.CachedTranslations))]
[JsonSerializable(typeof(SubtitlePipelineOrchestrator.CachedStage))]
[JsonSerializable(typeof(SubtitlePipelineOrchestrator.ReducedBlock))]
[JsonSerializable(typeof(ModelDownloadArtifact))]
[JsonSerializable(typeof(LlamaPackageArtifact))]
[JsonSerializable(typeof(LlamaPackageInstallation))]
[JsonSerializable(typeof(PreparedInferencePrompt))]
[JsonSerializable(typeof(List<ServerFile>))]
[JsonSerializable(typeof(InputFingerprint))]
[JsonSerializable(typeof(ChunkFingerprint))]
[JsonSerializable(typeof(ChunkIdentity))]
[JsonSerializable(typeof(VadIdentity))]
[JsonSerializable(typeof(AsrIdentity))]
[JsonSerializable(typeof(AsrExecution))]
[JsonSerializable(typeof(RecognitionStatus))]
[JsonSerializable(typeof(RecognitionFailure))]
[JsonSerializable(typeof(TranslationStatus))]
[JsonSerializable(typeof(QwenIdentity))]
[JsonSerializable(typeof(CrispIdentity))]
[JsonSerializable(typeof(ServerFile))]
[JsonSerializable(typeof(LocalIdentity))]
[JsonSerializable(typeof(CloudIdentity))]
[JsonSerializable(typeof(SegmentationCache))]
[JsonSerializable(typeof(LogicalRequest))]
[JsonSerializable(typeof(RepairRequest))]
[JsonSerializable(typeof(BatchRequest))]
[JsonSerializable(typeof(SourceCue))]
[JsonSerializable(typeof(TranslationCache))]
[JsonSerializable(typeof(CueOutput))]
[JsonSerializable(typeof(WordOutput))]
internal partial class StorageJson : JsonSerializerContext
{
    internal static StorageJson Files { get; } = new(new JsonSerializerOptions { WriteIndented = true });
    internal static StorageJson Credentials { get; } = new(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    internal JsonTypeInfo<T> For<T>() => (JsonTypeInfo<T>?)GetTypeInfo(typeof(T))
        ?? throw new NotSupportedException($"未注册的持久化类型：{typeof(T)}");
}
