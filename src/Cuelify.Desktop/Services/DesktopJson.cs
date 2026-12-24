using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cuelify.Core.Media;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Desktop.Services;

// 已保存的模型与步骤按这些字段生成身份，字段顺序与既有 JSON 保持一致。
internal sealed record CloudModelKey(TranslationProvider Provider, string Endpoint, string Model);
internal sealed record VadSignature(string modelHash, SileroVadOptions vadOptions, string Version);
internal sealed record LocalSessionKey(EmbeddedModelOptions options, string Runtime);
internal sealed record ChunkSettingsKey(string FfmpegPath, string FfprobePath, string VadPath, double VadThreshold,
    int MinimumSpeechMs, int MinimumSilenceMs, ChunkPlannerOptions Planner, string Model);
internal sealed record LocalAsrKey(string CrispModelId, string CrispProgramPath, string CrispProgramVersion,
    string CrispModelPath, string? AlignerPath, int CrispTimeoutSeconds);
internal sealed record AsrSettingsKey(SpeechProvider SpeechProvider, string AsrModel, string SourceCode, LocalAsrKey? Local);
internal sealed record SegmentationSettingsKey(JsonElement Pipeline, int ZeroDurationToleranceMs, bool OptimizeRetryRequests,
    string SourceLanguage, string TargetLanguage, string TargetStyle, Dictionary<string, JsonElement>? Model);
internal sealed record TranslationSettingsKey(Dictionary<string, JsonElement> Model, JsonElement Pipeline, string SourceLanguage,
    string TargetLanguage, string TargetStyle);
internal sealed record LocalPreview(PreparedInferencePrompt Prompt, InferenceParameters StageParameters,
    InferenceParameters ModelDefaults, int MaximumTokens);
internal sealed record SegmentationPreview(PreparedInferencePrompt Prompt, InferenceParameters Parameters, GenerationOutputContract? OutputContract);
internal sealed record ValidationPreview(string State, string Detail, string[] AcceptedIds, string ParentId, string CacheSource,
    string FinishReason, int? GeneratedTokens, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(List<JsonObject>))]
[JsonSerializable(typeof(CloudModelKey))]
[JsonSerializable(typeof(VadSignature))]
[JsonSerializable(typeof(LocalSessionKey))]
[JsonSerializable(typeof(ChunkSettingsKey))]
[JsonSerializable(typeof(LocalAsrKey))]
[JsonSerializable(typeof(AsrSettingsKey))]
[JsonSerializable(typeof(SegmentationSettingsKey))]
[JsonSerializable(typeof(TranslationSettingsKey))]
[JsonSerializable(typeof(LocalPreview))]
[JsonSerializable(typeof(SegmentationPreview))]
[JsonSerializable(typeof(ValidationPreview))]
internal partial class DesktopJson : JsonSerializerContext
{
    internal static DesktopJson Files { get; } = new(new JsonSerializerOptions { WriteIndented = true });
    internal static DesktopJson Preview { get; } = new(new JsonSerializerOptions
        { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
