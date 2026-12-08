using System.Text.Json;
using System.Text.Json.Serialization;
using DstServerQuery.Helpers;

namespace DstServerQuery.Converters;

public class LobbyTagsConverter : JsonConverter<string[]>
{
    // 多个区域并行反序列化, 必须线程安全
    public static ConcurrentStringCacheDictionary Cache { get; } = new();

    public override string[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return null;
        }

        using var str = TempUtf8JsonString.From(reader); // CopyString 会处理转义
        var span = str.String.Span;
        var tags = new string[span.Count(',') + 1];
        int index = 0;
        foreach (var range in span.Split(','))
        {
            if (span[range].IsEmpty) continue; // 空串或连续逗号不产生空tag
            tags[index++] = Cache.GetOrAdd(span[range]);
        }
        return index == tags.Length ? tags : tags[..index];
    }

    public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            writer.WriteStringValue(item);
        }
        writer.WriteEndArray();
    }
}
