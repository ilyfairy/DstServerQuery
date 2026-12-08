using DstServerQuery.Models;
using DstServerQuery.Services;
using MoonSharp.Interpreter;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DstServerQuery.Helpers;

public static partial class DstConverterHelper
{
    private static ConcurrentStringCacheDictionary PlayerColorCache { get; } = new(10_000);
    private static ConcurrentStringCacheDictionary PlayerPrefabCache { get; } = new(10_000);

    public static GeoIPService? GeoIPService { get; set; }

    private static readonly IPAddressInfo _localhost = new()
    {
        CountryInfo = null,
        IPAddress = IPAddress.Loopback,
    };

    // 无法解析的IP, 用 0.0.0.0 (未指定地址) 表示, 不再伪装成127.0.0.1
    private static readonly IPAddressInfo _unknownAddress = new()
    {
        CountryInfo = null,
        IPAddress = IPAddress.Any,
    };

    // 每轮都会对所有房间解析IP, 缓存GeoIP的查询结果
    private const int MaxAddressCacheCount = 50_000;
    private static readonly ConcurrentDictionary<string, IPAddressInfo> _addressCache = new();
    private static int _addressCacheCount;

    [return: NotNullIfNotNull(nameof(str))]
    public static string? RemovePrefixColon(string? str)
    {
        if (str is null) return null;
        var perfixIndex = str.IndexOf(':');
        if (perfixIndex != -1)
        {
            return str[(perfixIndex + 1)..];
        }
        return str;
    }

    public static ReadOnlySpan<char> RemovePrefixColon(ReadOnlySpan<char> str)
    {
        var perfixIndex = str.IndexOf(':');
        if (perfixIndex != -1)
        {
            return str[(perfixIndex + 1)..];
        }
        return str;
    }

    public static IPAddressInfo ParseAddress(string ip)
    {
        if (ip == "127.0.0.1") return _localhost;

        if (_addressCache.TryGetValue(ip, out var cached)) return cached;

        if (IPAddress.TryParse(ip, out IPAddress? ipAddress) is false)
        {
            return _unknownAddress;
        }

        IPAddressInfo info;
        try
        {
            if (GeoIPService?.TryCity(ipAddress, out var city) == true)
            {
                info = new IPAddressInfo()
                {
                    IPAddress = ipAddress,
                    CountryInfo = city?.Country,
                    CityInfo = city?.City,
                };
            }
            else
            {
                info = new IPAddressInfo()
                {
                    IPAddress = ipAddress,
                };
            }
        }
        catch
        {
            info = new IPAddressInfo()
            {
                CountryInfo = null,
                IPAddress = ipAddress,
            };
        }

        // GeoIP还没加载时不缓存, 否则加载后也查不到国家
        if (GeoIPService?.GeoIP is not null && _addressCache.TryAdd(ip, info) && Interlocked.Increment(ref _addressCacheCount) > MaxAddressCacheCount)
        {
            _addressCache.Clear();
            Interlocked.Exchange(ref _addressCacheCount, 0);
        }

        return info;
    }

