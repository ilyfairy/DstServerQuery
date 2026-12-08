using System.Diagnostics;
using System.Collections.Concurrent;
using DstServerQuery.Models.Requests;
using DstServerQuery.Models.Lobby;
using Microsoft.Extensions.Logging;

namespace DstServerQuery;

/// <summary>
/// 大厅的详细信息实时获取以及管理
/// </summary>
/// <remarks>
/// ServerMap里的对象发布后不再修改, 更新时用新对象替换引用, 避免API读到更新了一半的数据
/// </remarks>
public class LobbyServerManager : IDisposable
{
    private readonly ILogger? _logger;
    public ConcurrentDictionary<string, LobbyServerDetailed> ServerMap { get; } = new(2, 40000);
    private ICollection<LobbyServerDetailed> _serverCache = [];

    private readonly DstWebConfig _dstConfig;

    public bool Running => !HttpCancellationTokenSource.IsCancellationRequested;
    public LobbyDownloader LobbyDownloader { get; private set; }

    /// <summary>
    /// 最后更新时间
    /// </summary>
    public DateTimeOffset LastUpdate { get; private set; }

    public CancellationTokenSource HttpCancellationTokenSource { get; private set; } = new(0); // 初始为取消状态

    public event EventHandler<DstUpdatedEventArgs>? ServerUpdated;
    public event EventHandler<DstUpdatedDetailsChunk>? DetailsChunkUpdated;

    public bool ModifyEnabled { get; set; } = true;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _updateDetailsLock = new(); // 详细信息更新锁

    //参数是依赖注入
    public LobbyServerManager(DstWebConfig requestConfig, LobbyDownloader lobbyDownloader, ILogger<LobbyServerManager>? logger = null)
    {
        LobbyDownloader = lobbyDownloader;
        _logger = logger;
        _dstConfig = requestConfig;
    }


    public async Task Start()
    {
        // 先停止上一次启动的循环, 每次启动的循环只使用自己的token
        HttpCancellationTokenSource.Cancel();
        var cancellationTokenSource = new CancellationTokenSource();
        HttpCancellationTokenSource = cancellationTokenSource;
        var token = cancellationTokenSource.Token;

        try
        {
            await LobbyDownloader.InitializeAsync(token);
        }
        catch (Exception e)
        {
            // 不抛出, RequestLoop发现区域列表为空时会带退避地重试初始化
            _logger?.LogError(e, "大厅区域初始化失败, 稍后重试");
        }

        _logger?.LogInformation("开始DownloadLoop Task");

        //循环获取新版服务器数据
        _ = Task.Run(async () =>
        {
            try
            {
                await RequestLoop(token);
            }
            catch (Exception e)
            {
                cancellationTokenSource.Cancel();
                _logger?.LogError(e, "DownloadLoopException");
            }
        });

        //循环更新详细数据
        _ = UpdatingLoop(token);
    }

    public void Dispose()
    {
        HttpCancellationTokenSource.Cancel();
        GC.SuppressFinalize(this);
        _logger?.LogInformation("LobbyDetailsManager Dispose");
    }

