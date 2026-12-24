using System.Text.Json;
using Cuelify.Core.Projects;
using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class SentenceLayoutSnapshotTests
{
    [Fact]
    public void OldStageSnapshotReadsSettingsAndUsesTheCurrentAlgorithm()
    {
        var settings = new AppSettings { TaskPipelineId = SubtitlePipelinePresets.Direct.Id };
        var node = JsonSerializer.SerializeToNode(StageSettingsSnapshot.Capture(TaskStage.Subtitles, settings))!.AsObject();
        node["SubtitleProcessingVersion"] = 0; // 已保存的未知字段不控制当前执行。
        var old = ConfigurationStore.ReadSnapshot(JsonSerializer.SerializeToElement(node))!;
        Assert.Null(old.GetProfile().MaximumTextCharacters);
        WordToken[] words = [new("長い", TimeSpan.Zero, TimeSpan.FromSeconds(4), null), new("話です。", TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(10), null)];
        Assert.Single(ProgramSegmentation.Build(words, TimeSpan.FromSeconds(11), old.GetPipeline()).Cues);
        var current = ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(TaskStage.Subtitles, settings))!;
        Assert.Single(ProgramSegmentation.Build(words, TimeSpan.FromSeconds(11), current.GetPipeline()).Cues);
        var translated = ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(TaskStage.Translation, settings))!;
        Assert.Null(translated.GetProfile().MaximumTextCharacters); Assert.Equal(22, translated.GetProfile().LineCharacters);
    }

    [Fact]
    public void LayoutChangesOnlyTranslationIdentityAndSnapshot()
    {
        var settings = new AppSettings();
        var pipeline = SubtitlePipelinePresets.Direct with { Id = "custom", Name = "程序管线" };
        settings.PipelineLibrary[pipeline.Id] = pipeline; settings.TaskPipelineId = pipeline.Id;
        var segmentation = ProjectTaskService.ConfigurationIdentity(TaskStage.Subtitles, settings);
        var translation = ProjectTaskService.ConfigurationIdentity(TaskStage.Translation, settings);
        settings.PipelineLibrary[pipeline.Id] = pipeline with { LineCharacters = 10 };
        Assert.Equal(segmentation, ProjectTaskService.ConfigurationIdentity(TaskStage.Subtitles, settings));
        Assert.NotEqual(translation, ProjectTaskService.ConfigurationIdentity(TaskStage.Translation, settings));
        Assert.DoesNotContain("LineCharacters", StageSettingsSnapshot.Capture(TaskStage.Subtitles, settings).GetRawText());
        Assert.Equal(10, ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(TaskStage.Translation, settings))!.GetProfile().LineCharacters);
    }

    [Fact]
    public async Task ProgramResegmentationCreatesNewCuesButKeepsHistoricalSegmentationAndTranslation()
    {
        using var fixture = new Fixture(); var settings = fixture.Store.CreateDefaults();
        var store = new ProjectStore(fixture.Root);
        var project = new ProjectDocument { Name = "分句版本测试" }; var task = new MediaTaskDocument { InputPath = "fixture.wav" };
        task.Asr.Version = Guid.NewGuid().ToString("N"); task.Asr.State = ProcessingState.Completed; task.Asr.ResultPath = "asr.json";
        var words = new WordToken[] { new("前句。", TimeSpan.Zero, TimeSpan.FromSeconds(2), null), new("後句。", TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(3), null) };
        var source = new TranscriptionResult("cached", TimeSpan.FromSeconds(4), [], words, [], 0, 0, "");
        await AtomicFile.WriteJsonAsync(Path.Combine(store.MediaDirectory(project.Id, task.Id), task.Asr.ResultPath), source, default);
        task.Subtitles.Version = Guid.NewGuid().ToString("N"); task.Subtitles.State = ProcessingState.Completed;
        task.Subtitles.UpstreamStage = TaskStage.Asr; task.Subtitles.UpstreamVersionId = task.Asr.Version;
        task.Subtitles.ResultPath = "old-segmentation.json"; task.Subtitles.Settings = StageSettingsSnapshot.Capture(TaskStage.Subtitles, settings);
        var cue = new SubtitleCue("old-cue", TimeSpan.Zero, TimeSpan.FromSeconds(3), "前句。後句。");
        await AtomicFile.WriteJsonAsync(Path.Combine(store.MediaDirectory(project.Id, task.Id), task.Subtitles.ResultPath),
            new SubtitlePipelineResult([cue], [new(0, 1)], 0, 0), default);
        task.Translation.Version = Guid.NewGuid().ToString("N"); task.Translation.State = ProcessingState.Completed;
        task.Translation.UpstreamStage = TaskStage.Subtitles; task.Translation.UpstreamVersionId = task.Subtitles.Version;
        task.Translation.ResultPath = "old-translation.json";
        await AtomicFile.WriteJsonAsync(Path.Combine(store.MediaDirectory(project.Id, task.Id), task.Translation.ResultPath),
            new TranslationResult([cue with { TranslatedText = "已有译文" }], [], 0, 0), default);
        await store.SaveTaskAsync(project.Id, task);
        var originalSegmentation = task.Subtitles; var originalTranslation = task.Translation;
        var oldSource = Path.Combine(store.MediaDirectory(project.Id, task.Id), originalSegmentation.ResultPath);
        var oldTranslation = Path.Combine(store.MediaDirectory(project.Id, task.Id), originalTranslation.ResultPath);
        var sourceHash = await AtomicFile.HashFileAsync(oldSource, default);
        var translationHash = await AtomicFile.HashFileAsync(oldTranslation, default);
        await using var jobs = new DesktopJobService();
        var executor = new ProjectTaskService(jobs, store, () => "", _ => "");
        await executor.RunStageAsync(project, task, TaskStage.Subtitles, ProcessingMode.Restart, settings, new Progress<ProjectTaskProgress>(), default);
        var result = (await store.ReadResultAsync<SubtitlePipelineResult>(project.Id, task.Id, task.Subtitles.ResultPath, default))!;
        Assert.Equal(["前句。", "後句。"], result.Cues.Select(c => c.SourceText));
        Assert.NotEqual(originalSegmentation.Version, task.Subtitles.Version);
        Assert.Equal(sourceHash, await AtomicFile.HashFileAsync(oldSource, default));
        Assert.Equal(translationHash, await AtomicFile.HashFileAsync(oldTranslation, default));
        var history = await store.VersionsAsync(project.Id, task, TaskStage.Subtitles);
        Assert.Contains(history, entry => entry.Version == originalSegmentation.Version);
    }
}
