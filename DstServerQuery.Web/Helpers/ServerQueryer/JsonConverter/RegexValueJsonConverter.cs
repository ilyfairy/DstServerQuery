using System.Text.Json;
using System.Text.Json.Serialization;

namespace DstServerQuery.Web.Helpers.ServerQueryer.JsonConverter;

public class RegexValueJsonConverter : JsonConverter<RegexValue>
{
    public override RegexValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new RegexValue();
        }
        if (reader.TokenType == JsonTokenType.String)
        {
            return new RegexValue()
            {
                Value = reader.GetString(),
            };
        }
        else
        {
            return JsonSerializer.Deserialize<RegexValue>(ref reader, options); // 使用MVC的选项, 属性名不区分大小写
        }
    }

    public override void Write(Utf8JsonWriter writer, RegexValue value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}
