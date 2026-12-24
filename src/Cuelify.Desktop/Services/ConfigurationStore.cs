using System.Text.Json;
using System.Text.Json.Nodes;
using Cuelify.Core.Media;
using Cuelify.Core.Projects;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Desktop.Services;

public sealed class ConfigurationStore(string? root = null)
{
    public string Root { get; } = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cuelify");
    public string ModelsRoot => Path.Combine(Path.GetFullPath(Root), "Models");
    public string RuntimesRoot => Path.Combine(Path.GetFullPath(Root), "Runtimes");
    public string DefaultModelPath(EmbeddedModel model) => Path.Combine(ModelsRoot, model.DefaultFileName);
    public string DefaultLlamaServerPath => Path.Combine(RuntimesRoot, "llama.cpp", "llama-server.exe");
    public AppSettings CreateDefaults()
    {
        var settings = new AppSettings { LocalModelId = EmbeddedModelCatalog.Default.Id, ModelPath = DefaultModelPath(EmbeddedModelCatalog.Default), LlamaServerPath = DefaultLlamaServerPath };
        settings.CrispModelPath = DefaultModelPath(CrispAsrModels.Default);
        settings.CrispAlignerPath = DefaultModelPath(CrispAsrModels.Aligner);
        settings.CrispProgramPath = Path.Combine(RuntimesRoot, "CrispASR", "crispasr.exe");
        PopulateModels(settings); return settings;
    }
    public string LastLoadNotice { get; private set; } = "";
    public async Task<AppSettings?> LoadAsync(CancellationToken token = default)
    {
        LastLoadNotice = "";
        var path = SettingsPath;
        if (!File.Exists(path)) return null;
        var json = await File.ReadAllTextAsync(path, token);
        var node = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("设置内容无效。");
        var version = node["SchemaVersion"]?.GetValue<int>() ?? 0;
        if (version > AppSettings.CurrentSchemaVersion) throw new InvalidDataException("设置文件版本高于当前应用，请使用对应版本的应用。");
        if (version != AppSettings.CurrentSchemaVersion)
        {
            LastLoadNotice = "旧版设置已保留，请重新配置。新设置将保存到 settings.v7.json。";
            _separateSettings = true;
            return CreateDefaults();
        }
        var settings = ReadSettings(node);
        if (node["SelectedModel"]?.GetValue<string>() is { } selected && settings.Models.TryGetValue(selected, out var profile))
            profile.Apply(settings);
        BindDefaultFiles(settings);
        WithAssets(settings, settings);
        foreach (var (id, pipeline) in settings.PipelineLibrary.ToArray())
            if (pipeline.Method == SegmentationMethod.Model) settings.PipelineLibrary[id] = pipeline with { SegmentationFormat = SegmentationOutputFormat.SourceTexts };
        PopulateModels(settings);
        Validate(settings);
        return settings;
    }
    private bool _separateSettings;
    private string SettingsPath => Path.Combine(Root, _separateSettings || File.Exists(Path.Combine(Root, "settings.v7.json")) ? "settings.v7.json" : "settings.json");

    public Task SaveAsync(AppSettings settings, IEnumerable<string> secrets, CancellationToken token = default)
    {
        PopulateModels(settings);
        Validate(settings);
        settings.ModelFiles[settings.LocalOptions().ModelId] = new(settings.ModelPath, settings.ModelSha256);
        ValidateSecrets(settings, secrets);
        var node = JsonSerializer.SerializeToNode(settings, DesktopJson.Default.AppSettings)!.AsObject();
        node["SelectedModel"] = settings.ModelKey();
        foreach (var field in settings.Models[settings.ModelKey()].Parameters.Keys) node.Remove(field);
        node.Remove("ExecutionModels"); node.Remove("TaskPipelineId");
        node.Remove("ModelPath"); node.Remove("ModelSha256");
        if (settings.VadPath == new AppSettings().VadPath) node.Remove("VadPath");
        foreach (var model in Assets)
        {
            var file = settings.ModelFiles[model.Id];
            if (file.Path == DefaultModelPath(model) && file.Sha256.Length == 0)
                node["ModelFiles"]!.AsObject().Remove(model.Id);
        }
        return AtomicFile.WriteJsonAsync(SettingsPath, node, token, DesktopJson.Files.JsonObject);
    }
    private static IEnumerable<EmbeddedModel> Assets => EmbeddedModelCatalog.Presets.Concat(CrispAsrModels.Presets).Append(CrispAsrModels.Aligner);
    private void BindDefaultFiles(AppSettings settings)
    {
        foreach (var file in Assets) settings.ModelFiles.TryAdd(file.Id, new(DefaultModelPath(file), ""));
    }

