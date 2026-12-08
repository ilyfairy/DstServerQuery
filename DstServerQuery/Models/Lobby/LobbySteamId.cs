using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using DstServerQuery.Converters;

namespace DstServerQuery.Models.Lobby;

[DebuggerDisplay("{ToString()}")]
[JsonConverter(typeof(LobbySteamIdConverter))]
public readonly struct LobbySteamId
{
    public readonly ulong Value { get; }
    public string? String { get; }

    public LobbySteamId(ReadOnlySpan<byte> id)
    {
        // 只有纯ASCII数字且不溢出时才作为数字, 否则保留原字符串
        if (ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            Value = value;
        }
        else
        {
            String = Encoding.UTF8.GetString(id);
        }
    }

    public override string ToString()
    {
        if (String is not null)
        {
            return String;
        }
        else
        {
            return Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    public bool Equals(ReadOnlySpan<char> str, bool isIgnoreCase = false)
    {
        if (String is not null)
        {
            if (isIgnoreCase)
            {
                return String.AsSpan().Equals(str, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                return String == str;
            }
        }
        else
        {
            if (ulong.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                return Value == number;
            }
            else
            {
                return false;
            }
        }

    }
}
