using System.Text;
using Cuelify.Core.Speech;
using Cuelify.Core.Translation;

namespace Cuelify.Core.Subtitles;

public sealed record SubtitleCue(string Id, TimeSpan Start, TimeSpan End, string SourceText, string? TranslatedText = null);
public sealed record CueBuilderOptions
{
    public TimeSpan ZeroDurationTolerance { get; init; } = TimeSpan.FromMilliseconds(500);
}

public sealed class CueBuilder
{
    public IReadOnlyList<SubtitleCue> Build(IReadOnlyList<WordToken> words, CueBuilderOptions? options = null) => BuildWithRanges(words.OrderBy(w => w.Start).ToArray(), options).Cues;

    public SubtitlePipelineResult BuildWithRanges(IReadOnlyList<WordToken> words, CueBuilderOptions? options = null)
    {
        options ??= new CueBuilderOptions();
        if (words.Zip(words.Skip(1)).Any(pair => pair.First.Start > pair.Second.Start))
            throw new InvalidDataException("识别词顺序无效，不能建立连续词范围。");
        if (options.ZeroDurationTolerance < TimeSpan.FromMilliseconds(1) || options.ZeroDurationTolerance > TimeSpan.FromSeconds(7))
            throw new ArgumentException("零时长字幕的显示时长应为 1～7000 毫秒。");
        return BuildSentences(words, options.ZeroDurationTolerance);
    }

    private static SubtitlePipelineResult BuildSentences(IReadOnlyList<WordToken> words, TimeSpan zeroDurationTolerance)
    {
        ValidateWords(words);
        // 先确定文本边界，零时长词和时间间隔均不能创建句子边界。
        var ends = SentenceEnds(words);
        var ranges = new List<SourceWordRange>();
        var first = 0;
        for (var i = 0; i < words.Count; i++)
        {
            if (i > first && words[i - 1].SpeakerId is { } previous && words[i].SpeakerId is { } speaker && previous != speaker)
            { ranges.Add(new(first, i - 1)); first = i; }
            if (ends.Contains(i)) { ranges.Add(new(first, i)); first = i + 1; }
        }
        if (first < words.Count) ranges.Add(new(first, words.Count - 1));

        // 句界由文本确定；原生时间重叠不合句，仅为整句零时长补显示时间。
        var cues = ranges.Select((range, index) =>
        {
            var sentence = words.Skip(range.First).Take(range.Last - range.First + 1);
            var start = words[range.First].Start;
            var end = sentence.Max(w => w.End);
            if (end == start)
            {
                end = start + zeroDurationTolerance;
                if (index + 1 < ranges.Count)
                {
                    var nextStart = words[ranges[index + 1].First].Start;
                    // SRT 使用毫秒；同起点或不足一个可显示间隔时，保留独立且有效的字幕。
                    if (nextStart < end && nextStart.Ticks / TimeSpan.TicksPerMillisecond > start.Ticks / TimeSpan.TicksPerMillisecond)
                        end = nextStart;
                }
            }
            return new SubtitleCue($"cue-{index + 1:000000}", start, end, Join(sentence));
        }).ToArray();
        return new(cues, ranges.ToArray(), 0, 0);
    }

    private static void ValidateWords(IReadOnlyList<WordToken> words)
    {
        if (words.Any(word => word.Start < TimeSpan.Zero || word.End < word.Start || string.IsNullOrWhiteSpace(word.Text)))
            throw new InvalidDataException("词文本或时间戳无效，不能构建字幕。");
    }

    private static HashSet<int> SentenceEnds(IReadOnlyList<WordToken> words)
    {
        var ends = new HashSet<int>();
        for (var i = 0; i < words.Count; i++)
        {
            var text = words[i].Text.TrimEnd().TrimEnd(ClosingCharacters.ToCharArray()).TrimEnd();
            if (text.Length == 0 || !EndsSentence(text)) continue;
            // 闭引号/括号可能是独立的 ASR 词，将它们与句末标点留在同一句。
            while (i + 1 < words.Count && words[i + 1].Text.Trim() is { Length: > 0 } tail &&
                IsSentenceTail(tail)) i++;
            ends.Add(i);
        }
        return ends;
    }

    private const string ClosingCharacters = ")]}）］｝」』】〉》”’\"'";
    private static bool IsSentenceTail(string text) => text.Trim() is { Length: > 0 } tail &&
        tail.All(c => ClosingCharacters.Contains(c) || ".!?。！？".Contains(c));

    private static string Join(IEnumerable<WordToken> words)
    {
        var builder = new StringBuilder();
        foreach (var word in words)
        {
            var text = word.Text.Trim();
            if (builder.Length > 0 && !IsCjk(builder[^1]) && !IsCjk(text[0]) &&
                !".,!?;:，。！？；：、)]}”’".Contains(text[0]) && !"([{“‘".Contains(builder[^1])) builder.Append(' ');
            builder.Append(text);
        }
        return builder.ToString();
    }

    private static bool EndsSentence(string text) => ".!?。！？".Contains(text.TrimEnd()[^1]);
    private static bool IsCjk(char value) => value is >= '\u2e80' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';
}
