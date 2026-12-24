using System.Text.Json;
using System.Text.Json.Nodes;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Storage;

namespace Cuelify.Infrastructure.Translation;

// 审计文件与结果缓存独立；写入故障不能触发新的生成调用。
public sealed class GenerationAuditTrail(string directory, string modelName, IEnumerable<string>? secrets = null, Action<string>? warning = null)
{
    private readonly string _directory = directory;
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _last = new(StringComparer.Ordinal);
    private readonly string[] _secrets = (secrets ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
    public string Warning { get; private set; } = "";
    public string DirectoryPath => _directory;

    public async Task<TranslationResponse> SendAsync(ITranslationEngine engine, TranslationRequest request, string unit, string kind,
        int attempt, CancellationToken token, string parentId = "")
    {
        var audit = Create(engine, request, unit, kind, attempt, parentId.Length > 0 ? parentId : _last.GetValueOrDefault(unit) ?? "");
        _last[unit] = audit.Id;
        await audit.SaveAsync();
        try
        {
            var response = await engine.TranslateAsync(request with { Audit = audit }, token);
            audit.Record.Content = response.Content;
            await audit.ValidationAsync("待校验", "生成已返回，尚未通过业务校验。");
            return response with { Audit = audit };
        }
        catch (Exception e)
        {
            // 只记录安全分类；不保存 exception 正文或原始服务错误正文。
            var detail = e switch
            {
                TranslationServiceException service => $"HTTP {(int)service.StatusCode}",
                Local.PromptCapacityException => "提示词容量不足，按现有规则缩小请求。",
                TimeoutException => "请求超时。",
                OperationCanceledException => "请求已取消或中断；收到的返回可能不完整。",
                InvalidDataException => "返回结构或生成结束状态无效。",
                _ => "请求未完成：" + e.GetType().Name
            };
            await audit.ValidationAsync(e is OperationCanceledException ? "已取消" : "请求失败", detail);
            throw;
        }
    }

    public async Task<IGenerationRequestAudit> CacheAsync(ITranslationEngine engine, TranslationRequest request, string unit, string source, string content,
        IReadOnlyList<string>? acceptedIds = null, string originalAuditId = "", string originalDirectory = "",
        IReadOnlyList<GenerationAuditReference>? origins = null, string candidate = "")
    {
        origins ??= originalAuditId.Length > 0 && originalDirectory.Length > 0 ? [new(originalDirectory, originalAuditId)] : [];
        var audit = Create(engine, request, unit, "缓存命中", 0, originalAuditId, source, origins);
        audit.Record.Content = content;
        await audit.ValidationAsync("缓存命中", origins.Count == 0
            ? "本次未发送请求；历史原始请求记录不可用。" : "本次未发送请求；父记录指向原生成调用。", candidate: candidate, acceptedIds: acceptedIds);
        return audit;
    }

    private Entry Create(ITranslationEngine engine, TranslationRequest request, string unit, string kind, int attempt,
        string parent, string cacheSource = "", IReadOnlyList<GenerationAuditReference>? origins = null) => new(this, new()
        {
            Id = _run + "/" + Guid.NewGuid().ToString("N"), RunId = _run, ModelName = modelName, ModelIdentity = engine.CacheIdentity,
            Unit = unit, Kind = kind, Attempt = attempt, ParentId = parent, CacheSource = cacheSource,
            FirstWord = request.OutputContract?.Kind == GenerationOutputKind.Segmentation ? request.OutputContract.FirstWord : null,
            LastWord = request.OutputContract?.Kind == GenerationOutputKind.Segmentation ? request.OutputContract.LastWord : null,
            CueIds = request.OutputContract?.Kind == GenerationOutputKind.Translation ? request.OutputContract.CueIds : [],
            LogicalRequest = JsonSerializer.Serialize(new LogicalRequest(request.Messages, request.Parameters, request.OutputContract), StorageJson.Default.LogicalRequest),
            Origins = origins?.ToArray() ?? []
        });

    private string Safe(string value)
    {
        foreach (var secret in _secrets)
        {
            if (GenerationCredentialSafety.Contains(value, secret)) return "[内容包含认证信息，未保存]";
        }
        return value;
    }

    private void Failed()
    {
        Warning = "部分请求与返回记录未能保存，请检查存储空间和目录权限；已验收结果保留。";
        warning?.Invoke(Warning);
    }

    public static string EntryDirectory(string directory, string id)
    {
        var parts = id.Split('/');
        if (parts.Length != 2 || parts.Any(part => !Guid.TryParseExact(part, "N", out _)))
            throw new InvalidDataException("请求记录编号无效。");
        return Path.Combine(directory, "Audit", parts[0], parts[1]);
    }

    public static async Task<IReadOnlyList<GenerationAuditRecord>> ListAsync(string directory, CancellationToken token = default)
    {
        var root = Path.Combine(directory, "Audit");
        if (!Directory.Exists(root)) return [];
        var records = new List<GenerationAuditRecord>();
        foreach (var run in Directory.EnumerateDirectories(root).Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _)))
            foreach (var entry in Directory.EnumerateDirectories(run).Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _)))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var record = await AtomicFile.ReadJsonAsync<GenerationAuditRecord>(Path.Combine(entry, "record.json"), token);
                    if (record is not null && record.Id == Path.GetFileName(run) + "/" + Path.GetFileName(entry)) records.Add(record);
                }
                catch (InvalidDataException) { /* 损坏的元数据不当作完整请求。 */ }
            }
        return records.OrderBy(record => record.StartedAt).ToArray();
    }

    public static async Task<GenerationAuditRecord?> ReadAsync(string directory, string id, CancellationToken token = default)
    {
        var path = EntryDirectory(directory, id);
        var record = await AtomicFile.ReadJsonAsync<GenerationAuditRecord>(Path.Combine(path, "record.json"), token);
        if (record is null) return null;
        async Task<string> Text(string name) => File.Exists(Path.Combine(path, name)) ? await File.ReadAllTextAsync(Path.Combine(path, name), token) : "";
        record = record with { LogicalRequest = await Text("logical-request.json") };
        record.Request = await Text("request.txt"); record.Response = await Text("response.txt");
        record.Preparation = await Text("preparation.txt"); record.Content = await Text("content.txt"); record.Candidate = await Text("candidate.json");
        return record;
    }

    private sealed class Entry(GenerationAuditTrail owner, GenerationAuditRecord record) : IGenerationRequestAudit
    {
        public GenerationAuditRecord Record { get; } = record;
        public string Id => Record.Id;
        private readonly SemaphoreSlim _gate = new(1);
        public async Task RequestAsync(string protocol, string body, string preparation = "")
        {
            Record.Protocol = protocol; Record.Request = body;
            if (preparation.Length > 0) Record.Preparation = preparation;
            Record.State = "请求中";
            await SaveAsync();
        }
        public async Task ResponseAsync(string body, string finishReason = "", int? generatedTokens = null)
        {
            Record.Response = body; Record.FinishReason = finishReason; Record.GeneratedTokens = generatedTokens;
            await SaveAsync();
        }
        public async Task ValidationAsync(string state, string detail, string candidate = "", IReadOnlyList<string>? acceptedIds = null)
        {
            Record.State = state; Record.Detail = detail; Record.Candidate = candidate;
            Record.AcceptedIds = acceptedIds?.ToArray() ?? []; Record.FinishedAt = DateTimeOffset.UtcNow;
            await SaveAsync();
        }
        public async Task SaveAsync()
        {
            await _gate.WaitAsync();
            try
            {
                var path = EntryDirectory(owner._directory, Id); Directory.CreateDirectory(path);
                async Task Write(string name, string value)
                {
                    if (value.Length > 0) await AtomicFile.WriteTextAsync(Path.Combine(path, name), owner.Safe(value), true, CancellationToken.None);
                }
                await Write("logical-request.json", Record.LogicalRequest);
                await Write("request.txt", Record.Request); await Write("response.txt", Record.Response);
                await Write("preparation.txt", Record.Preparation); await Write("content.txt", Record.Content); await Write("candidate.json", Record.Candidate);
                var metadata = JsonSerializer.SerializeToNode(Record, StorageJson.Default.GenerationAuditRecord)!.AsObject();
                foreach (var name in new[] { "LogicalRequest", "Request", "Response", "Preparation", "Content", "Candidate" }) metadata.Remove(name);
                void Sanitize(JsonNode node)
                {
                    if (node is JsonObject obj)
                        foreach (var (name, value) in obj.ToArray())
                        {
                            if (value is JsonValue leaf && leaf.TryGetValue<string>(out var text)) obj[name] = owner.Safe(text);
                            else if (value is not null) Sanitize(value);
                        }
                    else if (node is JsonArray items)
                        for (var i = 0; i < items.Count; i++)
                            if (items[i] is JsonValue leaf && leaf.TryGetValue<string>(out var text)) items[i] = owner.Safe(text);
                            else if (items[i] is { } child) Sanitize(child);
                }
                Sanitize(metadata);
                await AtomicFile.WriteTextAsync(Path.Combine(path, "record.json"), metadata.ToJsonString(), true, CancellationToken.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { owner.Failed(); }
            finally { _gate.Release(); }
        }
    }
}
