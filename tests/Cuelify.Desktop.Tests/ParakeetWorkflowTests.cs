using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cuelify.Core.Media;
using Cuelify.Core.Projects;
using Cuelify.Desktop.Services;
using Cuelify.Desktop.Views;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Infrastructure.Translation.Local;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class ParakeetWorkflowTests
{
    [Fact]
    public async Task ModelsKeepIndependentFilesAndChunkProfilesAcrossSaveAndReload()
    {
        using var fixture = new Fixture(); var settings = fixture.Store.CreateDefaults();
        settings.ChunkTargetSeconds = 120; settings.ChunkMaximumSeconds = 240;
        settings.SpeechProvider = SpeechProvider.CrispASR;
        Assert.Equal(30, settings.ChunkTargetSeconds);
        settings.CrispModelPath = "qwen.gguf"; settings.CrispAlignerPath = "aligner.gguf";
        settings.ChunkTargetSeconds = 25; settings.OverlapMs = 300;
        settings.CrispModelId = CrispAsrModels.Parakeet.Id;
        Assert.Equal(10, settings.ChunkTargetSeconds); Assert.Equal(12, settings.ChunkMaximumSeconds);
        Assert.Equal(2.5, settings.ChunkSearchSeconds); Assert.Equal(250, settings.OverlapMs);
        settings.CrispModelPath = "parakeet.gguf"; settings.ChunkTargetSeconds = 9; settings.ChunkSearchSeconds = 2;
        var before = settings.RecognitionChunks();
        settings.CrispModelId = CrispAsrModels.Default.Id;
        Assert.Equal("qwen.gguf", settings.CrispModelPath); Assert.Equal(25, settings.ChunkTargetSeconds); Assert.Equal(300, settings.OverlapMs);
        settings.SpeechProvider = SpeechProvider.ElevenLabs;
        Assert.Equal(120, settings.ChunkTargetSeconds); Assert.Equal(240, settings.ChunkMaximumSeconds);
        await fixture.Store.SaveAsync(settings, []);
        var loaded = (await fixture.Store.LoadAsync())!;
        loaded.SpeechProvider = SpeechProvider.CrispASR; loaded.CrispModelId = CrispAsrModels.Parakeet.Id;
        Assert.Equal(before, loaded.RecognitionChunks()); Assert.Equal("parakeet.gguf", loaded.CrispModelPath);
        Assert.Empty(loaded.CrispOptions().AlignerPath); Assert.Equal("ja", loaded.CrispOptions().LanguageCode);
        loaded.ChunkMaximumSeconds = 13;
        Assert.Throws<ArgumentException>(() => loaded.RecognitionChunks());
    }

    [Fact]
    public async Task SnapshotsCaptureOnlySelectedAssetsAndFreezeEffectiveChunkSettings()
    {
        using var fixture = new Fixture(); var settings = fixture.Store.CreateDefaults();
        settings.SpeechProvider = SpeechProvider.CrispASR; settings.CrispModelId = CrispAsrModels.Parakeet.Id;
        settings.CrispModelPath = "parakeet-old.gguf"; settings.ChunkTargetSeconds = 9;
        var chunkSnapshot = StageSettingsSnapshot.Capture(TaskStage.Chunking, settings);
        var asrSnapshot = StageSettingsSnapshot.Capture(TaskStage.Asr, settings);
        Assert.DoesNotContain(CrispAsrModels.Aligner.Id, asrSnapshot.GetRawText());
        Assert.DoesNotContain(CrispAsrModels.Default.Id, asrSnapshot.GetRawText());
        Assert.DoesNotContain("AsrChunkProfiles", asrSnapshot.GetRawText());
        var asrIdentity = ProjectTaskService.ConfigurationIdentity(TaskStage.Asr, settings);
        var chunkIdentity = ProjectTaskService.ConfigurationIdentity(TaskStage.Chunking, settings);
        settings.CrispAlignerPath = "changed-unused-aligner.gguf";
        settings.AsrChunkProfiles[CrispAsrModels.Default.Id] = new() { TargetDuration = TimeSpan.FromSeconds(15) };
        Assert.Equal(asrIdentity, ProjectTaskService.ConfigurationIdentity(TaskStage.Asr, settings));
        Assert.Equal(chunkIdentity, ProjectTaskService.ConfigurationIdentity(TaskStage.Chunking, settings));
        settings.CrispModelPath = "parakeet-new.gguf"; settings.ChunkTargetSeconds = 8;
        var project = new ProjectDocument { Name = "快照测试" }; var task = new MediaTaskDocument { InputPath = "fixture.wav" };
        task.Chunking.Version = Guid.NewGuid().ToString("N"); task.Chunking.Settings = chunkSnapshot;
        task.Chunking.State = ProcessingState.Completed; task.Chunking.ResultPath = "prepared/chunking.json";
        task.Asr.Version = Guid.NewGuid().ToString("N"); task.Asr.Settings = asrSnapshot;
        task.Asr.UpstreamStage = TaskStage.Chunking; task.Asr.UpstreamVersionId = task.Chunking.Version;
        task.Asr.InputResultPath = task.Chunking.ResultPath; task.Asr.FailedUnits = ["0"];
        var resumedChunks = ConfigurationStore.ReadSnapshot(task.Chunking.Settings)!;
        Assert.Equal(9, resumedChunks.ChunkTargetSeconds);
        var store = new ProjectStore(fixture.Root);
        await AtomicFile.WriteJsonAsync(Path.Combine(store.MediaDirectory(project.Id, task.Id), task.Chunking.ResultPath),
            new ChunkingResult("prepared", TimeSpan.FromSeconds(5), "", "fixture.pcm", []), default);
        var executor = new ProjectTaskService(fixture.Jobs, store, () => "", _ => "");
        await executor.RunStageAsync(project, task, TaskStage.Asr, ProcessingMode.RetryFailed, settings, new Progress<ProjectTaskProgress>(), default);
        Assert.Equal("parakeet-old.gguf", fixture.Jobs.RecognitionSettings!.CrispModelPath);
        await executor.RunStageAsync(project, task, TaskStage.Asr, ProcessingMode.Restart, settings, new Progress<ProjectTaskProgress>(), default);
        Assert.Equal("parakeet-new.gguf", fixture.Jobs.RecognitionSettings!.CrispModelPath);
        await executor.RunStageAsync(project, task, TaskStage.Chunking, ProcessingMode.Restart, settings, new Progress<ProjectTaskProgress>(), default);
        Assert.Equal(8, ConfigurationStore.ReadSnapshot(task.Chunking.Settings)!.ChunkTargetSeconds);
    }

    [Fact]
    public async Task ExistingQwenFieldsAreImportedWithoutAffectingNewModelDefaults()
    {
        using var fixture = new Fixture();
        const string json = """{"SchemaVersion":6,"SpeechProvider":1,"CrispModelPath":"qwen-legacy.gguf","CrispAlignerPath":"aligner-legacy.gguf","ChunkTargetSeconds":180,"ChunkMaximumSeconds":300,"ChunkSearchSeconds":30,"OverlapMs":400}""";
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "settings.json"), json);
        var settings = (await fixture.Store.LoadAsync())!;
        Assert.Equal("qwen-legacy.gguf", settings.CrispModelPath); Assert.Equal("aligner-legacy.gguf", settings.CrispAlignerPath);
        Assert.Equal(30, settings.ChunkTargetSeconds); Assert.Equal(30, settings.ChunkMaximumSeconds);
        Assert.Equal(5, settings.ChunkSearchSeconds); Assert.Equal(400, settings.OverlapMs);
        var snapshot = ConfigurationStore.ReadSnapshot(JsonSerializer.Deserialize<JsonElement>(json))!;
        Assert.Equal(settings.RecognitionChunks(), snapshot.RecognitionChunks());
        Assert.Equal(settings.CrispModelPath, snapshot.CrispModelPath);
        settings.CrispModelId = CrispAsrModels.Parakeet.Id;
        Assert.Equal(10, settings.ChunkTargetSeconds); Assert.Equal(12, settings.ChunkMaximumSeconds);
        Assert.Equal(250, settings.OverlapMs);
    }

    [Fact]
    public async Task OversizedPreparedChunksAreRejectedBeforeLoadingModelsOrRechunking()
    {
        using var fixture = new Fixture(); var settings = fixture.Store.CreateDefaults();
        settings.SpeechProvider = SpeechProvider.CrispASR; settings.CrispModelId = CrispAsrModels.Parakeet.Id;
        var input = new PreparedChunk(new(0, TimeSpan.Zero, TimeSpan.FromSeconds(27.5), false), "missing.wav", 0, "");
        var prepared = new ChunkingResult("prepared", input.Chunk.Duration, "", "missing.pcm", [input]);
        await using var jobs = new DesktopJobService(fixture.Root);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => jobs.RecognizeChunksAsync(prepared, settings, "", Path.Combine(fixture.Root, "recognition"),
            false, null, new Progress<TranscriptionProgress>(), default));
        Assert.Contains("12", error.Message); Assert.Contains("重新执行分片", error.Message);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "recognition")));
    }

    [AvaloniaFact]
    public async Task DownloadUsesOnlySelectedModelsAndRetainsIndependentAssetPaths()
    {
        using var fixture = new Fixture(); var downloads = new Downloads();
        await using var model = fixture.Model(downloads); await model.InitializeCommand.ExecuteAsync(null);
        model.SpeechProviderIndex = 1; model.SelectedCrispModel = CrispAsrModels.Parakeet;
        Assert.False(model.NeedsCrispAligner);
        await model.DownloadCrispModelsCommand.ExecuteAsync(null);
        Assert.Equal(new[] { CrispAsrModels.Parakeet.Id }, downloads.Ids);
        var parakeetPath = model.Settings.CrispModelPath;
        Assert.Equal(new string('a', 64), model.Settings.ModelFiles[CrispAsrModels.Parakeet.Id].Sha256);
        model.Settings.CrispModelPath = parakeetPath;
        Assert.Equal(new string('a', 64), model.Settings.ModelFiles[CrispAsrModels.Parakeet.Id].Sha256);
        model.SelectedCrispModel = CrispAsrModels.Default;
        await model.DownloadCrispModelsCommand.ExecuteAsync(null);
        Assert.Equal(new[] { CrispAsrModels.Parakeet.Id, CrispAsrModels.Default.Id, CrispAsrModels.Aligner.Id }, downloads.Ids);
        Assert.NotEqual(parakeetPath, model.Settings.CrispModelPath); Assert.True(model.NeedsCrispAligner);
        model.SelectedCrispModel = CrispAsrModels.Parakeet;
        Assert.Equal(parakeetPath, model.Settings.CrispModelPath);
    }

    [AvaloniaTheory]
    [InlineData(1240, 860, "浅色")]
    [InlineData(900, 640, "深色")]
    public async Task RealSettingsBindingsSwitchModelsWithoutClampingOtherProfiles(int width, int height, string theme)
    {
        using var fixture = new Fixture(); await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null); model.Settings.Theme = theme;
        model.ShowSettingsCommand.Execute(null); model.SettingsSectionIndex = 0; model.SpeechProviderIndex = 1;
        var window = new MainWindow { DataContext = model, Width = width, Height = height }; window.Show();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var expander = window.GetVisualDescendants().OfType<Expander>().First(x => Equals(x.Header, "识别与音频高级参数"));
            expander.IsExpanded = true; window.UpdateLayout();
            model.SelectedCrispModel = CrispAsrModels.Parakeet;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(10, model.Settings.ChunkTargetSeconds); Assert.Equal(12, model.Settings.ChunkMaximumSeconds);
            var aligner = window.GetVisualDescendants().OfType<TextBox>().Single(x => AutomationProperties.GetName(x) == "CrispASR 对齐模型路径");
            Assert.False(aligner.IsEffectivelyVisible);
            var root = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
            if (!string.IsNullOrWhiteSpace(root)) { Directory.CreateDirectory(root); frame!.Save(Path.Combine(root, $"parakeet-settings-{width}-{theme}.png")); }
            model.SelectedCrispModel = CrispAsrModels.Default;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(30, model.Settings.ChunkTargetSeconds); Assert.Equal(30, model.Settings.ChunkMaximumSeconds);
            Assert.True(aligner.IsEffectivelyVisible);
            model.SpeechProviderIndex = 0;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(180, model.Settings.ChunkTargetSeconds); Assert.Equal(300, model.Settings.ChunkMaximumSeconds);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task WorkspaceSelectionUsesSelectedAssetInsteadOfGlobalActiveModelPath()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        model.Settings.CrispModelPath = "qwen-global.gguf";
        model.Settings.SetSpeechModelFile(CrispAsrModels.Parakeet.Id, new("parakeet-saved.gguf", ""));
        await model.SaveSettingsCommand.ExecuteAsync(null);
        model.ProjectName = "模型选择测试"; await model.CreateProjectCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(["fixture.wav"]);
        model.Workspace.SpeechProviderIndex = 1; model.Workspace.SelectedCrispModel = CrispAsrModels.Parakeet;
        await model.Workspace.SaveSpeechModelCommand.ExecuteAsync(null);
        await model.RunStageCommand.ExecuteAsync("Chunking:Restart");
        await model.RunStageCommand.ExecuteAsync("Asr:Restart");
        Assert.Equal("", model.Error);
        Assert.Equal(CrispAsrModels.Parakeet.Id, fixture.Jobs.RecognitionSettings!.CrispModelId);
        Assert.Equal("parakeet-saved.gguf", fixture.Jobs.RecognitionSettings.CrispModelPath);
        Assert.Equal(CrispAsrModels.Parakeet.Id, ConfigurationStore.ReadSnapshot(model.SelectedMedia!.Document.Chunking.Settings)!.CrispModelId);
        Assert.Equal("qwen-global.gguf", model.Settings.CrispModelPath);
    }

    private sealed class Downloads : IModelDownloadService
    {
        public List<string> Ids { get; } = [];
        public async Task<EmbeddedModelFile> DownloadAsync(EmbeddedModel model, string root, IProgress<ModelDownloadProgress> progress, CancellationToken token)
        {
            Ids.Add(model.Id); var path = Path.Combine(root, model.DefaultFileName);
            await File.WriteAllTextAsync(path, "GGUF fixture", token);
            return new(path, new string('a', 64));
        }
    }
}
