using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DstServerQuery.Models.Lobby;

namespace DstServerQuery.Converters;

public class LobbyNumberIdConverter : JsonConverter<LobbyNumberId>
{
    public override LobbyNumberId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // 无效值返回默认值, 不让整个区域反序列化失败
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt64(out var n) ? new LobbyNumberId(n) : default;
        }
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
        return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? new LobbyNumberId(number) : default;
    }

    public override void Write(Utf8JsonWriter writer, LobbyNumberId value, JsonSerializerOptions options)
    {
        Span<byte> output = stackalloc byte[20];
        value.Value.TryFormat(output, out var writtenLen);
        writer.WriteStringValue(output[..writtenLen]);
    }
}
