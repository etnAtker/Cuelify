using System.Text;
using System.Globalization;
using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;

namespace Cuelify.Core.Translation;

public static class PipelineDisplay
{
    public static (IReadOnlyList<SubtitleCue> Cues, IReadOnlyList<SourceWordRange> Ranges) Build(IReadOnlyList<WordToken> words,
        IReadOnlyList<SourceWordRange> segments, SubtitlePipelineProfile profile, TimeSpan duration)
    {
        var cues = new List<SubtitleCue>(); var ranges = new List<SourceWordRange>();
        int next = 0;
        foreach (var range in segments)
        {
            if (range.First != next || range.Last < range.First || range.Last >= words.Count) throw new InvalidDataException("字幕词范围未完整覆盖原文。");
            var slice = words.Skip(range.First).Take(range.Last - range.First + 1).ToArray();
            var start = slice.Min(w => w.Start); var end = slice.Max(w => w.End);
            var cue = new SubtitleCue("", start, end, string.Concat(slice.Select(w => w.Text)));
            // 重叠语音及同一时刻的零时长标点共屏，保留连续源文引用。
            if (cues.Count > 0 && (start < cues[^1].End || start == cues[^1].Start))
            {
                var prior = cues[^1];
                cue = prior with { End = end > prior.End ? end : prior.End, SourceText = prior.SourceText + cue.SourceText };
                ranges[^1] = new(ranges[^1].First, range.Last); cues[^1] = cue;
            }
            else { cues.Add(cue); ranges.Add(range); }
            next = range.Last + 1;
        }
        if (next != words.Count) throw new InvalidDataException("字幕未覆盖全部词。");
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var available = i + 1 < cues.Count ? cues[i + 1].Start : duration;
            var requested = cue.Start + TimeSpan.FromSeconds(profile.MinimumCueSeconds);
            var cap = cue.Start + TimeSpan.FromSeconds(profile.MaximumCueSeconds);
            var end = requested > cue.End ? new[] { requested, available, cap }.Min() : cue.End;
            if (end <= cue.Start) end = new[] { cue.Start + TimeSpan.FromMilliseconds(1), available }.Min();
            if (end <= cue.Start || end - cue.Start > TimeSpan.FromSeconds(profile.MaximumCueSeconds) + TimeSpan.FromMilliseconds(1))
                throw new InvalidDataException("字幕源文时间超出管线限制，请调整分句或最长显示时间。");
            cues[i] = cue with { Id = $"cue-{i + 1:000000}", End = end };

        }
        return (cues, ranges);
    }

    public static int CharacterCount(string text) => text.EnumerateRunes().Count(r => r.Value is not ('\r' or '\n'));

    public static string Wrap(string text, int lineCharacters)
    {
        if (lineCharacters <= 0) throw new ArgumentOutOfRangeException(nameof(lineCharacters));
        // 已有换行保留；新增换行不删除空格，也不切开组合字符或连续的英文单词。
        return string.Join('\n', text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').Select(WrapLine));

        string WrapLine(string line)
        {
            var elements = new List<string>();
            var enumerator = StringInfo.GetTextElementEnumerator(line);
            while (enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
            var visibleEnd = elements.Count;
            while (visibleEnd > 0 && string.IsNullOrWhiteSpace(elements[visibleEnd - 1])) visibleEnd--;
            var lines = new List<string>();
            var start = 0;
            while (visibleEnd - start > lineCharacters)
            {
                var remaining = visibleEnd - start;
                var target = start + (int)Math.Ceiling((double)remaining / (int)Math.Ceiling((double)remaining / lineCharacters));
                var maximum = start + lineCharacters;
                var candidates = Enumerable.Range(start + 1, maximum - start).Where(CanBreak).ToArray();
                var natural = candidates.Where(i => i >= start + Math.Max(1, (target - start) / 2) &&
                    (string.IsNullOrWhiteSpace(elements[i - 1]) || "，。！？；：、,.!?;:".Contains(elements[i - 1], StringComparison.Ordinal))).ToArray();
                var split = (natural.Length > 0 ? natural : candidates).OrderBy(i => Math.Abs(i - target)).FirstOrDefault();
                // 单个英文长词或标点组合超出行宽时保持完整，行宽是排版目标。
                if (split == 0) split = Enumerable.Range(maximum + 1, elements.Count - maximum).First(CanBreak);
                while (split < elements.Count && string.IsNullOrWhiteSpace(elements[split])) split++;
                lines.Add(string.Concat(elements.Skip(start).Take(split - start)));
                start = split;
            }
            if (start < elements.Count || lines.Count == 0) lines.Add(string.Concat(elements.Skip(start)));
            return string.Join('\n', lines);

            bool CanBreak(int i)
            {
                if (i == elements.Count) return true;
                var next = i; var previous = i - 1;
                while (next < elements.Count && string.IsNullOrWhiteSpace(elements[next])) next++;
                while (previous >= start && string.IsNullOrWhiteSpace(elements[previous])) previous--;
                return previous >= start && next < elements.Count &&
                    !ClosingPunctuation.Contains(elements[next], StringComparison.Ordinal) &&
                    !OpeningPunctuation.Contains(elements[previous], StringComparison.Ordinal) &&
                    !(WordPart(elements[i - 1]) && WordPart(elements[i]));
            }
        }

        static bool WordPart(string element) => element.EnumerateRunes().First() is var rune &&
            (rune.Value < 0x2e80 && Rune.IsLetterOrDigit(rune) || element is "_" or "'" or "’" or "-" or ".");
    }

    private const string ClosingPunctuation = "，。！？；：、,.!?;:)]}）］｝」』】〉》”’ぁぃぅぇぉっゃゅょァィゥェォッャュョー";
    private const string OpeningPunctuation = "([{（［｛「『【〈《“‘";

}
