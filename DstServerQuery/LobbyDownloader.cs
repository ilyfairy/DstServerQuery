using DstServerQuery.Helpers;
using DstServerQuery.Models;
using DstServerQuery.Models.Lobby;
using DstServerQuery.Models.Requests;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DstServerQuery;

public record struct RegionPlatform(string Region, LobbyPlatform Platform);
public record struct RegionUrl(string BriefsUrl, string DetailsUrl);

public class LobbyDownloader
{
    public const string RegionCapabilitiesUrl = "https://lobby-v2-cdn.klei.com/regioncapabilities-v2.json";

    private const int MaxLogBodyLength = 512; // 日志里响应体的最大长度
    private const int ChunkCallbackSize = 1000; // 详细信息每累积这么多个回调一次

    private readonly HttpClient _http;
    private readonly HttpClient _httpUpdate;
    private readonly DstWebConfig _dstWebConfig;
    private readonly ILogger? _logger;

    //通过区域和平台获取url
    public Dictionary<RegionPlatform, RegionUrl> RegionPlatformMap { get; set; } = [];

    public LobbyDownloader(DstWebConfig dstWebConfig, ILogger? logger = null)
    {
        this._dstWebConfig = dstWebConfig;
        this._logger = logger;
        static HttpClient Create()
        {
            SocketsHttpHandler handler = new()
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // 长期使用的HttpClient, 定期重建连接以感知DNS变化
            };
            HttpClient http = new(handler);

            var cacheHeader = new System.Net.Http.Headers.CacheControlHeaderValue();
            cacheHeader.NoCache = true;
            cacheHeader.NoStore = true;
            http.DefaultRequestHeaders.CacheControl = cacheHeader;

            http.Timeout = TimeSpan.FromSeconds(100);
            return http;
        }

        _http = Create();
        _httpUpdate = Create();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        //获取"区域&平台"的url映射
        string[] platforms = ["Steam", "PSN", "Rail", "XBone", "Switch"];

        using var response = await _http.GetAsync(RegionCapabilitiesUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var obj = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var regions = obj?["LobbyRegions"]?.AsArray().Select(v => v?["Region"]?.GetValue<string>()).OfType<string>().ToArray() ?? [];

        // 为空时服务会一直是0个房间, 当作失败让调用方重试
        if (regions.Length == 0)
            throw new InvalidOperationException("RegionCapabilities 没有返回任何区域");

        // 构建完再替换, 不在其他线程读取时修改字典
        Dictionary<RegionPlatform, RegionUrl> map = [];
        foreach (var region in regions)
        {
            foreach (var platform in platforms)
            {
                map[new(region, Enum.Parse<LobbyPlatform>(platform))] =
                    new(
                        _dstWebConfig.LobbyProxyTemplate.Replace("{region}", region).Replace("{platform}", platform),
                        $"https://lobby-v2-{region}.klei.com/lobby/read"
                    );
            }
        }
        RegionPlatformMap = map;
    }

    //GET请求
    private async Task<List<LobbyServerDetailed>> DownloadBriefs(string url, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var get = await response.Content.ReadFromJsonAsync<LobbyGet<LobbyServerDetailed>>(cancellationToken).ConfigureAwait(false);
        return get?.Data ?? []; // 没有房间的区域Klei返回的就是 {}, 是正常的空列表
    }

    //POST请求
    /// <summary>
    /// 原地更新为详细信息
    /// </summary>
    public async ValueTask<bool> UpdateToDetails(LobbyServerDetailed server, CancellationToken cancellationToken = default)
    {
        var newServer = await DownloadDetails(server, cancellationToken).ConfigureAwait(false);
        if (newServer is null) return false;
        server.UpdateFrom(newServer);
        return true;
    }

    /// <summary>
    /// 获取单个房间的详细信息, 返回新的对象, 不修改传入的server
    /// </summary>
    internal async Task<LobbyServerDetailed?> DownloadDetails(LobbyServerDetailed server, CancellationToken cancellationToken = default)
    {
        var newServer = await DownloadSingle<LobbyServerDetailed>(server, v => v.RowId, cancellationToken).ConfigureAwait(false);
        if (newServer is null) return null;
        // 只有单独请求详情时才解析世界设置 (用户打开详情时), 解析失败就沿用之前的
        var worldGen = ParseWorldGen(newServer);
        MarkDetailed(newServer, server, DateTimeOffset.Now);
        newServer.WorldGen = worldGen ?? server.WorldGen;
        return newServer;
    }

    // 先通过代理请求, 失败或代理没返回这个房间时改为直连
    private async Task<T?> DownloadSingle<T>(LobbyServerDetailed server, Func<T, string?> rowIdOf, CancellationToken cancellationToken) where T : class
    {
        if (GetProxyUrl() is { } proxyUrl)
        {
            try
            {
                if (await RequestSingle(server, proxyUrl, rowIdOf, cancellationToken).ConfigureAwait(false) is { } result)
                    return result;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(e, "通过代理获取详细信息失败, 改为直连 RowId:{RowId}", server.RowId);
            }
        }
        return await RequestSingle(server, null, rowIdOf, cancellationToken).ConfigureAwait(false);
    }

