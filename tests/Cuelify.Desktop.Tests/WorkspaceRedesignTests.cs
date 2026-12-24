using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cuelify.Core.Projects;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Desktop.ViewModels;
using Cuelify.Desktop.Views;
using Cuelify.Infrastructure.Storage;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class WorkspaceRedesignTests
{
    private static Task Flush() => Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask();
    private static async Task<string[]> Media(Fixture fixture, params string[] names)
    {
        var paths = names.Select(n => Path.Combine(fixture.Root, n)).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, "media fixture");
        return paths;
    }
    private static async Task Process(MainWindowViewModel model, string operation)
    {
        if (operation == "Complete")
        {
            foreach (var step in model.Workspace.Steps.ToArray())
                if (!model.SelectedMedia!.Document.Stage(step.Kind).IsReady) await Process(model, $"{step.Kind}:Complete");
            return;
        }
        await WorkspaceTestActions.ExecuteAsync(model, operation); await Flush();
    }
    [AvaloniaFact]
    public async Task SingleProcessingIgnoresBatchChecksAndKeepsEntryOnCompletedMedia()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        Assert.True(model.IsProjects);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4", "two.mp4"));
        model.MediaTasks[1].IsChecked = true;
        await Process(model, "Complete");
        Assert.Equal(1, fixture.Jobs.Transcriptions); Assert.True(model.MediaTasks[0].Document.Translation.IsReady);
        Assert.Equal(ProcessingState.NotStarted, model.MediaTasks[1].Document.Asr.State);
        Assert.Contains(model.Workspace.StepOperations, o => o.Operation == "Translation:Restart" && o.Available);
        Assert.Equal("one.mp4", model.SelectedMedia!.Name);
    }
    [AvaloniaFact]
    public async Task WordResultsNeverInventSubtitlesAndTwoStepSegmentationIsIndependent()
    {
        using var fixture = new Fixture(); fixture.Jobs.SourceWords = [new("Hello", TimeSpan.Zero, TimeSpan.FromMilliseconds(370), "s1"), new(" world", TimeSpan.FromMilliseconds(410), TimeSpan.FromMilliseconds(960), "s1")];
        await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4"));
        await Process(model, "Chunking:Restart"); await Process(model, "Asr:Restart");
        model.Workspace.ResultTab = 1; await model.WaitForWorkspaceAsync(); await Flush();
        Assert.Equal(2, model.Workspace.Words.Count); Assert.Equal("00:00:00.370", model.Workspace.Words[0].End);
        Assert.Empty(model.Rows); Assert.Empty(model.Workspace.Cues);
        model.Workspace.ResultTab = 2; await model.WaitForWorkspaceAsync(); await Flush(); Assert.Empty(model.Workspace.Cues); Assert.False(model.Workspace.CanExport);
        model.Workspace.SettingsCommand.Execute(null); model.Workspace.PipelineDraft = SubtitlePipelinePresets.TwoStage;
        await model.Workspace.SubmitDialogCommand.ExecuteAsync(null);
        await Process(model, "Subtitles:Restart");
        Assert.Equal(1, fixture.Jobs.Generations); Assert.Null(fixture.Jobs.LastSettings);
        Assert.Equal(ProcessingState.NotStarted, model.SelectedMedia!.Document.Translation.State);
        model.Workspace.SegmentationView = true; await model.WaitForWorkspaceAsync(); await Flush();
        Assert.Equal(2, model.Workspace.Cues.Count); Assert.False(model.Workspace.CanExport);
    }
    [AvaloniaFact]
    public async Task ProjectOptionsApplyToAllMediaIncludingNewImports()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4", "two.mp4"));
        var project = model.SelectedProject!;
        model.Workspace.SettingsCommand.Execute(null);
        model.Workspace.PipelineDraft = SubtitlePipelinePresets.TwoStage;
        Assert.Equal(SubtitlePipelinePresets.TwoStage.Id, model.Workspace.PipelineDraft.Id);
        model.Workspace.TargetDraft = "英语"; await model.Workspace.SubmitDialogCommand.ExecuteAsync(null);
        Assert.Contains("英语", model.CurrentProjectSettings);
        model.SelectedMedia = model.MediaTasks[1];
        Assert.Contains("英语", model.CurrentProjectSettings);
        model.Settings.TargetLanguage = "日语"; await model.SaveSettingsCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "three.mp4"));
        Assert.Contains("英语", model.CurrentProjectSettings);
        Assert.Equal("英语", project.Options!.Value.GetProperty("TargetLanguage").GetString());
        Assert.Equal(SubtitlePipelinePresets.TwoStage.Id, project.Options.Value.GetProperty("TaskPipelineId").GetString());
        foreach (var item in model.MediaTasks)
        {
            var json = JsonSerializer.SerializeToElement(item.Document);
            Assert.False(json.TryGetProperty("Options", out _));
            Assert.False(json.TryGetProperty("ModelOverrides", out _));
        }
    }
    [AvaloniaFact]
    public async Task UpstreamRestartRetainsHistoryAndSettingOldAsrCurrentRestoresExportableBranch()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4")); await Process(model, "Complete");
        var oldAsr = model.SelectedMedia!.Document.Asr.Version; var oldResult = model.SelectedMedia.Document.Translation.Version;
        fixture.Jobs.SourceWords = [new("new", TimeSpan.Zero, TimeSpan.FromSeconds(1), null)];
        await Process(model, "Asr:Restart");
        Assert.Equal("", model.SelectedMedia.Document.Translation.Version);
        Assert.Equal(2, model.Workspace.Versions.Count);
        model.Workspace.Version = model.Workspace.Versions.Single(v => v.Record.Version == oldAsr); await model.WaitForWorkspaceAsync();
        Assert.NotEqual(oldAsr, model.SelectedMedia.Document.Asr.Version);
        Assert.Contains("预览历史版本", model.Workspace.StepHint);
        Assert.True(model.Workspace.CanSetCurrent);
        await model.Workspace.SetCurrentCommand.ExecuteAsync(null);
        Assert.Equal(oldResult, model.SelectedMedia.Document.Translation.Version);
        model.Workspace.SelectedStep = model.Workspace.Steps.Last(); await model.WaitForWorkspaceAsync();
        Assert.True(model.Workspace.CanExport);
        fixture.Dialogs.SavePath = Path.Combine(fixture.Root, "old.srt"); await model.Workspace.ExportCommand.ExecuteAsync(null);
        Assert.Contains("中文译文", await File.ReadAllTextAsync(fixture.Dialogs.SavePath));
    }
    [AvaloniaFact]
    public async Task CancelledBatchPersistsScopeAndResumesWithoutStartingCompletedMedia()
    {
        using var fixture = new Fixture(); string projectId;
        await using (var model = fixture.Model())
        {
            await model.InitializeCommand.ExecuteAsync(null); await model.AddMediaPathsAsync(await Media(fixture, "one.mp4", "two.mp4", "three.mp4"));
            await Process(model, "Complete");
            model.MediaTasks[1].IsChecked = true; model.MediaTasks[2].IsChecked = true;
            fixture.Jobs.BlockTranslation = true;
            model.Workspace.BatchCommand.Execute(null); Assert.Equal(2, model.Workspace.BatchRows.Count);
            var running = model.Workspace.SubmitDialogCommand.ExecuteAsync(null); await fixture.Jobs.TranslationStarted.Task;
            model.ShowProjectsCommand.Execute(null); Assert.True(model.IsProcessing);
            model.CancelCommand.Execute(null); await running; await Flush();
            projectId = model.SelectedProject!.Id;
            Assert.Equal(ProcessingState.Cancelled, model.SelectedProject.Batch!.State);
            Assert.Equal(2, model.SelectedProject.Batch.Items.Count);
            Assert.Equal(ProcessingState.NotStarted, model.MediaTasks[2].Document.Asr.State);
        }
        fixture.Jobs.BlockTranslation = false;
        await using var restored = fixture.Model(); await restored.InitializeCommand.ExecuteAsync(null);
        Assert.Equal(projectId, restored.SelectedProject!.Id); Assert.True(restored.Workspace.HasInterruptedBatch);
        restored.Workspace.ResumeBatchCommand.Execute(null); Assert.Equal(2, restored.Workspace.BatchRows.Count);
        await restored.Workspace.SubmitDialogCommand.ExecuteAsync(null); await Flush();
        Assert.Equal(3, fixture.Jobs.Transcriptions); Assert.True(restored.SelectedProject.Batch!.Items.All(i => i.State == ProcessingState.Completed));
    }
    [AvaloniaFact]
    public async Task DeletingMediaPurgesOnlyItsFilesAndPreservesOriginal()
    {
        using var fixture = new Fixture(); var paths = await Media(fixture, "one.mp4", "two.mp4");
        var store = new ProjectStore(fixture.Root);
        await using (var model = fixture.Model())
        {
            await model.InitializeCommand.ExecuteAsync(null); await model.AddMediaPathsAsync(paths); await Process(model, "Complete");
            var project = model.SelectedProject!;
            var directory = store.MediaDirectory(project.Id, model.SelectedMedia!.Document.Id);
            Assert.True(Directory.Exists(directory));
            fixture.Dialogs.Confirm = false; await model.Workspace.RemoveCommand.ExecuteAsync(null);
            Assert.Equal(2, model.MediaTasks.Count); Assert.True(Directory.Exists(directory));
            fixture.Dialogs.Confirm = true; await model.Workspace.RemoveCommand.ExecuteAsync(null);
            Assert.Single(model.MediaTasks); Assert.False(Directory.Exists(directory)); Assert.True(File.Exists(paths[0]));
        }
        await using var reopened = fixture.Model(); await reopened.InitializeCommand.ExecuteAsync(null);
        Assert.Equal(paths[1], Assert.Single(reopened.MediaTasks).Document.InputPath);
    }
    [AvaloniaFact]
    public async Task ChangingJointTranslationModelDoesNotRegenerateFrozenCues()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4")); await Process(model, "Complete");
        var timeline = model.Rows.Select(c => (c.Id, c.Cue.Start, c.Cue.End)).ToArray();
        await WorkspaceTestActions.SetProjectModelAsync(model, TaskStage.Translation, model.PipelineModels.First(m => m.Settings.Provider == TranslationProvider.Local).Settings.ModelKey());
        await Process(model, "Translation:Retranslate");
        Assert.Equal(1, fixture.Jobs.Generations); Assert.Equal(1, fixture.Jobs.Transcriptions);
        Assert.Equal(timeline, model.Rows.Select(c => (c.Id, c.Cue.Start, c.Cue.End)).ToArray());
        Assert.Equal(TranslationProvider.Local, fixture.Jobs.LastSettings!.Provider);
    }
    [AvaloniaFact]
    public async Task SwitchingProjectsDuringBatchKeepsOriginalTargetsAndAllowsCompleteResultExport()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "view.mp4")); await Process(model, "Complete"); var viewedProject = model.SelectedProject!;
        model.ProjectName = "处理项目"; await model.CreateProjectCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "run.mp4", "later.mp4")); var runningProject = model.SelectedProject!;
        fixture.Jobs.BlockTranslation = true; model.Workspace.BatchCommand.Execute(null);
        var running = model.Workspace.SubmitDialogCommand.ExecuteAsync(null); await fixture.Jobs.TranslationStarted.Task;
        model.SelectedProject = viewedProject; await model.Workspace.OpenProjectCommand.ExecuteAsync(new ProjectListItem(viewedProject, "")); await model.WaitForWorkspaceAsync(); await Flush();
        Assert.Equal("view.mp4", model.SelectedMedia!.Name); Assert.True(model.Workspace.CanExport);
        fixture.Dialogs.SavePath = Path.Combine(fixture.Root, "during.srt"); await model.Workspace.ExportCommand.ExecuteAsync(null); Assert.True(File.Exists(fixture.Dialogs.SavePath));
        model.SelectedProject = runningProject; await model.Workspace.OpenProjectCommand.ExecuteAsync(new ProjectListItem(runningProject, "")); await model.WaitForWorkspaceAsync(); await Flush();
        Assert.Equal(ProcessingState.Running, model.MediaTasks[0].Document.Translation.State);
        model.CancelCommand.Execute(null); await running;
        Assert.Equal(ProcessingState.NotStarted, model.MediaTasks[1].Document.Asr.State);
    }
    [AvaloniaFact]
    public async Task LockedCredentialsCanBeUnlockedAndContinueTheConfirmedIntent()
    {
        using var fixture = new Fixture(); await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        model.LockCredentialsCommand.Execute(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4")); Assert.False(model.IsUnlocked); Assert.Equal(0, fixture.Jobs.Transcriptions);
        await Process(model, "Complete"); Assert.True(model.IsUnlocked); Assert.Equal(1, fixture.Jobs.Transcriptions);
        Assert.True(model.SelectedMedia!.Document.Translation.IsReady);
    }
    [AvaloniaFact]
    public async Task FailureFilterNeverHidesSourceSentencesAndSurvivesTabChanges()
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "source.mp4"));
        await Process(model, "Complete");
        var workspace = model.Workspace;
        var count = workspace.Cues.Count;
        Assert.True(count > 0);
        workspace.FailedOnly = true;
        Assert.Empty(workspace.Cues);
        workspace.ResultTab = 2;
        await model.WaitForWorkspaceAsync();
        Assert.Equal(count, workspace.Cues.Count);
        Assert.Equal(2, workspace.SourceColumnSpan);
        workspace.ResultTab = 3;
        await model.WaitForWorkspaceAsync();
        Assert.True(workspace.FailedOnly);
        Assert.Empty(workspace.Cues);
        workspace.FailedOnly = false;
        Assert.Equal(count, workspace.Cues.Count);
    }

    [AvaloniaFact]
    public async Task ImportNoticeIsDismissibleAndDoesNotFollowAnotherProject()
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        var paths = await Media(fixture, "duplicate.mp4");
        await model.AddMediaPathsAsync(paths);
        await model.AddMediaPathsAsync(paths);
        Assert.Contains("已在项目中", model.ImportNotice);
        Assert.Single(model.MediaTasks);
        model.DismissImportNoticeCommand.Execute(null);
        Assert.Empty(model.ImportNotice);
        await model.AddMediaPathsAsync(paths);
        Assert.NotEmpty(model.ImportNotice);
        model.ProjectName = "另一个项目";
        await model.CreateProjectCommand.ExecuteAsync(null);
        Assert.Empty(model.ImportNotice);
    }

    [AvaloniaFact]
    public async Task NamingDialogKeepsKeyboardInsideAndEscapeCancelsWithoutCreatingProject()
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        var window = new MainWindow { DataContext = model, Width = 900, Height = 608 };
        window.Show();
        try
        {
            await Flush();
            var navigation = window.FindControl<Button>("WorkspaceNavigation")!;
            model.Workspace.NewProjectCommand.Execute(null);
            await Flush();
            var dialog = window.GetVisualDescendants().OfType<WorkspaceDialogView>().Single();
            Assert.True(dialog.FindControl<TextBox>("ProjectNameInput")!.IsFocused);
            Assert.False(navigation.IsEffectivelyEnabled);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await Flush();
            Assert.False(model.Workspace.HasDialog);
            Assert.True(navigation.IsEffectivelyEnabled);
            Assert.Empty(model.Projects);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(900, "浅色")]
    [InlineData(1240, "浅色")]
    [InlineData(1240, "深色")]
    public async Task ProjectListKeepsOpenActionVisibleForLongNamesAndOpensTheChosenProject(int width, string theme)
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        model.Settings.Theme = theme;
        var name = string.Concat(Enumerable.Repeat("纪录片原声访谈与中英文对照字幕", 4));
        foreach (var title in new[] { name, "第二期访谈" })
        {
            model.Workspace.NewProjectCommand.Execute(null);
            model.Workspace.NameDraft = title;
            await model.Workspace.SubmitDialogCommand.ExecuteAsync(null);
        }
        model.ShowProjectsCommand.Execute(null);
        var window = new MainWindow { DataContext = model, Width = width, Height = 608 };
        window.Show();
        try
        {
            await Flush(); window.UpdateLayout();
            var page = window.FindControl<ProjectsView>("ProjectsPage")!;
            var open = page.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is ProjectListItem item && item.Name == name && Equals(b.Content, "打开项目"));
            Assert.True(open.IsEffectivelyVisible);
            var delete = page.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext == open.DataContext && b.Classes.Contains("danger"));
            Assert.True(delete.IsEffectivelyVisible);
            var openRight = open.TranslatePoint(new Point(open.Bounds.Width, 0), window)!.Value.X;
            var deleteLeft = delete.TranslatePoint(default, window)!.Value.X;
            Assert.Equal(8d, deleteLeft - openRight, 2);
            Assert.True(deleteLeft + delete.Bounds.Width <= window.Width);
            var artifacts = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
            if (artifacts is not null)
            {
                Directory.CreateDirectory(artifacts);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = window.CaptureRenderedFrame();
                frame!.Save(Path.Combine(artifacts, $"projects-{width}-{theme}.png"));
            }
            var point = open.TranslatePoint(new Point(8, 8), window)!.Value;
            window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
            await model.Workspace.OpenProjectCommand.ExecutionTask!;
            Assert.True(model.IsWorkspace);
            Assert.Equal(name, model.SelectedProject!.Name);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("浅色")]
    [InlineData("深色")]
    public async Task ProjectButtonsShowInteractionStatesAndStartOpensTheScopeDialog(string theme)
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4", "two.mp4"));
        model.Settings.Theme = theme;
        model.ShowWorkspaceCommand.Execute(null);
        var window = new MainWindow { DataContext = model, Width = 900, Height = 608 };
        window.Show();
        try
        {
            await Flush(); window.UpdateLayout();
            var workspace = window.FindControl<WorkspaceView>("WorkspacePage")!;
            var start = workspace.FindControl<Button>("StartProcessingButton")!;
            var settings = workspace.FindControl<Button>("ProjectSettingsButton")!;
            var danger = workspace.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "删除记录…");
            Assert.Equal("开始处理", start.Content);
            Assert.Contains("accent", start.Classes);
            Assert.True(start.IsEffectivelyEnabled);
            static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
            static ContentPresenter Face(Button button) => button.GetVisualDescendants().OfType<ContentPresenter>()
                .First(p => p.Name == "PART_ContentPresenter");
            Point Center(Button button) => button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            var accent = ColorOf(Face(start).Background);
            var warning = ColorOf(Face(danger).Foreground);
            Assert.NotEqual(ColorOf(Face(settings).Background), accent);
            Assert.NotEqual(ColorOf(Face(settings).Foreground), warning);
            Assert.True(start.Focus(NavigationMethod.Tab));
            await Flush();
            Assert.True(Face(start).BoxShadow.Count > 0);

            foreach (var button in new[] { settings, danger, start })
            {
                var face = Face(button);
                var normal = ColorOf(face.Background);
                var point = Center(button);
                window.MouseMove(point); await Flush();
                var hover = ColorOf(face.Background);
                Assert.NotEqual(normal, hover);
                Assert.NotEqual(ColorOf(window.Background), hover);
                if (button == settings) Assert.Equal(accent, ColorOf(face.BorderBrush));
                if (button == danger) Assert.Equal(warning, ColorOf(face.Foreground));
                var artifacts = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
                if (!string.IsNullOrWhiteSpace(artifacts))
                {
                    Directory.CreateDirectory(artifacts);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                    using var frame = window.CaptureRenderedFrame();
                    frame!.Save(Path.Combine(artifacts, $"hover-{theme}-{button.Content}.png"));
                }
                window.MouseDown(point, MouseButton.Left); await Flush();
                Assert.NotEqual(hover, ColorOf(face.Background));
                if (button == danger) Assert.Equal(warning, ColorOf(face.Foreground));
                var release = button == start ? point : new Point(8, 8);
                window.MouseMove(release); window.MouseUp(release, MouseButton.Left); await Flush();
            }
            Assert.True(model.Workspace.BatchDialog);
            Assert.Equal("开始处理", model.Workspace.DialogTitle);
            Assert.Equal(2, model.Workspace.BatchRows.Count);
            Assert.False(start.IsEffectivelyEnabled);
            Assert.NotEqual(accent, ColorOf(Face(start).Background));
            Assert.False(model.IsProcessing);
            Assert.Equal(0, fixture.Jobs.Transcriptions);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task MediaStepsOnlyOfferVersionSelectionAndDisplayTheSavedModel()
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "one.mp4"));
        model.ShowWorkspaceCommand.Execute(null);
        var window = new MainWindow { DataContext = model, Width = 900, Height = 608 };
        window.Show();
        try
        {
            await Flush();
            var workspace = window.FindControl<WorkspaceView>("WorkspacePage")!;
            var results = workspace.FindControl<WorkspaceResultsView>("Results")!;
            var summary = results.FindControl<TextBlock>("StepModelText")!;
            Assert.Same(results.FindControl<ComboBox>("VersionSelector"),
                Assert.Single(results.GetVisualDescendants().OfType<ComboBox>()));
            Assert.DoesNotContain(results.GetVisualDescendants().OfType<Button>(),
                b => b.Content is "应用到项目" or "使用管线默认");
            model.Workspace.SelectedStep = model.Workspace.Steps.Single(s => s.Kind == TaskStage.Asr);
            await model.WaitForWorkspaceAsync(); await Flush(); window.UpdateLayout();
            Assert.True(summary.IsEffectivelyVisible);
            Assert.Equal("项目设置 · ElevenLabs · scribe_v3", summary.Text);
            var artifacts = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
            if (!string.IsNullOrWhiteSpace(artifacts))
            {
                Directory.CreateDirectory(artifacts);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = window.CaptureRenderedFrame();
                frame!.Save(Path.Combine(artifacts, "workspace-asr-900.png"));
            }
            await Process(model, "Chunking:Complete");
            await Process(model, "Asr:Complete");
            Assert.Equal("此版本 · ElevenLabs · scribe_v3", summary.Text);
            model.Workspace.SettingsCommand.Execute(null);
            model.Workspace.SpeechModel = "scribe_v2";
            await model.Workspace.SubmitDialogCommand.ExecuteAsync(null);
            await model.WaitForWorkspaceAsync(); await Flush();
            Assert.Empty(model.Workspace.DialogError);
            Assert.Equal("此版本 · ElevenLabs · scribe_v3", summary.Text);
            await Process(model, "Asr:Restart");
            Assert.Equal("此版本 · ElevenLabs · scribe_v2", summary.Text);
            model.Workspace.Version = model.Workspace.Versions.Single(v => !v.Current);
            await model.WaitForWorkspaceAsync(); await Flush();
            Assert.Equal("此版本 · ElevenLabs · scribe_v3", summary.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task NarrowWindowKeepsSourceFullWidthWithWideMediaPreference()
    {
        using var fixture = new Fixture();
        await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "很长的文件名和中英文字幕对照.mp4"));
        await Process(model, "Complete");
        model.Workspace.MediaPaneWidth = 360;
        model.Settings.Theme = "深色";
        model.ShowWorkspaceCommand.Execute(null);
        var window = new MainWindow { DataContext = model, Width = 900, Height = 608 };
        window.Show();
        try
        {
            await Flush(); window.UpdateLayout();
            var workspace = window.FindControl<WorkspaceView>("WorkspacePage")!;
            var results = workspace.FindControl<WorkspaceResultsView>("Results")!;
            var list = results.FindControl<ListBox>("CueList")!;
            TextBlock Source() => list.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "CueSource");
            Assert.Equal(1, Grid.GetColumnSpan(Source()));
            Assert.True(results.Bounds.Width >= 540);
            model.Workspace.ResultTab = 2;
            await model.WaitForWorkspaceAsync(); await Flush(); window.UpdateLayout();
            Assert.Equal(2, Grid.GetColumnSpan(Source()));
            Assert.True(Source().Bounds.Width > list.Bounds.Width * 0.65);
            var artifacts = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
            if (artifacts is not null)
            {
                Directory.CreateDirectory(artifacts);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = window.CaptureRenderedFrame();
                frame!.Save(Path.Combine(artifacts, "sentences-900-深色.png"));
            }
            window.Width = 1240;
            await Flush(); window.UpdateLayout();
            Assert.Equal(360, workspace.FindControl<Grid>("MediaColumns")!.ColumnDefinitions[0].ActualWidth);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(900, 608, "深色")]
    [InlineData(1240, 828, "浅色")]
    public async Task WorkspaceShowsThreeNormalCueRowsAndPersistentSingleMediaControls(int width, int height, string theme)
    {
        using var fixture = new Fixture(); fixture.Jobs.SourceCues = Enumerable.Range(1, 8).Select(i => new SubtitleCue($"c{i}", TimeSpan.FromSeconds(i * 5), TimeSpan.FromSeconds(i * 5 + 4), "This is a normal subtitle with several words.", null)).ToArray();
        await using var model = fixture.Model(); await model.InitializeCommand.ExecuteAsync(null);
        await model.AddMediaPathsAsync(await Media(fixture, "一个很长的中文媒体名称.mp4", "two.mp4")); await Process(model, "Complete");
        model.Settings.Theme = theme; model.ShowWorkspaceCommand.Execute(null);
        var window = new MainWindow { DataContext = model, Width = width, Height = height, MinHeight = 0 };
        window.Show(); await Flush(); window.UpdateLayout();
        try
        {
            var workspace = window.FindControl<WorkspaceView>("WorkspacePage")!;
            var results = workspace.FindControl<WorkspaceResultsView>("Results")!;
            var list = results.FindControl<ListBox>("CueList")!;
            Assert.True(workspace.FindControl<Button>("ProjectSettingsButton")!.IsEffectivelyVisible);
            Assert.True(list.IsEffectivelyVisible); Assert.True(list.ItemCount >= 3);
            model.Workspace.Selection.Select(0);
            model.Workspace.Selection.Select(1);
            await Flush(); window.UpdateLayout();
            Assert.Equal("已选 2 条", results.FindControl<TextBlock>("CueSelectionSummary")!.Text);
            Assert.True(model.Workspace.CanRetranslateSelected);
            model.Workspace.Selection.Clear();
            await Flush(); window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2); using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
            var artifacts = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
            if (artifacts is not null) { Directory.CreateDirectory(artifacts); frame!.Save(Path.Combine(artifacts, $"workspace-new-{width}-{theme}.png")); }
            Assert.True(list.ContainerFromIndex(2)!.TranslatePoint(default, list)!.Value.Y + list.ContainerFromIndex(2)!.Bounds.Height <= list.Bounds.Height, $"第三行未完整显示：列表高 {list.Bounds.Height}，第三行 {list.ContainerFromIndex(2)!.TranslatePoint(default, list)!.Value.Y} + {list.ContainerFromIndex(2)!.Bounds.Height}");

        }
        finally { window.Close(); }
    }
}
