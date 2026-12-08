using DstServerQuery.Models;
using DstServerQuery.Models.Lobby;
using DstServerQuery.Web.Helpers.ServerQueryer.JsonConverter;
using System.Net;
using System.Numerics;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DstServerQuery.Web.Helpers.ServerQueryer;

public partial class LobbyServerQueryerV2
{
    private readonly ListQueryParams queryParams;
    private readonly ICollection<LobbyServerDetailed> servers;

    private IEnumerable<LobbyServerDetailed> current;

    private readonly long? latest;

    public RegexOptions RegexOptions => queryParams.IgnoreCase is null or true ? RegexOptions.IgnoreCase : RegexOptions.None;
    public StringComparison StringComparison => queryParams.IgnoreCase is null or true ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public LobbyServerQueryerV2(ListQueryParams queryParams, ICollection<LobbyServerDetailed> servers, long? latest = null)
    {
        this.queryParams = queryParams;
        this.servers = servers;
        current = servers;
        this.latest = latest;
    }

    public ICollection<LobbyServerDetailed> Query()
    {
        HandleServerName();
        HandlePlayerName();
        HandleSeason();
        HandleVersion();
        HandleGameMode();
        HandleIntent();
        HandleIP();
        HandlePort();
        HandleHost();
        HandlePlatform();
        HandleCountry();
        HandleModsName();
        HandleModsId();
        HandleIsOfficial();
        HandleIsPassword();
        HandleIsPvp();
        HandleDays();
        HandleDaysInSeason();
        HandleDescription();
        HandleTags();
        HandleMaxConnection();
        HandleConnected();
        HandlePlayerPrefab();
        HandleIsMods();
        HandleIsDedicated();
        HandleOwnerNetId();
        HandleIsAllowNewPlayers();
        HandleIsServerPaused();
        HandleNat();
        HandleIsFriendsOnly();

        HandleSort();

        try
        {
            return current.ToArray();
        }
        catch (RegexMatchTimeoutException)
        {
            throw new QueryArgumentException("正则匹配超时");
        }
    }


    private void HandleSort()
    {
        // 第一个键是主排序, 后面的键依次是次级排序, 最后按RowId降序保证顺序稳定
        IOrderedEnumerable<LobbyServerDetailed>? ordered = null;
        foreach (var item in queryParams.Sort?.Value?.Take(10) ?? [])
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;

            bool isDesc = item.StartsWith('-');
            Func<LobbyServerDetailed, object?>? key = item.TrimStart('+', '-').Trim().ToLowerInvariant() switch
            {
                "hashcode" => v => StableHash(v.Name),
                "rowid" or "id" => v => v.RowId,
                "servername" => v => v.Name,
                "connected" => v => v.Connected,
                "maxconnections" => v => v.MaxConnections,
                "season" => v => v.Season.Value,
                "mode" => v => v.Mode.Value,
                "ip" => v => v.Address.IP,
                "intent" => v => v.Intent.Value,
                "port" => v => v.Port,
                "days" => v => v.DaysInfo?.Day ?? 0,
                "daysinseason" => v => v.DaysInfo?.DaysElapsedInSeason ?? 0,
                _ => null,
            };
            if (key is null)
                continue;

            ordered = (ordered, isDesc) switch
            {
                (null, false) => current.OrderBy(key),
                (null, true) => current.OrderByDescending(key),
                (_, false) => ordered.ThenBy(key),
                (_, true) => ordered.ThenByDescending(key),
            };
        }