    public void PopulateModels(AppSettings settings)
    {
        BindDefaultFiles(settings);
        var selected = ModelProfile.Capture(settings); settings.Models[selected.Id] = selected;
        var deepSeek = ModelProfile.Capture(new AppSettings());
        settings.Models.TryAdd(deepSeek.Id, deepSeek);
        foreach (var model in EmbeddedModelCatalog.Presets)
        {
            var id = "local:" + model.Id;
            if (settings.Models.ContainsKey(id)) continue;
            var local = Snapshot(settings); local.Provider = TranslationProvider.Local; local.LocalModelId = model.Id;
            settings.Models[id] = ModelProfile.Capture(local);
        }
        foreach (var pipeline in settings.AllPipelines)
        {
            if (!settings.PipelineModelDefaults.TryGetValue(pipeline.Id, out var defaults)) settings.PipelineModelDefaults[pipeline.Id] = defaults = [];
            defaults.TryAdd(Cuelify.Core.Projects.TaskStage.Subtitles, selected.Id);
            defaults.TryAdd(Cuelify.Core.Projects.TaskStage.Translation, selected.Id);
        }
    }
    public static void ValidateSecrets(AppSettings settings, IEnumerable<string> secrets)
    {
        var keys = secrets.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0) return;
        // 只检查用户可编辑的文本；字段名、数值、枚举和自动生成的版本/模型身份不是凭据输入。
        var fields = new Dictionary<string, (string Label, string? Value)>
        {
            [nameof(AppSettings.FfmpegPath)] = ("FFmpeg 路径", settings.FfmpegPath), [nameof(AppSettings.FfprobePath)] = ("ffprobe 路径", settings.FfprobePath),
            [nameof(AppSettings.VadPath)] = ("VAD 路径", settings.VadPath), [nameof(AppSettings.AsrModel)] = ("识别模型", settings.AsrModel),
            [nameof(AppSettings.SourceLanguage)] = ("源语言", settings.SourceLanguage), [nameof(AppSettings.TargetLanguage)] = ("目标语言", settings.TargetLanguage),
            [nameof(AppSettings.TargetStyle)] = ("翻译风格", settings.TargetStyle), [nameof(AppSettings.BaseUrl)] = ("服务地址", settings.BaseUrl),
            [nameof(AppSettings.CloudModel)] = ("翻译模型名称", settings.CloudModel), [nameof(AppSettings.ModelPath)] = ("本地模型路径", settings.ModelPath),
            [nameof(AppSettings.LlamaServerPath)] = ("运行程序路径", settings.LlamaServerPath), [nameof(AppSettings.AdvancedJson)] = ("自定义请求参数", settings.AdvancedJson),
            [nameof(AppSettings.CrispProgramPath)] = ("CrispASR 运行程序", settings.CrispProgramPath), [nameof(AppSettings.CrispModelPath)] = ("CrispASR 模型路径", settings.CrispModelPath),
            [nameof(AppSettings.CrispAlignerPath)] = ("对齐模型路径", settings.CrispAlignerPath)
        };
        foreach (var (name, field) in fields)
            CheckField(name, field.Value, field.Label);
        var index = 0;
        foreach (var file in settings.ModelFiles.Values) Check(file.Path, $"模型文件 {++index} / 路径");
        index = 0;
        foreach (var model in settings.Models.Values)
        {
            var label = $"模型配置 {++index}";
            Check(model.Name, label + " / 名称");
            foreach (var (name, value) in model.Parameters)
                if (fields.TryGetValue(name, out var field) && value.ValueKind == JsonValueKind.String)
                    CheckField(name, value.GetString(), label + " / " + field.Label);
        }
        index = 0;
        foreach (var pipeline in settings.PipelineLibrary.Values)
        {
            var label = $"字幕管线 {++index}";
            Check(pipeline.Name, label + " / 名称"); Check(pipeline.Description, label + " / 说明");
            Check(pipeline.Segmentation.SystemTemplate, label + " / 分句系统提示词");
            Check(pipeline.Segmentation.UserTemplate, label + " / 分句用户提示词");
            Check(pipeline.Translation.Name, label + " / 翻译名称"); Check(pipeline.Translation.Description, label + " / 翻译说明");
            Check(pipeline.Translation.SystemTemplate, label + " / 翻译系统提示词");
            Check(pipeline.Translation.UserTemplate, label + " / 翻译用户提示词");
        }

