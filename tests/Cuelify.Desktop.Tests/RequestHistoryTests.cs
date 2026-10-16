using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cuelify.Core.Projects;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Desktop.ViewModels;
using Cuelify.Desktop.Views;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class RequestHistoryTests
{
    [Fact]
    public async Task ReadableJsonKeepsRawFilesAndCopiesTheChosenRepresentation()
    {
        using var fixture = new Fixture(); string copied = "";
        var viewer = new GenerationAuditViewModel(fixture.Root, text => { copied = text; return Task.CompletedTask; }, exception => throw exception);
        const string raw = "{\"message\":\"\\u65e5\\u672c\\u8a9e\"}";
        viewer.RequestText = raw;
        Assert.Contains("日本語", viewer.RequestDisplay);
        await viewer.CopyCommand.ExecuteAsync(null); Assert.Contains("日本語", copied);
        viewer.ReadableJson = false;
        Assert.Equal(raw, viewer.RequestDisplay);
        await viewer.CopyCommand.ExecuteAsync(null); Assert.Equal(raw, copied);
        Assert.Equal(raw, viewer.RequestText);
    }

    [Fact]
    public async Task SchemaFiveUpgradePreservesIndependentDefaultsAndLegacySnapshotRetry()
    {
        using var fixture = new Fixture(); var settings = fixture.Store.CreateDefaults();
        var pipeline = SubtitlePipelinePresets.TwoStage with { Id = "saved-pipeline", Name = "保存的管线" };
        settings.SavePipeline(pipeline); settings.SetDefaultPipeline(pipeline.Id);
        var qwen = "local:" + EmbeddedModelCatalog.Presets[^1].Id;
        var cloud = settings.ModelKey();
        settings.PipelineModelDefaults[pipeline.Id] = new() { [TaskStage.Subtitles] = qwen, [TaskStage.Translation] = cloud };
        var node = JsonSerializer.SerializeToNode(settings)!.AsObject(); node["SchemaVersion"] = 5; node.Remove("OptimizeRetryRequests");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "settings.json"), node.ToJsonString());
        var loaded = (await fixture.Store.LoadAsync())!;
        Assert.True(loaded.OptimizeRetryRequests); Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal(qwen, loaded.ForStep(TaskStage.Subtitles).ModelKey()); Assert.Equal(cloud, loaded.ForStep(TaskStage.Translation).ModelKey());
        Assert.Equal(pipeline.Segmentation, loaded.GetPipeline().Segmentation);
        Assert.Single(Directory.GetFiles(fixture.Root, "settings.schema5-*.backup"));
        Assert.False(ConfigurationStore.ReadSnapshot(JsonSerializer.SerializeToElement(node))!.OptimizeRetryRequests);
        Assert.True(ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(TaskStage.Subtitles, loaded.ForStep(TaskStage.Subtitles)))!.OptimizeRetryRequests);
        Assert.DoesNotContain("OptimizeRetryRequests", StageSettingsSnapshot.Capture(TaskStage.Translation, loaded.ForStep(TaskStage.Translation)).GetRawText());
        var subtitles = ProjectTaskService.ConfigurationIdentity(TaskStage.Subtitles, loaded);
        var translation = ProjectTaskService.ConfigurationIdentity(TaskStage.Translation, loaded);
        loaded.OptimizeRetryRequests = false;
        Assert.NotEqual(subtitles, ProjectTaskService.ConfigurationIdentity(TaskStage.Subtitles, loaded));
        Assert.Equal(translation, ProjectTaskService.ConfigurationIdentity(TaskStage.Translation, loaded));
    }

    [AvaloniaFact]
    public async Task ModelDefaultsSaveSeparatelyAndMediaCanRestorePipelineDefaultWithoutChangingHistory()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        model.DefaultPipeline = SubtitlePipelinePresets.TwoStage;
        model.SelectedPipeline = SubtitlePipelinePresets.TwoStage;
        model.DefaultSegmentationModel = model.PipelineModels.Single(choice => choice.Settings.LocalModelId == EmbeddedModelCatalog.Presets[^1].Id && choice.Settings.Provider == TranslationProvider.Local);
        model.DefaultTranslationModel = model.PipelineModels.First(choice => choice.Settings.Provider == TranslationProvider.DeepSeek);
        await model.SaveSettingsCommand.ExecuteAsync(null);
        var saved = (await fixture.Store.LoadAsync())!;
        Assert.NotEqual(saved.StepModelId(TaskStage.Subtitles), saved.StepModelId(TaskStage.Translation));
        await ImportAsync(fixture, model);
        foreach (var stage in new[] { TaskStage.Chunking, TaskStage.Asr, TaskStage.Subtitles })
            await WorkspaceTestActions.ExecuteAsync(model, $"{stage}:Complete");
        var historical = model.SelectedMedia!.Document.Subtitles.Settings!.Value.GetRawText();
        model.Workspace.StepModel = model.Workspace.Models.First(choice => choice.Settings.Provider == TranslationProvider.DeepSeek);
        await model.Workspace.SaveStepModelCommand.ExecuteAsync(null);
        Assert.Contains("此媒体指定", model.Workspace.StepModelSource);
        Assert.True(model.Workspace.UsePipelineDefaultCommand.CanExecute(null));
        await model.Workspace.UsePipelineDefaultCommand.ExecuteAsync(null);
        Assert.DoesNotContain(TaskStage.Subtitles, model.SelectedMedia.Document.ModelOverrides.Keys);
        Assert.Contains("使用管线默认", model.Workspace.StepModelSource);
        Assert.Equal(saved.StepModelId(TaskStage.Subtitles), model.Workspace.StepModel!.Settings.ModelKey());
        Assert.Equal(historical, model.SelectedMedia.Document.Subtitles.Settings!.Value.GetRawText());
    }

    [AvaloniaTheory]
    [InlineData(900, 608, "深色")]
    [InlineData(1240, 828, "浅色")]
    public async Task ViewerShowsActualSelectedVersionFiltersCopiesAndFollowsCacheOrigin(int width, int height, string theme)
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await ImportAsync(fixture, model);
        foreach (var stage in TaskStagePlan.Steps()) await WorkspaceTestActions.ExecuteAsync(model, $"{stage}:Complete");
        var task = model.SelectedMedia!.Document; var project = model.SelectedProject!;
        var directory = new ProjectStore(fixture.Root).StageDirectory(project.Id, task.Id, TaskStage.Translation, task.Translation.Version);
        var engine = new Engine(); var audit = new GenerationAuditTrail(directory, "测试模型");
        var request = new PromptBuilder().Build(PromptPresets.BatchSubtitles, new(), [FakeJobs.Cues[0]], []);
        var actual = await audit.SendAsync(engine, request, "cue-1", "翻译生成", 1, default);
        await actual.Audit!.ValidationAsync("已接受", "校验通过", acceptedIds: ["cue-1"]);
        await new GenerationAuditTrail(directory, "测试模型").CacheAsync(engine, request, "cue-1", "测试缓存", actual.Content,
            ["cue-1"], actual.Audit.Id, directory);
        model.Workspace.Selection.Select(0);
        await model.Workspace.OpenRequestsCommand.ExecuteAsync(null);
        await Flush();
        Assert.Equal(AppPage.Logs, model.Page); Assert.Equal(1, model.LogsTabIndex);
        Assert.Contains(model.Workspace.Version!.Label, model.Requests.Title);
        Assert.True(model.Requests.OnlySelection); Assert.Equal(2, model.Requests.Rows.Count);
        model.Requests.Selected = model.Requests.Rows.Single(row => row.Record.Kind == "翻译生成"); await Flush();
        Assert.Equal("实际发送正文", model.Requests.RequestText); Assert.Equal("原始服务返回", model.Requests.ResponseText);
        model.Requests.DetailTab = 1; await model.Requests.CopyCommand.ExecuteAsync(null); Assert.Equal("原始服务返回", fixture.Dialogs.CopiedText);
        model.Requests.OnlyFailures = true; Assert.Empty(model.Requests.Rows);
        model.Requests.OnlyFailures = false; model.Requests.Selected = model.Requests.Rows.Single(row => row.Record.Kind == "缓存命中"); await Flush();
        Assert.Contains("没有已发送", model.Requests.RequestText);
        await model.Requests.FollowParentCommand.ExecuteAsync(null); await Flush(); Assert.Equal(actual.Audit.Id, model.Requests.Selected!.Record.Id);
        model.Settings.Theme = theme;
        var window = new MainWindow { DataContext = model, Width = width, Height = height, MinHeight = 0 }; window.Show(); await Flush(); window.UpdateLayout();
        try
        {
            var view = window.FindControl<LogsView>("LogsPage")!;
            var detail = view.GetVisualDescendants().OfType<RequestHistoryView>().Single();
            Assert.True(detail.Bounds.Width > 600); Assert.True(detail.Bounds.Height > 200);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2); using var image = window.CaptureRenderedFrame(); Assert.NotNull(image);
            var artifacts = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
            if (!string.IsNullOrWhiteSpace(artifacts)) { Directory.CreateDirectory(artifacts); image!.Save(Path.Combine(artifacts, $"request-history-{width}-{theme}.png")); }
        }
        finally { window.Close(); }
    }
    private static async Task Flush()
    {
        // 记录读取为真实文件 I/O；允许 UI 续体完成，而不是将旧选项视为已加载。
        for (var i = 0; i < 8; i++) { await Task.Delay(10); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); }
    }
    private static async Task ImportAsync(Fixture fixture, MainWindowViewModel model)
    {
        var path = Path.Combine(fixture.Root, "fixture.mp4"); await File.WriteAllTextAsync(path, "测试媒体");
        await model.AddMediaPathsAsync([path]); await model.WaitForWorkspaceAsync();
    }
    private sealed class Engine : ITranslationEngine
    {
        public string CacheIdentity => "桌面审计测试替身";
        public async Task<TranslationResponse> TranslateAsync(TranslationRequest request, CancellationToken token)
        {
            await request.Audit!.RequestAsync("测试替身", "实际发送正文");
            await request.Audit.ResponseAsync("原始服务返回");
            return new("{\"cue-1\":\"你好\"}");
        }
    }
}
