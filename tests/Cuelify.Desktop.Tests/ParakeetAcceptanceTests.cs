using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cuelify.Core.Projects;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class ParakeetGpuFactAttribute : FactAttribute
{
    public ParakeetGpuFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || new[] { "CUELIFY_PARAKEET_PROGRAM", "CUELIFY_PARAKEET_MODEL", "CUELIFY_PARAKEET_CHUNKS", "CUELIFY_PARAKEET_ARTIFACTS", "CUELIFY_PARAKEET_INDICES" }
            .Any(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
            Skip = "需显式准备 Parakeet 日语 Q8、CrispASR Vulkan、缓存 WAV 分片和独立产物目录。";
    }
}

public sealed class ParakeetAcceptanceTests
{
    [ParakeetGpuFact]
    public async Task NativeCancellationStopsOwnedServerAndFollowingRequestRestarts()
    {
        var root = Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_ARTIFACTS")!), "cancellation-" + Guid.NewGuid().ToString("N"));
        var settings = new ConfigurationStore(root).CreateDefaults();
        settings.SpeechProvider = SpeechProvider.CrispASR; settings.CrispModelId = CrispAsrModels.Parakeet.Id;
        settings.CrispModelPath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_MODEL")!;
        settings.CrispProgramPath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_PROGRAM")!;
        settings.VadPath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_VAD") ?? settings.VadPath;
        var original = (await AtomicFile.ReadJsonAsync<ChunkingResult>(Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_CHUNKS")!, default))!;
        var index = int.Parse(Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_INDICES")!.Split(',')[0]);
        var source = original.Files.Single(f => f.Chunk.Index == index);
        await using var jobs = new DesktopJobService();
        var prepared = await jobs.PrepareChunksAsync(source.Path, settings, Path.Combine(root, "prepared"), false, new Progress<TranscriptionProgress>(), default);
        var input = prepared.Files[0].Path;
        await using var client = new CrispAsrClient(settings.CrispOptions(), Path.Combine(root, "raw"));
        var first = await client.TranscribeAsync(input, default); var firstPid = client.ProcessId!.Value;
        var warm = await client.TranscribeAsync(input, default);
        Assert.Equal(firstPid, client.ProcessId); Assert.Equal(first.Words, warm.Words);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TranscribeAsync(input, cancellation.Token));
        Assert.Null(client.ProcessId);
        try { using var process = Process.GetProcessById(firstPid); Assert.True(process.HasExited); }
        catch (ArgumentException) { }
        var resumed = await client.TranscribeAsync(input, default);
        Assert.NotEqual(firstPid, client.ProcessId); Assert.Equal(first.Words, resumed.Words);
        var lastPid = client.ProcessId!.Value; var log = client.Diagnostic;
        await client.DisposeAsync();
        try { using var process = Process.GetProcessById(lastPid); Assert.True(process.HasExited); }
        catch (ArgumentException) { }
        await AtomicFile.WriteTextAsync(Path.Combine(root, "runtime.log"), log, true, default);
        await AtomicFile.WriteJsonAsync(Path.Combine(root, "evidence.json"), JsonSerializer.SerializeToElement(new { SamePidAcrossWarmCalls = true, SameWords = true,
            Cancelled = true, OriginalProcessExited = true, Restarted = true, Released = true }), default);
    }

    [ParakeetGpuFact]
    public async Task ProductionStagesRecognizeCachedSamplesAndSegmentNativeOverlappingWords()
    {
        var root = Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_ARTIFACTS")!), "stages-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationStore(root); var settings = config.CreateDefaults();
        settings.SpeechProvider = SpeechProvider.CrispASR; settings.CrispModelId = CrispAsrModels.Parakeet.Id;
        settings.CrispModelPath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_MODEL")!;
        settings.CrispProgramPath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_PROGRAM")!;
        settings.SourceLanguage = "日语"; settings.SourceCode = "ja"; settings.AlwaysChunk = true;
        settings.VadPath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_VAD") ?? settings.VadPath;
        Assert.Empty(settings.CrispOptions().AlignerPath);
        var sourcePath = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_CHUNKS")!;
        var sourceHash = await AtomicFile.HashFileAsync(sourcePath, default);
        var originals = await AtomicFile.ReadJsonAsync<ChunkingResult>(sourcePath, default) ?? throw new InvalidDataException("缓存分片清单缺失。");
        var indices = Environment.GetEnvironmentVariable("CUELIFY_PARAKEET_INDICES")!.Split(',').Select(int.Parse).ToHashSet();
        var store = new ProjectStore(root); var project = new ProjectDocument { Name = "Parakeet 正式流程验证" };
        await using var jobs = new DesktopJobService();
        var executor = new ProjectTaskService(jobs, store, () => "", _ => "");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var progress = new Progress<ProjectTaskProgress>(); var cases = new List<object>();
        var resumedRequests = 0; var resumedHits = 0;
        foreach (var original in originals.Files.Where(f => indices.Contains(f.Chunk.Index)).OrderBy(f => f.Chunk.Index))
        {
            Assert.True(await ChunkingPipeline.ValidAsync(original, timeout.Token));
            var task = new MediaTaskDocument { InputPath = original.Path };
            project.MediaIds.Add(task.Id); await store.SaveAsync(project, timeout.Token); await store.SaveTaskAsync(project.Id, task, timeout.Token);
            var watch = Stopwatch.StartNew();
            await executor.RunStageAsync(project, task, TaskStage.Chunking, ProcessingMode.Restart, settings, progress, timeout.Token);
            var prepSeconds = watch.Elapsed.TotalSeconds; watch.Restart();
            await executor.RunStageAsync(project, task, TaskStage.Asr, ProcessingMode.Restart, settings, progress, timeout.Token);
            var asrSeconds = watch.Elapsed.TotalSeconds;
            await executor.RunStageAsync(project, task, TaskStage.Subtitles, ProcessingMode.Restart, settings, progress, timeout.Token);
            Assert.All(new[] { task.Chunking, task.Asr, task.Subtitles }, s => Assert.True(s.IsReady, s.Error));
            var chunks = (await store.ReadResultAsync<ChunkingResult>(project.Id, task.Id, task.Chunking.ResultPath, timeout.Token))!;
            Assert.All(chunks.Files, f => Assert.True(f.Chunk.Duration <= TimeSpan.FromSeconds(12)));
            var asr = (await store.ReadResultAsync<TranscriptionResult>(project.Id, task.Id, task.Asr.ResultPath, timeout.Token))!;
            var segmented = (await store.ReadResultAsync<SubtitlePipelineResult>(project.Id, task.Id, task.Subtitles.ResultPath, timeout.Token))!;
            Assert.Equal(chunks.Files.Count, asr.AsrRequests); Assert.Equal(0, asr.CacheHits);
            segmented.ValidateSource(asr.Words.Count);
            Assert.Equal(0, segmented.EngineCalls);
            var directory = store.StageDirectory(project.Id, task.Id, TaskStage.Asr, task.Asr.Version);
            var logs = Directory.GetFiles(Path.Combine(directory, "Raw"), "runtime.log", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
            Assert.Equal(chunks.Files.Count, logs.Length);
            Assert.All(logs, log => { Assert.Contains("using preferred GPU backend: Vulkan", log); Assert.Contains("backend 'parakeet' loaded", log); Assert.DoesNotContain("qwen3_asr: loaded", log); });
            Assert.Single(logs.Select(log => Regex.Match(log, @"listening on 127\.0\.0\.1:(\d+)").Value).Distinct());
            var saved = ConfigurationStore.ReadSnapshot(task.Asr.Settings)!;
            saved.CrispAlignerPath = "missing-unused-aligner.gguf";
            var resumed = await jobs.RecognizeChunksAsync(chunks, saved, "", directory, true, null, new Progress<TranscriptionProgress>(), timeout.Token);
            Assert.Equal(0, resumed.AsrRequests); Assert.Equal(chunks.Files.Count, resumed.CacheHits); Assert.Equal(asr.Words, resumed.Words);
            resumedRequests += resumed.AsrRequests; resumedHits += resumed.CacheHits;
            var srt = Path.Combine(store.StageDirectory(project.Id, task.Id, TaskStage.Subtitles, task.Subtitles.Version), "source.ja.srt");
            await AtomicFile.WriteTextAsync(srt, SrtSerializer.SerializeSource(segmented.Cues), true, timeout.Token);
            var row = new { Index = original.Chunk.Index, task.Id, OriginalSeconds = original.Chunk.Duration.TotalSeconds, PrepSeconds = prepSeconds,
                AsrSeconds = asrSeconds, Subchunks = chunks.Files.Count, asr.AsrRequests, asr.CacheHits, Words = asr.Words.Count, Cues = segmented.Cues.Count, SourceSrt = srt };
            cases.Add(row); Console.WriteLine(JsonSerializer.Serialize(row));
        }
        Assert.Equal(indices.Count, cases.Count);
        await AtomicFile.WriteJsonAsync(Path.Combine(root, "evidence.json"), JsonSerializer.SerializeToElement(new { Mode = "Production ProjectTaskService + DesktopJobService; real Vulkan inference",
            Model = settings.CrispModelId, Aligner = (string?)null, Cases = cases, ResumedRequests = resumedRequests, ResumedCacheHits = resumedHits,
            SourceManifestUnchanged = sourceHash == await AtomicFile.HashFileAsync(sourcePath, timeout.Token), CloudCalls = 0 }), timeout.Token);
    }
}
