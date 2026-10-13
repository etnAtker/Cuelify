using Cuelify.Core.Projects;
using Cuelify.Core.Speech;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Infrastructure.Translation;

public sealed partial class SubtitlePipelineOrchestrator
{
    private async Task<SubtitlePipelineResult> GenerateTextsAsync(IReadOnlyList<WordToken> words, TimeSpan duration,
        SubtitlePipelineProfile profile, TranslationSettings settings, IProgress<TranslationProgress>? progress,
        CancellationToken token, IReadOnlySet<string>? retryBlocks)
    {
        settings.Validate();
        PipelinePromptBuilder.ValidateInput(words, profile);
        var identity = AtomicFile.Hash(new { engine.CacheIdentity, Profile = profile.SegmentationIdentity,
            settings.SourceLanguage, settings.TargetLanguage, settings.TargetStyle, Words = words, Duration = duration, Schema = "segmentation-texts-v1" });
        var directory = Path.Combine(cacheRoot, identity); Directory.CreateDirectory(directory);
        await using var jobLock = new FileStream(Path.Combine(directory, "pipeline.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var accepted = new List<SourceWordRange>(); var next = 0; var calls = 0; var hits = 0; var pending = 0;
        const string remaining = "remaining-words";
        void Report(string unit, ProcessingState state, string stage = "Segmenting", int running = 0, int failed = 0) =>
            progress?.Report(new(stage, []) { UnitStates = new Dictionary<string, ProcessingState> { [unit] = state },
                WorkProgress = new(next, words.Count, running, failed, pending) });
        Report(remaining, words.Count == 0 ? ProcessingState.Completed : ProcessingState.NotStarted);
        while (next < words.Count)
        {
            token.ThrowIfCancellationRequested();
            var block = PipelinePromptBuilder.NextBlock(words, next, profile);
            var (processed, ranges) = await Process(block);
            // 最后一句暂不确认；下一块连同后文重新判断，容量缩块也不会冻结临时切点。
            var count = processed.Last == words.Count - 1 || ranges.Count == 1 ? ranges.Count : ranges.Count - 1;
            accepted.AddRange(ranges.Take(count));
            next = accepted[^1].Last + 1;
            pending = count < ranges.Count ? ranges[^1].Last - ranges[^1].First + 1 : 0;
            Report(remaining, next == words.Count ? ProcessingState.Completed : ProcessingState.NotStarted);
        }
        var display = PipelineDisplay.Build(words, accepted, profile, duration);
        var result = new SubtitlePipelineResult(display.Cues, display.Ranges, calls, hits);
        result.ValidateSource(words.Count);
        await AtomicFile.WriteJsonAsync(Path.Combine(directory, "result.json"), result, CancellationToken.None);
        progress?.Report(new("CuesReady", []) { Cues = result.Cues, WorkProgress = new(words.Count, words.Count) });
        return result;

        async Task<(PipelineWordBlock Block, IReadOnlyList<SourceWordRange> Ranges)> Process(PipelineWordBlock block)
        {
            var request = PipelinePromptBuilder.Build(words, block, profile, settings);
            var unit = "block-" + AtomicFile.Hash(new { request.Messages, request.Parameters, request.OutputContract }) + ".json";
            var path = Path.Combine(directory, unit);
            var reduced = await Read<ReducedBlock>(unit + ".capacity.json");
            if (reduced is not null)
            {
                if (reduced.Last < block.First || reduced.Last >= block.Last) throw new InvalidDataException("分句容量记录的词范围无效。");
                Report(unit, ProcessingState.Completed);
                return await Process(PipelinePromptBuilder.CreateBlock(words, block.First, reduced.Last, profile));
            }
            var cached = await Read<CachedStage>(unit);
            if (cached is not null)
            {
                IReadOnlyList<SourceWordRange>? parsed = null;
                try { parsed = request.OutputContract!.ParseRanges(cached.Content); }
                catch (InvalidDataException) { /* 原文和时长同样验收，损坏缓存不当作成功。 */ }
                if (parsed is not null)
                {
                    if (audit is not null) await audit.CacheAsync(engine, request, unit,
                        File.Exists(path) ? path : Path.Combine(fallbackCacheRoot!, identity, unit), cached.Content,
                        originalAuditId: cached.AuditId, originalDirectory: cached.AuditDirectory);
                    await AtomicFile.WriteJsonAsync(path, cached, CancellationToken.None);
                    if (File.Exists(path + ".failed")) File.Delete(path + ".failed");
                    hits++; Report(unit, ProcessingState.Completed); return (block, parsed);
                }
            }
            if (retryBlocks is not null && !retryBlocks.Contains(unit))
                throw new InvalidOperationException("还有未处理的分句块，请选择继续未完成部分。");
            Report(remaining, block.Last == words.Count - 1 ? ProcessingState.Completed : ProcessingState.NotStarted);
            Report(unit, ProcessingState.Running, running: 1);
            try
            {
                var original = request;
                string? candidate = null;
                string error = "";
                string parentId = "";
                for (var attempt = 1; ; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    SegmentationIssue? repair = null;
                    var kind = attempt == 1 ? "整块生成" : "整块重试";
                    if (attempt > 1 && settings.OptimizeRetryRequests && candidate is not null)
                    {
                        var inspection = original.OutputContract!.InspectRanges(candidate);
                        if (attempt < settings.MaximumAttempts && inspection.Error is null && inspection.Issues.Count > 0)
                        {
                            repair = inspection.Issues[0]; kind = "局部修复";
                            request = SegmentationRetryRequests.Local(words, repair, profile, settings);
                        }
                        else
                        {
                            kind = "整块回退";
                            request = SegmentationRetryRequests.Whole(original, candidate, error);
                        }
                    }
                    TranslationResponse? response = null;
                    // 缓存读取故障不是模型校验失败，不应消耗生成重试或触发整块付费回退。
                    var repairPath = repair is null ? null : Path.Combine(directory, "repair-" + AtomicFile.Hash(new
                        { request.Messages, request.Parameters, request.OutputContract, Strategy = "optimized-retry-v1" }) + ".json");
                    if (repairPath is not null)
                    {
                        var localCache = await AtomicFile.ReadJsonAsync<CachedStage>(repairPath, token);
                        if (localCache is not null && request.OutputContract!.InspectRanges(localCache.Content).IsValid)
                        {
                            hits++;
                            var cachedAudit = audit is null ? null : await audit.CacheAsync(engine, request, unit, repairPath, localCache.Content,
                                originalAuditId: localCache.AuditId, originalDirectory: localCache.AuditDirectory);
                            response = new(localCache.Content) { Audit = cachedAudit };
                        }
                    }
                    try
                    {
                        if (response is null)
                        {
                            calls++;
                            response = audit is null ? await engine.TranslateAsync(request, token) :
                                await audit.SendAsync(engine, request, unit, kind, attempt, token, parentId);
                        }
                        parentId = response.Audit?.Id ?? parentId;
                        if (repair is not null)
                        {
                            request.OutputContract!.ParseRanges(response.Content);
                            await AtomicFile.WriteJsonAsync(repairPath!, new CachedStage(response.Content, response.Audit?.Id ?? "", audit?.DirectoryPath ?? ""), CancellationToken.None);
                            candidate = SegmentationRetryRequests.Merge(candidate!, repair.Index, response.Content);
                            var combined = original.OutputContract!.InspectRanges(candidate);
                            if (response.Audit is not null) await response.Audit.ValidationAsync("局部已接受",
                                combined.IsValid ? "局部与合并后的整块均通过校验。" : "局部通过校验；整块仍需修复。", candidate);
                        }
                        else candidate = response.Content;
                        var parsed = original.OutputContract!.ParseRanges(candidate);
                        if (response.Audit is not null) await response.Audit.ValidationAsync("已接受", "完整原文、连续词范围和时长均通过校验。", candidate);
                        await AtomicFile.WriteJsonAsync(path, new CachedStage(candidate, response.Audit?.Id ?? "", audit?.DirectoryPath ?? ""), CancellationToken.None);
                        if (File.Exists(path + ".failed")) File.Delete(path + ".failed");
                        Report(unit, ProcessingState.Completed); return (block, parsed);
                    }
                    catch (PromptCapacityException) when (block.First < block.Last)
                    {
                        var last = block.First + (block.Last - block.First) / 2;
                        await AtomicFile.WriteJsonAsync(path + ".capacity.json", new ReducedBlock(last), CancellationToken.None);
                        Report(unit, ProcessingState.Completed);
                        return await Process(PipelinePromptBuilder.CreateBlock(words, block.First, last, profile));
                    }
                    catch (Exception e) when (!token.IsCancellationRequested && attempt < settings.MaximumAttempts &&
                        (e is InvalidDataException or HttpRequestException or TimeoutException || e is TranslationServiceException { IsTransient: true }))
                    {
                        error = e.Message;
                        if (e is InvalidDataException && response?.Audit is { } responseAudit)
                            await responseAudit.ValidationAsync(repair is null ? "校验失败" : "局部校验结束",
                                repair is not null && request.OutputContract!.InspectRanges(response.Content).IsValid
                                    ? "局部已接受，整块仍未通过校验：" + e.Message : "本次返回未被采纳：" + e.Message, candidate ?? "");
                        var delay = RetryDelay.Calculate(settings.RetryDelay, settings.MaximumRetryDelay, attempt,
                            (e as TranslationServiceException)?.RetryAfter, exponential: false);
                        if (delay is null) throw;
                        if (e is InvalidDataException && !settings.OptimizeRetryRequests) request = request with { Messages = request.Messages.Append(new PromptMessage("user",
                            "上次结果未通过校验：" + e.Message + "\n请逐字复制本块原文，不能增删标点；时间跨度包括停顿，返回完整 texts JSON。")).ToArray() };
                        else if (e is InvalidDataException && candidate is null) request = SegmentationRetryRequests.Whole(original, null, error);
                        Report(unit, ProcessingState.Running, "RetryWaiting", running: 1);
                        await Task.Delay(delay.Value, token);
                    }
                    catch (InvalidDataException e)
                    {
                        if (response?.Audit is { } failedAudit) await failedAudit.ValidationAsync("校验失败", e.Message, candidate ?? "");
                        throw;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { if (!File.Exists(path + ".capacity.json")) Report(unit, ProcessingState.Cancelled); throw; }
            catch (Exception)
            {
                // 容量记录仅描述缩块，真正失败归最小请求，避免父块污染失败重试名单。
                if (!File.Exists(path + ".capacity.json"))
                {
                    await AtomicFile.WriteTextAsync(path + ".failed", "阶段处理失败", true, CancellationToken.None);
                    Report(unit, ProcessingState.Failed, failed: 1);
                }
                throw;
            }
        }
        async Task<T?> Read<T>(string name) where T : class
        {
            var cached = await AtomicFile.ReadJsonAsync<T>(Path.Combine(directory, name), token);
            if (cached is null && fallbackCacheRoot is not null)
                cached = await AtomicFile.ReadJsonAsync<T>(Path.Combine(fallbackCacheRoot, identity, name), token);
            return cached;
        }
    }
    private sealed record ReducedBlock(int Last);
}
