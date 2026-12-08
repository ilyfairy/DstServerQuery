using System.Text.Json;
using System.Text.Json.Serialization;
using DstServerQuery.Models.Lobby;

namespace DstServerQuery.Converters;

internal class LobbyGuidConverter : JsonConverter<LobbyGuid>
{
    public override LobbyGuid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // 8451361192076405236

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
        return new LobbyGuid(value);
    }

    public override void Write(Utf8JsonWriter writer, LobbyGuid value, JsonSerializerOptions options)
    {
        Span<byte> output = stackalloc byte[20];
        value.Value.TryFormat(output, out var writtenLen);
        writer.WriteStringValue(output[..writtenLen]);
    }
}
