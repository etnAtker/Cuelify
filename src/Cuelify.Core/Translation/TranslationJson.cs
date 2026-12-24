using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cuelify.Core.Translation;

// 属性名和顺序属于已持久化的缓存身份。提示词正文保留可读中文，身份使用默认转义。
internal sealed record PromptIdentity(string SystemTemplate, string UserTemplate, bool BatchTranslation, int BatchSize,
    int MaximumBatchCharacters, InferenceParameters Parameters, int? MaximumTextCharacters, double? ReadingCharactersPerSecond);
internal sealed record ProgramIdentity(SegmentationMethod Method, double MinimumCueSeconds);
internal sealed record SegmentationIdentity(SegmentationMethod Method, PipelineStage Segmentation, int BlockSeconds,
    int ContextCharacters, double MaximumCueSeconds, double MinimumCueSeconds, SegmentationOutputFormat SegmentationFormat);
internal sealed record TranslationIdentity(JsonElement Translation, int BeforeCues, int AfterCues, int MaximumContextCharacters, int LineCharacters);

internal sealed record PromptContextRow(string Source, string? Translation);
internal sealed record FollowingRow(string Source);
internal sealed record CueDuration(string Id, double Seconds);
internal sealed record PromptWord(int id, string text, double start, double end, string? speaker);
internal sealed record PromptBoundary(int first, int last);
internal sealed record SegmentationTexts(List<string> texts);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PromptIdentity))]
[JsonSerializable(typeof(ProgramIdentity))]
[JsonSerializable(typeof(SegmentationIdentity))]
[JsonSerializable(typeof(TranslationIdentity))]
[JsonSerializable(typeof(List<PromptContextRow>))]
[JsonSerializable(typeof(FollowingRow[]))]
[JsonSerializable(typeof(CueDuration[]))]
[JsonSerializable(typeof(PromptWord[]))]
[JsonSerializable(typeof(Dictionary<string, PromptBoundary>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SegmentationTexts))]
[JsonSerializable(typeof(JsonNode))]
internal partial class TranslationJson : JsonSerializerContext
{
    internal static TranslationJson Prompt { get; } = new(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
