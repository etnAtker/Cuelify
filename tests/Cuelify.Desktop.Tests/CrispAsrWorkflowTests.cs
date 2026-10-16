using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Cuelify.Core.Projects;
using Cuelify.Desktop.Services;
using Cuelify.Desktop.Views;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class CrispAsrWorkflowTests
{
    [Fact]
    public void SnapshotsAndChunkPlannerReuseExistingStructuresAndIsolateRecognition()
    {
        var settings = new ConfigurationStore().CreateDefaults();
        Assert.Equal(TimeSpan.FromSeconds(180), settings.RecognitionChunks().TargetDuration);
        var before = ProjectTaskService.ConfigurationIdentity(TaskStage.Subtitles, settings);
        settings.SpeechProvider = SpeechProvider.CrispASR;
        Assert.Equal(TimeSpan.FromSeconds(30), settings.RecognitionChunks().MaximumDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(settings.OverlapMs), settings.RecognitionChunks().ForcedOverlap);
        Assert.Equal(before, ProjectTaskService.ConfigurationIdentity(TaskStage.Subtitles, settings));
        var snapshot = ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(TaskStage.Asr, settings))!;
        Assert.Equal(SpeechProvider.CrispASR, snapshot.SpeechProvider); Assert.Equal(settings.CrispAlignerPath, snapshot.CrispAlignerPath);
        Assert.DoesNotContain("LlamaServerPath", StageSettingsSnapshot.Capture(TaskStage.Asr, settings).GetRawText());
        Assert.Equal(SpeechProvider.CrispASR, ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(TaskStage.Chunking, settings))!.SpeechProvider);
        settings.SourceLanguage = "日语"; settings.SourceCode = "jpn"; Assert.Equal("ja", settings.CrispOptions().LanguageCode);
    }
    [AvaloniaTheory]
    [InlineData(1240, 860, "浅色")]
    [InlineData(900, 640, "深色")]
    public async Task LocalSpeechUsesModelSelectorAndDoesNotRequireCredentials(int width, int height, string theme)
    {
        using var fixture = new Fixture(); await using var model = fixture.Model();
        await model.InitializeCommand.ExecuteAsync(null);
        await model.LockCredentialsCommand.ExecuteAsync(null);
        Assert.False(model.IsUnlocked);
        model.SpeechProviderIndex = 1; model.ProviderIndex = 2; model.Settings.Theme = theme;
        await model.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Equal("llama.cpp", model.ProviderNames[2]); Assert.True(model.IsCrispAsr);
        Assert.Equal("", model.TaskCredentialHint);
        var loaded = (await fixture.Store.LoadAsync())!;
        Assert.Equal(SpeechProvider.CrispASR, loaded.SpeechProvider);
        model.ShowSettingsCommand.Execute(null); model.SettingsSectionIndex = 0;
        var window = new MainWindow { DataContext = model, Width = width, Height = height }; window.Show();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
        var root = Environment.GetEnvironmentVariable("CUELIFY_UI_ARTIFACTS");
        if (!string.IsNullOrWhiteSpace(root)) { Directory.CreateDirectory(root); frame!.Save(Path.Combine(root, $"crisp-settings-{width}-{theme}.png")); }
        model.SpeechProviderIndex = 0; Assert.False(model.IsCrispAsr);
        window.Close();
    }
}
