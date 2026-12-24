using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cuelify.Core.Media;
using Cuelify.Infrastructure.LocalInference;
using Cuelify.Core.Speech;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Storage;
using Cuelify.Infrastructure.Translation.Local;
using Xunit;

namespace Cuelify.Tests;

public sealed class CrispAsrTests
{
    private const string Valid = """
        {"language":"auto","segments":[{"text":"す。え","words":[
          {"word":"す。","start":3.2,"end":3.52},
          {"word":"え","start":3.52,"end":3.52}],"tokens":[-1]}]}
        """;
    [Fact]
    public void NativeWindowsPathsSupportLongProjectDirectories()
    {
        var path = Path.GetFullPath(Path.Combine(new string('a', 180), new string('b', 120), "音频.wav"));
        var native = CrispAsrClient.NativePath(path);
        Assert.Equal(OperatingSystem.IsWindows() ? @"\\?\" + path : path, native);
    }
    [Fact]
    public void NormalizesLanguageCodesAndRejectsLanguagesOutsideAlignerCoverage()
    {
        Assert.Equal("ja", CrispAsrModels.LanguageCode("jpn")); Assert.Equal("zh", CrispAsrModels.LanguageCode("cmn"));
        Assert.Equal("en", CrispAsrModels.LanguageCode("eng")); Assert.Null(CrispAsrModels.LanguageCode(""));
        Assert.Throws<ArgumentException>(() => CrispAsrModels.LanguageCode("tha"));
    }
    [Fact]
    public void UsesMeasuredMillisecondsPreservesPunctuationAndZeroDuration()
    {
        var result = CrispAsrClient.Parse(Valid);
        Assert.Null(result.LanguageCode); Assert.Equal(2, result.Words.Count);
        Assert.Equal("す。", result.Words[0].Text); Assert.Null(result.Words[0].SpeakerId);
        Assert.Equal(TimeSpan.FromMilliseconds(3200), result.Words[0].Start);
        Assert.Equal(result.Words[1].Start, result.Words[1].End);
    }
    [Fact]
    public void NativeOverlappingWordsPreserveTimesAndFlowThroughProgramSegmentation()
    {
        var transcript = CrispAsrClient.Parse("""{"language":"ja","segments":[{"text":"はい","words":[{"word":"はい","start":0,"end":0.32}]},{"text":"はい。次。","words":[{"word":"はい。","start":0.12,"end":0.5},{"word":"次。","start":0.48,"end":0.8}]}]}""");
        Assert.Equal(TimeSpan.FromMilliseconds(120), transcript.Words[1].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(320), transcript.Words[0].End);
        var words = new WordTimelineMerger().Merge([new(new(0, TimeSpan.Zero, TimeSpan.FromSeconds(1), false), transcript)]);
        Assert.Equal(transcript.Words, words);
        var result = Cuelify.Core.Translation.ProgramSegmentation.Build(words, TimeSpan.FromSeconds(1), Cuelify.Core.Translation.SubtitlePipelinePresets.Direct);
        result.ValidateSource(words.Count);
        Assert.Equal(["はいはい。", "次。"], result.Cues.Select(c => c.SourceText));
        Assert.Equal([new Cuelify.Core.Translation.SourceWordRange(0, 1), new(2, 2)], result.Ranges);
        Assert.Equal(TimeSpan.FromMilliseconds(500), result.Cues[0].End);
        Assert.Equal(TimeSpan.FromMilliseconds(480), result.Cues[1].Start);
    }
    [Theory]
    [InlineData("{\"language\":\"ja\",\"segments\":[]}")]
    [InlineData("{\"language\":\"ja\",\"segments\":[{\"text\":\"\",\"words\":[]}]}")]
    public void AcceptsEmptyNativeRecognitionWithoutInventingWords(string json) => Assert.Empty(CrispAsrClient.Parse(json).Words);
    [Fact]
    public async Task ParakeetUsesNativeTimestampsAndDoesNotDependOnAligner()
    {
        using var directory = new TestDirectory();
        var file = directory.File("parakeet.gguf"); await File.WriteAllTextAsync(file, "fixture");
        var options = new CrispAsrOptions(file, file, "missing-aligner.gguf", null, TimeSpan.FromSeconds(30)) { ModelId = CrispAsrModels.Parakeet.Id };
        options.Validate();
        Assert.Equal("ja", options.EffectiveLanguage);
        Assert.Single(options.ModelPaths);
        Assert.Equal(options.Identity, (options with { AlignerPath = "another-missing-aligner.gguf" }).Identity);
        Assert.NotEqual(options.Identity, (options with { ModelId = CrispAsrModels.Default.Id, AlignerPath = file, LanguageCode = "ja" }).Identity);
        var args = CrispAsrClient.Arguments(options, 12345).ToList();
        Assert.Equal("parakeet", args[args.IndexOf("--backend") + 1]);
        Assert.Equal("vulkan", args[args.IndexOf("--gpu-backend") + 1]);
        Assert.Equal("ja", args[args.IndexOf("-l") + 1]);
        Assert.DoesNotContain("-am", args); Assert.DoesNotContain("-n", args);
        Assert.Throws<ArgumentException>(() => (options with { LanguageCode = "en" }).Validate());
        Assert.Equal("ja", CrispAsrModels.LanguageCode("jpn", options.ModelId));
        using var http = new HttpClient(new Handler(request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("punctuation", body); Assert.Contains("require_word_timestamps", body);
            Assert.DoesNotContain("max_tokens", body);
            return new(HttpStatusCode.OK) { Content = new StringContent(Valid) };
        })) { BaseAddress = new("http://127.0.0.1:12345/") };
        var session = new Session(http, "using preferred GPU backend: Vulkan0");
        await using var client = new CrispAsrClient(options, directory.File("work"), session);
        await client.TranscribeAsync(file, default); await client.TranscribeAsync(file, default);
        Assert.Equal(1, session.Starts);
    }
    [Theory]
    [InlineData("3.52", "3.1")]
    [InlineData("3.2", "-1")]
    public void RejectsBackwardOrNegativeWordTimes(string before, string after) =>
        Assert.Throws<InvalidDataException>(() => CrispAsrClient.Parse(Valid.Replace(before, after)));
    [Fact]
    public void RejectsMissingOrInconsistentWords()
    {
        Assert.Throws<InvalidDataException>(() => CrispAsrClient.Parse(Valid.Replace("\"す。え\"", "\"違う\"")));
        Assert.Throws<InvalidDataException>(() => CrispAsrClient.Parse("""{"language":"ja","segments":[{"text":"発話"}]}"""));
    }
    [Fact]
    public void PreservesActualWhitespaceForSpaceDelimitedLanguagesWithoutInventingText()
    {
        var result = CrispAsrClient.Parse("""{"language":"en","segments":[{"text":"Hello  world.","words":[{"word":"Hello","start":0,"end":0.8},{"word":"world.","start":0.9,"end":1.6}]}]}""");
        Assert.Equal("Hello  world.", string.Concat(result.Words.Select(w => w.Text)));
        Assert.Equal("  world.", result.Words[1].Text); Assert.Equal(TimeSpan.FromMilliseconds(900), result.Words[1].Start);
        Assert.Throws<InvalidDataException>(() => CrispAsrClient.Parse("{}"));
    }
    [Fact]
    public void ReusesTimelineMergerAndRetainsBoundaryPunctuation()
    {
        var words = new WordTimelineMerger().Merge([
            new(new(0, TimeSpan.Zero, TimeSpan.FromSeconds(2), true), new("ja", [new("す", TimeSpan.FromSeconds(1.8), TimeSpan.FromSeconds(1.95), null)])),
            new(new(1, TimeSpan.FromSeconds(1.75), TimeSpan.FromSeconds(3), false), new("ja", [new("す。", TimeSpan.FromSeconds(.05), TimeSpan.FromSeconds(.2), null)]))]);
        Assert.Single(words); Assert.Equal("す。", words[0].Text); Assert.Equal(TimeSpan.FromSeconds(1.8), words[0].Start);
    }
    private sealed class Session(HttpClient http, string diagnostic) : ILocalServerSession
    {
        public HttpClient Http => http;
        public string Diagnostic => diagnostic;
        public int? ProcessId => 42;
        public bool IsRunning => true;
        public int Starts, Stops;
        private bool _started;
        public async Task EnsureStartedAsync(CancellationToken token, Func<CancellationToken, Task>? prepare = null,
            Func<HttpClient, CancellationToken, Task>? validate = null, Action<LocalServerState>? progress = null)
        {
            if (_started) return;
            if (prepare is not null) await prepare(token);
            if (validate is not null) await validate(http, token);
            _started = true; Starts++;
        }
        public Task<bool> IsReadyAsync(CancellationToken token) => Task.FromResult(_started);
        public Task StopAsync() { Stops++; _started = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => new(StopAsync());
    }
    [Fact]
    public async Task AdapterReusesResidentServerAndSendsStrictWordProtocol()
    {
        using var directory = new TestDirectory();
        var file = directory.File("模型 空格.gguf"); await File.WriteAllTextAsync(file, "fixture");
        var requests = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.RequestUri!.AbsolutePath);
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("verbose_json", body); Assert.Contains("require_word_timestamps", body);
            Assert.Contains("strict_pipeline", body); Assert.Contains("chunk_seconds", body);
            requests++; return new(HttpStatusCode.OK) { Content = new StringContent(Valid) };
        })) { BaseAddress = new("http://127.0.0.1:12345/") };
        var session = new Session(http, "using preferred GPU backend: Vulkan0");
        var options = new CrispAsrOptions(file, file, file, "ja", TimeSpan.FromSeconds(30));
        var previousIdentity = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Program = ModelFileVersion.Read(file),
            Libraries = Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.dll").Order(StringComparer.Ordinal).Select(ModelFileVersion.Read).ToArray(),
            Model = ModelFileVersion.Read(file), Aligner = ModelFileVersion.Read(file), LanguageCode = "ja",
            Protocol = "crisp-qwen-http-words-v1", Temperature = 0, MaximumTokens = 4096, Backend = "vulkan" })));
        Assert.Equal(previousIdentity, options.Identity);
        await using (var client = new CrispAsrClient(options, directory.File("work"), session))
        {
            Assert.Equal(2, (await client.TranscribeAsync(file, default)).Words.Count);
            await client.TranscribeAsync(file, default);
            Assert.Equal(1, session.Starts); Assert.Equal(2, requests);
        }
        Assert.Equal(1, session.Stops);
        var args = CrispAsrClient.Arguments(options, 12345).ToList();
        Assert.Contains("--server", args); Assert.DoesNotContain("-f", args);
        Assert.Equal("1", args[args.IndexOf("--server-workers") + 1]);
        Assert.Equal("0", args[args.IndexOf("--chunk-seconds") + 1]);
        await using var cpu = new CrispAsrClient(options, directory.File("cpu"), new Session(http, "CPU"));
        await Assert.ThrowsAsync<CrispAsrException>(() => cpu.TranscribeAsync(file, default));
    }
    [Fact]
    public async Task TimeoutStopsNativeComputationAndServerErrorsAreNotPersisted()
    {
        using var directory = new TestDirectory();
        var file = directory.File("model"); await File.WriteAllTextAsync(file, "fixture");
        using var http = new HttpClient(new AsyncHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new(HttpStatusCode.OK);
        })) { BaseAddress = new("http://127.0.0.1:12345/"), Timeout = Timeout.InfiniteTimeSpan };
        var session = new Session(http, "using preferred GPU backend: Vulkan0");
        await using var client = new CrispAsrClient(new(file, file, file, "ja", TimeSpan.FromMilliseconds(50)), directory.File("work"), session);
        await Assert.ThrowsAsync<TimeoutException>(() => client.TranscribeAsync(file, default));
        Assert.Equal(1, session.Stops);
        using var errorHttp = new HttpClient(new Handler(_ => new(HttpStatusCode.BadRequest) { Content = new StringContent("PRIVATE_ERROR_BODY") }))
            { BaseAddress = http.BaseAddress };
        await using var failed = new CrispAsrClient(new(file, file, file, "ja", TimeSpan.FromSeconds(1)), directory.File("failed"), new Session(errorHttp, session.Diagnostic));
        var exception = await Assert.ThrowsAsync<CrispAsrException>(() => failed.TranscribeAsync(file, default));
        Assert.Contains("400", exception.Message); Assert.DoesNotContain("PRIVATE_ERROR_BODY", exception.Message);
        Assert.Empty(Directory.GetFiles(directory.File("failed"), "*.json", SearchOption.AllDirectories));
    }
    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token); }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request)); }
    private sealed class Progress : IProgress<ModelDownloadProgress> { public void Report(ModelDownloadProgress value) { } }
    [Fact]
    public async Task SharedInstallerResolvesCrispVulkanPackageAndPreservesBundledFiles()
    {
        using var directory = new TestDirectory(); using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var name in new[] { "bin/crispasr.exe", "bin/ggml-vulkan.dll", "bin/LICENSE", "bin/THIRD_PARTY_NOTICES.txt" })
            { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write("fixture"); }
        var bytes = stream.ToArray(); var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var http = new HttpClient(new Handler(request => new(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.Host == "api.github.com" ? new StringContent(JsonSerializer.Serialize(new[] {
                new {tag_name="v-test",draft=false,assets=new[] { new {name="crispasr-windows-x86_64-vulkan.zip",
                    browser_download_url="https://github.com/CrispStrobe/CrispASR/releases/download/v-test/package.zip",size=bytes.Length,digest="sha256:"+hash}}}}))
                : request.RequestUri.Host == "raw.githubusercontent.com" ? new StringContent("MIT") : new ByteArrayContent(bytes)
        }));
        var installation = await new LlamaPackageService(http, RuntimePackageSource.Crisp).DownloadAsync(directory.File("配置"), new Progress(), default);
        Assert.Contains("CrispASR", installation.ServerPath); Assert.Equal("crispasr.exe", Path.GetFileName(installation.ServerPath));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(installation.ServerPath)!, "THIRD_PARTY_NOTICES.txt")));
    }
}
