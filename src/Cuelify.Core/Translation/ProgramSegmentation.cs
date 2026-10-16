using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;

namespace Cuelify.Core.Translation;

public static class ProgramSegmentation
{
    public static SubtitlePipelineResult Build(IReadOnlyList<WordToken> words, TimeSpan duration,
        SubtitlePipelineProfile profile, TimeSpan? zeroDurationTolerance = null)
    {
        profile.ValidateSegmentation();
        var result = new CueBuilder().BuildWithRanges(words, new()
        {
            ZeroDurationTolerance = zeroDurationTolerance ?? TimeSpan.FromMilliseconds(500)
        });
        // 先分句再计算整句时码；只在可用静音中延长显示，不修改原始词时码。
        var cues = result.Cues.Select((cue, index) =>
        {
            var available = index + 1 < result.Cues.Count ? result.Cues[index + 1].Start : duration;
            var end = cue.End;
            // 只在存在有效显示间隙时限制人工补时；原生重叠和文本句界均保持。
            var range = result.Ranges[index];
            if (end > available && available.Ticks / TimeSpan.TicksPerMillisecond > cue.Start.Ticks / TimeSpan.TicksPerMillisecond &&
                words.Skip(range.First).Take(range.Last - range.First + 1).Max(w => w.End) == cue.Start) end = available;
            var target = cue.Start + TimeSpan.FromSeconds(profile.MinimumCueSeconds);
            if (target > end && available > end) end = new[] { target, available }.Min();
            return cue with { End = end };
        }).ToArray();
        result = result with { Cues = cues }; result.ValidateSource(words.Count);
        return result;
    }
}
