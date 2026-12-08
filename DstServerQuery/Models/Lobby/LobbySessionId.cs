using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using DstServerQuery.Converters;

namespace DstServerQuery.Models.Lobby;

// "0E516F29EF6D3712"
// "05375D373EC81FY3"
[JsonConverter(typeof(LobbySessionIdConverter))]
[DebuggerDisplay("{ToString()}")]
public readonly struct LobbySessionId
{
    /// <summary>
    /// 16个ASCII字符, 无效的会话id为null
    /// </summary>
    public readonly byte[]? Value { get; }

    public LobbySessionId(ReadOnlySpan<byte> sessionId)
    {
        // 无效值不抛异常, 保持默认值, 避免单个字段让整个区域反序列化失败
        if (sessionId.Length != 16 || !Ascii.IsValid(sessionId))
            return;

        Value = sessionId.ToArray();
    }

    public override string ToString()
    {
        if (Value is null) return string.Empty;
        return string.Create(Value.Length, Value, (span, value) =>
        {
            for (var i = 0; i < value.Length; i++)
            {
                span[i] = (char)value[i];
            }
        });
    }
}
