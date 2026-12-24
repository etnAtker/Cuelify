using System.Text.Json;
using Cuelify.Core.Projects;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class TrimCompatibilityTests
{
    [Fact]
    public void CacheIdentitiesMatchPreviousRelease()
    {
        // 由改造前的发行程序集生成。固定路径，避免将本机目录带进签名。
        var settings = new AppSettings
        {
            AsrModel = "scribe_v2", CloudModel = "翻译 \"version\"", FfmpegPath = "ffmpeg", VadPath = "vad", TargetStyle = "精简 & 清晰"
        };
        Assert.Equal("cloud:5239ab2cba6c3c49a48acc2e083e599ca6a49cd8eb28230179c86b370eae0556", settings.ModelKey());
        Assert.Equal("2dda268103267ac5976cde796b2894b76d1c8b5fe9e101729fdcadc67aa9ff92", Identity(TaskStage.Chunking));
        Assert.Equal("ff4513416736d93f328525eb35ca854c2f3080a1738425aadced9501430e446c", Identity(TaskStage.Asr));
        Assert.Equal("e43390404323aa2d0263d0835520dd9666211633d795eef16d5ad1a72eea8b99", Identity(TaskStage.Subtitles));
        Assert.Equal("3be76751ddc10375b1ea90468c55863826f0583d7792359a7b9e553bfd21dd2f", Identity(TaskStage.Translation));

        string Identity(TaskStage stage) => ProjectTaskService.ConfigurationIdentity(stage, settings);
    }

    [Fact]
    public async Task SettingsAndModelParametersSurviveRoundTrip()
    {
        using var fixture = new Fixture();
        var settings = fixture.Store.CreateDefaults();
        settings.FfmpegPath = @"D:\工具\ffmpeg.exe";
        settings.Temperature = "0.25";
        settings.ThinkingEnabled = true;
        settings.TimeoutSeconds = 96;
        settings.Theme = "深色";
        await fixture.Store.SaveAsync(settings, []);
        var loaded = Assert.IsType<AppSettings>(await fixture.Store.LoadAsync());
        Assert.Equal(settings.FfmpegPath, loaded.FfmpegPath);
        Assert.Equal(settings.Theme, loaded.Theme);
        var target = new AppSettings();
        loaded.Models[settings.ModelKey()].Apply(target);
        Assert.Equal(settings.Temperature, target.Temperature);
        Assert.True(target.ThinkingEnabled);
        Assert.Equal(96, target.TimeoutSeconds);
    }

    [Fact]
    public void PartialSnapshotPreservesMissingDefaultsAndExplicitZeroes()
    {
        using var snapshot = JsonDocument.Parse("""
            {"TaskPipelineId":"snapshot:old","PipelineLibrary":{"snapshot:old":{
                "Name":"旧管线","Id":"snapshot:old","Method":0,"BeforeCues":0,
                "Translation":{"Name":"旧模板","SystemTemplate":"系统","UserTemplate":"翻译","BatchTranslation":true}
            }}}
            """);
        var settings = Assert.IsType<AppSettings>(ConfigurationStore.ReadSnapshot(snapshot.RootElement));
        var pipeline = settings.GetPipeline();
        Assert.True(settings.OptimizeRetryRequests);
        Assert.Equal(0, pipeline.BeforeCues);
        Assert.Equal(2, pipeline.AfterCues);
        Assert.NotNull(pipeline.Segmentation.Parameters);
        Assert.NotNull(pipeline.Translation.Parameters);
        Assert.Equal(12, pipeline.Translation.BatchSize);
        ConfigurationStore.ValidateSecrets(settings, ["unrelated-fixture"]);
    }
}