        current = ordered?.ThenByDescending(v => v.RowId) ?? current.OrderByDescending(v => v.RowId);
    }

    /// <summary>
    /// 稳定的字符串哈希 (FNV-1a). string.GetHashCode每次进程启动都不同, 重启后顺序会变
    /// </summary>
    private static int StableHash(string? text)
    {
        uint hash = 2166136261;
        foreach (char c in text ?? "")
        {
            hash = (hash ^ c) * 16777619;
        }
        return (int)hash;
    }

    private void HandleServerName()
    {
        current = current.Where(v => v.Name != null);
        if (queryParams.ServerName is null)
            return;

        var serverName = queryParams.ServerName.Value;

        if (string.IsNullOrWhiteSpace(serverName.Value))
            return;


        if (serverName.IsRegex)
        {
            var regex = CreateRegex(serverName.Value);
            current = current.Where(v => serverName.IsExclude ^ regex.IsMatch(v.Name));
        }
        else
        {
            current = current.Where(v => serverName.IsExclude ^ v.Name.Contains(serverName.Value, StringComparison));
        }
    }

    private void HandlePlayerName()
    {
        if (queryParams.PlayerName is null)
            return;

        var playerName = queryParams.PlayerName.Value;

        if (string.IsNullOrEmpty(playerName.Value))
            return;

        if (playerName.IsRegex)
        {
            var regex = CreateRegex(playerName.Value);
            current = current.Where(v => playerName.IsExclude ^ (v.Players is not null && v.Players.Any(p => regex.IsMatch(p.Name))));
        }
        else
        {
            current = current.Where(v => playerName.IsExclude ^ (v.Players is not null && v.Players.Any(p => p.Name?.Contains(playerName.Value, StringComparison) == true)));
        }
    }

    private void HandleSeason()
    {
        if (queryParams.Season is null)
            return;

        var season = queryParams.Season.Value;

        if (season.Value is null)
            return;

        if (season.Value.Length == 0)
            return;

        current = current.Where(v => season.IsExclude ^ season.Value.Any(s => string.Equals(s, v.Season.Value, StringComparison)));
    }

    private void HandleVersion()
    {
        if (queryParams.Version is null)
            return;

        string versionString = queryParams.Version;

        if (versionString is "string")
            return;

        Match match = VersionRegex().Match(versionString);
        if (!match.Success)
        {
            throw new QueryArgumentException("'Version' syntax error");
        }

        var op = match.Groups["op"].Value;
        long version;
        if (match.Groups["latest"].Success)
        {
            // 还没获取到最新版本时不过滤, "latest" 和 "<latest" 行为一致
            if (latest is null)
                return;
            version = latest.Value;
            if (op == "")
                op = ">=";
        }
        else if (!long.TryParse(match.Groups["version"].ValueSpan, out version))
        {
            throw new QueryArgumentException("not a number");
        }

        current = current.Where(v => Compare(op, v.Version, version));
    }

    private void HandleGameMode()
    {
        if (queryParams.GameMode is null)
            return;

        var gamemode = queryParams.GameMode.Value;

        if (gamemode.Value is null)
            return;

        if (gamemode.Value.Length == 0)
            return;

        current = current.Where(v => gamemode.IsExclude ^ gamemode.Value.Any(s => string.Equals(s, v.Mode.Value, StringComparison)));
    }

    private void HandleIntent()
    {
        if (queryParams.Intent is null)
            return;

        var intent = queryParams.Intent.Value;

        if (intent.Value is null)
            return;

        if (intent.Value.Length == 0)
            return;

        current = current.Where(v => intent.IsExclude ^ intent.Value.Any(s => string.Equals(s, v.Intent.Value, StringComparison)));
    }

    private void HandleIP()
    {
        if (queryParams.IP is null)
            return;

        if (queryParams.IP is "string")
            return;

        //如果是IP
        if (IPAddress.TryParse(queryParams.IP, out var ipAddress))
        {
            current = current.Where(v => v.Address.IP == queryParams.IP);
            return;
        }
        
        //如果是CIDR
        if (queryParams.IP.Contains('/'))
        {
            if (!TryParseNetwork(queryParams.IP, out var network))
                throw new QueryArgumentException("'IP' syntax error");
            current = current.Where(v => network.Contains(v.Address.IPAddress));
            return;
        }

        //如果是*.*.*.*
        Match match = IPRegex().Match(queryParams.IP);
        if (!match.Success)
        {
            throw new QueryArgumentException("'IP' syntax error");
        }

        string[] ips = [match.Groups["a"].Value, match.Groups["b"].Value, match.Groups["c"].Value, match.Groups["d"].Value];

        current = current.Where(v =>
        {
            var split = v.Address.IP.Split('.');
            if (split.Length != 4) // IPv6
                return false;
            for (int i = 0; i < 4; i++)
            {
                if (ips[i] == "*")
                {
                    continue;
                }
                else
                {
                    if (ips[i] != split[i])
                    {
                        return false;
                    }
                }
            }
            return true;
        });
    }

    /// <summary>
    /// 解析CIDR. IPNetwork.TryParse 不接受主机位非0的写法 (例如 1.2.3.4/24), 这里先把主机位清零
    /// </summary>
    private static bool TryParseNetwork(string text, out IPNetwork network)
    {
        network = default;
        if (text.Split('/') is not [var addressText, var prefixText]
            || !IPAddress.TryParse(addressText.Trim(), out var address)
            || !int.TryParse(prefixText.Trim(), out var prefix))
            return false;

        var bytes = address.GetAddressBytes();
        if (prefix < 0 || prefix > bytes.Length * 8)
            return false;
        for (int i = 0; i < bytes.Length; i++)
        {
            int bits = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }

    private void HandlePort()
    {
        if (queryParams.Port is null)
            return;

        string portString = queryParams.Port;

        if (portString is "string")
            return;

        var (op, port, _) = ParseCompare(portString, "Port", allowPercent: false);
        current = current.Where(v => Compare(op, v.Port, port));
    }

    private void HandleHost()
    {
        if (queryParams.Host is null)
            return;

        current = current.Where(v => string.Equals(v.Host, queryParams.Host, StringComparison));
    }

    private void HandlePlatform()
    {
        if (queryParams.Platform is null)
            return;

        var platformString = queryParams.Platform.Value;

        if (platformString.Value is null)
            return;

        if (platformString.Value.Length == 0)
            return;

        if (platformString.Value is ["string"])
            return;

        Platform[] platforms = platformString.Value.Select(v =>
        {
            if (string.Equals("Steam", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.Steam;
            }
            else if (string.Equals("PlayStation", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.PlayStation;
            }
            else if (string.Equals("WeGame", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.WeGame;
            }
            else if (string.Equals("QQGame", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.QQGame;
            }
            else if (string.Equals("Xbox", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.Xbox;
            }
            else if (string.Equals("Switch", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.Switch;
            }
            else if (string.Equals("PS4Official", v, StringComparison.OrdinalIgnoreCase))
            {
                return Platform.PS4Official;
            }
            if (int.TryParse(v, out int platform))
            {
                return (Platform)platform;
            }
            throw new QueryArgumentException("'platform' syntax error");
        }).ToArray();

        current = current.Where(v => platformString.IsExclude ^ platforms.Any(s => v.Platform == s));
    }

    private void HandleCountry()
    {
        if (queryParams.Country is null)
            return;

        var country = queryParams.Country.Value;

        // Value为空并且IsExclude: 排除国家未知的服务器
        if (country.Value is null or [])
        {
            if (country.IsExclude)
                current = current.Where(v => !string.IsNullOrEmpty(v.Address.IsoCode));
            return;
        }

        current = current.Where(v => country.IsExclude ^ country.Value.Any(s => string.Equals(s, v.Address.IsoCode, StringComparison.OrdinalIgnoreCase)));
    }

    private void HandleModsName()
    {
        if (queryParams.ModsName is null)
            return;

        var modName = queryParams.ModsName.Value;

        if (modName.Value is null)
            return;

        if (modName.Value.Length == 0)
            return;

        if (modName.IsRegex)
        {
            var regex = CreateRegex(modName.Value);
            current = current.Where(v => modName.IsExclude ^ (v.ModsInfo?.Any(m => regex.IsMatch(m.Name)) == true));
        }
        else
        {
            current = current.Where(v => modName.IsExclude ^ (v.ModsInfo?.Any(m => m.Name?.Contains(modName.Value, StringComparison) is true) == true));
        }
    }

    private void HandleModsId()
    {
        if (queryParams.ModsId is null)
            return;

        var modsId = queryParams.ModsId.Value;

        if (modsId.Value is null)
            return;

        if (modsId.Value.Length == 0)
            return;

        if (modsId.Value is ["string"])
            return;

        long[] modsIds;
        try
        {
            modsIds = modsId.Value.Select(v => long.Parse(v ?? throw new())).ToArray();
        }
        catch (Exception)
        {
            throw new QueryArgumentException("'ModsId' format error");
        }

        current = current.Where(v => modsId.IsExclude ^ modsIds.Any(id => v.ModsInfo?.Any(m => m.Id == id) == true));
    }

    private void HandleIsPassword()
    {
        if (queryParams.IsPassword is null)
            return;

        current = current.Where(v => v.IsPassword == queryParams.IsPassword.Value);
    }

    private void HandleIsOfficial()
    {
        if (queryParams.IsOfficial is null)
            return;

        current = current.Where(v => v.IsKleiOfficial == queryParams.IsOfficial.Value);
    }

    private void HandleIsPvp()
    {
        if (queryParams.IsPvp is null)
            return;

        current = current.Where(v => v.IsPvp == queryParams.IsPvp.Value);
    }

    private void HandleDays()
    {
        if (queryParams.Days is null)
            return;

        string daysString = queryParams.Days;

        if (daysString is "string" || string.IsNullOrWhiteSpace(daysString))
            return;

        // 区间: min-max, min-, -max
        Match rangeMatch = DaysRangeRegex().Match(daysString);
        if (rangeMatch.Success)
        {
            var minGroup = rangeMatch.Groups["min"];
            var maxGroup = rangeMatch.Groups["max"];
            if (!minGroup.Success && !maxGroup.Success)
            {
                throw new QueryArgumentException("'Days' syntax error");
            }

            int? min = null, max = null;
            if (minGroup.Success)
            {
                if (!int.TryParse(minGroup.ValueSpan, out var v))
                    throw new QueryArgumentException("not a number");
                min = v;
            }
            if (maxGroup.Success)
            {
                if (!int.TryParse(maxGroup.ValueSpan, out var v))
                    throw new QueryArgumentException("not a number");
                max = v;
            }
            if (min > max)
            {
                (min, max) = (max, min);
            }

            if (min is not null)
                current = current.Where(v => v.DaysInfo?.Day >= min);
            if (max is not null)
                current = current.Where(v => v.DaysInfo?.Day <= max);
            return;
        }

        var (op, day, isPercentage) = ParseCompare(daysString, "Days");
        if (isPercentage)
            current = current.Where(v => Compare(op, SeasonPercent(v.DaysInfo), day));
        else
            current = current.Where(v => Compare(op, v.DaysInfo?.Day, day));
    }

    private void HandleDaysInSeason()
    {
        if (queryParams.DaysInSeason is null)
            return;

        string daysInSeasonString = queryParams.DaysInSeason;

        if (daysInSeasonString is "string")
            return;

        var (op, daysInSeason, percent) = ParseCompare(daysInSeasonString, "DaysInSeason");
        if (percent)
            current = current.Where(v => Compare(op, SeasonPercent(v.DaysInfo), daysInSeason));
        else
            current = current.Where(v => Compare(op, v.DaysInfo?.DaysElapsedInSeason, daysInSeason));
    }

    /// <summary>
    /// 当前季节已过去的百分比. DaysElapsedInSeason 最大是 TotalDaysSeason-1, 用它做分母让季节第一天是0%, 最后一天是100%
    /// </summary>
    private static double? SeasonPercent(LobbyDaysInfo? daysInfo)
    {
        if (daysInfo is null)
            return null;
        int days = daysInfo.TotalDaysSeason - 1;
        return days <= 0 ? 100 : daysInfo.DaysElapsedInSeason * 100.0 / days;
    }

    private void HandleDescription()
    {
        if (queryParams.Description is null)
            return;

        var description = queryParams.Description.Value;

        if (description.Value is null)
            return;

        if (description.IsRegex)
        {
            var regex = CreateRegex(description.Value);
            current = current.Where(v => description.IsExclude ^ regex.IsMatch(v.Description));
        }
        else
        {
            current = current.Where(v => description.IsExclude ^ (v.Description?.Contains(description.Value, StringComparison) == true));
        }
    }

    private void HandleTags()
    {
        if (queryParams.Tags is null)
            return;

        var queryTags = queryParams.Tags.Value;

        if (queryTags.Value is null)
            return;

        if (queryTags.Value.Length == 0)
            return;

        // 标签精确匹配 (前端从GetTags中选择), 多个标签之间是"或"的关系, 和其它多选筛选一致
        current = current
            .Where(v => queryTags.IsExclude ^ queryTags.Value.Any(queryTag => queryTag is not null && v.Tags?.Contains(queryTag, StringComparer.OrdinalIgnoreCase) == true));
    }

    private void HandleMaxConnection()
    {
        if (queryParams.MaxConnections is null)
            return;

        string maxConnectionString = queryParams.MaxConnections;

        if (maxConnectionString is "string")
            return;

        var (op, maxConnections, _) = ParseCompare(maxConnectionString, "MaxConnections", allowPercent: false);
        current = current.Where(v => Compare(op, v.MaxConnections, maxConnections));
    }

    private void HandleConnected()
    {
        if (queryParams.Connected is null)
            return;

        string connectedString = queryParams.Connected;

        if (connectedString is "string")
            return;

        var (op, connected, percent) = ParseCompare(connectedString, "Connected");
        if (percent)
            current = current.Where(v => Compare(op, v.MaxConnections > 0 ? (int)((double)v.Connected / v.MaxConnections * 100) : null, connected));
        else
            current = current.Where(v => Compare(op, v.Connected, connected));
    }

    private void HandlePlayerPrefab()
    {
        if (queryParams.PlayerPrefab is null)
            return;

        var playerPrefab = queryParams.PlayerPrefab.Value;

        if (string.IsNullOrEmpty(playerPrefab.Value))
            return;

        if (playerPrefab.IsRegex)
        {
            var regex = CreateRegex(playerPrefab.Value);
            current = current.Where(v => playerPrefab.IsExclude ^ (v.Players is not null && v.Players.Any(p => regex.IsMatch(p.Prefab))));
        }
        else
        {
            current = current.Where(v => playerPrefab.IsExclude ^ v.Players?.Any(p => p.Prefab?.Contains(playerPrefab.Value, StringComparison) == true) == true);
        }
    }

    private void HandleIsMods()
    {
        if (queryParams.IsMods is null)
            return;

        current = current.Where(v => v.IsMods == queryParams.IsMods);
    }

    private void HandleIsDedicated()
    {
        if (queryParams.IsDedicated is null)
            return;

        current = current.Where(v => v.IsDedicated == queryParams.IsDedicated);
    }

    private void HandleOwnerNetId()
    {
        if (queryParams.OwnerNetId is null)
            return;

        var ownerNetId = queryParams.OwnerNetId.Value;

        if (ownerNetId.Value is null)
            return;

        if (ownerNetId.Value.Length == 0)
            return;

        if (ownerNetId.Value is ["string"])
            return;

        current = current.Where(v => ownerNetId.IsExclude ^ ownerNetId.Value.Any(id => id is null ? v.OwnerNetId == null : v.OwnerNetId?.Equals(id.AsSpan().Trim(), true) == true));
    }

    private void HandleIsAllowNewPlayers()
    {
        if (queryParams.IsAllowNewPlayers is null)
            return;

        current = current.Where(v => v.IsAllowNewPlayers == queryParams.IsAllowNewPlayers);
    }

    private void HandleIsServerPaused()
    {
        if (queryParams.IsServerPaused is null)
            return;

        current = current.Where(v => v.IsServerPaused == queryParams.IsServerPaused);
    }

    private void HandleNat()
    {
        if (queryParams.Nat is null)
            return;

        current = current.Where(v => v.Nat == queryParams.Nat);
    }

    private void HandleIsFriendsOnly()
    {
        if (queryParams.IsFriendsOnly is null)
            return;

        current = current.Where(v => v.IsFriendsOnly == queryParams.IsFriendsOnly);
    }


    private UserRegex CreateRegex(string pattern)
    {
        try
        {
            return new UserRegex(pattern, RegexOptions.HasFlag(RegexOptions.IgnoreCase));
        }
        catch (ArgumentException ex)
        {
            throw new QueryArgumentException($"正则表达式错误: {ex.Message}");
        }
    }

    /// <summary>
    /// 解析比较表达式, 例如 "&gt;=10", "&lt;= 5", "=50%"
    /// </summary>
    private static (string Op, int Value, bool IsPercent) ParseCompare(string text, string name, bool allowPercent = true)
    {
        Match match = CompareRegex().Match(text);
        if (!match.Success || (!allowPercent && match.Groups["percent"].Success))
            throw new QueryArgumentException($"'{name}' syntax error");
        if (!int.TryParse(match.Groups["value"].ValueSpan, out var value))
            throw new QueryArgumentException("not a number");
        return (match.Groups["op"].Value, value, match.Groups["percent"].Success);
    }

    private static bool Compare<T>(string op, T? left, T right) where T : struct, IComparisonOperators<T, T, bool>
    {
        if (left is not { } value)
            return false;
        return op switch
        {
            ">" => value > right,
            "<" => value < right,
            ">=" => value >= right,
            "<=" => value <= right,
            _ => value == right, // "" "=" "=="
        };
    }

    [GeneratedRegex(@"^\s*(?<a>\d+|\*)\.(?<b>\d+|\*)\.(?<c>\d+|\*)\.(?<d>\d+|\*)\s*$")]
    private static partial Regex IPRegex();

    [GeneratedRegex(@"^\s*(?<min>\d+)?\s*-\s*(?<max>\d+)?\s*$")]
    private static partial Regex DaysRangeRegex();

    [GeneratedRegex(@"^\s*(?<op><=|>=|==|<|>|=)?\s*(?<value>\d+)\s*(?<percent>%)?\s*$")]
    private static partial Regex CompareRegex();

    [GeneratedRegex(@"^\s*(?<op><=|>=|==|<|>|=)?\s*(?:(?<latest>latest)|(?<version>\d+))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();
}

/// <summary>
/// 查询参数异常
/// </summary>
/// <param name="message"></param>
public class QueryArgumentException(string message) : Exception(message);

/// <summary>
/// 查询参数
/// </summary>
public record ListQueryParams
{
    /// <summary>
    /// 每页数量
    /// </summary>
    public int? PageCount { get; set; } = 100;
    /// <summary>
    /// 页索引
    /// </summary>
    public int? PageIndex { get; set; }

    /// <summary>
    /// 是否忽略大小写
    /// </summary>
    public bool? IgnoreCase { get; set; } = true;

    /// <summary>
    /// 是否获取详细信息
    /// </summary>
    public bool? IsDetailed { get; set; } = false;


    /// <summary>
    /// 排序, 默认按RowId降序<br/>
    /// 可以使用|分割进行多个排序, 第一个是主排序; 使用+-前缀代表升序或者降序排序<br/>
    /// 可选: ServerName Connected MaxConnections Season Mode IP Intent Port Days DaysInSeason RowId HashCode<br/>
    /// IsExclude属性无效
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? Sort { get; set; }

    /// <summary>
    /// 服务器名
    /// </summary>
    [JsonConverter(typeof(RegexValueJsonConverter))]
    public RegexValue? ServerName { get; set; }

    /// <summary>
    /// 玩家名
    /// </summary>
    [JsonConverter(typeof(RegexValueJsonConverter))]
    public RegexValue? PlayerName { get; set; }

    /// <summary>
    /// 季节, 可以使用|获取多个季节
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? Season { get; set; }

    /// <summary>
    /// 服务器版本 可以使用运算符&lt; &lt;= > >= =
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// 游戏模式, 可以使用|获取多个模式
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? GameMode { get; set; }


    /// <summary>
    /// 游戏风格, 可以使用|获取多个风格
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? Intent { get; set; }

    /// <summary>
    /// IP地址, 可以使用CIDR或者通配符\*.\*.\*.\*
    /// </summary>
    public string? IP { get; set; }

    /// <summary>
    /// 端口, 可以运算符&lt; &lt;= > >= =
    /// </summary>
    public string? Port { get; set; }

    /// <summary>
    /// 房主的KleiId
    /// </summary>
    public string? Host { get; set; }

    /// <summary>
    /// 平台, 可以使用|来获取多个平台
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? Platform { get; set; }

    /// <summary>
    /// 国家, 根据IsoCode
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? Country { get; set; }

    /// <summary>
    /// 根据Mod名搜索
    /// </summary>
    [JsonConverter(typeof(RegexValueJsonConverter))]
    public RegexValue? ModsName { get; set; }

    /// <summary>
    /// 通过ModId搜索Mod, 可以使用|来获取多个Id
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? ModsId { get; set; }

    /// <summary>
    /// 根据天数信息查询, 可以使用运算符&lt; &lt;= > >= =<br/>
    /// 也可以使用区间(包含两端): 10-100, 10- (大于等于10), -100 (小于等于100)
    /// </summary>
    public string? Days { get; set; }

    /// <summary>
    /// 季节已过去的天数, 可以运算符&lt; &lt;= > >= =或使用%后缀来表达已过去的百分比
    /// </summary>
    public string? DaysInSeason { get; set; }

    /// <summary>
    /// 描述
    /// </summary>
    [JsonConverter(typeof(RegexValueJsonConverter))]
    public RegexValue? Description { get; set; }

    /// <summary>
    /// 是否有密码
    /// </summary>
    public bool? IsPassword { get; set; }

    /// <summary>
    /// 是否是官方服务器
    /// </summary>
    public bool? IsOfficial { get; set; }

    /// <summary>
    /// 标签, 使用|获取多个标签
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? Tags { get; set; }

    /// <summary>
    /// 是否PVP
    /// </summary>
    public bool? IsPvp { get; set; }

    /// <summary>
    /// 连接个数, 可以使用%, 或者&lt; &lt;= > >= =
    /// </summary>
    [JsonConverter(typeof(ToStringJsonConverter))]
    public string? Connected { get; set; }

    /// <summary>
    /// 最大连接个数
    /// </summary>
    public string? MaxConnections { get; set; }

    /// <summary>
    /// 玩家角色
    /// </summary>
    [JsonConverter(typeof(RegexValueJsonConverter))]
    public RegexValue? PlayerPrefab { get; set; }

    /// <summary>
    /// 是否启用Mods
    /// </summary>
    public bool? IsMods { get; set; }

    /// <summary>
    /// 是否是专用服务器
    /// </summary>
    public bool? IsDedicated { get; set; }

    /// <summary>
    /// 所有者的玩家ID
    /// </summary>
    [JsonConverter(typeof(StringArrayJsonConverter))]
    public StringArray? OwnerNetId { get; set; }

    /// <summary>
    /// 是否允许新玩家加入
    /// </summary>
    public bool? IsAllowNewPlayers { get; set; }

    /// <summary>
    /// 服务器是否已暂停
    /// </summary>
    public bool? IsServerPaused { get; set; }

    /// <summary>
    /// 服务器网络类型
    /// </summary>
    public int? Nat { get; set; }

    /// <summary>
    /// 仅限好友加入
    /// </summary>
    public bool? IsFriendsOnly { get; set; }
}

/// <summary>
/// 正则值
/// </summary>
public readonly record struct RegexValue
{
    /// <summary>
    /// 值
    /// </summary>
    public string? Value { get; init; }
    /// <summary>
    /// 是否使用正则
    /// </summary>
    public bool IsRegex { get; init; }
    /// <summary>
    /// 是否排除
    /// </summary>
    public bool IsExclude { get; init; }
}

/// <summary>
/// 字符串或数组
/// </summary>
public readonly record struct StringArray
{
    /// <summary>
    /// 值
    /// </summary>
    [JsonConverter(typeof(StringSplitConverter))]
    public string?[]? Value { get; init; }

    /// <summary>
    /// 是否排除
    /// </summary>
    public bool IsExclude { get; init; }
}
