using System.Text.Json;
using Cuelify.Core.Speech;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Translation;
using Xunit;

namespace Cuelify.Tests;

public sealed class OptimizedRetryTests
{
    private static readonly WordToken[] Words = [Word("はい。", 0), Word("ウォルターが", 1), Word("旅行に", 2),
        Word("行って", 3), Word("帰ってきた。", 10), Word("そうです。", 12)];
    private static WordToken Word(string text, double start) => new(text, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(start + 1), null);
    private const string Initial = "{\"texts\":[\"はい。\",\"ウォルターが旅行に行って帰ってきた。\",\"そうです。\"]}";
    private const string Part = "{\"texts\":[\"ウォルターが旅行に行って\",\"帰ってきた。\"]}";
    private const string Whole = "{\"texts\":[\"はい。\",\"ウォルターが旅行に行って\",\"帰ってきた。\",\"そうです。\"]}";

    [Fact]
    public async Task RepairsExactNonzeroRangeAndAuditsRawPartSeparatelyFromMergedWhole()
    {
        using var directory = new TestDirectory(); var engine = new Engine(Initial, Part);
        var audit = new GenerationAuditTrail(directory.Path, "测试模型");
        var result = await new SubtitlePipelineOrchestrator(engine, directory.Path, audit: audit).GenerateAsync(Words,
            TimeSpan.FromSeconds(14), SubtitlePipelinePresets.TwoStage, new() { RetryDelay = TimeSpan.Zero });
        Assert.Equal(2, result.EngineCalls); Assert.Equal(4, result.Cues.Count);
        Assert.Equal(1, engine.Requests[1].OutputContract!.FirstWord); Assert.Equal(4, engine.Requests[1].OutputContract!.LastWord);
        Assert.Contains("最大原文前缀", engine.Requests[1].Messages[^1].Content);
        Assert.Contains("帰ってきた。", engine.Requests[1].Messages[^1].Content);
        Assert.Equal(string.Concat(Words.Select(word => word.Text)), string.Concat(result.Cues.Select(cue => cue.SourceText)));
        var records = await GenerationAuditTrail.ListAsync(directory.Path);
        var first = Assert.Single(records, record => record.Kind == "整块生成");
        var local = await GenerationAuditTrail.ReadAsync(directory.Path, Assert.Single(records, record => record.Kind == "局部修复").Id);
        Assert.Equal(first.Id, local!.ParentId); Assert.Equal(Part, local.Content); Assert.Equal(Part, local.Response);
        using var candidate = JsonDocument.Parse(local.Candidate);
        Assert.Equal(4, candidate.RootElement.GetProperty("texts").GetArrayLength());
        var resumed = await new SubtitlePipelineOrchestrator(engine, directory.Path, audit: new(directory.Path, "测试模型"))
            .GenerateAsync(Words, TimeSpan.FromSeconds(14), SubtitlePipelinePresets.TwoStage, new());
        Assert.Equal(0, resumed.EngineCalls);
        var cached = Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path), record => record.Kind == "缓存命中");
        Assert.Single(cached.Origins); Assert.Equal(local.Id, cached.Origins[0].Id);
    }

    [Fact]
    public async Task InvalidLocalOmissionNeverEntersCandidateAndLastRequestUsesWholeContract()
    {
        using var directory = new TestDirectory();
        var engine = new Engine(Initial, "{\"texts\":[\"ウォルターが旅行に行って\"]}", Whole);
        var audit = new GenerationAuditTrail(directory.Path, "测试模型");
        var result = await new SubtitlePipelineOrchestrator(engine, directory.Path, audit: audit).GenerateAsync(Words,
            TimeSpan.FromSeconds(14), SubtitlePipelinePresets.TwoStage, new() { RetryDelay = TimeSpan.Zero });
        Assert.Equal(3, result.EngineCalls);
        Assert.Equal(0, engine.Requests[2].OutputContract!.FirstWord); Assert.Equal(5, engine.Requests[2].OutputContract!.LastWord);
        Assert.Contains(Initial, engine.Requests[2].Messages[^1].Content);
        Assert.All(engine.Requests[2].Messages, message => Assert.Contains(message.Role, new[] { "system", "user" }));
        var record = Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path), record => record.Kind == "局部修复");
        Assert.Contains("未被采纳", record.Detail);
        Assert.Equal(string.Concat(Words.Select(word => word.Text)), string.Concat(result.Cues.Select(cue => cue.SourceText)));
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    public async Task DisabledOptimizationOrTwoAttemptsUsesWholeRequest(bool optimized, int attempts)
    {
        using var directory = new TestDirectory(); var engine = new Engine(Initial, Whole);
        await new SubtitlePipelineOrchestrator(engine, directory.Path).GenerateAsync(Words, TimeSpan.FromSeconds(14),
            SubtitlePipelinePresets.TwoStage, new() { OptimizeRetryRequests = optimized, MaximumAttempts = attempts, RetryDelay = TimeSpan.Zero });
        Assert.All(engine.Requests, request => Assert.Equal(0, request.OutputContract!.FirstWord));
        Assert.Equal(2, engine.Requests.Count);
    }

    [Fact]
    public async Task NetworkFailureConsumesSameBudgetAndUnmappableOutputUsesWholeCorrection()
    {
        using var directory = new TestDirectory();
        var engine = new Engine("unused", "invalid JSON", Part) { FailFirst = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => new SubtitlePipelineOrchestrator(engine, directory.Path)
            .GenerateAsync(Words, TimeSpan.FromSeconds(14), SubtitlePipelinePresets.TwoStage,
                new() { MaximumAttempts = 3, RetryDelay = TimeSpan.Zero }));
        Assert.Equal(3, engine.Requests.Count);
        Assert.All(engine.Requests, request => Assert.Equal(0, request.OutputContract!.FirstWord));
    }

    [Fact]
    public void CompleteMappingCollectsAllTimeFailuresButRejectsPartialOrRewrittenMapping()
    {
        WordToken[] words = [Word("A", 0), Word("B", 10), Word("C", 11), Word("D", 21)];
        var contract = PipelinePromptBuilder.CreateBlock(words, 0, 3, SubtitlePipelinePresets.TwoStage).OutputContract!;
        var inspected = contract.InspectRanges("{\"texts\":[\"AB\",\"CD\"]}");
        Assert.Null(inspected.Error); Assert.Equal(2, inspected.Issues.Count); Assert.Equal("A", inspected.Issues[0].MaximumPrefix);
        Assert.Equal("B", inspected.Issues[0].RequiredTail);
        Assert.NotNull(contract.InspectRanges("{\"texts\":[\"AB\",\"C\"]}").Error);
        Assert.NotNull(contract.InspectRanges("{\"texts\":[\"A改写B\",\"CD\"]}").Error);
    }

    [Fact]
    public async Task CorruptLocalCacheStopsInsteadOfSpendingRemainingGenerationBudget()
    {
        using var directory = new TestDirectory();
        var settings = new TranslationSettings { RetryDelay = TimeSpan.Zero };
        await new SubtitlePipelineOrchestrator(new Engine(Initial, Part), directory.Path).GenerateAsync(Words,
            TimeSpan.FromSeconds(14), SubtitlePipelinePresets.TwoStage, settings);
        var local = Assert.Single(Directory.GetFiles(directory.Path, "repair-*.json", SearchOption.AllDirectories));
        await File.WriteAllTextAsync(local, "{");
        foreach (var cached in Directory.GetFiles(directory.Path, "block-*.json", SearchOption.AllDirectories)) File.Delete(cached);
        var engine = new Engine(Initial, Whole);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => new SubtitlePipelineOrchestrator(engine, directory.Path)
            .GenerateAsync(Words, TimeSpan.FromSeconds(14), SubtitlePipelinePresets.TwoStage, settings));
        Assert.Contains("缓存 JSON 损坏", exception.Message); Assert.Single(engine.Requests);
    }

    private sealed class Engine(params string[] responses) : ITranslationEngine
    {
        public string CacheIdentity => "optimized-fixture";
        public List<TranslationRequest> Requests { get; } = [];
        public bool FailFirst;
        public async Task<TranslationResponse> TranslateAsync(TranslationRequest request, CancellationToken token)
        {
            Requests.Add(request);
            if (FailFirst && Requests.Count == 1) throw new HttpRequestException("测试暂时故障");
            var content = responses[Requests.Count - 1];
            if (request.Audit is not null)
            {
                await request.Audit.RequestAsync("测试替身", JsonSerializer.Serialize(request.Messages));
                await request.Audit.ResponseAsync(content);
            }
            return new(content);
        }
    }
}
