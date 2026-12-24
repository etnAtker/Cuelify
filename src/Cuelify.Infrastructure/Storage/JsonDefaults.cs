using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Cuelify.Infrastructure.Storage;

public static class JsonDefaults
{
    // 源生成会向 init 属性写入零值。仅补足旧文件未提供的字段，不替换显式的 null、0 或 false。
    public static void FillMissing<T>(JsonObject node, T defaults, JsonTypeInfo<T> type) where T : class
    {
        foreach (var property in type.Properties)
            if (property.Get is not null && !node.ContainsKey(property.Name))
                node.Add(property.Name, JsonSerializer.SerializeToNode(property.Get(defaults), type.Options.GetTypeInfo(property.PropertyType)));
    }
}
