using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DstServerQuery.Helpers;
using DstServerQuery.Models;

namespace DstServerQuery.Converters;

/*
 * [
 *  "workshop-xxxx", // Id
 *  "Name", // Name
 *  1.1.0, // NewVersion
 *  1.0.0, // CurrentVersion
 *  false // IsClientDownload
 * ]
 */

public partial class LobbyModsInfoConverter : JsonConverter<LobbyModInfo[]>
{
    public static ConcurrentStringCacheDictionary ModsVersionCache { get; } = new();
    public static ConcurrentStringCacheDictionary ModsNameCache { get; } = new();

    private static ReadOnlySpan<byte> WorkshopPrefix => "workshop-"u8;
    private const int MaxCachedLength = 256;

    public override LobbyModInfo[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is not JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        List<LobbyModInfo> list = new();
        LobbyModInfo? current = null;
        int pos = 0; // 当前值在5元组中的位置: 0 Id, 1 Name, 2 NewVersion, 3 CurrentVersion, 4 IsClientDownload, 5 本组已结束

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                reader.Skip(); // 非预期的嵌套值, 忽略
                continue;
            }

            // 新的一组: 位置0, 或者在期望bool/本组已结束时遇到字符串, 或者版本位置遇到"workshop-"开头的字符串
            // 这样某组缺字段或多字段时能对齐到下一组, 而不是让后面全部错位
            var isString = reader.TokenType is JsonTokenType.String;
            if (isString && (pos is 0 or >= 4 || (pos >= 2 && reader.ValueSpan.StartsWith(WorkshopPrefix))))
            {
                current = new() { Id = ReadModId(ref reader) };
                list.Add(current);
                pos = 1;
                continue;
            }
            if (current is null) continue; // 还没遇到Id

            switch (pos)
            {
                case 1 when isString:
                    current.Name = ReadCachedString(ref reader, ModsNameCache);
                    break;
                case 2 or 3 when reader.TokenType is JsonTokenType.True or JsonTokenType.False:
                    current.IsClientDownload = reader.GetBoolean(); // 缺少版本号, 本组提前结束
                    pos = 5;
                    continue;
                case 2 when isString:
                    current.NewVersion = ReadCachedString(ref reader, ModsVersionCache);
                    break;
                case 3 when isString:
                    current.CurrentVersion = ReadCachedString(ref reader, ModsVersionCache);
                    break;
                case 4 when reader.TokenType is JsonTokenType.True or JsonTokenType.False:
                    current.IsClientDownload = reader.GetBoolean();
                    break;
            }
            pos++;
        }

        return list.ToArray();
    }

    private static long ReadModId(ref Utf8JsonReader reader)
    {
        Span<byte> buffer = stackalloc byte[128];
        if (reader.ValueSpan.Length > buffer.Length) return 0;

        var id = buffer[..reader.CopyString(buffer)];
        if (id.StartsWith(WorkshopPrefix) && long.TryParse(id[WorkshopPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }
        return 0;
    }

    private static string ReadCachedString(ref Utf8JsonReader reader, ConcurrentStringCacheDictionary cache)
    {
        // 转义前的字节数 >= 字符数, 不超过缓冲区才能安全 CopyString; 过长的直接分配, 不进缓存
        if (reader.ValueSpan.Length > MaxCachedLength) return reader.GetString()!;

        Span<char> buffer = stackalloc char[MaxCachedLength];
        return cache.GetOrAdd(buffer[..reader.CopyString(buffer)]);
    }

    public override void Write(Utf8JsonWriter writer, LobbyModInfo[] value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }

}
