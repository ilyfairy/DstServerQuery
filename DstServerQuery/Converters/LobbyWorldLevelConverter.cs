using System.Text.Json;
using System.Text.Json.Serialization;
using DstServerQuery.Models;

namespace DstServerQuery.Converters;

public class LobbyWorldLevelConverter : JsonConverter<WorldLevelItem[]>
{
    public override WorldLevelItem[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // 大厅数据是 {"分片id": {...}} 的对象, 其他类型忽略
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }
        var r = JsonSerializer.Deserialize<Dictionary<string, WorldLevelRawItem>>(ref reader, options);
        return r?.Values.Select(WorldLevelItem.FromRaw).ToArray();
    }

    public override void Write(Utf8JsonWriter writer, WorldLevelItem[] value, JsonSerializerOptions options)
    {
        // 和接口(V1/V2)的输出一致, 写成数组
        JsonSerializer.Serialize(writer, value, options);
    }
}
