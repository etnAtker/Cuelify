using System.Text.Json;
using Cuelify.Core.Speech;

namespace Cuelify.Core.Translation;

public static class SegmentationRetryRequests
{
    public static TranslationRequest Local(IReadOnlyList<WordToken> words, SegmentationIssue issue,
        SubtitlePipelineProfile profile, TranslationSettings settings)
    {
        var block = PipelinePromptBuilder.CreateBlock(words, issue.Range.First, issue.Range.Last, profile);
        var request = PipelinePromptBuilder.Build(words, block, profile, settings);
        return request with { Messages = request.Messages.Append(new PromptMessage("user",
            "只重新分句本次提供的问题片段，保留完整原文。" + issue.Message + Feedback(issue) +
            "\n请选择自然的提前断点，不要把允许的最大前缀机械当作第一句。尽量保留完整单词和短语；只有原始词时间使完整单词无法满足时长时才拆开。返回完整 texts JSON。")).ToArray() };
    }

    public static TranslationRequest Whole(TranslationRequest original, string? candidate, string error)
    {
        var inspected = candidate is null ? null : original.OutputContract!.InspectRanges(candidate);
        var messages = original.Messages.ToList();
        var details = inspected is { Error: null } ? string.Join("\n", inspected.Issues.Select(Feedback)) : "";
        messages.Add(new("user", "上次结果未通过校验：" + error + "\n" + details +
            (candidate is null ? "" : "\n当前待校验候选（原文仍以本块输入为准）：\n" + candidate) +
            "\n请返回本块完整 texts JSON。拼接 texts 必须逐字等于本块全部原文，不能遗漏末尾、增删文字或标点。参考前后文不输出；请选择自然断点，时间跨度包括停顿。"));
        return original with { Messages = messages };
    }

    public static string Merge(string candidate, int index, string replacement)
    {
        using var whole = JsonDocument.Parse(candidate);
        using var part = JsonDocument.Parse(replacement);
        var rows = whole.RootElement.GetProperty("texts").EnumerateArray().Select(row => row.GetString()!).ToList();
        rows.RemoveAt(index);
        rows.InsertRange(index, part.RootElement.GetProperty("texts").EnumerateArray().Select(row => row.GetString()!));
        return JsonSerializer.Serialize(new SegmentationTexts(rows), TranslationJson.Default.SegmentationTexts);
    }

    private static string Feedback(SegmentationIssue issue) =>
        $"\n问题原文：{issue.Text}\n第一条允许的最大原文前缀：{issue.MaximumPrefix}\n超出此前缀的后续原文必须完整保留：{issue.RequiredTail}";
}
