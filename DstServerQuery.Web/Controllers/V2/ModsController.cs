using Asp.Versioning;
using DstDownloaders.Mods;
using DstServerQuery.Models;
using DstServerQuery.Web.Helpers.ServerQueryer;
using DstServerQuery.Web.Models;
using DstServerQuery.Web.Models.Http;
using DstServerQuery.Web.Models.Http.Mods;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SteamDownloader.WebApi.Interfaces;

namespace DstServerQuery.Web.Controllers.V2;

[ApiController]
[ApiVersion(2.0)]
[Route("api/v{version:apiVersion}/[controller]")]
[Produces("application/json")]
public class ModsController(
            ILogger<ModsController> logger,
            LobbyServerManager LobbyDetailsManager,
            IServiceProvider serviceProvider,
            IMemoryCache memoryCache) : ControllerBase
{
    private readonly LobbyServerManager lobbyDetailsManager = LobbyDetailsManager;
    // 模组服务只在配置启用时注册, 未启用时只有依赖它的接口不可用
    private readonly DstModsFileService? modsService = serviceProvider.GetService<DstModsFileService>();
    private readonly ILogger _logger = logger;

    private static JsonResult ModsServiceDisabled() => ResponseBase.From(new ResponseBase() { Error = "Mods service is disabled" }, 503);

    /// <summary>
    /// 获取指定平台Mods的信息和使用量
    /// </summary>
    /// <param name="maxCount">最大返回个数</param>
    /// <param name="platform">平台, 默认Steam</param>
    /// <returns></returns>
    [HttpPost("GetUsage")]
    [ProducesResponseType<DstModsUsageResponse>(200)]
    public IActionResult GetUsage(int maxCount = 100, string platform = "Steam")
    {
        //_logger.Info("获取Mod个数 TopCount{0}", maxCount);
        var list = lobbyDetailsManager.GetCurrentServers();

        Platform platformEnum;
        if (int.TryParse(platform, out var platformNum))
        {
            platformEnum = (Platform)platformNum;
        }
        else if (Enum.TryParse(platform, true, out platformEnum)) { }
        else
        {
            platformEnum = Platform.Steam;
        }

        IEnumerable<LobbyModInfo> mods = list.Where(v => v is { ModsInfo: { } } && v.Platform == platformEnum)
            .SelectMany(v => v.ModsInfo ?? []);

        var group = mods.GroupBy(v => v.Id).Select(v =>
        {
            var mod = v.First();
            return new DstModCount(mod.Id, mod.Name, v.Count());
        });

        var r = group.OrderByDescending(v => v.Count);

        DstModsUsageResponse response = new();
        response.Mods = r.Take(maxCount);

        return response.ToJsonResult();
    }


    /// <summary>
    /// 获取正在游玩的Mods的名称和使用量
    /// </summary>
    /// <param name="minUsage">最小个数</param>
    /// <returns></returns>
    [HttpPost("GetUsageNames")]
    [ProducesResponseType<DstModsNameUsageResponse>(200)]
    public IActionResult GetUsageNames([FromQuery] int minUsage = 1)
    {
        var list = lobbyDetailsManager.GetCurrentServers();

        IEnumerable<string> mods = list.SelectMany(v => v.ModsInfo ?? []).Select(v => v.Name);

        var group = mods.GroupBy(v => v).Select(v => new DstModNameCount(v.Key, v.Count()));

        var r = group.OrderByDescending(v => v.Count)
            .Where(v => v.Count >= minUsage);

        DstModsNameUsageResponse response = new();
        response.Mods = r;

        return response.ToJsonResult();
    }


    /// <summary>
    /// 获取Mod信息
    /// </summary>
    /// <response code="404">Mod不存在</response>
    /// <response code="503">Mods服务未启用</response>
    /// <returns></returns>
    [HttpPost("GetModsInfo")]
    [ProducesResponseType<DstModsInfoResponse>(200)]
    [ProducesResponseType<ResponseBase>(404)]
    [ProducesResponseType<ResponseBase>(503)]
    public async Task<IActionResult> GetModInfo([FromBody] DstModsInfoRequest request)
    {
        if (modsService is null)
            return ModsServiceDisabled();

        DstModStore? info;
        try
        {
            info = await modsService.GetOrDownloadAsync(request.WorkshopId, HttpContext.RequestAborted);
        }
        catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            // 例如 "没有查询到指定Mod", 或者Steam请求失败
            _logger.LogWarning("获取Mod信息失败 WorkshopId:{WorkshopId} {Error}", request.WorkshopId, ex.Message);
            return ResponseBase.NotFound("Mod不存在或获取失败");
        }

        if (info?.SteamModInfo is null)
        {
            return ResponseBase.NotFound("Mod不存在");
        }

        return new DstModsInfoResponse()
        {
            Mod = new WebModsInfo(info, request.Language)
        }.ToJsonResult();
    }

    private static readonly char[] SortSplitChars = [',', '|', ';'];
    /// <summary>
    /// 查询Mods
    /// </summary>
    /// <response code="400">参数错误</response>
    /// <response code="503">Mods服务未启用</response>
    /// <returns></returns>
    [HttpPost("QueryMods")]
    [ProducesResponseType<ModsQueryResponse>(200)]
    [ProducesResponseType<ResponseBase>(400)]
    [ProducesResponseType<ResponseBase>(503)]
    public IActionResult QueryMods([FromBody] QueryModsParams param)
    {
        if (modsService is null)
            return ModsServiceDisabled();

        // 先规范化参数再做缓存key
        param = param with
        {
            PageSize = Math.Clamp(param.PageSize ?? 100, 1, 1000),
            PageIndex = Math.Max(param.PageIndex ?? 0, 0),
        };
        int pageSize = param.PageSize.Value;
        int pageIndex = param.PageIndex.Value;

        bool isCache = param is
        {
            PageSize: 100, Text: null or "", PageIndex: 0 or 1,
            Language: PublishedFileServiceLanguage.English or PublishedFileServiceLanguage.Chinese,
        };
        if (isCache && memoryCache.TryGetValue<ModsQueryResponse>(param, out var value))
        {
            return value!.ToJsonResult();
        }

        var text = param.Text;

        Func<string?, bool> IsMatch;
        if (string.IsNullOrEmpty(text))
        {
            IsMatch = v => true;
        }
        else if (text.Length > 2 && text[0] == '/' && text[^1] == '/') // 如果是/正则/
        {
            UserRegex regex;
            try
            {
                regex = new UserRegex(text[1..^1], param.IgnoreCase is true);
            }
            catch (ArgumentException)
            {
                return ResponseBase.BadRequest("正则表达式错误");
            }
            IsMatch = regex.IsMatch;
        }
        else
        {
            IsMatch = v => v?.Contains(text, param.IgnoreCase is true ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) is true;
        }

        //查询过滤器, 返回搜索相关程度, null为不匹配
        int? QueryFunc(DstModStore v)
        {
            // 没有Steam信息的无法显示
            if (v.SteamModInfo is not { } steamModInfo || v.UpdatedTime is null)
                return null;

            // 类型是必须满足的条件, 和搜索文字是 "并且" 的关系
            if (param.Type is DstModType.Client or DstModType.Server && v.ModInfoLua?.DstModType != param.Type)
                return null;

            if (string.IsNullOrEmpty(text))
                return 0;

            if (param.IsQueryWorkshopId is true && ulong.TryParse(text, out var id) && v.WorkshopId == id)
                return 10;

            if (param.IsQueryName is true
                && (IsMatch(steamModInfo.Name)
                    || v.ExtInfo.MultiLanguage?.Any(v => IsMatch(v.Value.Name)) == true))
                return 9;

            if (param.IsQueryDescription is true
                && (IsMatch(steamModInfo.Description)
                || v.ExtInfo.MultiLanguage?.Any(v => IsMatch(v.Value.Description)) == true))
                return 8;

            if (param.IsQueryTag is true && steamModInfo.Tags?.Any(v => IsMatch(v)) is true)
                return 7;

            if (param.IsQueryAuthor is true && IsMatch(v.ModInfoLua?.Author))
                return 6;

            return null;
        }

        QueryFilterResult[] matched;
        try
        {
            matched = modsService.Cache
                .AsParallel()
                .Where(v => v != null)
                .Select(v => QueryFunc(v!) is int level ? new QueryFilterResult(v!, level) : null)
                .Where(v => v != null)
                .ToArray()!;
        }
        catch (Exception ex) when (UserRegex.IsTimeout(ex))
        {
            return ResponseBase.BadRequest("正则匹配超时");
        }

        //排序, 第一个键是主排序
        IOrderedEnumerable<QueryFilterResult>? ordered = null;
        foreach (var sort in (param.Sort ?? "").Split(SortSplitChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(10))
        {
            bool isDesc = sort[0] == '-';
            if (!Enum.TryParse(sort.TrimStart('+', '-'), true, out QueryModsParams.SortType sortType))
                continue;
            if (sortType is QueryModsParams.SortType.Relevance && sort[0] != '+')
                isDesc = true; // 相关程度默认从高到低

            Func<QueryFilterResult, object?> key = sortType switch
            {
                QueryModsParams.SortType.UpdateTime => v => v.Store.UpdatedTime,
                QueryModsParams.SortType.CreatedTime => v => v.Store.SteamModInfo!.CreatedTime,
                QueryModsParams.SortType.Name => v => GetName(v.Store, param.Language),
                QueryModsParams.SortType.WorkshopId => v => v.Store.WorkshopId,
                QueryModsParams.SortType.Size => v => v.Store.ExtInfo.Size,
                QueryModsParams.SortType.Views => v => v.Store.SteamModInfo!.Views,
                QueryModsParams.SortType.Subscriptions => v => v.Store.SteamModInfo!.Subscriptions,
                QueryModsParams.SortType.Favorited => v => v.Store.SteamModInfo!.Favorited,
                QueryModsParams.SortType.CommentsPublic => v => v.Store.SteamModInfo!.CommentsPublic,
                _ => v => v.Level,
            };
            ordered = (ordered, isDesc) switch
            {
                (null, false) => matched.OrderBy(key),
                (null, true) => matched.OrderByDescending(key),
                (_, false) => ordered.ThenBy(key),
                (_, true) => ordered.ThenByDescending(key),
            };
        }
        // 默认: 没有搜索文字时按访问量, 有时按相关程度
        ordered ??= string.IsNullOrEmpty(text)
            ? matched.OrderByDescending(v => v.Store.SteamModInfo!.Views)
            : matched.OrderByDescending(v => v.Level);

        // 只为当前页构造返回数据
        var list = ordered.ThenBy(v => v.Store.WorkshopId)
            .Skip(pageIndex * pageSize)
            .Take(pageSize)
            .Select(v => new WebModsInfoLite(v.Store, param.Language))
            .ToArray();

        ModsQueryResponse response = new()
        {
            Mods = list,
            PageIndex = pageIndex,
            Count = list.Length,
            TotalCount = matched.Length,
            MaxPageIndex = Math.Max((matched.Length + pageSize - 1) / pageSize - 1, 0),
        };

        if (isCache)
        {
            memoryCache.Set(param, response, TimeSpan.FromSeconds(30));
            _logger.LogDebug("QueryMods已缓存 {Params}", param);
        }

        return response.ToJsonResult();
    }

    /// <summary>
    /// 指定语言的名称, 和 <see cref="WebModsInfoLite"/> 的取法一致
    /// </summary>
    private static string? GetName(DstModStore store, PublishedFileServiceLanguage? language)
    {
        if (language is { } lang && store.ExtInfo.MultiLanguage?.TryGetValue(lang, out var data) is true && data.Name is not null)
            return data.Name;
        return store.SteamModInfo?.Name;
    }
}


file record QueryFilterResult(DstModStore Store, int Level); // Level: 搜索相关程度(数字越高则越高)
