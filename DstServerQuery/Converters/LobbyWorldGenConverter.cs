using System.Text.Json;
using System.Text.Json.Serialization;

namespace DstServerQuery.Converters;

/// <summary>
/// worldgen 字段: 保留字符串原文, 其他类型跳过 (必须消费掉整个值, 否则对象/数组会让整批反序列化失败)
/// </summary>
public class LobbyWorldGenConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}