        void CheckField(string name, string? value, string label)
        {
            if (name != nameof(AppSettings.AdvancedJson) || string.IsNullOrWhiteSpace(value)) { Check(value, label); return; }
            try
            {
                using var json = JsonDocument.Parse(value);
                CheckJson(json.RootElement, label);
            }
            catch (JsonException) { throw new ArgumentException($"{label}必须是合法 JSON 对象。"); }
        }
        void CheckJson(JsonElement value, string label)
        {
            // 解码后比较字符串，避免把 JSON 转义或参数字段名误当作密钥。
            if (value.ValueKind == JsonValueKind.String) Check(value.GetString(), label);
            else if (value.ValueKind == JsonValueKind.Object)
                foreach (var property in value.EnumerateObject())
                {
                    // 自定义参数名称也是用户输入，不允许把长密钥用作参数名。
                    if (property.Name.Length >= 16) Check(property.Name, label + " / 字段名");
                    CheckJson(property.Value, label);
                }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) CheckJson(item, label);
        }
        void Check(string? value, string label)
        {
            // 短占位值可能与普通文本相同，仅比较完整字段；真实长密钥还检查误贴到文本中的情况。
            if (value is not null && keys.Any(key => value.Trim().Equals(key, StringComparison.Ordinal) ||
                key.Length >= 16 && value.Contains(key, StringComparison.Ordinal)))
                throw new ArgumentException($"{label}包含 API 密钥，无法保存。请移除该字段中的密钥；专用密钥输入框可正常使用。");
        }
    }
    public static AppSettings Snapshot(AppSettings settings)
    {
        var node = JsonSerializer.SerializeToNode(settings, DesktopJson.Default.AppSettings)!;
        node[nameof(AppSettings.SchemaVersion)] = AppSettings.CurrentSchemaVersion;
        return node.Deserialize(DesktopJson.Default.AppSettings)!;
    }
    public static AppSettings? ReadSnapshot(JsonElement? json)
    {
        if (json is not { } value) return null;
        var settings = ReadSettings(JsonNode.Parse(value.GetRawText())!.AsObject());
        // 步骤已经解析了模型，重翻复用同一份参数，不再持久化完整模型库。
        if (value.TryGetProperty("Provider", out _) && settings.Models.Count == 0)
        {
            var model = ModelProfile.Capture(settings);
            settings.Models[model.Id] = model;
            settings.ExecutionModels[TaskStage.Translation] = settings.ExecutionModels[TaskStage.Subtitles] = model.Id;
        }
        return settings;
    }

    public static JsonElement BatchSnapshot(AppSettings settings)
    {
        var node = JsonSerializer.SerializeToNode(settings, DesktopJson.Default.AppSettings)!.AsObject();
        foreach (var key in node.Select(p => p.Key).Where(k => k.EndsWith("Path", StringComparison.Ordinal)).ToArray()) node.Remove(key);
        node.Remove("ModelFiles"); node.Remove("ModelSha256");
        foreach (var name in ModelProfile.Fields) node.Remove(name);
        var pipeline = settings.GetPipeline();
        node["PipelineLibrary"] = SubtitlePipelinePresets.IsBuiltIn(pipeline.Id) ? new JsonObject() :
            new JsonObject { [pipeline.Id] = JsonSerializer.SerializeToNode(pipeline, DesktopJson.Default.SubtitlePipelineProfile) };
        node["TaskPipelineId"] = pipeline.Id;
        node.Remove("PipelineModelDefaults");
        var models = new JsonObject(); var execution = new JsonObject();
        foreach (var step in TaskStagePlan.Steps().Where(k => StageExecutionPolicy.NeedsModel(k, settings)))
        {
            var id = settings.StepModelId(step);
            if (id is null || !settings.Models.TryGetValue(id, out var model)) continue;
            execution[step.ToString()] = id;
            models[id] = JsonSerializer.SerializeToNode(model, DesktopJson.Default.ModelProfile);
        }
        node["ExecutionModels"] = execution; node["Models"] = models;
        return JsonSerializer.SerializeToElement(node, DesktopJson.Default.JsonObject);
    }

    public static JsonElement ProjectOptions(AppSettings settings)
    {
        var node = new JsonObject
        {
            ["TaskPipelineId"] = settings.GetPipeline().Id, ["SourceLanguage"] = settings.SourceLanguage,
            ["SourceCode"] = settings.SourceCode, ["TargetLanguage"] = settings.TargetLanguage, ["TargetStyle"] = settings.TargetStyle,
            ["SpeechProvider"] = (int)settings.SpeechProvider, ["AsrModel"] = settings.AsrModel, ["CrispModelId"] = settings.CrispModelId
        };
        return JsonSerializer.SerializeToElement(node, DesktopJson.Default.JsonObject);
    }

    public static AppSettings ForProject(Cuelify.Core.Projects.ProjectDocument project, AppSettings global)
    {
        var settings = Snapshot(global);
        if (ReadSnapshot(project.Options) is { } saved)
        {
            settings.TaskPipelineId = saved.TaskPipelineId;
            settings.SourceLanguage = saved.SourceLanguage; settings.SourceCode = saved.SourceCode;
            settings.TargetLanguage = saved.TargetLanguage; settings.TargetStyle = saved.TargetStyle;
            settings.SpeechProvider = saved.SpeechProvider; settings.AsrModel = saved.AsrModel; settings.CrispModelId = saved.CrispModelId;
        }
        settings.ExecutionModels = new(project.ModelOverrides);
        return settings;
    }

    internal static AppSettings WithAssets(AppSettings settings, AppSettings assets)
    {
        settings.FfmpegPath = assets.FfmpegPath; settings.FfprobePath = assets.FfprobePath; settings.VadPath = assets.VadPath;
        settings.LlamaServerPath = assets.LlamaServerPath; settings.CrispProgramPath = assets.CrispProgramPath;
        settings.ModelFiles = new(assets.ModelFiles);
        if (settings.ModelFiles.TryGetValue(settings.LocalModelId, out var file))
        {
            settings.ModelPath = file.Path; settings.ModelSha256 = file.Sha256;
        }
        return settings;
    }

    private static AppSettings ReadSettings(JsonObject node)
    {
        // 源生成反序列化会把缺少的 init 属性设为零值。步骤快照有意只存本步骤字段，
        // 读取时恢复原记录的初始化值，保留显式的零、空值和历史配置。
        if (node[nameof(AppSettings.PipelineLibrary)] is JsonObject library)
            foreach (var profile in library.Select(pair => pair.Value).OfType<JsonObject>())
            {
                if (profile[nameof(SubtitlePipelineProfile.Translation)] is JsonObject prompt)
                    JsonDefaults.FillMissing(prompt, new PromptProfile("", "", "", false), DesktopJson.Default.PromptProfile);
                if (profile[nameof(SubtitlePipelineProfile.Segmentation)] is JsonObject stage)
                    JsonDefaults.FillMissing(stage, new PipelineStage("", ""), DesktopJson.Default.PipelineStage);
                JsonDefaults.FillMissing(profile, new SubtitlePipelineProfile("", SegmentationMethod.Program), DesktopJson.Default.SubtitlePipelineProfile);
            }
        if (node[nameof(AppSettings.AsrChunkProfiles)] is JsonObject chunks)
            foreach (var options in chunks.Select(pair => pair.Value).OfType<JsonObject>())
                JsonDefaults.FillMissing(options, new ChunkPlannerOptions(), DesktopJson.Default.ChunkPlannerOptions);

        return node.Deserialize(DesktopJson.Default.AppSettings) ?? throw new InvalidDataException("设置内容无效。");
    }
    public static void Validate(AppSettings settings, bool validateAllProfiles = true, Cuelify.Core.Projects.TaskStage? step = null)
    {
        if (settings.SchemaVersion != AppSettings.CurrentSchemaVersion || settings.PipelineLibrary is null || settings.Models is null || settings.PipelineModelDefaults is null || settings.ModelFiles is null || settings.AsrChunkProfiles is null)
            throw new ArgumentException("设置文件版本或字幕管线库无效。");
        var source = SpeechLanguages.Resolve(settings.SourceLanguage);
        settings.SourceCode = SpeechLanguages.AsrCode(source, settings.SourceCode);
        settings.SourceLanguage = source?.Name ?? "自动识别";
        if (step is null or Cuelify.Core.Projects.TaskStage.Asr || step == Cuelify.Core.Projects.TaskStage.Subtitles && settings.GetPipeline().Method == SegmentationMethod.Program)
            if (settings.ZeroDurationToleranceMs is < 1 or > 7000) throw new ArgumentException("零时长字幕的显示时长应为 1～7000 毫秒。");
        if (!Enum.IsDefined(settings.Provider) || step is null && settings.Theme is not ("系统" or "浅色" or "深色")) throw new ArgumentException("提供商或主题无效。");
        if (!Enum.IsDefined(settings.SpeechProvider) || settings.CrispTimeoutSeconds is < 1 or > 3600) throw new ArgumentException("识别引擎或超时配置无效。");
        if (settings.SpeechProvider == SpeechProvider.CrispASR) _ = CrispAsrModels.Get(settings.CrispModelId);
        if (step is null or Cuelify.Core.Projects.TaskStage.Chunking) _ = settings.RecognitionChunks();
        if (step == Cuelify.Core.Projects.TaskStage.Subtitles) settings.SegmentationSettings().Validate();
        else if (step is null or Cuelify.Core.Projects.TaskStage.Translation) settings.TranslationSettings().Validate();
        if (validateAllProfiles)
        {
            foreach (var (id, profile) in settings.PipelineLibrary)
            {
                if (profile is null || id != profile.Id || SubtitlePipelinePresets.IsBuiltIn(id)) throw new ArgumentException("自定义管线 ID 无效或与内置管线冲突。");
                ValidatePipeline(profile);
            }
            if (settings.AllPipelines.GroupBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                throw new ArgumentException("字幕管线名称重复。");
            foreach (var (id, defaults) in settings.PipelineModelDefaults)
            {
                _ = settings.FindPipeline(id);
                if (defaults is null || defaults.Any(item => item.Key is not (Cuelify.Core.Projects.TaskStage.Subtitles or Cuelify.Core.Projects.TaskStage.Translation) || !settings.Models.ContainsKey(item.Value)))
                    throw new ArgumentException("管线步骤的默认模型无效，请重新选择。");
            }
        }
        ValidatePipeline(settings.GetPipeline(), step);
        // 写盘时检查高级 JSON 的安全边界，不解析未使用的云端数值参数。
        if (step is null) _ = new CloudTranslationOptions { AdditionalParametersJson = settings.AdvancedJson,
            ReasoningCapability = settings.ReasoningCapability }.AdditionalParameters();
        if (settings.Provider == TranslationProvider.Local) settings.LocalOptions().Validate();
        if (settings.Provider != TranslationProvider.Local)
        {
            var profile = settings.GetPipeline();
            var stages = step == Cuelify.Core.Projects.TaskStage.Subtitles ? new[] { profile.Segmentation.Parameters } :
                profile.Method == SegmentationMethod.Program || step == Cuelify.Core.Projects.TaskStage.Translation
                    ? new[] { profile.TranslationParameters } : new[] { profile.Segmentation.Parameters, profile.TranslationParameters };
            foreach (var parameters in stages)
                _ = CloudRequestBuilder.Build(settings.CloudOptions(), new TranslationRequest([], [new("user", "配置校验")]) { Parameters = parameters },
                    settings.Provider == TranslationProvider.DeepSeek ? settings.ThinkingOptions() : null);
        }
    }

    private static void ValidatePipeline(SubtitlePipelineProfile profile, Cuelify.Core.Projects.TaskStage? step = null)
    {
        try { if (step == Cuelify.Core.Projects.TaskStage.Subtitles) profile.ValidateSegmentation();
            else if (step == Cuelify.Core.Projects.TaskStage.Translation) profile.ValidateTranslation(); else profile.Validate(); }
        catch (ArgumentException exception) { throw new ArgumentException($"管线“{profile.Name}”：{exception.Message}", exception); }
    }
}
