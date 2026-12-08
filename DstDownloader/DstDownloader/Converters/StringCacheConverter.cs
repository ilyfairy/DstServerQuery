using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DstDownloaders.Converters;

public class StringCacheConverter : JsonConverter<string>
{
    public const int MaxCacheLength = 64;

    public ConcurrentDictionary<string, string> Cache { get; } = new();
    public ConcurrentDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> CacheAlternateLookup { get; }

    public StringCacheConverter()
    {
        CacheAlternateLookup = Cache.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("不是一个字符串");
        }

        // 只缓存短字符串(标签/选项名等重复率高的), 描述等长字符串不缓存, 否则缓存无限增长
        if (reader.HasValueSequence || reader.ValueSpan.Length > MaxCacheLength * 3) // UTF8字节数 >= 字符数
        {
            return reader.GetString();
        }

        Span<char> buffer = stackalloc char[MaxCacheLength * 3];
        var len = reader.CopyString(buffer);
        if (len > MaxCacheLength)
        {
            return new string(buffer[..len]);
        }
        if (CacheAlternateLookup.TryGetValue(buffer[..len], out var str))
        {
            return str;
        }
        str = new string(buffer[..len]);
        Cache.TryAdd(str, str);
        return str;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}
