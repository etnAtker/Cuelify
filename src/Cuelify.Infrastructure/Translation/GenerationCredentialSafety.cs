using Cuelify.Infrastructure.Storage;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cuelify.Infrastructure.Translation;

internal static class GenerationCredentialSafety
{
    // JSON 中的编码回显同样是凭证，不应先落盘再由 UI 隐藏。
    public static bool Contains(string text, string secret)
    {
        if (text.Contains(secret, StringComparison.Ordinal) || text.Contains(JsonSerializer.Serialize(secret, StorageJson.Default.String)[1..^1], StringComparison.Ordinal)) return true;
        var decoded = Regex.Replace(text, @"\\u([0-9a-fA-F]{4})", match =>
            ((char)int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
        decoded = decoded.Replace("\\/", "/", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        return decoded.Contains(secret, StringComparison.Ordinal);
    }
}
