using System.Net;
using System.Text;
using System.Text.Json;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Translation;
using Cuelify.Infrastructure.Translation.Local;
using Xunit;

namespace Cuelify.Tests;

public sealed class GenerationAuditTests
{
    private static TranslationRequest Request(string id = "a") => new PromptBuilder().Build(PromptPresets.BatchSubtitles,
        new(), [TranslationPromptTests.Cue(id)], []);
    private const string Key = "private-test-credential-12345";

    [Fact]
    public async Task CapturesActualBodyRawEnvelopeAndMalformedFinishWithoutCredentials()
    {
        using var directory = new TestDirectory(); string sent = "";
        const string raw = "{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"{\",\"reasoning_content\":\"服务返回的额外内容\"}}],\"usage\":{\"completion_tokens\":7}}";
        using var http = new HttpClient(new CloudTranslationTests.Handler(async (request, token) =>
        {
            sent = await request.Content!.ReadAsStringAsync(token);
            Assert.Equal(Key, request.Headers.Authorization!.Parameter);
            return new(HttpStatusCode.OK) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };
        }));
        var engine = new DeepSeekOfficialProvider(http, () => Key, new() { BaseUrl = "https://api.deepseek.com", Model = "test-model",
            AdditionalParametersJson = "{\"response_format\":{\"type\":\"json_object\"}}" }, new(false));
        var audit = new GenerationAuditTrail(directory.Path, "测试", [Key]);
        await Assert.ThrowsAsync<InvalidDataException>(() => audit.SendAsync(engine, Request(), "batch", "翻译生成", 1, default));
        var record = await GenerationAuditTrail.ReadAsync(directory.Path, Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path)).Id);
        Assert.Equal(sent, record!.Request); Assert.Equal(raw, record.Response); Assert.Equal("请求失败", record.State);
        Assert.Equal("length", record.FinishReason); Assert.Equal(7, record.GeneratedTokens);
        Assert.Contains("response_format", record.Request); Assert.Contains("reasoning_content", record.Response);
        foreach (var file in Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(Key, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceErrorBodyAndCredentialEchoAreNeverPersisted(bool echoed)
    {
        using var directory = new TestDirectory();
        using var http = new HttpClient(new CloudTranslationTests.Handler((_, _) => Task.FromResult(echoed
            ? CloudTranslationTests.Success(Key)
            : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("原始服务错误：" + Key) })));
        var engine = new OpenAiCompatibleTranslationEngine(http, () => Key, new() { BaseUrl = "https://test.example", Model = "test" });
        var audit = new GenerationAuditTrail(directory.Path, "测试", [Key]);
        var exception = await Record.ExceptionAsync(() => audit.SendAsync(engine, Request(), "batch", "翻译生成", 1, default));
        Assert.NotNull(exception);
        var record = await GenerationAuditTrail.ReadAsync(directory.Path, Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path)).Id);
        Assert.Empty(record!.Response);
        if (!echoed) Assert.Equal("HTTP 401", record.Detail);
        foreach (var file in Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories))
        { var text = await File.ReadAllTextAsync(file); Assert.DoesNotContain(Key, text); Assert.DoesNotContain("原始服务错误", text); }
    }

    [Fact]
    public async Task AuditWriteFailureDoesNotReplaySuccessfulInference()
    {
        using var directory = new TestDirectory(); await File.WriteAllTextAsync(Path.Combine(directory.Path, "Audit"), "阻止创建审计目录");
        var calls = 0; var warnings = 0;
        using var http = new HttpClient(new CloudTranslationTests.Handler((_, _) =>
        { calls++; return Task.FromResult(CloudTranslationTests.Success("有效返回")); }));
        var engine = new OpenAiCompatibleTranslationEngine(http, () => Key, new() { BaseUrl = "https://test.example", Model = "test" });
        var audit = new GenerationAuditTrail(directory.Path, "测试", [Key], _ => warnings++);
        Assert.Equal("有效返回", (await audit.SendAsync(engine, Request(), "batch", "翻译生成", 1, default)).Content);
        Assert.Equal(1, calls); Assert.True(warnings > 0); Assert.NotEmpty(audit.Warning);
    }

    [Fact]
    public async Task UnicodeEncodedCredentialEchoIsRejectedBeforeRawResponsePersistence()
    {
        using var directory = new TestDirectory();
        var encoded = string.Concat(Key.Select(character => "\\u" + ((int)character).ToString("x4")));
        var raw = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"" + encoded + "\"}}]}";
        using var http = new HttpClient(new CloudTranslationTests.Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(raw, Encoding.UTF8, "application/json") })));
        var engine = new OpenAiCompatibleTranslationEngine(http, () => Key, new() { BaseUrl = "https://test.example", Model = "test" });
        var audit = new GenerationAuditTrail(directory.Path, "测试", [Key]);
        await Assert.ThrowsAsync<InvalidDataException>(() => audit.SendAsync(engine, Request(), "batch", "翻译生成", 1, default));
        var record = await GenerationAuditTrail.ReadAsync(directory.Path, Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path)).Id);
        Assert.Empty(record!.Response);
        foreach (var file in Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories))
        { var text = await File.ReadAllTextAsync(file); Assert.DoesNotContain(Key, text); Assert.DoesNotContain(encoded, text); }
    }

    [Fact]
    public async Task LocalRecordsActualGrammarStreamAndStoppingEvidence()
    {
        using var directory = new TestDirectory(); string sent = "";
        const string stream = "data: {\"content\":\"{\\\"a\\\":\\\"你好。\\\"}\",\"stop\":true,\"stop_type\":\"eos\",\"tokens_predicted\":9,\"truncated\":false}\n\n";
        using var http = new HttpClient(new CloudTranslationTests.Handler(async (request, token) =>
        {
            sent = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") };
        })) { BaseAddress = new("http://127.0.0.1/") };
        var request = Request(); var protocol = new LlamaServerProtocol(http, 4096, 256);
        var engine = new ProtocolEngine(protocol);
        var audit = new GenerationAuditTrail(directory.Path, "本地测试");
        var response = await audit.SendAsync(engine, request, "batch", "翻译生成", 1, default);
        await response.Audit!.ValidationAsync("已接受", "测试校验通过。", acceptedIds: ["a"]);
        var record = await GenerationAuditTrail.ReadAsync(directory.Path, response.Audit.Id);
        Assert.Equal(sent, record!.Request); Assert.Equal(stream, record.Response);
        Assert.Equal("eos", record.FinishReason); Assert.Equal(9, record.GeneratedTokens);
        using var body = JsonDocument.Parse(record.Request);
        Assert.Equal(OutputGrammarCompiler.Compile(request.OutputContract!), body.RootElement.GetProperty("grammar").GetString());
        Assert.Equal("服务端最终提示词", body.RootElement.GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task PartialTranslationAndCacheOriginsRemainTraceableWithoutNewRequests()
    {
        using var directory = new TestDirectory(); var calls = 0;
        using var http = new HttpClient(new CloudTranslationTests.Handler(async (request, token) =>
        {
            await request.Content!.ReadAsStringAsync(token);
            return CloudTranslationTests.Success(++calls == 1 ? "{\"a\":\"甲\"}" : "{\"b\":\"乙\"}");
        }));
        var engine = new OpenAiCompatibleTranslationEngine(http, () => Key, new() { BaseUrl = "https://test.example", Model = "test" });
        var cues = new[] { TranslationPromptTests.Cue("a"), TranslationPromptTests.Cue("b", start: 2) };
        var service = new TranslationOrchestrator(engine, directory.Path, audit: new(directory.Path, "测试", [Key]));
        Assert.True((await service.TranslateAsync(cues, PromptPresets.BatchSubtitles, new() { RetryDelay = TimeSpan.Zero })).IsComplete);
        var records = await GenerationAuditTrail.ListAsync(directory.Path);
        var batch = Assert.Single(records, record => record.State == "部分接受");
        Assert.Equal(new[] { "a" }, batch.AcceptedIds);
        var supplement = Assert.Single(records, record => record.Kind == "单条补翻"); Assert.Equal(batch.Id, supplement.ParentId);
        var resumed = await new TranslationOrchestrator(engine, directory.Path, audit: new(directory.Path, "测试", [Key]))
            .TranslateAsync(cues, PromptPresets.BatchSubtitles, new());
        Assert.Equal(0, resumed.EngineCalls); Assert.Equal(2, calls);
        var cache = Assert.Single(await GenerationAuditTrail.ListAsync(directory.Path), record => record.Kind == "缓存命中");
        Assert.Equal(2, cache.Origins.Length);
        Assert.Contains(cache.Origins, origin => origin.Id == batch.Id); Assert.Contains(cache.Origins, origin => origin.Id == supplement.Id);
    }

    private sealed class ProtocolEngine(LlamaServerProtocol protocol) : ITranslationEngine
    {
        public string CacheIdentity => "local-protocol-fixture";
        public async Task<TranslationResponse> TranslateAsync(TranslationRequest request, CancellationToken token) =>
            new((await protocol.CompleteAsync("服务端最终提示词", null, token, request)).Content);
    }
}