    public static LobbyDaysInfo? ParseDays(ReadOnlySpan<char> luaDayCode)
    {
        LobbyDaysInfo info = new();
        var dayOk = false;
        var daysElapsedInSeasonOk = false;
        var daysLeftInSeasonOk = false;
        Span<Range> range2 = [default, default];
        foreach (var item in LuaKeyValuePairRegex().EnumerateMatches(luaDayCode))
        {
            const string Day = "day";
            const string DaysElapsedInSeason = "dayselapsedinseason";
            const string DaysLeftInSeason = "daysleftinseason";
            var span = luaDayCode.Slice(item.Index, item.Length);
            span.Split(range2, '=');
            if (!int.TryParse(span[range2[1]].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return null; // 溢出等情况交给Lua解析
            }
            if (span[range2[0]].Trim().SequenceEqual(Day))
            {
                dayOk = true;
                info.Day = number;
            }
            else if (span[range2[0]].Trim().SequenceEqual(DaysElapsedInSeason))
            {
                daysElapsedInSeasonOk = true;
                info.DaysElapsedInSeason = number;
            }
            else if (span[range2[0]].Trim().SequenceEqual(DaysLeftInSeason))
            {
                daysLeftInSeasonOk = true;
                info.DaysLeftInSeason = number;
            }
        }
        if (dayOk && daysElapsedInSeasonOk && daysLeftInSeasonOk)
        {
            return info;
        }
        return null;
    }

    public static LobbyDaysInfo? ParseDays(ReadOnlyMemory<char> luaDayCode)
    {
        // fallback
        Table? table = LuaTempEnvironment.Instance.DoChunk(luaDayCode)?.Table;
        if (table is null) return null;

        // 缺少的键返回null, 而不是得到0
        if (GetInt(table, "day") is not { } day ||
            GetInt(table, "dayselapsedinseason") is not { } daysElapsedInSeason ||
            GetInt(table, "daysleftinseason") is not { } daysLeftInSeason)
        {
            return null;
        }

        return new LobbyDaysInfo()
        {
            Day = day,
            DaysElapsedInSeason = daysElapsedInSeason,
            DaysLeftInSeason = daysLeftInSeason,
        };

        static int? GetInt(Table table, string key) => table.Get(key) is { Type: DataType.Number } v ? (int)v.Number : null;
    }

    public static LobbyPlayerInfo[]? ParsePlayers(ReadOnlySpan<char> playerLuaCode)
    {
        List<LobbyPlayerInfo> players = new();

        Span<Range> ranges = stackalloc Range[16]; // lines
        Span<Range> kvRange = [default, default];
        int lastEnd = -1;
        foreach (var item in PlayerObjectRegex().EnumerateMatches(playerLuaCode))
        {
            // 玩家块之间只能有空白和逗号, 否则说明有没匹配上的玩家, 交给Lua解析, 避免返回缺人的列表
            var gap = playerLuaCode[(lastEnd < 0 ? 0 : lastEnd)..item.Index].Trim(LuaSeparators);
            if (lastEnd < 0 ? !gap.SequenceEqual("return {") : !gap.IsEmpty)
            {
                return null;
            }
            lastEnd = item.Index + item.Length;

            var itemSpan = playerLuaCode.Slice(item.Index, item.Length);
            var lineCount = itemSpan.SplitAny(ranges, ['\r', '\n']);
            LobbyPlayerInfo player = new();
            var colorOk = false;
            var eventLevelOk = false;
            var nameOk = false;
            var netIdOk = false;
            var prefabOk = false;
            foreach (var range in ranges[..lineCount])
            {
                var kvItem = itemSpan[range];
                if (kvItem.Split(kvRange, '=') != 2) continue; // "{" "}" 行

                var k = kvItem[kvRange[0]].Trim();
                var v = kvItem[kvRange[1]].Trim().TrimEnd(',');
                if (k.SequenceEqual("eventlevel"))
                {
                    eventLevelOk = int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var eventlevel);
                    player.EventLevel = eventlevel;
                    continue;
                }

                // 其余都是字符串, 只去掉首尾各一个引号 (Trim('"') 会把名字末尾的转义引号也去掉)
                if (v.Length < 2 || v[0] != '"' || v[^1] != '"') return null;
                v = v[1..^1];
                if (k.SequenceEqual("colour"))
                {
                    player.Color = PlayerColorCache.GetOrAdd(v);
                    colorOk = true;
                }
                else if (k.SequenceEqual("name"))
                {
                    if (UnescapeLuaString(v) is not { } name) return null;
                    player.Name = name;
                    nameOk = true;
                }
                else if (k.SequenceEqual("netid")) // 可能有冒号
                {
                    if (UnescapeLuaString(v) is not { } netId) return null;
                    player.NetId = RemovePrefixColon(netId);
                    netIdOk = true;
                }
                else if (k.SequenceEqual("prefab"))
                {
                    player.Prefab = PlayerPrefabCache.GetOrAdd(v); // 没有选择角色时为空字符串
                    prefabOk = true;
                }
            }

            if (!(colorOk && eventLevelOk && nameOk && netIdOk && prefabOk))
            {
                return null;
            }
            players.Add(player);
        }

        // 没有匹配项, 或者最后一个玩家后面还有其他内容
        if (lastEnd < 0 || !playerLuaCode[lastEnd..].Trim(LuaSeparators).SequenceEqual("}"))
        {
            return null;
        }

        return players.ToArray();
    }

    public static LobbyPlayerInfo[]? ParsePlayers(ReadOnlyMemory<char> playerLuaCode)
    {
        // fallback
        if (playerLuaCode.Span.SequenceEqual("return {  }")) //玩家列表是空的
        {
            return [];
        }

        //将lua解析为LuauTable
        Table? table = LuaTempEnvironment.Instance.DoChunk(playerLuaCode)?.Table;
        if (table == null)
            return null;

        List<LobbyPlayerInfo> players = new(table.Length);
        foreach (var value in table.Values)
        {
            if (value.Table is not { } item) continue;

            LobbyPlayerInfo info = new();
            info.Color = item.Get("colour").String ?? "000000"; //玩家文字颜色
            info.EventLevel = item.Get("eventlevel") is { Type: DataType.Number } eventLevel ? (int)eventLevel.Number : -1;
            info.Name = item.Get("name").String ?? ""; //玩家名
            info.NetId = RemovePrefixColon(item.Get("netid").String) ?? ""; //玩家ID, 分割ID只需要后半部分
            info.Prefab = item.Get("prefab").String ?? ""; //玩家选择的角色, 如果没有选择角色则为空字符串
            players.Add(info);
        }

        return players.ToArray();
    }

    /// <summary>
    /// 处理Lua字符串的常见转义 (%q 的输出格式), 遇到不支持的转义返回null
    /// </summary>
    private static string? UnescapeLuaString(ReadOnlySpan<char> str)
    {
        if (!str.Contains('\\')) return str.ToString();

        StringBuilder sb = new(str.Length);
        for (int i = 0; i < str.Length; i++)
        {
            var c = str[i];
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }

            if (++i >= str.Length) return null;
            c = str[i];
            switch (c)
            {
                case '"' or '\'' or '\\':
                    sb.Append(c);
                    break;
                case 'n':
                    sb.Append('\n');
                    break;
                case 'r':
                    sb.Append('\r');
                    break;
                case 't':
                    sb.Append('\t');
                    break;
                case >= '0' and <= '9': // \ddd
                    int number = 0;
                    int end = Math.Min(i + 3, str.Length);
                    for (; i < end && char.IsAsciiDigit(str[i]); i++)
                    {
                        number = number * 10 + (str[i] - '0');
                    }
                    i--;
                    if (number > 255) return null;
                    sb.Append((char)number);
                    break;
                default:
                    return null;
            }
        }
        return sb.ToString();
    }

    private const string LuaSeparators = " \t\r\n,";

    [GeneratedRegex(@"([a-z]+)\s*=\s*([0-9]+)")]
    private static partial Regex LuaKeyValuePairRegex();

    [GeneratedRegex("""\{\s*colour="[a-zA-Z0-9]*",\s*eventlevel=-?[0-9]+,\s*name=".*",\s*netid=".*",\s*prefab=".*"\s*\}""")]
    private static partial Regex PlayerObjectRegex();
}