    // proxyUrl为null时直接请求Klei
    private async Task<LobbyServerDetailed?> RequestDetails(LobbyServerDetailed server, string? proxyUrl, CancellationToken cancellationToken)
    {
        var newServer = await RequestSingle<LobbyServerDetailed>(server, proxyUrl, v => v.RowId, cancellationToken).ConfigureAwait(false);
        if (newServer is not null) MarkDetailed(newServer, server, DateTimeOffset.Now);
        return newServer;
    }

    // 请求单个房间, 响应反序列化成T
    private async Task<T?> RequestSingle<T>(LobbyServerDetailed server, string? proxyUrl, Func<T, string?> rowIdOf, CancellationToken cancellationToken) where T : class
    {
        if (server.LobbyRegion is null) return null;

        string url;
        object body;
        if (proxyUrl is null)
        {
            if (!RegionPlatformMap.TryGetValue(new(server.LobbyRegion, server.LobbyPlatform), out var regionUrl)) return null;
            url = regionUrl.DetailsUrl;
            body = new
            {
                __gameId = "DontStarveTogether",
                __token = _dstWebConfig.Token,
                query = new { __rowId = server.RowId },
            };
        }
        else
        {
            url = proxyUrl;
            body = new[] { new RowIdRegion(server.RowId, server.LobbyRegion) };
        }

        using var requestBody = JsonContent.Create(body, null, JsonSerializerOptions.Default);
        using var response = await _httpUpdate.PostAsync(url, requestBody, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode(); // 由调用方统一记录日志

        var get = await response.Content.ReadFromJsonAsync<LobbyGet<T>>(cancellationToken).ConfigureAwait(false);
        return get?.Data?.Find(v => rowIdOf(v) == server.RowId);
    }

    private static void MarkDetailed(LobbyServerDetailed newServer, LobbyServerDetailed oldServer, DateTimeOffset dateTime)
    {
        newServer.LobbyRegion = oldServer.LobbyRegion;
        newServer.LobbyPlatform = oldServer.LobbyPlatform;
        newServer._LastUpdate = dateTime;
        newServer._LastDetailedUpdate = dateTime;
        newServer._IsDetailed = true;
        // 世界设置原文不保存 (两万多个房间太占内存), 已经解析过的沿用
        newServer.WorldGenRaw = null;
        newServer.WorldGen = oldServer.WorldGen;
    }

    private LobbyWorldGen[]? ParseWorldGen(LobbyServerDetailed server)
    {
        if (server.WorldGenRaw is not { } raw) return null;
        try
        {
            return WorldGenParser.Parse(raw);
        }
        catch (InvalidDataException e)
        {
            _logger?.LogWarning("世界设置解析失败 RowId:{RowId} {Error}", server.RowId, e.Message);
            return null;
        }
    }

    /// <summary>
    /// 用新对象替换字典里的旧对象, 而不是原地修改 (旧对象可能正在被API读取)
    /// 房间如果已经被移除则不再加回去
    /// </summary>
    internal static void ReplaceServer(IDictionary<string, LobbyServerDetailed> servers, LobbyServerDetailed newServer)
    {
        if (servers is ConcurrentDictionary<string, LobbyServerDetailed> map)
        {
            while (map.TryGetValue(newServer.RowId, out var current) && !map.TryUpdate(newServer.RowId, newServer, current))
            {
            }
        }
        else if (servers.ContainsKey(newServer.RowId))
        {
            servers[newServer.RowId] = newServer;
        }
    }

    //POST请求
    /// <summary>
    /// 批量更新详细信息, 新数据会替换servers里的对象
    /// </summary>
    /// <returns>实际更新的数量</returns>
    public async Task<int> UpdateToDetails(IDictionary<string, LobbyServerDetailed> servers, Action<ICollection<LobbyServerDetailed>>? chunkCallback, CancellationToken cancellationToken = default)
    {
        if (servers.Count == 0) return 0;

        int updatedCount = 0;
        int failedCount = 0;
        List<LobbyServerDetailed> pending = new(ChunkCallbackSize + 100); // 每次调用独立, 出异常也不会残留到下一轮
        Lock pendingLock = new();

        // 写回servers, 每累积一批就回调一次 (回调拿到的是副本)
        void Commit(List<LobbyServerDetailed> updated)
        {
            LobbyServerDetailed[]? chunk = null;
            lock (pendingLock)
            {
                foreach (var item in updated)
                {
                    ReplaceServer(servers, item);
                }
                updatedCount += updated.Count;
                pending.AddRange(updated);
                if (pending.Count >= ChunkCallbackSize)
                {
                    chunk = [.. pending];
                    pending.Clear();
                }
            }
            if (chunk != null) chunkCallback?.Invoke(chunk);
        }

        void OnFailed(Exception e, string target)
        {
            // 只记录第一次的完整异常, 其余只计数, 避免刷屏
            if (Interlocked.Increment(ref failedCount) == 1)
                _logger?.LogWarning(e, "服务器详细信息下载失败 {Target}", target);
        }

        var targets = servers.Values
            .Where(v => v.LobbyRegion is not null && RegionPlatformMap.ContainsKey(new(v.LobbyRegion, v.LobbyPlatform)))
            .ToArray();

        ParallelOptions opt = new()
        {
            MaxDegreeOfParallelism = Math.Max(1, _dstWebConfig.UpdateThreads ?? 6),
            CancellationToken = cancellationToken
        };

        var proxyUrl = GetProxyUrl();
        if (string.IsNullOrWhiteSpace(proxyUrl))
        {
            // 没有代理: 逐个直连Klei, 有限并发, 单个失败不影响整轮
            await Parallel.ForEachAsync(targets.Chunk(50), opt, async (chunk, ct) =>
            {
                List<LobbyServerDetailed> updated = new(chunk.Length);
                foreach (var server in chunk)
                {
                    try
                    {
                        if (await RequestDetails(server, null, ct).ConfigureAwait(false) is { } newServer)
                            updated.Add(newServer);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        OnFailed(e, $"RowId:{server.RowId} Region:{server.LobbyRegion}");
                    }
                }
                Commit(updated);
            }).ConfigureAwait(false);
        }
        else
        {
            //并行更新
            await Parallel.ForEachAsync(targets.Chunk(50), opt, async (chunk, ct) =>
            {
                try
                {
                    using var content = JsonContent.Create(chunk.Select(v => new RowIdRegion(v.RowId, v.LobbyRegion!)), null, JsonSerializerOptions.Default);
                    using var r = await _httpUpdate.PostAsync(proxyUrl, content, ct).ConfigureAwait(false);

                    if (!r.IsSuccessStatusCode || !string.Equals(r.Content.Headers.ContentType?.MediaType, MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase))
                    {
                        var body = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        if (body.Length > MaxLogBodyLength) body = body[..MaxLogBodyLength] + "...";
                        _logger?.LogError("服务器详细信息下载失败 响应异常 Url:{Url} 状态:{StatusCode} 响应:{Body}", proxyUrl, r.StatusCode, body);
                        Interlocked.Increment(ref failedCount);
                        return;
                    }

                    var get = await r.Content.ReadFromJsonAsync<LobbyGet<LobbyServerDetailed>>(ct).ConfigureAwait(false);
                    var dateTime = DateTimeOffset.Now;

                    // 只接受本批请求的房间, 代理多返回或重复返回的数据忽略
                    var requested = chunk.ToDictionary(v => v.RowId);
                    List<LobbyServerDetailed> updated = new(chunk.Length);
                    foreach (var newServer in get?.Data ?? [])
                    {
                        if (newServer.RowId is not null && requested.Remove(newServer.RowId, out var server))
                        {
                            MarkDetailed(newServer, server, dateTime);
                            updated.Add(newServer);
                        }
                    }
                    Commit(updated);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    OnFailed(e, $"Url:{proxyUrl}");
                }
            }).ConfigureAwait(false);
        }

        if (pending.Count != 0)
        {
            chunkCallback?.Invoke([.. pending]);
        }

        if (failedCount > 0)
        {
            _logger?.LogWarning("服务器详细信息更新有{FailedCount}次请求失败", failedCount);
        }

        return updatedCount;
    }

    public IAsyncEnumerable<LobbyServer> DownloadAllBriefs(CancellationToken cancellationToken = default)
    {
        return DownloadAllBriefs(null, cancellationToken);
    }

    /// <summary>
    /// 下载所有区域的简要信息, 某个区域请求失败时跳过并记录到failedRegions, 不影响其他区域
    /// </summary>
    /// <remarks>请求失败(网络/状态码/JSON错误)的区域由调用方保留上一轮的数据; 返回空列表是正常的空区域</remarks>
    public async IAsyncEnumerable<LobbyServer> DownloadAllBriefs(ICollection<RegionPlatform>? failedRegions, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var map in RegionPlatformMap)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<LobbyServerDetailed>? servers = null;
            try
            {
                servers = await DownloadBriefs(map.Value.BriefsUrl, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(e, "简要信息下载失败 Url:{Url}", map.Value.BriefsUrl);
            }

            if (servers is null)
            {
                failedRegions?.Add(map.Key);
                continue;
            }

            var now = DateTimeOffset.Now;
            foreach (var item in servers)
            {
                item._LastUpdate = now;
                item.LobbyRegion = map.Key.Region;
                item.LobbyPlatform = map.Key.Platform;
                yield return item;
            }
        }
    }

    public string? GetProxyUrl()
    {
        var dstDetailsProxyUrls = _dstWebConfig.DstDetailsProxyUrls;

        if (dstDetailsProxyUrls is null or { Length: 0 }) return null;
        var rand = Random.Shared.Next() % dstDetailsProxyUrls.Length;
        return dstDetailsProxyUrls[rand];
    }

}

file record struct RowIdRegion(string RowId, string Region);

