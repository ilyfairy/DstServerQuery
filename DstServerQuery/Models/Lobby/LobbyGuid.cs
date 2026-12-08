using System.Globalization;
using System.Text.Json.Serialization;
using DstServerQuery.Converters;

namespace DstServerQuery.Models.Lobby;

[JsonConverter(typeof(LobbyGuidConverter))]
public readonly struct LobbyGuid
{
    public readonly ulong Value { get; }

    public LobbyGuid(ReadOnlySpan<byte> id)
    {
        // 无效值为0, 不抛异常
        if (ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            Value = value;
        }
    }

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
