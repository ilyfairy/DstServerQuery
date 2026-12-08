using DstServerQuery.EntityFrameworkCore.Model;
using DstServerQuery.EntityFrameworkCore.Model.Entities;
using DstServerQuery.Models;
using DstServerQuery.Models.Lobby;
using DstServerQuery.Models.Requests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DstServerQuery.EntityFrameworkCore;

/// <summary>
/// 大厅服务器历史房间数量管理器
/// </summary>
public class HistoryCountService
{
    private readonly ILogger<HistoryCountService> _logger;
    private readonly IServiceScopeFactory serviceScopeFactory;
    private readonly Queue<ServerCountInfo> cache = new(10100); // 后台线程写, 请求线程读, 访问时加锁
    private readonly bool isCountFromPlayers;

    public DateTimeOffset LastUpdate { get; private set; }
    public DateTimeOffset First
    {
        get
        {
            lock (cache)
                return cache.TryPeek(out var first) ? first.UpdateDate : DateTimeOffset.Now;
        }
    }

    /// <summary>
    /// 缓存的快照
    /// </summary>
    public ServerCountInfo[] Cache => GetServerHistory();

    public HistoryCountService(IServiceScopeFactory serviceScopeFactory, ILogger<HistoryCountService> logger, DstWebConfig config)
    {
        _logger = logger;
        this.serviceScopeFactory = serviceScopeFactory;
        isCountFromPlayers = config.IsCountFromPlayers;
    }

    /// <summary>
    /// 初始化,缓存3天数据
    /// </summary>
    public async Task Initialize()
    {
        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<DstDbContext>();

        var day3 = DateTimeOffset.Now - TimeSpan.FromDays(3); //三天前
        var r = await dbContext.ServerHistoryCountInfos.Where(v => v.UpdateDate > day3).AsNoTracking().ToArrayAsync();
        lock (cache)
        {
            foreach (var item in r.OrderBy(v => v.UpdateDate))
            {
                cache.Enqueue(item);
            }
        }
        _logger.LogInformation("HistoryCountService 初始缓存个数:{CacheCount}", r.Length);
    }

    private async Task AddAsync(ServerCountInfo info, CancellationToken cancellationToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<DstDbContext>();

        var r = dbContext.ServerHistoryCountInfos.Add(info);
        await dbContext.SaveChangesAsync(cancellationToken);

        lock (cache)
        {
            cache.Enqueue(info);
            while (cache.Count > 10000)
            {
                cache.Dequeue();
            }
        }

    }

    // data to info
    public Task AddAsync(ICollection<LobbyServerDetailed> data, DateTimeOffset updateTime, CancellationToken cancellationToken)
    {
        LastUpdate = updateTime;

        ServerCountInfo countInfo = new();
        countInfo.UpdateDate = updateTime;
        countInfo.AllServerCount = data.Count;

        foreach (var item in data)
        {
            countInfo.AllPlayerCount += isCountFromPlayers ? item.Players?.Length ?? 0 : item.Connected;
            switch (item.Platform)
            {
                case Platform.Steam:
                    countInfo.SteamServerCount++;
                    countInfo.SteamPlayerCount += isCountFromPlayers ? item.Players?.Length ?? 0 : item.Connected;
                    break;
                case Platform.PlayStation:
                    countInfo.PlayStationServerCount++;
                    countInfo.PlayStationPlayerCount += isCountFromPlayers ? item.Players?.Length ?? 0 : item.Connected;
                    break;
                case Platform.WeGame or Platform.QQGame:
                    countInfo.WeGameServerCount++;
                    countInfo.WeGamePlayerCount += isCountFromPlayers ? item.Players?.Length ?? 0 : item.Connected;
                    break;
                case Platform.Xbox:
                    countInfo.XboxServerCount++;
                    countInfo.XboxPlayerCount += isCountFromPlayers ? item.Players?.Length ?? 0 : item.Connected;
                    break;
                case Platform.Switch:
                    countInfo.SwitchServerCount++;
                    countInfo.SwitchPlayerCount += isCountFromPlayers ? item.Players?.Length ?? 0 : item.Connected;
                    break;
            }
        }
        return AddAsync(countInfo, cancellationToken);
    }

    /// <summary>
    /// 获取缓存的服务器历史数量信息
    /// </summary>
    /// <returns></returns>
    public ServerCountInfo[] GetServerHistory()
    {
        lock (cache)
            return cache.ToArray();
    }
}
