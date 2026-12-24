using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Cuelify.Core.Speech;
using Cuelify.Core.Subtitles;
using Cuelify.Core.Translation;

namespace Cuelify.Infrastructure.Storage;

public static class AtomicFile
{
    public static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken, T? defaults = null) where T : class
    {
        if (!File.Exists(path)) return null;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var type = StorageJson.Files.For<T>();
            if (defaults is null)
                return await JsonSerializer.DeserializeAsync(input, type, cancellationToken) ?? throw new InvalidDataException("缓存为空。");
            if (await JsonNode.ParseAsync(input, cancellationToken: cancellationToken) is not JsonObject node)
                throw new InvalidDataException("缓存不是 JSON 对象。");
            JsonDefaults.FillMissing(node, defaults, type);
            return node.Deserialize(type) ?? throw new InvalidDataException("缓存为空。");
        }
        catch (JsonException) { throw new InvalidDataException($"缓存 JSON 损坏：{Path.GetFileName(path)}。请检查该作业缓存，避免意外重复计费。"); }
    }

    public static Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken, JsonTypeInfo<T>? typeInfo = null) =>
        WriteAsync(path, stream => JsonSerializer.SerializeAsync(stream, value, typeInfo ?? StorageJson.Files.For<T>(), cancellationToken), true, cancellationToken);

    public static Task WriteTextAsync(string path, string text, bool overwrite, CancellationToken cancellationToken) =>
        WriteAsync(path, async stream =>
        {
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            await writer.WriteAsync(text.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }, overwrite, cancellationToken);

    private static async Task WriteAsync(string path, Func<Stream, Task> write, bool overwrite, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await write(output);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string Hash<T>(T value, JsonTypeInfo<T>? typeInfo = null) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo ?? StorageJson.Default.For<T>())));

    public static string HashCues(IReadOnlyList<SubtitleCue> cues, IReadOnlyList<SourceWordRange> ranges) => Hash(new CueOutput(cues, ranges));
    public static string HashWords(IReadOnlyList<WordToken> words, TimeSpan duration) => Hash(new WordOutput(words, duration));
    public static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken, IProgress<Cuelify.Core.Projects.StageWorkProgress>? progress = null)
    {
        await using var file = File.OpenRead(path);
        if (progress is null) return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
        void Report(long bytes) => progress.Report(new(bytes, file.Length) { Unit = "字节" });
        Report(0);
        using var tracked = new ProgressStream(file, Report);
        var hash = await SHA256.HashDataAsync(tracked, cancellationToken);
        tracked.ReportCompleted();
        return Convert.ToHexStringLower(hash);
    }
}
