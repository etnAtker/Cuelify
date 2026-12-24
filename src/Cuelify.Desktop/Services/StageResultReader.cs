using Cuelify.Core.Projects;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Core.Translation;

namespace Cuelify.Desktop.Services;

internal static class StageResultReader
{
    public static async Task CheckAsync(ProjectStore store, string projectId, MediaTaskDocument task, TaskStage kind, CancellationToken token)
    {
        var stage = task.Stage(kind);
        object? result = kind switch
        {
            TaskStage.Chunking => await ReadAsync<ChunkingResult>(store, projectId, task, stage, token),
            TaskStage.Asr => await ReadAsync<TranscriptionResult>(store, projectId, task, stage, token),
            TaskStage.Subtitles => await ReadAsync<SubtitlePipelineResult>(store, projectId, task, stage, token),
            _ => await ReadAsync<TranslationResult>(store, projectId, task, stage, token)
        };
        if (result is null) throw new InvalidDataException(stage.Error);
        if (stage.NeedsUpdate) throw new InvalidDataException("步骤已过期，请重新执行。");
    }

    public static async Task<T?> ReadAsync<T>(ProjectStore store, string projectId, MediaTaskDocument task,
        StageRecord stage, CancellationToken token = default) where T : class
    {
        try
        {
            var result = stage.ResultPath.Length == 0 ? null :
                await store.ReadResultAsync<T>(projectId, task.Id, stage.ResultPath, token);
            if (stage.State != ProcessingState.Completed) return result;
            if (result is null) throw new InvalidDataException("阶段结果文件缺失，请恢复或重新执行本步骤。");
            var identity = result switch
            {
                ChunkingResult { Files: not null } chunks => chunks.Identity,
                TranscriptionResult { Words: not null } words => AtomicFile.HashWords(words.Words, words.Duration),
                SubtitlePipelineResult { Cues: not null, Ranges: not null } sub => AtomicFile.HashCues(sub.Cues, sub.Ranges),
                TranslationResult { Cues: not null, Ranges: not null, FailedIds: not null, IsComplete: true } translation =>
                    AtomicFile.HashCues(translation.Cues, translation.Ranges),
                _ => throw new InvalidDataException("步骤结果不完整，请恢复文件或重新执行该步骤。")
            };
            if (identity != stage.OutputIdentity)
                throw new InvalidDataException("步骤结果内容已改变，请恢复文件或重新执行该步骤。");
            if (stage.ResultUnavailable) stage.Error = "";
            stage.ResultUnavailable = false;
            return result;
        }
        catch (InvalidDataException error)
        { stage.ResultUnavailable = true; stage.Error = error.Message; return null; }
    }
}
