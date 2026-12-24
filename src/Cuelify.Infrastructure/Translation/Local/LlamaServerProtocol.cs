using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cuelify.Core.Translation;

namespace Cuelify.Infrastructure.Translation.Local;

internal sealed record ChatMessage(string role, string content);
internal sealed record TemplateRequest(ChatMessage[] messages, bool add_generation_prompt);
internal sealed record TokenizeRequest(string content, bool add_special, bool parse_special);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TemplateRequest))]
[JsonSerializable(typeof(TokenizeRequest))]
[JsonSerializable(typeof(JsonObject))]
internal partial class LlamaJson : JsonSerializerContext;

// 预览和生成共用服务端模板、分词及同一份最终提示词。
public sealed class LlamaServerProtocol(HttpClient http, uint contextSize, int maximumTokens, InferenceParameters? defaults = null)
{
    public async Task ValidateCapacityAsync(int concurrency, CancellationToken token)
    {
        using var response = await http.GetAsync("props", token);
        CheckResponse(response);
        var json = await ReadJsonAsync(response, token);
        if (!json.TryGetProperty("total_slots", out var slots) || slots.GetInt32() < concurrency ||
            !json.TryGetProperty("default_generation_settings", out var settings) ||
            !settings.TryGetProperty("n_ctx", out var context) || context.GetInt64() < contextSize)
            throw new LocalTranslationException("ServerCapacity", "本地服务的并发数或每条上下文长度不足，请检查运行包版本和显存。");
    }

    public Task<PreparedInferencePrompt> PrepareAsync(TranslationRequest request, CancellationToken token)
    {
        request.Parameters.Validate();
        var budget = request.Parameters.MaximumTokens ?? maximumTokens;
        return EmbeddedPromptBudget.PrepareAsync(request, RenderAsync, contextSize, budget, token);
    }

    private async Task<(string Prompt, int Tokens)> RenderAsync(IReadOnlyList<PromptMessage> messages, CancellationToken token)
    {
        using var rendered = await http.PostAsJsonAsync("apply-template",
            new TemplateRequest(messages.Select(m => new ChatMessage(m.Role, m.Content)).ToArray(), true),
            LlamaJson.Default.TemplateRequest, token);
        CheckResponse(rendered);
        var template = await ReadJsonAsync(rendered, token);
        if (!template.TryGetProperty("prompt", out var value) || value.ValueKind != JsonValueKind.String)
            throw new LocalTranslationException("ServerIncompatible", "本地服务没有返回有效的模型提示词模板。");
        var prompt = value.GetString()!;
        using var tokenized = await http.PostAsJsonAsync("tokenize", new TokenizeRequest(prompt, true, true), LlamaJson.Default.TokenizeRequest, token);
        CheckResponse(tokenized);
        var tokens = await ReadJsonAsync(tokenized, token);
        if (!tokens.TryGetProperty("tokens", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new LocalTranslationException("ServerIncompatible", "本地服务没有返回有效的 token 信息。");
        return (prompt, items.GetArrayLength());
    }

    public async Task<LocalCompletion> CompleteAsync(string prompt, IProgress<int>? progress, CancellationToken token, TranslationRequest? stageRequest = null)
    {
        var parameters = stageRequest?.Parameters ?? new();
        var body = new JsonObject
        {
            ["prompt"] = prompt, ["stream"] = true, ["n_predict"] = parameters.MaximumTokens ?? maximumTokens,
            ["temperature"] = parameters.Temperature ?? defaults?.Temperature ?? .7, ["top_p"] = parameters.TopP ?? defaults?.TopP ?? .6,
            ["top_k"] = parameters.TopK ?? defaults?.TopK ?? 20, ["repeat_penalty"] = parameters.RepeatPenalty ?? defaults?.RepeatPenalty ?? 1.05,
            ["repeat_last_n"] = 64, ["min_p"] = 0, ["seed"] = 42,
            ["samplers"] = new JsonArray("penalties", "top_k", "top_p", "temperature"), ["cache_prompt"] = false
        };
        if (stageRequest?.OutputContract is { } contract) body["grammar"] = OutputGrammarCompiler.Compile(contract);
        using var request = new HttpRequestMessage(HttpMethod.Post, "completion")
        {
            Content = JsonContent.Create(body, LlamaJson.Default.JsonObject)
        };
        if (stageRequest?.Audit is { } requestAudit)
            await requestAudit.RequestAsync("llama.cpp /completion", await request.Content.ReadAsStringAsync(token));
        // 流式连接在取消时立即关闭，使 llama-server 撤销该请求并归还 slot。
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        CheckResponse(response);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new LocalTranslationException("ServerIncompatible", "本地服务不支持所需的流式生成接口，请更新 llama.cpp。");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var captured = new CapturedResponseStream(stream, stageRequest?.Audit is not null);
        using var reader = new StreamReader(captured, Encoding.UTF8);
        var output = new StringBuilder();
        var safeResponse = true;
        var events = 0;
        var finish = "";
        int? generated = null;
        try
        {
            while (await reader.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                var data = line[6..];
                if (data == "[DONE]") break;
                using var json = JsonDocument.Parse(data);
                var value = json.RootElement;
                if (value.TryGetProperty("error", out _))
                {
                    safeResponse = false;
                    throw new LocalTranslationException("ServerRequest", "本地服务未能生成译文，请检查模型设置和显存。");
                }
                if (value.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    output.Append(content.GetString());
                if (output.Length > 1_048_576) throw new InvalidDataException("本地服务返回的译文过长。");
                if (value.TryGetProperty("stop", out var stop) && stop.ValueKind == JsonValueKind.True)
                {
                    var count = value.TryGetProperty("tokens_predicted", out var predicted) ? predicted.GetInt32() :
                        value.TryGetProperty("timings", out var timings) && timings.TryGetProperty("predicted_n", out predicted) ? predicted.GetInt32() : 0;
                    var stopType = value.TryGetProperty("stop_type", out var type) ? type.GetString() ?? "none" :
                        value.TryGetProperty("stopped_eos", out var eos) && eos.ValueKind == JsonValueKind.True ? "eos" : "none";
                    var truncated = value.TryGetProperty("truncated", out var truncation) && truncation.ValueKind == JsonValueKind.True;
                    finish = stopType; generated = count;
                    progress?.Report(count);
                    return new(output.ToString(), count, stopType, truncated);
                }
                progress?.Report(++events);
            }
            throw new InvalidDataException("本地服务在生成完成前断开连接，请重试。");
        }
        finally
        {
            if (stageRequest?.Audit is { } responseAudit) await responseAudit.ResponseAsync(safeResponse ? captured.Text : "", finish, generated);
        }
    }

    // 保留读取到的原始 SSE 正文，不通过逐行拼接重新构造响应。
    private sealed class CapturedResponseStream(Stream inner, bool capture) : Stream
    {
        private readonly MemoryStream _received = new();
        public string Text => Encoding.UTF8.GetString(_received.GetBuffer(), 0, checked((int)_received.Length));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count); if (capture) _received.Write(buffer, offset, read); return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var read = await inner.ReadAsync(buffer, token); if (capture) _received.Write(buffer.Span[..read]); return read;
        }
        protected override void Dispose(bool disposing) { if (disposing) _received.Dispose(); base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return json.RootElement.Clone();
    }

    private static void CheckResponse(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var category = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest ? "ServerIncompatible" : "ServerRequest";
        throw new LocalTranslationException(category, $"本地服务请求失败（HTTP {(int)response.StatusCode}），请检查运行包版本和模型设置。");
    }
}
