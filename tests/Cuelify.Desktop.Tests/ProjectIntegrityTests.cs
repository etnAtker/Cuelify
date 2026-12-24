using Avalonia.Headless.XUnit;
using System.Text.Json;
using Cuelify.Core.Projects;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Infrastructure.Storage;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class ProjectIntegrityTests
{
    [AvaloniaFact]
    public async Task ProjectSettingsApplyToAllMediaWithoutRewritingTasks()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(["one.mp4", "two.mp4"]);
        var before = model.MediaTasks.Select(item => item.Document.Revision).ToArray();
        var workspace = model.Workspace;
        workspace.SettingsCommand.Execute(null);
        Assert.Equal("scribe_v3", workspace.SpeechModel);
        workspace.SpeechModel = "scribe_v2"; workspace.TargetDraft = "日语";
        workspace.TranslationDraft = workspace.ProjectModels.First(m => m.Id != null);
        await workspace.SubmitDialogCommand.ExecuteAsync(null);
        Assert.Empty(workspace.DialogError);
        var saved = await new ProjectStore(fixture.Root).ReadProjectAsync(model.SelectedProject!.Id);
        Assert.Equal("scribe_v2", saved.Options!.Value.GetProperty("AsrModel").GetString());
        Assert.Single(saved.ModelOverrides);
        Assert.Equal(before, model.MediaTasks.Select(item => item.Document.Revision));
        foreach (var media in model.MediaTasks)
        {
            model.SelectedMedia = media; await model.WaitForWorkspaceAsync();
            Assert.Contains("日语", model.CurrentProjectSettings);
            workspace.SelectedStep = workspace.Steps.Single(s => s.Kind == TaskStage.Asr);
            await model.WaitForWorkspaceAsync();
            Assert.Equal("项目设置 · ElevenLabs · scribe_v2", workspace.StepModelText);
        }
        workspace.SettingsCommand.Execute(null);
        workspace.SpeechModel = "scribe_v3"; workspace.CloseDialogCommand.Execute(null);
        Assert.Equal("项目设置 · ElevenLabs · scribe_v2", workspace.StepModelText);
        workspace.SettingsCommand.Execute(null);
        Assert.Equal("scribe_v2", workspace.SpeechModel);
        workspace.CloseDialogCommand.Execute(null);
        Assert.Equal("scribe_v3", model.Settings.AsrModel);
    }

    [AvaloniaFact]
    public async Task PermanentProjectDeletionRequiresConfirmationAndKeepsSource()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        var input = Path.Combine(fixture.Root, "one.mp4");
        await File.WriteAllTextAsync(input, "original");
        await model.AddMediaPathsAsync([input]);
        var project = Assert.Single(model.Workspace.ProjectItems);
        var store = new ProjectStore(fixture.Root);
        var directory = store.ProjectDirectory(project.Document.Id);
        var source = Path.Combine(fixture.Root, "export.srt");
        await File.WriteAllTextAsync(source, "SRT");
        var cache = Directory.CreateDirectory(Path.Combine(store.MediaDirectory(project.Document.Id, model.SelectedMedia!.Document.Id), "Cache"));
        await File.WriteAllTextAsync(Path.Combine(cache.FullName, "test.pcm"), "test");
        using (store.AcquireProject(project.Document.Id))
            await Assert.ThrowsAsync<IOException>(() => store.DeleteProjectAsync(project.Document));
        fixture.Dialogs.Confirm = false; await model.DeleteProjectCommand.ExecuteAsync(project);
        Assert.Single(model.Workspace.ProjectItems);
        fixture.Dialogs.Confirm = true; await model.DeleteProjectCommand.ExecuteAsync(project);
        Assert.Empty(model.Workspace.ProjectItems);
        Assert.Empty(await new ProjectStore(fixture.Root).ListAsync());
        Assert.Equal("original", await File.ReadAllTextAsync(input));
        Assert.False(Directory.Exists(directory));
        Assert.Equal("SRT", await File.ReadAllTextAsync(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(store.ProjectsRoot));
    }

    [Fact]
    public async Task BuiltInVadAndModelPathsStayOutOfSnapshots()
    {
        using var fixture = new Fixture();
        var settings = fixture.Store.CreateDefaults();
        await fixture.Store.SaveAsync(settings, []);
        var node = JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "settings.json")));
        Assert.False(node.TryGetProperty("VadPath", out _));
        Assert.False(node.TryGetProperty("ModelPath", out _));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Assets", "silero_vad.onnx"), (await fixture.Store.LoadAsync())!.VadPath);
        foreach (var kind in TaskStagePlan.Steps())
            Assert.DoesNotContain("Path\"", StageSettingsSnapshot.Capture(kind, settings).GetRawText());
        Assert.DoesNotContain("Path\"", ConfigurationStore.BatchSnapshot(settings).GetRawText());
    }

    [AvaloniaFact]
    public async Task UploadNeedsConfirmationAndSavingKeyDoesNotResumeIt()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        var input = Path.Combine(fixture.Root, "one.mp4");
        await File.WriteAllTextAsync(input, "fixture");
        await model.AddMediaPathsAsync([input]);
        await WorkspaceTestActions.ExecuteAsync(model, "Chunking:Complete");
        fixture.Dialogs.Confirm = false;
        await WorkspaceTestActions.ExecuteAsync(model, "Asr:Complete");
        Assert.Contains("上传", fixture.Dialogs.ConfirmationMessage);
        Assert.Equal(0, fixture.Jobs.Transcriptions);
        model.ElevenLabsKey = "";
        await WorkspaceTestActions.ExecuteAsync(model, "Asr:Complete");
        Assert.True(model.HasPendingRun);
        fixture.Dialogs.Confirm = true;
        model.ElevenLabsKey = "fixture-secret";
        await model.SaveSettingsCommand.ExecuteAsync(null);
        await model.WaitForWorkspaceAsync();
        Assert.Equal(0, fixture.Jobs.Transcriptions);
        model.ResumePendingWorkspaceActionCommand.Execute(null);
        await model.WaitForWorkspaceAsync();
        Assert.Equal(1, fixture.Jobs.Transcriptions);
    }

    [Fact]
    public async Task InvalidTranslationSettingsStopBeforePaidRecognition()
    {
        using var fixture = new Fixture();
        var settings = fixture.Store.CreateDefaults();
        settings.TargetLanguage = "";
        var service = new ProjectTaskService(fixture.Jobs, new(fixture.Root), () => "fake", _ => "fake");
        await Assert.ThrowsAsync<ArgumentException>(() => service.RunAllAsync(new(), new() { InputPath = "fixture.mp4" },
            settings, new Progress<ProjectTaskProgress>(), default));
        Assert.Equal(0, fixture.Jobs.Transcriptions);
    }

    [Fact]
    public async Task DamagedTranslationIsNotACompletedRun()
    {
        using var fixture = new Fixture();
        var store = new ProjectStore(fixture.Root);
        var project = new ProjectDocument(); var task = new MediaTaskDocument { InputPath = "fixture.mp4" };
        var service = new ProjectTaskService(fixture.Jobs, store, () => "fake", _ => "fake");
        Task Run() => service.RunAllAsync(project, task, fixture.Store.CreateDefaults(), new Progress<ProjectTaskProgress>(), default);
        await Run();
        await File.WriteAllTextAsync(store.ResolveResult(project.Id, task.Id, task.Translation.ResultPath), "{broken");
        await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.False(task.Translation.IsReady);
        Assert.Equal(1, fixture.Jobs.Transcriptions);
    }

    [Fact]
    public async Task OldListEntryCannotReplaceNewMedia()
    {
        using var fixture = new Fixture();
        var store = new ProjectStore(fixture.Root);
        var project = new ProjectDocument();
        await store.SaveAsync(project);
        var stale = Assert.Single(await store.ListAsync());
        using (store.AcquireProject(project.Id))
        {
            project.MediaIds.Add(Guid.NewGuid().ToString("N"));
            await store.SaveAsync(project);
        }
        using (store.AcquireProject(project.Id))
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(stale));
        Assert.Equal(project.MediaIds, Assert.Single(await store.ListAsync()).MediaIds);
    }

    [Fact]
    public async Task MissingResultsCannotReportBatchSuccess()
    {
        using var fixture = new Fixture();
        var store = new ProjectStore(fixture.Root);
        var project = new ProjectDocument();
        var task = new MediaTaskDocument { InputPath = "offline.mp4" };
        foreach (var kind in TaskStagePlan.Steps())
        {
            var parent = TaskStagePlan.Upstream(kind);
            task.SetStage(kind, new() { Version = Guid.NewGuid().ToString("N"), State = ProcessingState.Completed,
                ResultPath = $"{kind}/missing.json", UpstreamStage = parent, UpstreamVersionId = parent is {} p ? task.Stage(p).Version : "" });
        }
        await store.SaveTaskAsync(project.Id, task);
        var service = new ProjectTaskService(fixture.Jobs, store, () => "", _ => "");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RunAllAsync(project, task, fixture.Store.CreateDefaults(), new Progress<ProjectTaskProgress>(), default));
        Assert.False(task.Chunking.IsReady);
        Assert.Equal(0, fixture.Jobs.Transcriptions);
    }

    [Fact]
    public async Task EarlyRetranslationFailureLeavesPreviousVersionSelected()
    {
        using var fixture = new Fixture();
        var store = new ProjectStore(fixture.Root);
        var project = new ProjectDocument();
        var task = new MediaTaskDocument { InputPath = "offline.mp4" };
        var settings = fixture.Store.CreateDefaults();
        var service = new ProjectTaskService(fixture.Jobs, store, () => "fake", _ => "fake");
        var progress = new Progress<ProjectTaskProgress>();
        await service.RunAllAsync(project, task, settings, progress, default);
        var original = task.Translation.Version;
        settings.TargetLanguage = "";
        await Assert.ThrowsAsync<ArgumentException>(() => service.RunStageAsync(project, task, TaskStage.Translation,
            ProcessingMode.Restart, settings, progress, default, operation: StageOperation.Retranslate));
        Assert.Equal(original, task.Translation.Version);
        Assert.Equal(original, (await store.LoadTaskAsync(project.Id, task.Id)).Translation.Version);
    }

    [Fact]
    public async Task AbandonedHistoricalRunIsInterrupted()
    {
        using var fixture = new Fixture();
        var store = new ProjectStore(fixture.Root);
        var project = new ProjectDocument();
        var task = new MediaTaskDocument { InputPath = "offline.mp4" };
        var stage = new StageRecord { Version = Guid.NewGuid().ToString("N"), State = ProcessingState.Running, ResultPath = "result.json" };
        using var projectLock = store.AcquireProject(project.Id);
        var path = Path.Combine(store.StageDirectory(project.Id, task.Id, TaskStage.Chunking, stage.Version), "stage.json");
        await AtomicFile.WriteJsonAsync(path, stage, default);
        var versions = await store.VersionsAsync(project.Id, task, TaskStage.Chunking, matchingUpstreamOnly: true);
        Assert.Equal(ProcessingState.Interrupted, Assert.Single(versions).State);
    }
}
