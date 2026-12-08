using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DstServerQuery.Web.Helpers.ServerQueryer.JsonConverter;

public class ToStringJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }
        else if (reader.TokenType == JsonTokenType.Number)
        {
            return ReadNumberText(ref reader);
        }
        throw new JsonException();
    }

    /// <summary>
    /// 数字按原文转成字符串, 1.5 之类的小数交给后面的解析报参数错误, 不要在这里抛 FormatException 变成 500
    /// </summary>
    public static string ReadNumberText(ref Utf8JsonReader reader) => Encoding.UTF8.GetString(reader.ValueSpan);

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}
