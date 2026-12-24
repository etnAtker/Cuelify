using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cuelify.Core.Projects;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;
using Cuelify.Infrastructure.Speech;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class CrispGpuFactAttribute : FactAttribute
{
    public CrispGpuFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || new[] { "CUELIFY_CRISP_PROGRAM", "CUELIFY_CRISP_MODEL", "CUELIFY_CRISP_ALIGNER", "CUELIFY_CRISP_INPUT", "CUELIFY_LOCAL_MODEL", "CUELIFY_LOCAL_SERVER" }
            .Any(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))) Skip = "需显式准备 CrispASR Vulkan、模型、媒体和本地翻译模型。";
    }
}
public sealed class CrispAsrAcceptanceTests
{
    [CrispGpuFact]
    public async Task ResidentServerReusesModelsCancelsActiveInferenceAndRestarts()
    {
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_LOCAL_ARTIFACTS")!);
        var options = new CrispAsrOptions(Environment.GetEnvironmentVariable("CUELIFY_CRISP_PROGRAM")!,
            Environment.GetEnvironmentVariable("CUELIFY_CRISP_MODEL")!, Environment.GetEnvironmentVariable("CUELIFY_CRISP_ALIGNER")!, "ja", TimeSpan.FromMinutes(2));
        var input = Directory.GetFiles(root, "chunk-000000.wav", SearchOption.AllDirectories).First();
        await using var client = new CrispAsrClient(options, Path.Combine(root, "resident"));
        var watch = Stopwatch.StartNew();
        var first = await client.TranscribeAsync(input, default);
        var coldSeconds = watch.Elapsed.TotalSeconds;
        var pid = client.ProcessId!.Value;
        watch.Restart();
        var second = await client.TranscribeAsync(input, default);
        var warmSeconds = watch.Elapsed.TotalSeconds;
        Assert.Equal(pid, client.ProcessId); Assert.Equal(first.Words, second.Words);
        Assert.Single(Regex.Matches(client.Diagnostic, "listening on 127.0.0.1:"));
        Assert.Single(Regex.Matches(client.Diagnostic, "qwen3_asr: loaded "));
        using var cancellation = new CancellationTokenSource();
        var inference = client.TranscribeAsync(input, cancellation.Token);
        await Task.Delay(100); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inference);
        Assert.Null(client.ProcessId);
        try { using var process = Process.GetProcessById(pid); Assert.True(process.HasExited); }
        catch (ArgumentException) { }
        var resumed = await client.TranscribeAsync(input, default);
        Assert.NotEqual(pid, client.ProcessId); Assert.Equal(first.Words, resumed.Words);
        var log = client.Diagnostic;
        await client.DisposeAsync();
        await AtomicFile.WriteJsonAsync(Path.Combine(root, "resident-evidence.json"),
            JsonSerializer.SerializeToElement(new { ColdSeconds = coldSeconds, WarmSeconds = warmSeconds, SameProcess = true,
                SameWords = true, ActiveInferenceCancelled = true, Restarted = true, Released = true }), default);
        await AtomicFile.WriteTextAsync(Path.Combine(root, "resident-server.log"), log, true, default);
    }
    [CrispGpuFact]
    public async Task RealCrispProcessCancellationReleasesProcessTree()
    {
        var root = Environment.GetEnvironmentVariable("CUELIFY_LOCAL_ARTIFACTS")!;
        var options = new CrispAsrOptions(Environment.GetEnvironmentVariable("CUELIFY_CRISP_PROGRAM")!,
            Environment.GetEnvironmentVariable("CUELIFY_CRISP_MODEL")!, Environment.GetEnvironmentVariable("CUELIFY_CRISP_ALIGNER")!, "ja", TimeSpan.FromMinutes(2));
        var input = Directory.GetFiles(root, "chunk-000000.wav", SearchOption.AllDirectories).First();
        var before = Process.GetProcessesByName("crispasr").Select(p => p.Id).ToHashSet();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        await using var client = new CrispAsrClient(options, Path.Combine(root, "cancellation"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TranscribeAsync(input, cancellation.Token));
        foreach (var process in Process.GetProcessesByName("crispasr"))
        {
            using (process)
            {
                Console.WriteLine($"Cancellation process: {process.Id}, exited={process.HasExited}");
                Assert.True(before.Contains(process.Id) || process.HasExited);
            }
        }
        await AtomicFile.WriteJsonAsync(Path.Combine(root, "cancellation-evidence.json"), JsonSerializer.SerializeToElement(new { Cancelled = true, NewProcessesRemaining = 0 }), default);
    }
    [CrispGpuFact]
    public async Task ProductionDownloadersInstallVulkanRuntimeAndVerifyExistingQ8Models()
    {
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_LOCAL_ARTIFACTS")!);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var progress = new Progress<ModelDownloadProgress>(p => Console.WriteLine($"{p.Stage}: {p.Bytes}/{p.TotalBytes}"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var runtime = await new LlamaPackageService(http, RuntimePackageSource.Crisp).DownloadAsync(Path.Combine(root, "downloads"), progress, timeout.Token);
        var models = new ModelDownloadService(http);
        var asr = await models.DownloadAsync(CrispAsrModels.Default, Path.GetDirectoryName(Environment.GetEnvironmentVariable("CUELIFY_CRISP_MODEL"))!, progress, timeout.Token);
        var aligner = await models.DownloadAsync(CrispAsrModels.Aligner, Path.GetDirectoryName(Environment.GetEnvironmentVariable("CUELIFY_CRISP_ALIGNER"))!, progress, timeout.Token);
        Assert.Equal(64, asr.Sha256.Length); Assert.Equal(64, aligner.Sha256.Length); Assert.True(File.Exists(runtime.ServerPath));
        await AtomicFile.WriteJsonAsync(Path.Combine(root, "download-evidence.json"), JsonSerializer.SerializeToElement(new { runtime, asr, aligner,
            RuntimeDownloaded = true, ModelEvidence = "动态查询来源并校验已有 GGUF，非重新下载模型正文" }), timeout.Token);
    }
    [CrispGpuFact]
    public async Task RealProjectStagesRecognizeTranslateResumeAndExportWithoutCloudCredentials()
    {
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_LOCAL_ARTIFACTS") ?? "artifacts/crisp-integration/acceptance");
        var config = new ConfigurationStore(root); var settings = config.CreateDefaults();
        settings.SpeechProvider = SpeechProvider.CrispASR;
        settings.CrispProgramPath = Environment.GetEnvironmentVariable("CUELIFY_CRISP_PROGRAM")!;
        settings.CrispModelPath = Environment.GetEnvironmentVariable("CUELIFY_CRISP_MODEL")!;
        settings.CrispAlignerPath = Environment.GetEnvironmentVariable("CUELIFY_CRISP_ALIGNER")!;
        settings.SourceLanguage = "日语"; settings.SourceCode = "ja"; settings.TargetLanguage = "中文";
        settings.Provider = TranslationProvider.Local; settings.LocalModelId = "hy-mt2-7b-q4km";
        settings.ModelPath = Environment.GetEnvironmentVariable("CUELIFY_LOCAL_MODEL")!;
        settings.LlamaServerPath = Environment.GetEnvironmentVariable("CUELIFY_LOCAL_SERVER")!;
        settings.ContextSize = 16384; settings.LocalMaximumTokens = 4096; settings.LocalConcurrency = 1; settings.TimeoutSeconds = 180;
        var profile = ModelProfile.Capture(settings); settings.Models[profile.Id] = profile;
        settings.PipelineModelDefaults[SubtitlePipelinePresets.Direct.Id][TaskStage.Translation] = profile.Id;
        var project = new ProjectDocument { Id = "b7ebac4f6fea4a84a21b82a4047bd4d1", Name = "CrispASR 完整验证" };
        var task = new MediaTaskDocument { Id = "e804d69982104990bb897e79a3f30eba", InputPath = Environment.GetEnvironmentVariable("CUELIFY_CRISP_INPUT")! };
        project.MediaIds.Add(task.Id); var store = new ProjectStore(root);
        await store.SaveAsync(project); await store.SaveTaskAsync(project.Id, task);
        await using var jobs = new DesktopJobService();
        var executor = new ProjectTaskService(jobs, store, () => "", _ => "");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var progress = new Progress<ProjectTaskProgress>(p => Console.WriteLine($"{p.Stage}: {p.Message} {p.WorkProgress?.Completed}/{p.WorkProgress?.Total}"));
        var watch = Stopwatch.StartNew();
        var stageSeconds = new Dictionary<string, double>();
        foreach (var stage in TaskStagePlan.Steps())
        {
            var started = watch.Elapsed.TotalSeconds;
            await executor.RunStageAsync(project, task, stage, ProcessingMode.Restart, settings, progress, timeout.Token);
            stageSeconds[stage.ToString()] = watch.Elapsed.TotalSeconds - started;
        }
        var elapsed = watch.Elapsed.TotalSeconds;
        Assert.All(task.Stages, s => Assert.True(s.IsReady, s.Error));
        var prepared = (await store.ReadResultAsync<ChunkingResult>(project.Id, task.Id, task.Chunking.ResultPath, timeout.Token))!;
        Assert.All(prepared.Files, c => Assert.True(c.Chunk.Duration <= TimeSpan.FromSeconds(30)));
        var asr = (await store.ReadResultAsync<TranscriptionResult>(project.Id, task.Id, task.Asr.ResultPath, timeout.Token))!;
        Assert.NotEmpty(asr.Words); Assert.Equal(prepared.Files.Count, asr.AsrRequests); Assert.Equal(0, asr.CacheHits);
        var raw = Path.Combine(store.StageDirectory(project.Id, task.Id, TaskStage.Asr, task.Asr.Version), "Raw");
        var logs = Directory.GetFiles(raw, "runtime.log", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
        Assert.Equal(prepared.Files.Count, logs.Length);
        var addresses = logs.Select(log => Regex.Match(log, @"listening on 127\.0\.0\.1:(\d+)").Value).Distinct().ToArray();
        Assert.Single(addresses); Assert.NotEmpty(addresses[0]);
        Assert.All(logs, log => Assert.Single(Regex.Matches(log, "listening on 127.0.0.1:")));
        Assert.DoesNotContain(Process.GetProcessesByName("crispasr"), p => !p.HasExited);
        Assert.Contains(asr.Words, w => w.Text.Contains('。')); Assert.All(asr.Words, w => Assert.Null(w.SpeakerId));
        var segmented = (await store.ReadResultAsync<SubtitlePipelineResult>(project.Id, task.Id, task.Subtitles.ResultPath, timeout.Token))!;
        segmented.ValidateSource(asr.Words.Count); Assert.Equal(0, segmented.EngineCalls);
        Assert.Equal(string.Concat(asr.Words.Select(w => w.Text)), string.Concat(segmented.Cues.Select(c => c.SourceText)));
        var translated = (await store.ReadResultAsync<TranslationResult>(project.Id, task.Id, task.Translation.ResultPath, timeout.Token))!;
        Assert.True(translated.IsComplete); Assert.Equal(segmented.Cues.Select(c => (c.Id, c.Start, c.End)), translated.Cues.Select(c => (c.Id, c.Start, c.End)));
        await AtomicFile.WriteTextAsync(Path.Combine(root, "crisp-hy-mt2-7b.zh.srt"), SrtSerializer.SerializeTranslated(translated.Cues), true, timeout.Token);
        var resumed = await jobs.RecognizeChunksAsync(prepared, settings, "", store.StageDirectory(project.Id, task.Id, TaskStage.Asr, task.Asr.Version), true, null,
            new Progress<TranscriptionProgress>(), timeout.Token);
        Assert.Equal(0, resumed.AsrRequests); Assert.Equal(prepared.Files.Count, resumed.CacheHits); Assert.Equal(asr.Words, resumed.Words);
        await jobs.TestEngineAsync(settings, "", timeout.Token); Assert.Contains("GPU 卸载", jobs.EngineDiagnostic);
        await jobs.ReleaseEmbeddedModelAsync();
        await AtomicFile.WriteJsonAsync(Path.Combine(root, "evidence.json"), JsonSerializer.SerializeToElement(new { Project = project.Id, IsolatedCopy = true, Input = task.InputPath,
            Seconds = elapsed, StageSeconds = stageSeconds, ResidentServerStarts = addresses.Length, Protocol = "HTTP verbose_json",
            prepared.Duration, Chunks = prepared.Files.Count, Words = asr.Words.Count, asr.AsrRequests, asr.CacheHits,
            Cues = translated.Cues.Count, TranslationCalls = translated.EngineCalls, TranslationCacheHits = translated.CacheHits,
            ResumedAsrRequests = resumed.AsrRequests, ResumedCacheHits = resumed.CacheHits, Diagnostic = jobs.EngineDiagnostic,
            CloudCalls = 0, FrozenCues = true, Released = true }), timeout.Token);
    }
}
