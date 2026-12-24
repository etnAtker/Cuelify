using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cuelify.Desktop.Services;

// 模型只保存服务、推理参数与资产引用，管线和媒体参数不属于模型。
public sealed record ModelProfile(string Id, string Name, Dictionary<string, JsonElement> Parameters)
{
    private static readonly string[] LocalFields = [nameof(AppSettings.Provider), nameof(AppSettings.LocalModelId),
        nameof(AppSettings.LocalConcurrency),
        nameof(AppSettings.GpuLayers), nameof(AppSettings.ContextSize), nameof(AppSettings.LocalMaximumTokens), nameof(AppSettings.TimeoutSeconds)];
    private static readonly string[] CloudFields = [nameof(AppSettings.Provider), nameof(AppSettings.BaseUrl), nameof(AppSettings.CloudModel),
        nameof(AppSettings.Temperature), nameof(AppSettings.TopP), nameof(AppSettings.MaximumTokens), nameof(AppSettings.FrequencyPenalty),
        nameof(AppSettings.PresencePenalty), nameof(AppSettings.ReasoningCapability), nameof(AppSettings.ReasoningEffort), nameof(AppSettings.AdvancedJson),
        nameof(AppSettings.ThinkingEnabled), nameof(AppSettings.ThinkingEffort), nameof(AppSettings.TimeoutSeconds), nameof(AppSettings.TranslationConcurrency)];
    internal static readonly string[] Fields = CloudFields.Concat(LocalFields).Distinct().ToArray();
    public static ModelProfile Capture(AppSettings settings) => new(settings.ModelKey(), settings.ModelName(), ExecutionParameters(settings));
    public static Dictionary<string, JsonElement> ExecutionParameters(AppSettings settings) =>
        ReadParameters(settings, settings.Provider == TranslationProvider.Local ? LocalFields : CloudFields);
    // 只允许写回白名单中的服务参数，访问器和字段类型均取自源生成的设置契约。
    private static readonly Dictionary<string, JsonPropertyInfo> Properties =
        DesktopJson.Default.AppSettings.Properties.Where(p => Fields.Contains(p.Name)).ToDictionary(p => p.Name);

    private static Dictionary<string, JsonElement> ReadParameters(AppSettings settings, IEnumerable<string> names) =>
        names.ToDictionary(name => name, name =>
        {
            var property = Properties[name];
            return JsonSerializer.SerializeToElement(property.Get!(settings), DesktopJson.Default.Options.GetTypeInfo(property.PropertyType));
        });

    public void Apply(AppSettings settings)
    {
        foreach (var name in Fields)
            if (Parameters.TryGetValue(name, out var value))
            {
                var property = Properties[name];
                property.Set!(settings, value.Deserialize(DesktopJson.Default.Options.GetTypeInfo(property.PropertyType)));
            }
    }
}
