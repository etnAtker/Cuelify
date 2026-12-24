using System.Text.RegularExpressions;
using Cuelify.Core.Projects;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Desktop.Services;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Infrastructure.Translation;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class CachedSentenceFactAttribute : FactAttribute
{
    public CachedSentenceFactAttribute()
    {
        if (new[] { "CUELIFY_SENTENCE_TASK", "CUELIFY_SENTENCE_ARTIFACTS" }
            .Any(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
            Skip = "需显式指定已有项目任务和独立产物目录；只读取缓存，不调用 ASR 或翻译。";
    }
}

public sealed class ProgramSentenceReplayTests
{
    [CachedSentenceFact]
    public async Task ProductionProgramSegmentationReplaysCachedWordsWithoutChangingProjectResults()
    {
        var taskPath = Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_SENTENCE_TASK")!);
        var media = Path.GetDirectoryName(taskPath)!;
        var output = Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable("CUELIFY_SENTENCE_ARTIFACTS")!), "replay-" + Guid.NewGuid().ToString("N"));
        Assert.False(output.StartsWith(media + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        var taskHash = await AtomicFile.HashFileAsync(taskPath, default);
        var mediaDirectory = new DirectoryInfo(media);
        var project = mediaDirectory.Parent!.Parent!;
        var store = new ProjectStore(project.Parent!.Parent!.FullName);
        var task = await store.ReadTaskAsync(project.Name, mediaDirectory.Name);
        var settings = ConfigurationStore.ReadSnapshot(task.Subtitles.Settings) ?? throw new InvalidDataException("分句快照缺失。");
        Assert.Equal(SegmentationMethod.Program, settings.GetPipeline().Method);
        string SourcePath(string relative)
        {
            var path = Path.GetFullPath(Path.Combine(media, relative));
            Assert.StartsWith(media + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
            return path;
        }
        var sourcePaths = new Dictionary<string, string> { ["Task"] = taskPath, ["Asr"] = SourcePath(task.Subtitles.InputResultPath),
            ["Subtitles"] = SourcePath(task.Subtitles.ResultPath) };
        foreach (var stage in new[] { TaskStage.Chunking, TaskStage.Translation })
            if (task.Stage(stage).ResultPath.Length > 0) sourcePaths[stage.ToString()] = SourcePath(task.Stage(stage).ResultPath);
        var sourceHashes = new Dictionary<string, string>();
        foreach (var (key, path) in sourcePaths) sourceHashes[key] = await AtomicFile.HashFileAsync(path, default);
        Assert.Equal(taskHash, sourceHashes["Task"]);
        var asr = await AtomicFile.ReadJsonAsync<TranscriptionResult>(sourcePaths["Asr"], default) ?? throw new InvalidDataException("识别词缓存缺失。");
        var existing = await AtomicFile.ReadJsonAsync<SubtitlePipelineResult>(sourcePaths["Subtitles"], default) ?? throw new InvalidDataException("原分句结果缺失。");
        var originalWords = asr.Words.ToArray();
        await using var jobs = new DesktopJobService();
        var result = await jobs.GenerateStageAsync(asr, settings, "", output, false, null, new Progress<TranslationProgress>(), default);
        Assert.Equal(0, result.EngineCalls); result.ValidateSource(asr.Words.Count);
        Assert.Equal(originalWords, asr.Words);
        static string WithoutWhitespace(string text) => Regex.Replace(text, @"\s", "");
        Assert.Equal(WithoutWhitespace(string.Concat(asr.Words.Select(w => w.Text))), WithoutWhitespace(string.Concat(result.Cues.Select(c => c.SourceText))));
        for (var i = 0; i < result.Cues.Count; i++)
        {
            var range = result.Ranges[i]; var cue = result.Cues[i];
            Assert.Equal(asr.Words[range.First].Start, cue.Start);
            Assert.True(cue.End >= asr.Words.Skip(range.First).Take(range.Last - range.First + 1).Max(w => w.End));
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("CUELIFY_SENTENCE_EXPECTED_COUNT"), out var expected))
            Assert.Equal(expected, result.Cues.Count);
        var overlapCount = result.Cues.Zip(result.Cues.Skip(1)).Count(pair => pair.Second.Start < pair.First.End);
        var srt = SrtSerializer.SerializeSource(result.Cues);
        await AtomicFile.WriteJsonAsync(Path.Combine(output, "result.json"), result, default);
        await AtomicFile.WriteTextAsync(Path.Combine(output, "source.srt"), srt, true, default);
        foreach (var (key, path) in sourcePaths) Assert.Equal(sourceHashes[key], await AtomicFile.HashFileAsync(path, default));
        var evidence = new { Mode = "Production DesktopJobService program segmentation; recorded ASR words, no new inference",
            SourceAsrVersion = task.Subtitles.UpstreamVersionId, OriginalSegmentationVersion = task.Subtitles.Version,
            Words = asr.Words.Count, OldCues = existing.Cues.Count, NewCues = result.Cues.Count, OverlappingAdjacentCues = overlapCount,
            OriginalWordsUnchanged = true, TextMatchesSourceIgnoringDisplayWhitespace = true, ContinuousRangesValidated = true,
            SrtSerialized = true, OriginalFilesUnchanged = true, SourceHashes = sourceHashes,
            NewAsrRequests = 0, NewModelRequests = result.EngineCalls, NewTranslationRequests = 0 };
        await AtomicFile.WriteJsonAsync(Path.Combine(output, "evidence.json"), System.Text.Json.JsonSerializer.SerializeToElement(evidence), default);
        Console.WriteLine($"Words={asr.Words.Count}, old cues={existing.Cues.Count}, new cues={result.Cues.Count}, output={output}");
    }
}
