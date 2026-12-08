using DstServerQuery;
using DstServerQuery.EntityFrameworkCore;
using DstServerQuery.EntityFrameworkCore.Model;
using DstServerQuery.EntityFrameworkCore.Model.Entities;
using DstServerQuery.Models;
using DstServerQuery.Models.Lobby;
using DstServerQuery.Models.Requests;
using DstServerQuery.Web.Helpers;
using EFCore.BulkExtensions;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;

namespace DstServerQuery.Web.Services;

public class DstHistoryService(ILogger<DstHistoryService> logger, DstWebConfig config, IServiceScopeFactory serviceScopeFactory, LobbyServerManager lobbyServerManager, HistoryCountService historyCountManager) : IHostedService
{
    private readonly CancellationTokenSource cts = new();
    private readonly TimeSpan historyLiteUpdateInterval = TimeSpan.FromSeconds(config.HistoryLiteUpdateInterval ?? 10 * 60);
    private readonly ConcurrentDictionary<string, LobbyServerDetailed> working = new();
    private readonly SemaphoreSlim chunkUpdateLock = new(1, 1);
    private int liteUpdating = 0; // 简略信息写库是否正在进行

    private DateTimeOffset lastHistoryLiteUpdate;


    public Task StartAsync(CancellationToken cancellationToken)
    {
        using (var scope = serviceScopeFactory.CreateScope())
        {
            if (config.IsDisabledInsertDatabase is not true && scope.ServiceProvider.GetRequiredService<DstDbContext>().Database.IsInMemory())
            {
                // 写历史记录用的 EFCore.BulkExtensions 不支持内存数据库
                logger.LogWarning("内存数据库不支持写入历史记录, 已跳过. 请设置 DstConfig:IsDisabledInsertDatabase=true");
                return Task.CompletedTask;
            }
        }

        if (config.IsDisabledInsertDatabase is not true)
        {
            lobbyServerManager.DetailsChunkUpdated += LobbyServerManager_DetailsChunkUpdated;
            lobbyServerManager.ServerUpdated += LobbyServerManager_Updated;
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        cts.Cancel();
        return Task.CompletedTask;
    }

    //详细信息
    private async void LobbyServerManager_DetailsChunkUpdated(object? sender, DstUpdatedDetailsChunk e)
    {
        var chunk = e.Chunk;
        using var scope = serviceScopeFactory.CreateScope();
        using var db = scope.ServiceProvider.GetRequiredService<DstDbContext>();
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(60));

        try
        {
            await chunkUpdateLock.WaitAsync(cts.Token); // 在try外面取消时不会执行finally里的Release
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
#if DEBUG
            foreach (var item in chunk)
            {
                if (!working.TryAdd(item.RowId, item))
                {
                    var err = e.Chunk.GroupBy(v => v.RowId).Where(v => v.Count() > 1).ToArray();
                }
            }
#endif
            await UpdatedDetailed(db, chunk);
#if DEBUG
            foreach (var item in chunk)
            {
                if (!working.TryRemove(item.RowId, out var server))
                {
                    var a = working.Where(v => v.Key == "KU_1W-yHDWL");
                }
            }
#endif
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "UpdateHistoryServerChunk更新异常");
        }
        finally
        {
            chunkUpdateLock.Release();
        }
    }

    //简略信息
    private async void LobbyServerManager_Updated(object? sender, DstUpdatedEventArgs e)
    {
        if (cts.Token.IsCancellationRequested) return;
        if (e.Servers.Count == 0) return;

        DateTimeOffset updateDateTime = e.UpdatedDateTime;

        if (updateDateTime - lastHistoryLiteUpdate <= historyLiteUpdateInterval) // 更新间隔
            return;

        // 上一轮还没写完时跳过这一轮, 避免写库慢时多轮并发堆积
        if (Interlocked.Exchange(ref liteUpdating, 1) == 1)
        {
            logger.LogWarning("上一次历史信息写入还未完成, 跳过本次");
            return;
        }

        lastHistoryLiteUpdate = updateDateTime;

        logger.LogInformation("历史信息储存数据库");
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<DstDbContext>();

            ICollection<LobbyServerDetailed> servers = e.Servers.ToArray();

            await historyCountManager.AddAsync(servers, updateDateTime, cts.Token);
            await UpdatedLite(dbContext, servers);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "UpdateHistoryServer失败");
        }
        finally
        {
            Volatile.Write(ref liteUpdating, 0);
        }
    }

    /// <summary>
    /// 有效的玩家, 同一个服务器内按NetId去重. 大厅数据不可信, 单个异常玩家不能让整批写入失败
    /// </summary>
    private static IEnumerable<LobbyPlayerInfo> ValidPlayers(LobbyServerDetailed server)
        => server.Players?.Where(v => !string.IsNullOrEmpty(v?.NetId)).DistinctBy(v => v.NetId) ?? [];

    private async Task EnsureServersCreated(DstDbContext dbContext, ICollection<LobbyServerDetailed> servers)
    {
        List<DstServerHistory> list = new(servers.Count);
        foreach (var server in servers)
        {
            //var server = allMap[unKey];
            var h = new DstServerHistory()
            {
                Id = server.RowId,
                IP = server.Address.IP,
                Port = server.Port,
                Host = server.Host,
                Name = server.Name,
                Platform = server.Platform,
                Intent = server.Intent.Value,
                GameMode = server.Mode.Value,
                UpdateTime = server.GetUpdateTime(),
            };
            list.Add(h);
        }

        try
        {
            await dbContext.BulkInsertOrUpdateAsync(list, new BulkConfig()
            {
                SetOutputIdentity = true,
            }, cancellationToken: cts.Token);
            await dbContext.BulkSaveChangesAsync(cancellationToken: cts.Token);
        }
        catch (Exception e)
        {
            logger.LogError("EnsureServersCreated Exception: {Exception}", e);
            throw;
        }
    }
    private async Task EnsurePlayersCreated(DstDbContext dbContext, IEnumerable<KeyValuePair<LobbyServerDetailed, LobbyPlayerInfo>> players)
    {
        HashSet<DstPlayer> updatePlayers = new(10000, DstPlayerEqualityComparer.Instance);

        foreach (var item in players)
        {
            updatePlayers.Add(new DstPlayer()
            {
                Id = item.Value.NetId,
                Name = item.Value.Name ?? "",
                Platform = item.Key.Platform,
            });
        }

        try
        {
            await dbContext.BulkInsertOrUpdateAsync(updatePlayers, new BulkConfig()
            {
                SetOutputIdentity = true
            });
            await dbContext.BulkSaveChangesAsync();
        }
        catch (Exception)
        {
            throw;
        }
    }


    private async Task UpdatedLite(DstDbContext dbContext, ICollection<LobbyServerDetailed> servers)
    {
        dbContext.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        await EnsureServersCreated(dbContext, servers);

        List<DstServerHistoryItem> updateList = new(servers.Count);
        foreach (var item in servers)
        {
            DstServerHistoryItem hItem = new()
            {
                ServerId = item.RowId,
                DateTime = item.GetUpdateTime(),
                PlayerCount = item.Connected,
                Season = item.Season.Value,
            };

            updateList.Add(hItem);
        }

        await dbContext.BulkInsertAsync(updateList, cancellationToken: cts.Token);
        await dbContext.BulkSaveChangesAsync(cancellationToken: cts.Token);
    }
    private async Task UpdatedDetailed(DstDbContext dbContext, ICollection<LobbyServerDetailed> servers)
    {
        dbContext.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await EnsureServersCreated(dbContext, servers);

        var ServerPlayerKV = servers.SelectMany(s => ValidPlayers(s).Select(v => KeyValuePair.Create(s, v)));
        await EnsurePlayersCreated(dbContext, ServerPlayerKV);

        List<DstServerHistoryItem> items = new();
        List<HistoryServerItemPlayer> pairs = new();
        foreach (var item in servers)
        {
            DstServerHistoryItem hItem = new()
            {
                IsDetailed = true,
                ServerId = item.RowId,
                DateTime = item.GetUpdateTime(),
                PlayerCount = item.Connected,
                Season = item.Season.Value,
                DaysInfo = DstDaysInfo.FromLobby(item.DaysInfo)
            };

            //dbContext.ServerHistoryItems.Add(hItem);
            items.Add(hItem);

            pairs.AddRange(ValidPlayers(item).Select(v => new HistoryServerItemPlayer()
            {
                HistoryServerItem = hItem,
                PlayerId = v.NetId
            }));
        }

        try
        {
            dbContext.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            await dbContext.ServerHistoryItems.AddRangeAsync(items, cts.Token);
            await dbContext.SaveChangesAsync(cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "History Item更新失败");
            return; // 条目没有写入就没有Id, 玩家关系会全部指向Id=0
        }

        foreach (var item in pairs)
        {
            item.HistoryServerItemId = item.HistoryServerItem.Id;
        }

        try
        {
            dbContext.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            await dbContext.HistoryServerItemPlayerPair.AddRangeAsync(pairs, cts.Token);
            await dbContext.SaveChangesAsync(cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "History PlayerPair更新失败");
        }

        //var pairsKvs = pairs.Select(v => new
        //{
        //    v.PlayerId,
        //    v.HistoryServerItem.Id,
        //}).ToArray();

        ////有重复的服务器和玩家
        //var uniquePairs = pairs.GroupBy(v => (v.PlayerId, v.HistoryServerItem.Id)).Select(v => v.First());
    }

}