    //循环获取数据
    private async Task RequestLoop(CancellationToken token)
    {
        List<string> newRowIdLst = new();
        HashSet<RegionPlatform> failedRegions = new();
        int failedCount = 0; // 连续失败次数, 用于退避
        while (!token.IsCancellationRequested)
        {
            bool modifyEnabled = ModifyEnabled;
            List<LobbyServer>? unchanged = modifyEnabled ? new(10000) : null;
            List<LobbyServer>? added = modifyEnabled ? new(1000) : null;
            try
            {
                newRowIdLst.Clear();
                failedRegions.Clear();

                // 区域列表为空(初始化失败)时重新初始化
                if (LobbyDownloader.RegionPlatformMap.Count == 0)
                {
                    _logger?.LogError("大厅区域列表为空, 重新初始化");
                    await LobbyDownloader.InitializeAsync(token);
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromMinutes(3));
                _logger?.LogInformation("开始 Download");

                await foreach (var item in LobbyDownloader.DownloadAllBriefs(failedRegions, cts.Token))
                {
                    newRowIdLst.Add(item.RowId);
                    if (AddOrReplace((LobbyServerDetailed)item))
                        unchanged?.Add(item); //重复的
                    else
                        added?.Add(item); //新增的
                }

                if (failedRegions.Count != 0 && failedRegions.Count >= LobbyDownloader.RegionPlatformMap.Count)
                {
                    throw new HttpRequestException("所有区域的简要信息都下载失败");
                }
                failedCount = 0;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                {
                    _logger?.LogWarning("取消请求, 结束");
                    break;
                }

                // 失败也要等待, 按连续失败次数退避, 避免无间隔的热循环
                failedCount++;
                var delay = TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, Math.Min(failedCount, 10) - 1), _dstConfig.ServerUpdateInterval ?? 60));
                if (ex is OperationCanceledException)
                {
                    _logger?.LogWarning("请求超时, {Delay}秒后重新请求", delay.TotalSeconds);
                }
                else
                {
                    _logger?.LogError(ex, "请求失败, {Delay}秒后重新请求", delay.TotalSeconds);
                }
                if (!await DelayAsync(delay, token)) break;
                continue;
            }

            LastUpdate = DateTimeOffset.Now;

            //移除的
            HashSet<string> newRowIds = [.. newRowIdLst];
            List<LobbyServer>? removed = modifyEnabled ? new(1000) : null;
            foreach (var (rowId, server) in ServerMap)
            {
                if (newRowIds.Contains(rowId)) continue;

                // 下载失败的区域保留上一轮的数据, 不当作移除
                if (server.LobbyRegion is not null && failedRegions.Contains(new(server.LobbyRegion, server.LobbyPlatform))) continue;

                // 不Dispose信号量, 可能还有请求在等待它
                _updateDetailsLock.TryRemove(rowId, out _);
                if (ServerMap.TryRemove(rowId, out var rm))
                {
                    removed?.Add(rm);
                }
            }

            _serverCache = [.. ServerMap.Values];

            // 订阅者的异常不能让循环退出
            try
            {
                ServerUpdated?.Invoke(this, new DstUpdatedEventArgs(_serverCache, DateTimeOffset.Now)
                {
                    UnchangedServers = unchanged,
                    AddedServers = added,
                    RemovedServers = removed
                });
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "ServerUpdated事件处理异常");
            }

            _logger?.LogInformation("已获取所有服务器数据  一共{Count}个  更新了{UnchangedCount}个  新增了{AddedCount}个  移除了{RemovedCount}个  失败的区域{FailedRegionCount}个",
                newRowIdLst.Count, unchanged?.Count.ToString() ?? "N/A", added?.Count.ToString() ?? "N/A", removed?.Count.ToString() ?? "N/A", failedRegions.Count);

            if (!await DelayAsync(TimeSpan.FromSeconds(_dstConfig.ServerUpdateInterval ?? 60), token)) break;
        }
    }

    /// <summary>
    /// 简要信息加入ServerMap, 已存在时用新对象替换并保留旧对象的详细信息
    /// </summary>
    /// <returns>true: 已存在, false: 新增</returns>
    private bool AddOrReplace(LobbyServerDetailed item)
    {
        while (true)
        {
            if (!ServerMap.TryGetValue(item.RowId, out var current))
            {
                if (ServerMap.TryAdd(item.RowId, item)) return false;
                continue;
            }

            // item还没发布, 可以修改; 简要信息不包含详细信息, 从旧对象继承
            if (current._IsDetailed)
            {
                item.CopyDetailsFrom(current);
            }
            if (ServerMap.TryUpdate(item.RowId, item, current)) return true;
        }
    }

    private async Task UpdatingLoop(CancellationToken token)
    {
        if (_dstConfig.ServerDetailsUpdateInterval is not { } interval) return;

        await Task.Yield();
        if (!await DelayAsync(TimeSpan.FromSeconds(20), token)) return; // 延迟,等待RequestLoop更新完

        Stopwatch s = new();
        DateTimeOffset lastUpdated = default;
        DateTimeOffset lastHistoryUpdateTime = new(); // 上次更新的详细信息历史记录时间
        while (!token.IsCancellationRequested)
        {
            //更新间隔; 没有房间时也要等待, 否则会空转
            var totalCount = ServerMap.Count;
            if (totalCount == 0 || DateTimeOffset.Now - lastUpdated < TimeSpan.FromSeconds(interval))
            {
                if (!await DelayAsync(TimeSpan.FromSeconds(1), token)) return;
                continue;
            }

            s.Restart();
            try
            {
                //历史记录更新间隔
                bool isInsertHistory = false;
                if (_dstConfig.HistoryDetailsUpdateInterval != null &&
                    DateTimeOffset.Now - lastHistoryUpdateTime >= TimeSpan.FromSeconds(_dstConfig.HistoryDetailsUpdateInterval.Value))
                {
                    lastHistoryUpdateTime = DateTimeOffset.Now;
                    isInsertHistory = true;
                    _logger?.LogInformation("此次更新开始添加到历史记录 {DateTime}", lastHistoryUpdateTime);
                }

                //开始更新
                var updatedCount = await LobbyDownloader.UpdateToDetails(ServerMap, updatedChunk =>
                {
                    if (!isInsertHistory) return;
                    try
                    {
                        DetailsChunkUpdated?.Invoke(this, new DstUpdatedDetailsChunk(updatedChunk, DateTimeOffset.Now));
                    }
                    catch (Exception e)
                    {
                        _logger?.LogError(e, "DetailsChunkUpdated事件处理异常");
                    }
                }, token);

                // 详细信息是替换引用写回ServerMap的, 刷新列表缓存
                _serverCache = [.. ServerMap.Values];

                _logger?.LogInformation("所有详细信息已更新  在{OriginCount}个中更新了{UpdateCount}  耗时:{ElapsedMinutes:0.00}分钟  距离上次更新{LateUpdate:0.00}分钟", totalCount, updatedCount, s.Elapsed.TotalMinutes, (DateTimeOffset.Now - lastUpdated).TotalMinutes);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger?.LogWarning(ex, "服务器详细信息更新异常");
            }
            catch (Exception)
            {
                return; // 已取消
            }

            lastUpdated = DateTimeOffset.Now;
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// 获取当前当前所有房间的详细数据
    /// </summary>
    /// <returns></returns>
    public ICollection<LobbyServerDetailed> GetCurrentServers()
    {
        var servers = _serverCache;
        return servers;
    }

    /// <summary>
    /// 通过RowId获取房间详细信息
    /// </summary>
    /// <param name="rowid">RowId</param>
    /// <param name="forceUpdate">是否强制更新</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns></returns>
    public async Task<LobbyServerDetailed?> GetDetailedByRowIdAsync(string rowid, bool forceUpdate, CancellationToken cancellationToken)
    {
        if (!ServerMap.ContainsKey(rowid)) return null;

        using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(HttpCancellationTokenSource.Token, cancellationToken);
        var token = linkedTokenSource.Token;

        var lck = _updateDetailsLock.GetOrAdd(rowid, _ => new(1, 1));
        await lck.WaitAsync(token); // 在try外面: 等待被取消时没有拿到锁, 不能Release
        try
        {
            // 等锁期间可能已经被其他请求更新或被移除
            if (ServerMap.GetValueOrDefault(rowid) is not { } server) return null;

            // 世界设置只有单独请求详情时才有 (批量更新不带), 还没有就也要请求一次
            if (forceUpdate || !server._IsDetailed || server.WorldGen is null || DateTimeOffset.Now - server._LastDetailedUpdate > TimeSpan.FromSeconds(20))
            {
                if (await LobbyDownloader.DownloadDetails(server, token) is { } newServer)
                {
                    LobbyDownloader.ReplaceServer(ServerMap, newServer);
                    server = newServer;
                }
            }
            return server;
        }
        finally
        {
            lck.Release();
        }
    }

}


public class DstUpdatedEventArgs : EventArgs
{
    public ICollection<LobbyServerDetailed> Servers { get; init; }
    public ICollection<LobbyServer>? AddedServers { get; init; }
    public ICollection<LobbyServer>? RemovedServers { get; init; }
    public ICollection<LobbyServer>? UnchangedServers { get; init; }

    public DateTimeOffset UpdatedDateTime { get; init; }

    public DstUpdatedEventArgs(ICollection<LobbyServerDetailed> data, DateTimeOffset updatedDateTime)
    {
        Servers = data;
        UpdatedDateTime = updatedDateTime;
    }
}

public class DstUpdatedDetailsChunk(ICollection<LobbyServerDetailed> chunks, DateTimeOffset updatedDateTime) : EventArgs
{
    public ICollection<LobbyServerDetailed> Chunk { get; } = chunks;
    public DateTimeOffset UpdatedDateTime { get; } = updatedDateTime;
}
