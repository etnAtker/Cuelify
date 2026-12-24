using System.Runtime.ExceptionServices;
using Cuelify.Core.Projects;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Transcription;
using Cuelify.Infrastructure.Translation;

namespace Cuelify.Desktop.Services;

public sealed record ProjectTaskProgress(TaskStage Stage, string Message, IReadOnlyList<SubtitleCue>? Cues = null,
    IReadOnlyList<string>? FailedIds = null, IReadOnlyList<string>? CueIds = null)
{
    public StageWorkProgress? WorkProgress { get; init; }
}

public sealed class ProjectTaskService(IDesktopJobService jobs, ProjectStore store,
    Func<string> speechKey, Func<AppSettings, string> translationKey, Func<AppSettings, string>? credentialHint = null,
    Func<AppSettings, CancellationToken, Task>? prepareTranslation = null)
{
    public static string ConfigurationIdentity(TaskStage kind, AppSettings settings)
    {
        var pipeline = settings.GetPipeline();
        return kind switch
        {
            TaskStage.Chunking => AtomicFile.Hash(new ChunkSettingsKey(settings.FfmpegPath, settings.FfprobePath, settings.VadPath,
                settings.VadThreshold, settings.MinimumSpeechMs, settings.MinimumSilenceMs,
                settings.RecognitionChunks(), settings.RecognitionModelKey), DesktopJson.Default.ChunkSettingsKey),
            TaskStage.Asr => AtomicFile.Hash(new AsrSettingsKey(settings.SpeechProvider, settings.AsrModel, settings.SourceCode,
                settings.SpeechProvider == SpeechProvider.CrispASR ? new LocalAsrKey(settings.CrispModelId, settings.CrispProgramPath,
                    settings.CrispProgramVersion, settings.CrispModelPath, Cuelify.Infrastructure.Speech.CrispAsrModels.Describe(settings.CrispModelId).Aligner is null ? null : settings.CrispAlignerPath,
                    settings.CrispTimeoutSeconds) : null), DesktopJson.Default.AsrSettingsKey),
            TaskStage.Subtitles => AtomicFile.Hash(new SegmentationSettingsKey(pipeline.SegmentationIdentity, settings.ZeroDurationToleranceMs,
                pipeline.Method == SegmentationMethod.Model && settings.OptimizeRetryRequests,
                settings.SourceLanguage, settings.TargetLanguage, settings.TargetStyle,
                pipeline.Method == SegmentationMethod.Program ? null : ModelProfile.ExecutionParameters(settings)), DesktopJson.Default.SegmentationSettingsKey),
            _ => AtomicFile.Hash(new TranslationSettingsKey(ModelProfile.ExecutionParameters(settings), pipeline.TranslationIdentity,
                settings.SourceLanguage, settings.TargetLanguage, settings.TargetStyle), DesktopJson.Default.TranslationSettingsKey)
        };
    }
    public static bool ConfigurationChanged(StageRecord stage, TaskStage kind, AppSettings settings)
    {
        if (stage.Settings is not { } snapshot) return false;
        var current = ConfigurationStore.Snapshot(settings);
        return ConfigurationIdentity(kind, ConfigurationStore.ReadSnapshot(snapshot)!) != ConfigurationIdentity(kind, current);
    }

    private void ValidateStep(TaskStage kind, AppSettings settings)
    {
        ConfigurationStore.ValidateSecrets(settings, [speechKey(), translationKey(settings)]);
        if (kind == TaskStage.Asr && settings.SpeechProvider == SpeechProvider.ElevenLabs && string.IsNullOrWhiteSpace(speechKey()))
            throw new Cuelify.Infrastructure.ServiceCredentialException("ElevenLabs");
        if (!StageExecutionPolicy.NeedsModel(kind, settings)) return;
        ConfigurationStore.Validate(settings, validateAllProfiles: false, step: kind);
        if (settings.Provider != TranslationProvider.Local && (string.IsNullOrWhiteSpace(translationKey(settings)) || !string.IsNullOrEmpty(credentialHint?.Invoke(settings))))
            throw new Cuelify.Infrastructure.ServiceCredentialException("翻译服务");
    }

    public async Task PreflightAsync(ProjectDocument project, MediaTaskDocument task, AppSettings settings,
        IReadOnlyList<TaskStage> steps, ProcessingMode mode, CancellationToken token)
    {
        foreach (var kind in TaskStagePlan.Steps())
        {
            var stage = task.Stage(kind);
            if (stage.State == ProcessingState.Completed && mode == ProcessingMode.Complete)
                await StageResultReader.CheckAsync(store, project.Id, task, kind, token);
            if (!steps.Contains(kind) || stage.IsReady) continue;
            var resolved = StageExecutionPolicy.ResolveSettings(task, kind, mode, settings);
            ValidateStep(kind, resolved);
            jobs.ValidateAssets(kind, resolved, task.InputPath);
        }
    }

    public async Task RunAllAsync(ProjectDocument project, MediaTaskDocument task, AppSettings settings,
        IProgress<ProjectTaskProgress> progress, CancellationToken token)
    {
        var steps = StageExecutionPolicy.NeededStages(task);
        await PreflightAsync(project, task, settings, steps, ProcessingMode.Complete, token);
        await RunPlanAsync(project, task, settings, steps, progress, token);
    }

    public async Task RunPlanAsync(ProjectDocument project, MediaTaskDocument task, AppSettings settings,
        IReadOnlyList<TaskStage> steps, IProgress<ProjectTaskProgress> progress, CancellationToken token)
    {
        foreach (var kind in steps)
        {
            token.ThrowIfCancellationRequested();
            if (!task.Stage(kind).IsReady)
                await RunStageAsync(project, task, kind, ProcessingMode.Complete, settings, progress, token);
        }
        if (task.Stages.Any(stage => !stage.IsReady && stage.State != ProcessingState.PartialFailure))
            throw new InvalidDataException("当前步骤尚未全部完成，请检查失败或过期的版本。");
    }

    public async Task RunStageAsync(ProjectDocument project, MediaTaskDocument task, TaskStage kind, ProcessingMode mode, AppSettings requested,
        IProgress<ProjectTaskProgress> progress, CancellationToken token, IReadOnlySet<string>? selectedIds = null,
        StageOperation operation = StageOperation.Generate)
    {
        if (!TaskStagePlan.Steps().Contains(kind)) throw new ArgumentException("当前管线没有此步骤。");
        var previous = task.Stage(kind);
        var upstreamKind = TaskStagePlan.Upstream(kind);
        var upstream = upstreamKind is { } parent ? task.Stage(parent) : null;
        if (upstream is not null && !upstream.IsReady) throw new ArgumentException("请先完成上游步骤并设为当前。");
        if (mode == ProcessingMode.RetryFailed && previous.FailedUnits.Count == 0) throw new ArgumentException("本步骤没有失败部分。");
        if (mode == ProcessingMode.RetryFailed && previous.WorkPlanKnown && previous.HasPendingWork)
            throw new ArgumentException("本步骤还有未处理部分，请继续处理。");
        if (mode != ProcessingMode.Restart && previous.Version.Length > 0 &&
            (previous.UpstreamStage != upstreamKind || previous.UpstreamVersionId != (upstream?.Version ?? "")))
            throw new ArgumentException("当前版本与上游不一致，请重新选择版本。");
        if (mode != ProcessingMode.Restart && previous.State == ProcessingState.Completed)
        {
            if (previous.IsReady && mode == ProcessingMode.Complete && selectedIds is null) return;
            throw new ArgumentException("此版本已完成，请重新执行本步骤以生成新版本。");
        }
        var creating = mode == ProcessingMode.Restart || previous.Version.Length == 0;
        var settings = StageExecutionPolicy.ResolveSettings(task, kind, mode, requested);
        if (!creating) operation = previous.Operation;
        else if (selectedIds is not null) operation = StageOperation.Retranslate;
        ValidateStep(kind, settings);
        if (operation == StageOperation.Retranslate && prepareTranslation is not null)
            await prepareTranslation(settings, token);
        IReadOnlyList<SubtitleCue>? accepted = null;
        IReadOnlyList<SourceWordRange> ranges = [];
        if (kind == TaskStage.Translation && previous.ResultPath.Length > 0 && (!creating || operation == StageOperation.Retranslate))
        {
            var saved = await StageResultReader.ReadAsync<TranslationResult>(store, project.Id, task, previous, token);
            accepted = saved?.Cues; ranges = saved?.Ranges ?? [];
            if (accepted is not null)
            {
                var source = await store.ReadResultAsync<SubtitlePipelineResult>(project.Id, task.Id, task.Subtitles.ResultPath, token)
                    ?? throw new InvalidDataException("分句结果缺失。");
                TranslationOrchestrator.ValidateTimeline(source.Cues, accepted);
            }
        }
        var originalFailures = previous.FailedUnits.ToHashSet(StringComparer.Ordinal);
        var forced = selectedIds ?? (mode == ProcessingMode.RetryFailed ? originalFailures : null);
        if (kind == TaskStage.Translation && operation == StageOperation.Retranslate)
        {
            if (accepted is null) throw new ArgumentException("请先生成字幕结果。");
            if (creating) forced ??= accepted.Select(c => c.Id).ToHashSet();
        }
        var stage = creating ? new StageRecord { Version = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.UtcNow,
            UpstreamStage = upstreamKind, UpstreamVersionId = upstream?.Version ?? "", InputResultPath = upstream?.ResultPath ?? "",
            InputIdentity = upstream?.OutputIdentity ?? task.InputPath, Settings = StageSettingsSnapshot.Capture(kind, settings),
            Operation = operation, BaseResultVersionId = operation == StageOperation.Retranslate ? previous.Version : "",
            PreviousVersionId = previous.Version, RetranslateIds = forced?.ToList(), ReuseSharedCache = mode != ProcessingMode.Restart } : previous;
        var directory = store.StageDirectory(project.Id, task.Id, kind, stage.Version);
        var resultFile = Path.Combine(directory, "result.json"); Directory.CreateDirectory(directory);
        stage.ResultPath = Path.GetRelativePath(store.MediaDirectory(project.Id, task.Id), resultFile);
        // 新版本先写好可恢复的初始字幕，再提交当前指针。
        if (kind == TaskStage.Translation && creating)
        {
            if (accepted is null)
            {
                var segmentation = await store.ReadResultAsync<SubtitlePipelineResult>(project.Id, task.Id, stage.InputResultPath, token)
                    ?? throw new InvalidDataException("分句结果缺失。");
                accepted = segmentation.Cues; ranges = segmentation.Ranges;
            }
            accepted = accepted.Select(c => forced is null || forced.Contains(c.Id) ? c with { TranslatedText = null } : c).ToArray();
            await AtomicFile.WriteJsonAsync(resultFile, new TranslationResult(accepted, [], 0, 0) { Ranges = ranges }, token);
        }
        stage.State = ProcessingState.Running; stage.NeedsUpdate = false; stage.ResultUnavailable = false; stage.Error = "";
        var downstream = creating ? TaskStagePlan.Steps().SkipWhile(k => k != kind).Skip(1).ToDictionary(k => k, task.Stage) : [];
        task.SetStage(kind, stage);
        foreach (var child in downstream.Keys) task.SetStage(child, new());
        try { await store.SaveTaskAsync(project.Id, task, token, kind); }
        catch
        {
            task.SetStage(kind, previous);
            foreach (var (child, record) in downstream) task.SetStage(child, record);
            throw;
        }
        Task writes = Task.CompletedTask; var gate = new object();
        TranslationResult? pending = null;
        async Task FlushAsync()
        {
            while (true)
            {
                TranslationResult snapshot;
                lock (gate)
                {
                    if (pending is null) return;
                    snapshot = pending; pending = null;
                }
                await AtomicFile.WriteJsonAsync(resultFile, snapshot, CancellationToken.None);
            }
        }
        void Report(TranslationProgress value)
        {
            lock (gate)
            {
                if (value.AuditWarning.Length > 0) stage.AuditWarning = value.AuditWarning;
                if (value.UnitStates is not null)
                {
                    stage.WorkPlanKnown = true;
                    foreach (var unit in value.UnitStates) stage.UnitStates[unit.Key] = unit.Value;
                }
                if (kind == TaskStage.Translation && value.Cues is not null)
                {
                    accepted = TranslationResult.MergeAccepted(value.Cues, accepted ?? []);
                    pending = new TranslationResult(accepted, value.FailedIds ?? [], 0, 0) { Ranges = ranges };
                    if (writes.IsFaulted) writes.GetAwaiter().GetResult();
                    if (writes.IsCompleted) writes = FlushAsync();
                }
                foreach (var id in value.CueIds) stage.UnitStates[id] = ProcessingState.Running;
                foreach (var cue in value.Cues ?? []) if (cue.TranslatedText is not null) stage.UnitStates[cue.Id] = ProcessingState.Completed;
                foreach (var id in value.FailedIds ?? []) stage.UnitStates[id] = ProcessingState.Failed;
            }
            progress.Report(new(kind, value.Stage, value.Cues, value.FailedIds, value.CueIds) { WorkProgress = value.WorkProgress });
        }
        Exception? failure = null;
        void RecordPersistenceFailure(Exception error)
        {
            if (!ReferenceEquals(failure, error))
                failure = failure is null ? error : new AggregateException("处理或结果保存失败。", failure, error);
            if (stage.State != ProcessingState.Cancelled) stage.State = ProcessingState.Failed;
            stage.Error = UserErrorMessages.FromException(failure);
        }
        try
        {
            progress.Report(new(kind, "开始处理"));
            if (operation != StageOperation.Retranslate && StageExecutionPolicy.NeedsModel(kind, settings) && prepareTranslation is not null)
                await prepareTranslation(settings, token);
            switch (kind)
            {
                case TaskStage.Chunking:
                    stage.WorkPlanKnown = true; stage.UnitStates["chunking"] = ProcessingState.Running;
                    var chunks = await jobs.PrepareChunksAsync(task.InputPath, settings, directory, !stage.ReuseSharedCache,
                        new InlineProgress<TranscriptionProgress>(v => progress.Report(new(kind, v.Stage) { WorkProgress = v.WorkProgress })), token);
                    await AtomicFile.WriteJsonAsync(resultFile, chunks.RelativeTo(store.ProjectDirectory(project.Id)), CancellationToken.None);
                    stage.InputIdentity = chunks.SourceSha256 ?? task.InputPath;
                    stage.OutputIdentity = chunks.Identity; task.SourceSha256 = chunks.SourceSha256; task.Duration = chunks.Duration;
                    stage.UnitStates["chunking"] = ProcessingState.Completed;
                    break;
                case TaskStage.Asr:
                    var prepared = await store.ReadResultAsync<ChunkingResult>(project.Id, task.Id, stage.InputResultPath, token) ?? throw new InvalidDataException("分片结果缺失。");
                    prepared = store.ResolveChunks(project.Id, prepared);
                    stage.WorkPlanKnown = true;
                    foreach (var file in prepared.Files) stage.UnitStates.TryAdd(file.Chunk.Index.ToString(), ProcessingState.NotStarted);
                    void ReportAsr(string message)
                    {
                        lock (gate)
                        {
                            var states = prepared.Files.Select(f => stage.UnitStates.GetValueOrDefault(f.Chunk.Index.ToString())).ToArray();
                            progress.Report(new(kind, message) { WorkProgress = new(states.Count(s => s == ProcessingState.Completed), states.Length,
                                states.Count(s => s == ProcessingState.Running), states.Count(s => s == ProcessingState.Failed)) });
                        }
                    }
                    ReportAsr("Transcribing");
                    var source = await jobs.RecognizeChunksAsync(prepared, settings, speechKey(), directory, stage.ReuseSharedCache,
                        mode == ProcessingMode.RetryFailed ? originalFailures.Select(int.Parse).ToHashSet() : null,
                        new InlineProgress<TranscriptionProgress>(v =>
                        {
                            if (v.ChunkIndex is { } index && v.State is { } state) lock (gate) stage.UnitStates[index.ToString()] = state;
                            ReportAsr(v.Stage);
                        }), token);
                    source = source with { Cues = [] };
                    await AtomicFile.WriteJsonAsync(resultFile, source, CancellationToken.None);
                    stage.OutputIdentity = AtomicFile.HashWords(source.Words, source.Duration);
                    break;
                case TaskStage.Subtitles:
                    var asr = await store.ReadResultAsync<TranscriptionResult>(project.Id, task.Id, stage.InputResultPath, token) ?? throw new InvalidDataException("识别结果缺失。");
                    var segmented = await jobs.GenerateStageAsync(asr, settings, translationKey(settings), directory, stage.ReuseSharedCache,
                        mode == ProcessingMode.RetryFailed ? originalFailures : null, new InlineProgress<TranslationProgress>(Report), token);
                    await AtomicFile.WriteJsonAsync(resultFile, segmented, CancellationToken.None);
                    stage.OutputIdentity = AtomicFile.HashCues(segmented.Cues, segmented.Ranges);
                    progress.Report(new(kind, "Completed", segmented.Cues));
                    break;
                case TaskStage.Translation:
                    if (accepted is null) throw new InvalidDataException("字幕结果缺失。");
                    progress.Report(new(kind, "CuesReady", accepted));
                    var frozen = accepted;
                    var translated = forced is null && accepted.All(c => c.TranslatedText is not null)
                        ? new TranslationResult(accepted, [], 0, 0)
                        : await jobs.TranslateStageAsync(accepted, settings, translationKey(settings), directory, stage.ReuseSharedCache, forced, new InlineProgress<TranslationProgress>(Report), token);
                    await writes;
                    TranslationOrchestrator.ValidateTimeline(frozen, translated.Cues);
                    translated = translated with { Ranges = ranges };
                    await AtomicFile.WriteJsonAsync(resultFile, translated, CancellationToken.None);
                    stage.FailedUnits = translated.FailedIds.ToList();
                    stage.UnitErrors = translated.FailureReasons.ToDictionary(k => k.Key, k => UserErrorMessages.FromCategory(k.Value));
                    stage.OutputIdentity = AtomicFile.HashCues(translated.Cues, translated.Ranges);
                    stage.State = translated.IsComplete ? ProcessingState.Completed : ProcessingState.PartialFailure;
                    foreach (var cue in translated.Cues) stage.UnitStates[cue.Id] = translated.FailedIds.Contains(cue.Id) ? ProcessingState.Failed : ProcessingState.Completed;
                    if (!translated.IsComplete) stage.Error = $"{translated.FailedIds.Count} 条字幕翻译失败。";
                    progress.Report(new(kind, translated.IsComplete ? "Completed" : "PartialFailure", translated.Cues, translated.FailedIds));
                    break;
            }
            if (kind != TaskStage.Translation) { stage.State = ProcessingState.Completed; stage.WorkPlanKnown = true; stage.FailedUnits.Clear(); stage.UnitErrors.Clear(); }
        }
        catch (Exception e)
        {
            failure = e;
            stage.State = token.IsCancellationRequested ? ProcessingState.Cancelled : ProcessingState.Failed;
            if (e is TranscriptionFailedException failed)
            {
                stage.FailedUnits = failed.FailedChunks.Select(i => i.ToString()).ToList();
                stage.UnitErrors = failed.Categories.ToDictionary(k => k.Key.ToString(), k => UserErrorMessages.FromCategory(k.Value));
            }
            else if (kind == TaskStage.Subtitles && Directory.Exists(directory))
            {
                try { stage.FailedUnits = Directory.GetFiles(directory, "*.failed", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)[..^7]).ToList(); }
                catch (Exception error) { RecordPersistenceFailure(error); }
            }
            else if (kind == TaskStage.Chunking && !token.IsCancellationRequested) stage.FailedUnits = ["chunking"];
            stage.Error = UserErrorMessages.FromException(failure);
            try { await writes; await FlushAsync(); }
            catch (Exception writeError) { RecordPersistenceFailure(writeError); }
        }
        finally
        {
            stage.UpdatedAt = DateTimeOffset.UtcNow;
            foreach (var id in stage.UnitStates.Where(u => u.Value == ProcessingState.Running).Select(u => u.Key).ToArray())
                stage.UnitStates[id] = token.IsCancellationRequested ? ProcessingState.Cancelled : ProcessingState.Failed;
            RefreshValidity(task);
            try { await store.SaveTaskAsync(project.Id, task, CancellationToken.None, kind); }
            catch (Exception error) { RecordPersistenceFailure(error); }
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
    public static void RefreshValidity(MediaTaskDocument task)
    {
        foreach (var stage in task.Stages.Where(s => s.Version.Length > 0 && s.UpstreamStage is not null))
            stage.NeedsUpdate = stage.UpstreamStage is { } upstream && (!task.Stage(upstream).IsReady || stage.UpstreamVersionId != task.Stage(upstream).Version);
    }
}
