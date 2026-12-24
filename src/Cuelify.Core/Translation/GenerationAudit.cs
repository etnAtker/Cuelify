namespace Cuelify.Core.Translation;

// 每次调用持有独立记录，不绑定提供商，也不进入生成参数或缓存身份。
public interface IGenerationRequestAudit
{
    string Id { get; }
    Task RequestAsync(string protocol, string body, string preparation = "");
    Task ResponseAsync(string body, string finishReason = "", int? generatedTokens = null);
    Task ValidationAsync(string state, string detail, string candidate = "", IReadOnlyList<string>? acceptedIds = null);
}

public sealed record GenerationAuditRecord
{
    public int SchemaVersion { get; init; } = 1;
    public string Id { get; init; } = "";
    public string RunId { get; init; } = "";
    public string Unit { get; init; } = "";
    public string Kind { get; init; } = "";
    public int Attempt { get; init; }
    public string ParentId { get; init; } = "";
    public string ModelIdentity { get; init; } = "";
    public string ModelName { get; init; } = "";
    public int? FirstWord { get; init; }
    public int? LastWord { get; init; }
    public string[] CueIds { get; init; } = [];
    public string LogicalRequest { get; init => field = value ?? ""; } = "";
    public string Protocol { get; set; } = "";
    public string Request { get; set; } = "";
    public string Preparation { get; set; } = "";
    public string Response { get; set; } = "";
    public string Content { get; set; } = "";
    public string Candidate { get; set; } = "";
    public string FinishReason { get; set; } = "";
    public int? GeneratedTokens { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public string State { get; set; } = "准备请求";
    public string Detail { get; set; } = "";
    public string CacheSource { get; init; } = "";
    public string[] AcceptedIds { get; set; } = [];
    public GenerationAuditReference[] Origins { get; init => field = value ?? []; } = [];
}

public sealed record GenerationAuditReference(string Directory, string Id);
