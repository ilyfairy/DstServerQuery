using System.Text.Json;
using System.Text.Json.Serialization;
using DstServerQuery.Models.Lobby;

namespace DstServerQuery.Converters;

public class LobbySessionIdConverter : JsonConverter<LobbySessionId>
{
    public override LobbySessionId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // "0E516F29EF6D3712"
        // "05375D373EC81FY3"

        // 无效值返回默认值, 不让整个区域反序列化失败
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return default;
        }

        scoped ReadOnlySpan<byte> value = reader.ValueSpan;
        Span<byte> buffer = stackalloc byte[128];
        if (reader.ValueIsEscaped)
        {
            if (value.Length > buffer.Length) return default;
            value = buffer[..reader.CopyString(buffer)];
        }
        return new LobbySessionId(value);
    }

    public override void Write(Utf8JsonWriter writer, LobbySessionId value, JsonSerializerOptions options)
    {
        if (value.Value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStringValue(value.ToString());
    }
}
