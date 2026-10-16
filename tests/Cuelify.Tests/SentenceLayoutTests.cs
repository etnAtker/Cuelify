using System.Text.Json;
using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Translation;
using Xunit;

namespace Cuelify.Tests;

public sealed class SentenceLayoutTests
{
    private static WordToken Word(string text, double start, double end, string? speaker = "a") =>
        new(text, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), speaker);

    [Fact]
    public void ProgramKeepsLongSentencesAcrossCommasPausesAndDurationLimits()
    {
        WordToken[] words = [Word("昨日は、", 0, 3), Word(new string('日', 50), 5, 12), Word("東京へ行きました。", 12, 18)];
        var original = words.ToArray();
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(20), SubtitlePipelinePresets.Direct);
        var cue = Assert.Single(result.Cues);
        Assert.Equal(string.Concat(words.Select(w => w.Text)), cue.SourceText);
        Assert.Equal(TimeSpan.FromSeconds(18), cue.End);
        Assert.Equal(new SourceWordRange(0, 2), Assert.Single(result.Ranges));
        Assert.Equal(original, words); result.ValidateSource(words.Length);
    }

    [Fact]
    public void ShortRepliesIncludeSeparateClosingQuotesAndZeroDurationPunctuation()
    {
        WordToken[] words = [Word("「はい。", 0, .2), Word("」", .2, .2), Word("うん", .2, .4), Word("。", .4, .4), Word("次です。", .4, 1)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(2), SubtitlePipelinePresets.Direct);
        Assert.Equal(["「はい。」", "うん。", "次です。"], result.Cues.Select(c => c.SourceText));
        Assert.Equal([new SourceWordRange(0, 1), new(2, 3), new(4, 4)], result.Ranges);
        Assert.True(result.Cues[0].End <= result.Cues[1].Start);
        Assert.True(result.Cues[1].End <= result.Cues[2].Start);
    }

    [Fact]
    public void UnpunctuatedSpeechEndsAtSpeakerChangeOrMediaEnd()
    {
        WordToken[] words = [Word("これは", 0, 4), Word("長い話", 8, 14), Word("返事", 15, 16, "b"), Word("続き", 20, 22, "b")];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(23), SubtitlePipelinePresets.Direct);
        Assert.Equal(["これは長い話", "返事続き"], result.Cues.Select(c => c.SourceText));
        result.ValidateSource(words.Length);
    }

    [Fact]
    public void NativeOverlappingSentencesKeepPunctuationRangesAndOriginalTimes()
    {
        WordToken[] words = [Word("お", 19.5, 19.82), Word("ああ。", 19.62, 21.3),
            Word("す", 21.22, 21.54), Word("いません。", 21.54, 21.94),
            Word("待", 21.9, 22.06), Word("た", 22.06, 22.38), Word("せ", 22.38, 22.7), Word("しました。", 22.7, 29.1)];
        var original = words.ToArray();
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(30), SubtitlePipelinePresets.Direct);
        Assert.Equal(["おああ。", "すいません。", "待たせしました。"], result.Cues.Select(c => c.SourceText));
        Assert.Equal([new SourceWordRange(0, 1), new(2, 3), new(4, 7)], result.Ranges);
        Assert.Equal([19.5, 21.22, 21.9], result.Cues.Select(c => c.Start.TotalSeconds));
        Assert.Equal([21.3, 21.94, 29.1], result.Cues.Select(c => c.End.TotalSeconds));
        Assert.Equal(result.Cues.Select(c => c.SourceText), new CueBuilder().Build(words).Select(c => c.SourceText));
        Assert.Equal(original, words); result.ValidateSource(words.Length);
        Assert.Contains("00:00:21,220 --> 00:00:21,940", SrtSerializer.SerializeSource(result.Cues));
    }

    [Fact]
    public void SameStartSentencesKeepSeparateRangesAndNativeTimes()
    {
        WordToken[] words = [Word("はい。", 1, 3), Word("次です。", 1, 2)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(4), SubtitlePipelinePresets.Direct with { MinimumCueSeconds = 0 });
        Assert.Equal(["はい。", "次です。"], result.Cues.Select(c => c.SourceText));
        Assert.Equal([new SourceWordRange(0, 0), new(1, 1)], result.Ranges);
        Assert.All(result.Cues, cue => Assert.Equal(TimeSpan.FromSeconds(1), cue.Start));
        Assert.Equal([3d, 2d], result.Cues.Select(c => c.End.TotalSeconds));
        result.ValidateSource(words.Length); _ = SrtSerializer.SerializeSource(result.Cues);
    }

    [Theory]
    [InlineData(1, 1.5)]
    [InlineData(1.0001, 1.5)]
    [InlineData(1.1, 1.1)]
    public void WholeZeroDurationSentenceRemainsIndependentWithValidDisplayTime(double nextStart, double expectedEnd)
    {
        WordToken[] words = [Word("はい。", 1, 1), Word("次です。", nextStart, 2)];
        var original = words.ToArray();
        var basic = new CueBuilder().BuildWithRanges(words);
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(3), SubtitlePipelinePresets.Direct with { MinimumCueSeconds = 0 });
        foreach (var candidate in new[] { basic, result })
        {
            Assert.Equal(2, candidate.Cues.Count);
            Assert.Equal(TimeSpan.FromSeconds(expectedEnd), candidate.Cues[0].End);
            Assert.Equal(new SourceWordRange(0, 0), candidate.Ranges[0]);
            candidate.ValidateSource(words.Length); _ = SrtSerializer.SerializeSource(candidate.Cues);
        }
        Assert.Equal(original, words);
    }

    [Fact]
    public void SeparateZeroDurationSentencesAtTheSameTimeAreNotCombined()
    {
        WordToken[] words = [Word("はい。", 1, 1), Word("うん。", 1, 1), Word("次。", 1, 1)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(3), SubtitlePipelinePresets.Direct with { MinimumCueSeconds = 0 }, TimeSpan.FromMilliseconds(200));
        Assert.Equal(["はい。", "うん。", "次。"], result.Cues.Select(c => c.SourceText));
        Assert.All(result.Cues, cue => { Assert.Equal(TimeSpan.FromSeconds(1), cue.Start); Assert.Equal(TimeSpan.FromSeconds(1.2), cue.End); });
        result.ValidateSource(words.Length); _ = SrtSerializer.SerializeSource(result.Cues);
    }

    [Fact]
    public void MinimumDisplayTargetCannotShortenNativeSentenceOverlap()
    {
        WordToken[] words = [Word("前句。", 0, 3), Word("後句。", 2, 4)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(4), SubtitlePipelinePresets.Direct with { MinimumCueSeconds = 15 });
        Assert.Equal(2, result.Cues.Count);
        Assert.Equal(TimeSpan.FromSeconds(3), result.Cues[0].End);
        Assert.Equal(TimeSpan.FromSeconds(4), result.Cues[1].End);
        Assert.Equal(words[1].Start, result.Cues[1].Start);
    }

    [Fact]
    public void ZeroDurationSuffixBelongsToItsTextSentenceNotTheNearestTimedWord()
    {
        WordToken[] words = [Word("前句", 0, 1), Word("尾。", 9, 9), Word("次句。", 9, 10)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(11), SubtitlePipelinePresets.Direct);
        Assert.Equal(["前句尾。", "次句。"], result.Cues.Select(c => c.SourceText));
        Assert.Equal(new SourceWordRange(0, 1), result.Ranges[0]);
        Assert.Equal(TimeSpan.FromSeconds(9), result.Cues[0].End);
        Assert.Equal(TimeSpan.FromSeconds(9), words[1].End);
    }

    [Fact]
    public void DelayedZeroDurationSentencePunctuationStaysWithItsSentence()
    {
        WordToken[] words = [Word("話です", 0, 1), Word("。", 2, 2), Word("はい。", 3, 3.2)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(4), SubtitlePipelinePresets.Direct);
        Assert.Equal(["話です。", "はい。"], result.Cues.Select(c => c.SourceText));
        Assert.Equal(new SourceWordRange(0, 1), result.Ranges[0]);
        Assert.Equal(TimeSpan.FromSeconds(2), result.Cues[0].End);
        Assert.Equal(TimeSpan.FromSeconds(2), words[1].End);
    }

    [Fact]
    public void WholeZeroDurationSentenceUsesConfiguredDisplayTime()
    {
        var result = ProgramSegmentation.Build([Word("孤立", 0, 0)], TimeSpan.FromSeconds(10),
            SubtitlePipelinePresets.Direct with { MaximumCueSeconds = 1 }, TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.FromSeconds(7), Assert.Single(result.Cues).End);
        var extended = ProgramSegmentation.Build([Word("はい。", 0, .2)], TimeSpan.FromSeconds(4),
            SubtitlePipelinePresets.Direct with { MaximumCueSeconds = 1, MinimumCueSeconds = 2 });
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(extended.Cues).End);
    }

    [Fact]
    public void ArtificialPunctuationDisplayExtensionStopsBeforeTheNextSentence()
    {
        WordToken[] words = [Word("話です", 0, 1), Word("。", 2, 2), Word("はい。", 2.1, 2.3)];
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(3), SubtitlePipelinePresets.Direct);
        Assert.Equal(2, result.Cues.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), result.Cues[0].End);
        Assert.Equal(TimeSpan.FromSeconds(2), words[1].End);
        Assert.True(result.Cues[0].End <= result.Cues[1].Start);
    }

    [Theory]
    [InlineData("これは、とても長い文章ですが、文字を削らずに何行にも分けて表示します。", 10)]
    [InlineData("hello world and extraordinarilylongword", 5)]
    [InlineData("文字👨‍👩‍👧‍👦文字e\u0301文字。文字が続きます。", 5)]
    public void LayoutPreservesContentWordsGraphemesAndIsIdempotent(string text, int width)
    {
        var wrapped = PipelineDisplay.Wrap(text, width);
        Assert.Equal(text, wrapped.Replace("\n", ""));
        Assert.Equal(wrapped, PipelineDisplay.Wrap(wrapped, width));
        Assert.All(wrapped.Split('\n'), line => Assert.False(string.IsNullOrWhiteSpace(line)));
        if (text.Contains("extraordinarilylongword")) Assert.Contains("extraordinarilylongword", wrapped);
        if (text.Contains("👨‍👩‍👧‍👦")) { Assert.Contains("👨‍👩‍👧‍👦", wrapped); Assert.Contains("e\u0301", wrapped); }
    }

    [Fact]
    public void LayoutHasNoTwoLineCap()
    {
        var text = new string('字', 70) + "。";
        Assert.True(PipelineDisplay.Wrap(text, 22).Split('\n').Length > 2);
        Assert.Null(SubtitlePipelinePresets.Direct.EffectiveTranslation.MaximumTextCharacters);
    }

    [Fact]
    public void DelayedZeroDurationSuffixDoesNotSplitAWordOrChangeAsrTimes()
    {
        WordToken[] words = [Word("あ、どうもありがとうございま", 54.94, 56.12), Word("す", 62.16, 62.16),
            Word("。", 62.16, 62.16), Word("まだ何かありました？", 62.18, 64.04)];
        var original = words.ToArray();
        var result = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(65), SubtitlePipelinePresets.Direct);
        Assert.Equal(["あ、どうもありがとうございます。", "まだ何かありました？"], result.Cues.Select(c => c.SourceText));
        Assert.Equal(new SourceWordRange(0, 2), result.Ranges[0]);
        Assert.Equal(TimeSpan.FromSeconds(54.94), result.Cues[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(62.16), result.Cues[0].End);
        Assert.Equal(original, words); result.ValidateSource(words.Length);
    }

    [Fact]
    public void WholeZeroDurationSentenceCannotCoverTheFollowingSentence()
    {
        WordToken[] words = [Word("はい。", 1, 1), Word("次です。", 1.1, 2)];
        var cues = new CueBuilder().Build(words, new() { ZeroDurationTolerance = TimeSpan.FromSeconds(7) });
        Assert.Equal(2, cues.Count); Assert.Equal(TimeSpan.FromSeconds(1.1), cues[0].End);
        Assert.Equal(TimeSpan.FromSeconds(1), words[0].End);
    }

    [Fact]
    public void RepeatedLayoutPreservesMixedPunctuationAndWhitespace()
    {
        var random = new Random(17);
        string[] pieces = ["文章", "，", "hello ", " ", "「", "」", "3.14", "e\u0301", "👨‍👩‍👧‍👦", "。"];
        for (var sample = 0; sample < 100; sample++)
        {
            var text = string.Concat(Enumerable.Range(0, 30).Select(_ => pieces[random.Next(pieces.Length)]));
            var width = random.Next(5, 23);
            var wrapped = PipelineDisplay.Wrap(text, width);
            Assert.Equal(text, wrapped.Replace("\n", ""));
            Assert.Equal(wrapped, PipelineDisplay.Wrap(wrapped, width));
        }
    }

    [Fact]
    public async Task TranslationLayoutsProgressAndResultsButCachesRawTextAcrossLineWidths()
    {
        using var directory = new TestDirectory();
        const string text = "这是一段很长的完整译文，需要按字数分成多行，同时保留所有原有内容，不能因为两行放不下就丢掉后半句。";
        var engine = new TextEngine(text);
        SubtitleCue[] cues = [new("a", TimeSpan.Zero, TimeSpan.FromSeconds(18), "長い文章。")];
        var profile = SubtitlePipelinePresets.Direct.EffectiveTranslation;
        var progress = new CueProgress();
        var audit = new GenerationAuditTrail(directory.Path, "测试模型");
        var service = new TranslationOrchestrator(engine, directory.Path, audit: audit);
        var result = await service.TranslateAsync(cues, profile, new(), progress: progress);
        Assert.True(result.IsComplete); Assert.Equal(1, result.EngineCalls);
        Assert.Equal(text, result.Cues[0].TranslatedText!.Replace("\n", ""));
        Assert.Equal(result.Cues, progress.Last);
        var cache = Directory.GetFiles(directory.Path, "batch-*.json", SearchOption.AllDirectories).Single();
        using var cached = JsonDocument.Parse(await File.ReadAllTextAsync(cache));
        Assert.Equal(text, cached.RootElement.GetProperty("Translations").GetProperty("a").GetString());
        var record = Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path));
        record = (await GenerationAuditTrail.ReadAsync(directory.Path, record.Id))!;
        using var response = JsonDocument.Parse(record.Content);
        Assert.Equal(text, response.RootElement.GetProperty("a").GetString());
        using var candidate = JsonDocument.Parse(record.Candidate);
        Assert.Equal(result.Cues[0].TranslatedText, candidate.RootElement.GetProperty("a").GetString());
        var narrower = await service.TranslateAsync(cues, profile with { LineCharacters = 10 }, new());
        Assert.Equal(0, narrower.EngineCalls); Assert.Equal(1, narrower.CacheHits);
        Assert.NotEqual(result.Cues[0].TranslatedText, narrower.Cues[0].TranslatedText);
        Assert.Equal(text, narrower.Cues[0].TranslatedText!.Replace("\n", ""));
        var selected = await service.TranslateAsync(cues, profile with { LineCharacters = 10 }, new(), new HashSet<string> { "a" }, previousCues: result.Cues);
        Assert.Equal(narrower.Cues, selected.Cues); Assert.Equal(1, selected.EngineCalls);
        Assert.Equal(cues[0].Start, selected.Cues[0].Start); Assert.Equal(cues[0].End, selected.Cues[0].End);
        Assert.Contains("\r\n", SrtSerializer.SerializeTranslated(selected.Cues));
    }

    [Fact]
    public async Task SelectedRetranslationKeepsUnselectedLayoutExactly()
    {
        using var directory = new TestDirectory();
        SubtitleCue[] cues = [new("a", TimeSpan.Zero, TimeSpan.FromSeconds(1), "前文", "原来的\n分行保持"), new("b", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), "長い文章。", "旧译文")];
        var service = new TranslationOrchestrator(new TextEngine(new string('字', 50)), directory.Path);
        var result = await service.TranslateAsync(cues, SubtitlePipelinePresets.Direct.EffectiveTranslation, new(), new HashSet<string> { "b" }, previousCues: cues);
        Assert.Equal(cues[0], result.Cues[0]); Assert.Equal(1, result.EngineCalls);
        Assert.Contains('\n', result.Cues[1].TranslatedText!);
    }

    [Fact]
    public async Task ProgramPipelineTranslatesInBatchesAndResumesWithoutChangingSentenceTimeline()
    {
        using var directory = new TestDirectory();
        var pipeline = SubtitlePipelinePresets.Direct;
        pipeline.Validate();
        var words = Enumerable.Range(0, 13).Select(i => Word($"日本語の文章{i}。", i, i + .8)).ToArray();
        var segmentation = ProgramSegmentation.Build(words, TimeSpan.FromSeconds(13), pipeline);
        segmentation.ValidateSource(words.Length);
        var engine = new TextEngine("中文译文。");
        var service = new TranslationOrchestrator(engine, directory.Path);
        var settings = new TranslationSettings { Concurrency = 1 };
        var result = await service.TranslateAsync(segmentation.Cues, pipeline.EffectiveTranslation, settings);
        Assert.True(result.IsComplete); Assert.Equal(2, result.EngineCalls);
        Assert.Equal(new[] { 12, 1 }, engine.Requests.Select(request => request.Cues.Count));
        Assert.All(engine.Requests, request =>
        {
            Assert.Equal(TranslationOutputFormat.CueIdJson, request.OutputContract!.Format);
            Assert.Equal(request.Cues.Select(c => c.Id), request.OutputContract.CueIds);
            Assert.DoesNotContain(request.Messages, message => message.Content.Contains("{cues_json}"));
        });
        Assert.Equal(segmentation.Cues.Select(c => (c.Id, c.Start, c.End, c.SourceText)),
            result.Cues.Select(c => (c.Id, c.Start, c.End, c.SourceText)));
        var resumed = await service.TranslateAsync(segmentation.Cues, pipeline.EffectiveTranslation, settings);
        Assert.True(resumed.IsComplete); Assert.Equal(0, resumed.EngineCalls); Assert.Equal(13, resumed.CacheHits);
        Assert.Equal(result.Cues, resumed.Cues);
    }

    private sealed class TextEngine(string text) : ITranslationEngine
    {
        public string CacheIdentity => "layout-test";
        public List<TranslationRequest> Requests { get; } = [];
        public Task<TranslationResponse> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new TranslationResponse(request.OutputContract?.Format == TranslationOutputFormat.CueIdJson
                ? JsonSerializer.Serialize(request.Cues.ToDictionary(c => c.Id, _ => text)) : text));
        }
    }
    private sealed class CueProgress : IProgress<TranslationProgress>
    {
        public IReadOnlyList<SubtitleCue>? Last { get; private set; }
        public void Report(TranslationProgress value) { if (value.Cues is not null) Last = value.Cues; }
    }
}
